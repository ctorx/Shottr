using System;
using System.Printing;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Shottr.Core;

/// <summary>Prints a finished image through the standard Windows print dialog.</summary>
internal static class ImagePrint
{
    /// <summary>Keeps the image clear of the paper edge even when the printer reports no margin.</summary>
    private const double MinMargin = 0.4 * 96;

    /// <summary>
    /// Caps the margin taken from the printer. Some drivers report the printable area for the
    /// other orientation, which would otherwise leave a wide blank strip.
    /// </summary>
    private const double MaxMargin = 0.75 * 96;

    /// <summary>Shows the print dialog and prints the image. Returns false if the user cancelled.</summary>
    public static bool Print(BitmapSource image)
    {
        var dialog = new PrintDialog { UserPageRangeEnabled = false };
        // A capture wider than it is tall usually prints larger in landscape.
        if (image.PixelWidth > image.PixelHeight)
            dialog.PrintTicket.PageOrientation = PageOrientation.Landscape;
        if (dialog.ShowDialog() != true)
            return false;

        double pageWidth = dialog.PrintableAreaWidth, pageHeight = dialog.PrintableAreaHeight;
        Thickness margin = GetMargin(dialog, pageWidth, pageHeight);
        double contentWidth = pageWidth - margin.Left - margin.Right;
        double contentHeight = pageHeight - margin.Top - margin.Bottom;

        var (scale, slices) = PrintLayout.Plan(image.PixelWidth, image.PixelHeight, contentWidth, contentHeight);

        var document = new FixedDocument();
        document.DocumentPaginator.PageSize = new Size(pageWidth, pageHeight);
        foreach (PrintLayout.Slice slice in slices)
        {
            BitmapSource part = slice.Top == 0 && slice.Height == image.PixelHeight
                ? image
                : new CroppedBitmap(image, new Int32Rect(0, slice.Top, image.PixelWidth, slice.Height));

            var picture = new Image
            {
                Source = part,
                Width = image.PixelWidth * scale,
                Height = slice.Height * scale,
                Stretch = Stretch.Fill,
            };
            RenderOptions.SetBitmapScalingMode(picture, BitmapScalingMode.HighQuality);

            var page = new FixedPage { Width = pageWidth, Height = pageHeight };
            // Centre the image across the page, and keep it at the top so pages read on.
            FixedPage.SetLeft(picture, margin.Left + (contentWidth - picture.Width) / 2);
            FixedPage.SetTop(picture, margin.Top);
            page.Children.Add(picture);

            var content = new PageContent();
            ((IAddChild)content).AddChild(page);
            document.Pages.Add(content);
        }

        dialog.PrintDocument(document.DocumentPaginator, "Shottr screenshot");
        return true;
    }

    /// <summary>
    /// Uses the printer's own unprintable border where it reports one, and never less than
    /// <see cref="MinMargin"/>.
    /// </summary>
    private static Thickness GetMargin(PrintDialog dialog, double pageWidth, double pageHeight)
    {
        double left = 0, top = 0, right = 0, bottom = 0;
        try
        {
            PageImageableArea? area = dialog.PrintQueue.GetPrintCapabilities(dialog.PrintTicket).PageImageableArea;
            if (area != null)
            {
                left = area.OriginWidth;
                top = area.OriginHeight;
                right = pageWidth - area.OriginWidth - area.ExtentWidth;
                bottom = pageHeight - area.OriginHeight - area.ExtentHeight;
            }
        }
        catch (Exception)
        {
            // Some drivers cannot report capabilities. The minimum margin is enough then.
        }
        static double Clamp(double value) => Math.Clamp(value, MinMargin, MaxMargin);
        return new Thickness(Clamp(left), Clamp(top), Clamp(right), Clamp(bottom));
    }
}
