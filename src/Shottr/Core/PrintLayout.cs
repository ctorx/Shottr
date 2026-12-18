using System;
using System.Collections.Generic;

namespace Shottr.Core;

/// <summary>
/// Decides how a screenshot is laid out on printed pages. Sizes are in device-independent
/// units (1/96 inch), and one image pixel counts as one unit.
/// </summary>
public static class PrintLayout
{
    /// <summary>
    /// A screenshot that is only somewhat taller than the page is shrunk to fit on one page, as
    /// long as that keeps at least this share of the size it would have when fitted to the
    /// page width. A taller one, such as a scrolling capture, is fitted to the width and runs
    /// onto more pages instead, so it stays readable.
    /// </summary>
    public const double MinOnePageShrink = 0.75;

    /// <summary>One printed page: the band of image rows it shows.</summary>
    public readonly record struct Slice(int Top, int Height);

    /// <summary>
    /// Returns the scale to print at and the bands of rows that go on each page. The image is
    /// never enlarged, so a small capture prints at its natural size.
    /// </summary>
    public static (double Scale, IReadOnlyList<Slice> Pages) Plan(
        int imageWidth, int imageHeight, double contentWidth, double contentHeight)
    {
        if (imageWidth <= 0 || imageHeight <= 0 || contentWidth <= 0 || contentHeight <= 0)
            throw new ArgumentOutOfRangeException(nameof(imageWidth), "Sizes must be positive.");

        double widthScale = Math.Min(1, contentWidth / imageWidth);
        double onePageScale = Math.Min(widthScale, contentHeight / imageHeight);

        if (onePageScale >= widthScale * MinOnePageShrink)
            return (onePageScale, new[] { new Slice(0, imageHeight) });

        // Each page shows as many whole rows as fit at the width-fitted scale.
        int rowsPerPage = Math.Max(1, (int)Math.Floor(contentHeight / widthScale));
        var pages = new List<Slice>();
        for (int top = 0; top < imageHeight; top += rowsPerPage)
            pages.Add(new Slice(top, Math.Min(rowsPerPage, imageHeight - top)));
        return (widthScale, pages);
    }
}
