using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Shottr.Core;

/// <summary>
/// Prints a finished image. It shows the system print dialog through PrintDlgEx, which
/// Windows 11 presents as its modern print dialog, and draws the pages with GDI on the
/// printer device context that the dialog returns.
/// </summary>
internal static class ImagePrint
{
    /// <summary>Half-inch margins on every side, measured from the paper's edge.</summary>
    private const double MarginInches = 0.5;

    // The printer and its settings from the last print, kept so the dialog reopens with them.
    // These are global memory handles that the dialog may replace. They live for the whole app.
    private static IntPtr s_devMode, s_devNames;

    /// <summary>
    /// Shows the print dialog and prints the image. Returns false if the user cancelled.
    /// Throws if the dialog or the print job fails.
    /// </summary>
    public static bool Print(BitmapSource image, Window owner)
    {
        IntPtr dc = ChoosePrinter(new WindowInteropHelper(owner).Handle,
            landscape: image.PixelWidth > image.PixelHeight);
        if (dc == IntPtr.Zero)
            return false;
        try
        {
            PrintPages(dc, image);
            return true;
        }
        finally
        {
            DeleteDC(dc);
        }
    }

    /// <summary>Shows the dialog. Returns a printer DC, or zero when the user cancels.</summary>
    private static IntPtr ChoosePrinter(IntPtr owner, bool landscape)
    {
        if (s_devMode == IntPtr.Zero)
            s_devMode = DefaultPrinterDevMode(owner);
        // A capture wider than it is tall usually prints larger in landscape. The user can
        // still change it in the dialog.
        SetOrientation(s_devMode, landscape);

        var pd = new PRINTDLGEXW
        {
            lStructSize = (uint)Marshal.SizeOf<PRINTDLGEXW>(),
            hwndOwner = owner,
            hDevMode = s_devMode,
            hDevNames = s_devNames,
            Flags = PD_RETURNDC | PD_NOPAGENUMS | PD_NOSELECTION | PD_NOCURRENTPAGE | PD_USEDEVMODECOPIESANDCOLLATE,
            nCopies = 1,
            nStartPage = START_PAGE_GENERAL,
        };
        int hr = PrintDlgExW(ref pd);

        // The dialog may replace the handles, so keep whatever it returns.
        s_devMode = pd.hDevMode;
        s_devNames = pd.hDevNames;

        if (hr < 0 || pd.dwResultAction != PD_RESULT_PRINT)
        {
            if (pd.hDC != IntPtr.Zero)
                DeleteDC(pd.hDC);
            if (hr < 0)
                Marshal.ThrowExceptionForHR(hr);
            return IntPtr.Zero;
        }
        return pd.hDC;
    }

    private static void PrintPages(IntPtr dc, BitmapSource image)
    {
        // Device units per inch, and the page in device units. DC coordinates start at the
        // corner of the printable area, which is inset from the paper's edge.
        int dpiX = Math.Max(1, GetDeviceCaps(dc, LOGPIXELSX));
        int dpiY = Math.Max(1, GetDeviceCaps(dc, LOGPIXELSY));
        int printableWidth = GetDeviceCaps(dc, HORZRES), printableHeight = GetDeviceCaps(dc, VERTRES);
        int paperWidth = GetDeviceCaps(dc, PHYSICALWIDTH), paperHeight = GetDeviceCaps(dc, PHYSICALHEIGHT);
        int offsetX = GetDeviceCaps(dc, PHYSICALOFFSETX), offsetY = GetDeviceCaps(dc, PHYSICALOFFSETY);
        if (paperWidth <= 0 || paperHeight <= 0)
        {
            // Not a real printer: treat the whole surface as the paper.
            paperWidth = printableWidth;
            paperHeight = printableHeight;
            offsetX = offsetY = 0;
        }

        int marginX = (int)(MarginInches * dpiX), marginY = (int)(MarginInches * dpiY);
        int left = Math.Max(0, marginX - offsetX), top = Math.Max(0, marginY - offsetY);
        int right = Math.Min(printableWidth, paperWidth - marginX - offsetX);
        int bottom = Math.Min(printableHeight, paperHeight - marginY - offsetY);
        if (right - left < dpiX || bottom - top < dpiY)
            throw new InvalidOperationException("the paper is too small to print on.");

        // PrintLayout works in 1/96 inch, where one image pixel is one unit.
        var (scale, slices) = PrintLayout.Plan(image.PixelWidth, image.PixelHeight,
            (right - left) * 96.0 / dpiX, (bottom - top) * 96.0 / dpiY);

        int width = image.PixelWidth, stride = width * 4;
        var pixels = new byte[stride * image.PixelHeight];
        new FormatConvertedBitmap(image, PixelFormats.Bgr32, null, 0).CopyPixels(pixels, stride, 0);

        int destWidth = Math.Min(right - left, (int)Math.Round(width * scale * dpiX / 96));
        int destLeft = left + ((right - left) - destWidth) / 2;

        var info = new DOCINFOW { cbSize = Marshal.SizeOf<DOCINFOW>(), lpszDocName = "Shottr screenshot" };
        if (StartDocW(dc, ref info) <= 0)
            throw new InvalidOperationException("the printer did not accept the job.");

        GCHandle pin = GCHandle.Alloc(pixels, GCHandleType.Pinned);
        bool ok = true;
        try
        {
            foreach (PrintLayout.Slice slice in slices)
            {
                if (StartPage(dc) <= 0) { ok = false; break; }

                // Each page draws its band of rows as a separate top-down bitmap, so the source
                // rectangle always starts at the band's first row.
                var header = new BITMAPINFOHEADER
                {
                    biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
                    biWidth = width,
                    biHeight = -slice.Height,
                    biPlanes = 1,
                    biBitCount = 32,
                };
                IntPtr bits = pin.AddrOfPinnedObject() + slice.Top * stride;
                int destHeight = Math.Min(bottom - top, (int)Math.Round(slice.Height * scale * dpiY / 96));

                SetStretchBltMode(dc, HALFTONE);
                SetBrushOrgEx(dc, 0, 0, IntPtr.Zero);
                if (StretchDIBits(dc, destLeft, top, destWidth, destHeight,
                        0, 0, width, slice.Height, bits, ref header, DIB_RGB_COLORS, SRCCOPY) == 0)
                {
                    ok = false;
                    break;
                }

                if (EndPage(dc) <= 0) { ok = false; break; }
            }
        }
        finally
        {
            pin.Free();
        }

        if (ok && EndDoc(dc) > 0)
            return;
        AbortDoc(dc);
        throw new InvalidOperationException("the print job failed.");
    }

