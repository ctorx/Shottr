using System;
using System.Drawing.Printing;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using Shottr.Core;
using Shottr.Interop;

namespace Shottr.Editor;

/// <summary>
/// Shottr's own print dialog. It offers the controls of the Windows 11 print dialog without
/// the preview pane, which Windows cannot fill for classic apps. "More settings" opens the
/// printer driver's own preferences dialog, for paper size, quality and the rest.
/// </summary>
public partial class PrintWindow : Window
{
    private const int MaxCopies = 999;

    private PrinterSettings? _printer;
    private bool _loading;

    /// <summary>The chosen printer and settings, once the user clicks Print.</summary>
    public PrinterSettings? Result { get; private set; }

    /// <param name="previous">The settings from the last print, to reopen with, or null.</param>
    /// <param name="landscape">Whether to start in landscape, which suits wide captures.</param>
    public PrintWindow(PrinterSettings? previous, bool landscape)
    {
        InitializeComponent();
        _loading = true;

        string? wanted = previous?.PrinterName ?? new PrinterSettings().PrinterName;
        foreach (string name in PrinterSettings.InstalledPrinters)
            PrinterBox.Items.Add(name);
        int index = PrinterBox.Items.IndexOf(wanted);
        if (index < 0 && PrinterBox.Items.Count > 0)
            index = 0;

        if (previous != null && previous.PrinterName == wanted)
            _printer = (PrinterSettings)previous.Clone();
        _loading = false;
        PrinterBox.SelectedIndex = index; // Loads the printer and fills the fields.

        if (_printer == null)
        {
            PrintButton.IsEnabled = false;
            MoreSettingsLink.IsEnabled = false;
            ShowError("No printers are installed. Add one in Windows Settings, under Bluetooth & devices.");
            return;
        }
        CopiesBox.Text = Math.Max(1, (int)_printer.Copies).ToString();
        OrientationBox.SelectedIndex = landscape ? 1 : 0;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        Native.SetDarkTitleBar(new WindowInteropHelper(this).Handle, ThemeHelper.IsDarkMode);
    }

