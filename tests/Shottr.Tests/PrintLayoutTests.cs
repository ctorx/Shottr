using Shottr.Core;

namespace Shottr.Tests;

/// <summary>Checks how screenshots of different shapes are spread over printed pages.</summary>
public class PrintLayoutTests
{
    // A Letter page in portrait with 0.4 inch margins, in 1/96 inch units.
    private const double PageWidth = 739.2, PageHeight = 979.2;

    [Fact]
    public void SmallCaptureIsNotEnlarged()
    {
        var (scale, pages) = PrintLayout.Plan(400, 300, PageWidth, PageHeight);
        Assert.Equal(1, scale);
        Assert.Single(pages);
    }

    [Fact]
    public void WideCaptureIsFittedToWidth()
    {
        var (scale, pages) = PrintLayout.Plan(1920, 1080, PageWidth, PageHeight);
        Assert.Equal(PageWidth / 1920, scale, 6);
        Assert.Single(pages);
    }

    [Fact]
    public void SomewhatTallCaptureShrinksOntoOnePage()
    {
        // Fitted to the width it would be about 1.2 pages tall.
        var (scale, pages) = PrintLayout.Plan(1000, 1600, PageWidth, PageHeight);
        Assert.Equal(PageHeight / 1600, scale, 6);
        Assert.Single(pages);
    }

    [Fact]
    public void ScrollingCaptureKeepsWidthAndRunsOntoMorePages()
    {
        var (scale, pages) = PrintLayout.Plan(1000, 8000, PageWidth, PageHeight);
        Assert.Equal(PageWidth / 1000, scale, 6);
        Assert.True(pages.Count > 1);
        Assert.Equal(0, pages[0].Top);
        Assert.Equal(8000, pages.Sum(p => p.Height));
        for (int i = 1; i < pages.Count; i++)
            Assert.Equal(pages[i - 1].Top + pages[i - 1].Height, pages[i].Top);
        Assert.All(pages, p => Assert.True(p.Height * scale <= PageHeight + 1e-9));
    }
}