    // ---- Printer settings -----------------------------------------------------------------

    /// <summary>
    /// Reads the default printer's settings into a global memory block, so the orientation can
    /// be set before the dialog first opens. Returns zero if there is no default printer.
    /// </summary>
    private static IntPtr DefaultPrinterDevMode(IntPtr owner)
    {
        int length = 0;
        GetDefaultPrinterW(null, ref length);
        if (length <= 0)
            return IntPtr.Zero;
        var name = new char[length];
        if (!GetDefaultPrinterW(name, ref length))
            return IntPtr.Zero;
        string printer = new string(name).TrimEnd('\0');

        if (!OpenPrinterW(printer, out IntPtr handle, IntPtr.Zero))
            return IntPtr.Zero;
        try
        {
            int size = DocumentPropertiesW(owner, handle, printer, IntPtr.Zero, IntPtr.Zero, 0);
            if (size <= 0)
                return IntPtr.Zero;
            IntPtr block = GlobalAlloc(GMEM_MOVEABLE | GMEM_ZEROINIT, (UIntPtr)size);
            if (block == IntPtr.Zero)
                return IntPtr.Zero;
            IntPtr devMode = GlobalLock(block);
            int result = DocumentPropertiesW(owner, handle, printer, devMode, IntPtr.Zero, DM_OUT_BUFFER);
            GlobalUnlock(block);
            if (result < 0)
            {
                GlobalFree(block);
                return IntPtr.Zero;
            }
            return block;
        }
        finally
        {
            ClosePrinter(handle);
        }
    }

    private static void SetOrientation(IntPtr devModeBlock, bool landscape)
    {
        if (devModeBlock == IntPtr.Zero)
            return;
        IntPtr devMode = GlobalLock(devModeBlock);
        if (devMode == IntPtr.Zero)
            return;
        try
        {
            int fields = Marshal.ReadInt32(devMode, DevModeFieldsOffset);
            Marshal.WriteInt32(devMode, DevModeFieldsOffset, fields | DM_ORIENTATION);
            Marshal.WriteInt16(devMode, DevModeOrientationOffset, landscape ? DMORIENT_LANDSCAPE : DMORIENT_PORTRAIT);
        }
        finally
        {
            GlobalUnlock(devModeBlock);
        }
    }

    // ---- Interop --------------------------------------------------------------------------

    // DEVMODEW starts with a 32-character device name and four 16-bit fields. Then come
    // dmFields and a union whose first member is dmOrientation.
    private const int DevModeFieldsOffset = 64 + 8;
    private const int DevModeOrientationOffset = DevModeFieldsOffset + 4;
    private const int DM_ORIENTATION = 0x1;
    private const short DMORIENT_PORTRAIT = 1, DMORIENT_LANDSCAPE = 2;
    private const int DM_OUT_BUFFER = 2;
    private const uint GMEM_MOVEABLE = 0x2, GMEM_ZEROINIT = 0x40;