    private void PrinterBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || PrinterBox.SelectedItem is not string name)
            return;
        bool keepLayout = _printer != null;
        int orientation = OrientationBox.SelectedIndex;

        if (_printer == null || _printer.PrinterName != name)
            _printer = new PrinterSettings { PrinterName = name };
        HideError();
        if (!_printer.IsValid)
        {
            ShowError("Windows cannot reach this printer. Choose another one.");
            PrintButton.IsEnabled = false;
            MoreSettingsLink.IsEnabled = false;
            return;
        }
        PrintButton.IsEnabled = true;
        MoreSettingsLink.IsEnabled = true;

        LoadFields();
        // Switching printers keeps the orientation the user already chose.
        if (keepLayout && orientation >= 0)
            OrientationBox.SelectedIndex = orientation;
    }

    /// <summary>Shows the current printer's orientation and color mode in the fields.</summary>
    private void LoadFields()
    {
        if (_printer == null)
            return;
        PageSettings page = _printer.DefaultPageSettings;
        OrientationBox.SelectedIndex = page.Landscape ? 1 : 0;

        bool color = _printer.SupportsColor;
        ((ComboBoxItem)ColorBox.Items[0]).IsEnabled = color;
        ColorBox.SelectedIndex = color && page.Color ? 0 : 1;
    }

    /// <summary>Copies the fields into the printer settings.</summary>
    private void ApplyFields()
    {
        if (_printer == null)
            return;
        _printer.Copies = (short)ReadCopies();
        _printer.Collate = true;
        PageSettings page = _printer.DefaultPageSettings;
        page.Landscape = OrientationBox.SelectedIndex == 1;
        page.Color = ColorBox.SelectedIndex == 0 && _printer.SupportsColor;
    }

    // ---- Copies ---------------------------------------------------------------------------

    private int ReadCopies() =>
        int.TryParse(CopiesBox.Text, out int n) ? Math.Clamp(n, 1, MaxCopies) : 1;

    private void CopiesBox_PreviewTextInput(object sender, TextCompositionEventArgs e)
    {
        foreach (char ch in e.Text)
            if (!char.IsDigit(ch))
                e.Handled = true;
    }

    private void CopiesBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (CopiesBox.Text.Length > 0 && !int.TryParse(CopiesBox.Text, out _))
            CopiesBox.Text = "1";
    }

    private void CopiesUp_Click(object sender, RoutedEventArgs e) =>
        CopiesBox.Text = Math.Min(MaxCopies, ReadCopies() + 1).ToString();

    private void CopiesDown_Click(object sender, RoutedEventArgs e) =>
        CopiesBox.Text = Math.Max(1, ReadCopies() - 1).ToString();

    // ---- More settings --------------------------------------------------------------------

    private void MoreSettings_Click(object sender, RoutedEventArgs e)
    {
        if (_printer == null)
            return;
        ApplyFields();
        try
        {
            if (ShowDriverPreferences(_printer, new WindowInteropHelper(this).Handle))
            {
                LoadFields();
                if (_printer.Copies >= 1)
                    CopiesBox.Text = ((int)_printer.Copies).ToString();
            }
        }
        catch (Exception ex)
        {
            ShowError("Could not open the printer's settings: " + ex.Message);
        }
    }

    /// <summary>
    /// Opens the driver's preferences dialog on the current settings. Returns true, with the
    /// settings updated, if the user clicked OK.
    /// </summary>
    private static bool ShowDriverPreferences(PrinterSettings printer, IntPtr owner)
    {
        IntPtr devModeBlock = printer.GetHdevmode(printer.DefaultPageSettings);
        if (!OpenPrinterW(printer.PrinterName, out IntPtr handle, IntPtr.Zero))
        {
            GlobalFree(devModeBlock);
            throw new InvalidOperationException("Windows could not open the printer.");
        }
        try
        {
            IntPtr devMode = GlobalLock(devModeBlock);
            int result;
            try
            {
                result = DocumentPropertiesW(owner, handle, printer.PrinterName, devMode, devMode,
                    DM_IN_BUFFER | DM_IN_PROMPT | DM_OUT_BUFFER);
            }
            finally
            {
                GlobalUnlock(devModeBlock);
            }
            if (result != IDOK)
                return false;
            printer.SetHdevmode(devModeBlock);
            printer.DefaultPageSettings.SetHdevmode(devModeBlock);
            return true;
        }
        finally
        {
            ClosePrinter(handle);
            GlobalFree(devModeBlock);
        }
    }

    // ---- Print ----------------------------------------------------------------------------

    private void Print_Click(object sender, RoutedEventArgs e)
    {
        if (_printer == null)
            return;
        ApplyFields();
        Result = _printer;
        DialogResult = true;
    }

    private void ShowError(string message)
    {
        ErrorText.Text = message;
        ErrorText.Visibility = Visibility.Visible;
    }

    private void HideError() => ErrorText.Visibility = Visibility.Collapsed;

    // ---- Interop --------------------------------------------------------------------------

    private const int DM_OUT_BUFFER = 2, DM_IN_PROMPT = 4, DM_IN_BUFFER = 8;
    private const int IDOK = 1;

    [DllImport("winspool.drv", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool OpenPrinterW(string name, out IntPtr printer, IntPtr defaults);

    [DllImport("winspool.drv")] private static extern bool ClosePrinter(IntPtr printer);

    [DllImport("winspool.drv", CharSet = CharSet.Unicode)]
    private static extern int DocumentPropertiesW(IntPtr owner, IntPtr printer, string deviceName,
        IntPtr devModeOutput, IntPtr devModeInput, int mode);

    [DllImport("kernel32.dll")] private static extern IntPtr GlobalLock(IntPtr block);
    [DllImport("kernel32.dll")] private static extern bool GlobalUnlock(IntPtr block);
    [DllImport("kernel32.dll")] private static extern IntPtr GlobalFree(IntPtr block);
}
