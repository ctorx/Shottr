using System;
using System.Drawing.Printing;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Shottr.Editor;

namespace Shottr.Core;

/// <summary>
/// Prints a finished image. Shottr's own print dialog chooses the printer and settings, and
/// the pages are drawn with GDI on a device context for that printer.
/// </summary>
internal static class ImagePrint
{
    /// <summary>Half-inch margins on every side, measured from the paper's edge.</summary>
    private const double MarginInches = 0.5;

    /// <summary>The printer and settings from the last print, so the dialog reopens with them.</summary>
    private static PrinterSettings? s_lastPrinter;

    /// <summary>
    /// Shows the print dialog and prints the image. Returns false if the user cancelled.
    /// Throws if the print job fails.
    /// </summary>
    public static bool Print(BitmapSource image, Window owner)
    {
        var dialog = new PrintWindow(s_lastPrinter, landscape: image.PixelWidth > image.PixelHeight) { Owner = owner };
        if (dialog.ShowDialog() != true || dialog.Result == null)
            return false;
        PrinterSettings printer = dialog.Result;
        s_lastPrinter = printer;

        IntPtr dc = CreatePrinterDc(printer);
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

    /// <summary>Creates a device context for the printer with the chosen settings applied.</summary>
    private static IntPtr CreatePrinterDc(PrinterSettings printer)
    {
        IntPtr devModeBlock = printer.GetHdevmode(printer.DefaultPageSettings);
        try
        {
            IntPtr devMode = GlobalLock(devModeBlock);
            try
            {
                IntPtr dc = CreateDCW("WINSPOOL", printer.PrinterName, null, devMode);
                if (dc == IntPtr.Zero)
                    throw new InvalidOperationException("Windows could not open the printer.");
                return dc;
            }
            finally
            {
                GlobalUnlock(devModeBlock);
            }
        }
        finally
        {
            GlobalFree(devModeBlock);
        }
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

    // ---- Interop --------------------------------------------------------------------------

    private const int HORZRES = 8, VERTRES = 10, LOGPIXELSX = 88, LOGPIXELSY = 90;
    private const int PHYSICALWIDTH = 110, PHYSICALHEIGHT = 111, PHYSICALOFFSETX = 112, PHYSICALOFFSETY = 113;
    private const int HALFTONE = 4, DIB_RGB_COLORS = 0;
    private const uint SRCCOPY = 0x00CC0020;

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

    [DllImport("gdi32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateDCW(string driver, string device, string? output, IntPtr devMode);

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

    [DllImport("kernel32.dll")] private static extern IntPtr GlobalLock(IntPtr block);
    [DllImport("kernel32.dll")] private static extern bool GlobalUnlock(IntPtr block);
    [DllImport("kernel32.dll")] private static extern IntPtr GlobalFree(IntPtr block);
}