    private const uint PD_NOSELECTION = 0x4, PD_NOPAGENUMS = 0x8, PD_RETURNDC = 0x100;
    private const uint PD_USEDEVMODECOPIESANDCOLLATE = 0x40000, PD_NOCURRENTPAGE = 0x800000;
    private const uint START_PAGE_GENERAL = 0xFFFFFFFF;
    private const uint PD_RESULT_PRINT = 1;

    private const int HORZRES = 8, VERTRES = 10, LOGPIXELSX = 88, LOGPIXELSY = 90;
    private const int PHYSICALWIDTH = 110, PHYSICALHEIGHT = 111, PHYSICALOFFSETX = 112, PHYSICALOFFSETY = 113;
    private const int HALFTONE = 4, DIB_RGB_COLORS = 0;
    private const uint SRCCOPY = 0x00CC0020;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct PRINTDLGEXW
    {
        public uint lStructSize;
        public IntPtr hwndOwner;
        public IntPtr hDevMode;
        public IntPtr hDevNames;
        public IntPtr hDC;
        public uint Flags;
        public uint Flags2;
        public uint ExclusionFlags;
        public uint nPageRanges;
        public uint nMaxPageRanges;
        public IntPtr lpPageRanges;
        public uint nMinPage;
        public uint nMaxPage;
        public uint nCopies;
        public IntPtr hInstance;
        public IntPtr lpPrintTemplateName;
        public IntPtr lpCallback;
        public uint nPropertyPages;
        public IntPtr lphPropertyPages;
        public uint nStartPage;
        public uint dwResultAction;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DOCINFOW
    {
        public int cbSize;
        public string lpszDocName;
        public string? lpszOutput;
        public string? lpszDatatype;
        public uint fwType;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public uint biSize;
        public int biWidth;
        public int biHeight;
        public ushort biPlanes;
        public ushort biBitCount;
        public uint biCompression;
        public uint biSizeImage;
        public int biXPelsPerMeter;
        public int biYPelsPerMeter;
        public uint biClrUsed;
        public uint biClrImportant;
    }

    [DllImport("comdlg32.dll", CharSet = CharSet.Unicode)]
    private static extern int PrintDlgExW(ref PRINTDLGEXW pd);

    [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr dc);
    [DllImport("gdi32.dll")] private static extern int GetDeviceCaps(IntPtr dc, int index);
    [DllImport("gdi32.dll", CharSet = CharSet.Unicode)] private static extern int StartDocW(IntPtr dc, ref DOCINFOW info);
    [DllImport("gdi32.dll")] private static extern int StartPage(IntPtr dc);
    [DllImport("gdi32.dll")] private static extern int EndPage(IntPtr dc);
    [DllImport("gdi32.dll")] private static extern int EndDoc(IntPtr dc);
    [DllImport("gdi32.dll")] private static extern int AbortDoc(IntPtr dc);
    [DllImport("gdi32.dll")] private static extern int SetStretchBltMode(IntPtr dc, int mode);
    [DllImport("gdi32.dll")] private static extern bool SetBrushOrgEx(IntPtr dc, int x, int y, IntPtr previous);

    [DllImport("gdi32.dll")]
    private static extern int StretchDIBits(IntPtr dc, int xDest, int yDest, int destWidth, int destHeight,
        int xSrc, int ySrc, int srcWidth, int srcHeight, IntPtr bits, ref BITMAPINFOHEADER info, int usage, uint rop);

    [DllImport("winspool.drv", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetDefaultPrinterW(char[]? buffer, ref int length);

    [DllImport("winspool.drv", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool OpenPrinterW(string name, out IntPtr printer, IntPtr defaults);

    [DllImport("winspool.drv")] private static extern bool ClosePrinter(IntPtr printer);

    [DllImport("winspool.drv", CharSet = CharSet.Unicode)]
    private static extern int DocumentPropertiesW(IntPtr owner, IntPtr printer, string deviceName,
        IntPtr devModeOutput, IntPtr devModeInput, int mode);

    [DllImport("kernel32.dll")] private static extern IntPtr GlobalAlloc(uint flags, UIntPtr bytes);
    [DllImport("kernel32.dll")] private static extern IntPtr GlobalLock(IntPtr block);
    [DllImport("kernel32.dll")] private static extern bool GlobalUnlock(IntPtr block);
    [DllImport("kernel32.dll")] private static extern IntPtr GlobalFree(IntPtr block);
}
