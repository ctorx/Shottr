using Shottr.Capture;

namespace Shottr.Tests;

/// <summary>
/// Drives the stitcher with frames cut from a synthetic tall page, the way a scrolling window
/// would show it: an optional fixed header and footer, a viewport onto the page, and a scrollbar
/// at the right edge that changes in every frame.
/// </summary>
public class ScrollStitcherTests
{
    private const int Width = 120;
    private const int ScrollbarWidth = 10;
    private const int ViewHeight = 200;

    private sealed class FakeWindow
    {
        public readonly uint[] Page; // Width × PageHeight
        public readonly int PageHeight;
        public readonly int Header;
        public readonly int Footer;

        public FakeWindow(int pageHeight, int header = 0, int footer = 0, bool blankGaps = false, int seed = 1)
        {
            PageHeight = pageHeight;
            Header = header;
            Footer = footer;
            Page = new uint[Width * pageHeight];
            var rnd = new Random(seed);
            for (int y = 0; y < pageHeight; y++)
            {
                // With gaps, every other band of 15 rows is plain white, like spacing between paragraphs.
                bool blank = blankGaps && (y / 15) % 2 == 1;
                for (int x = 0; x < Width; x++)
                    Page[y * Width + x] = blank ? 0xFFFFFFu : (uint)rnd.Next(0, 0xFFFFFF);
            }
        }

        public int ViewportRows => ViewHeight - Header - Footer;
        public int MaxOffset => PageHeight - ViewportRows;

        public uint[] Frame(int offset)
        {
            var f = new uint[Width * ViewHeight];
            for (int y = 0; y < ViewHeight; y++)
            {
                for (int x = 0; x < Width; x++)
                {
                    uint p;
                    if (y < Header)
                        p = 0x203040u + (uint)x;
                    else if (y >= ViewHeight - Footer)
                        p = 0x405060u + (uint)(x * 3);
                    else
                        p = Page[(offset + y - Header) * Width + x];
                    f[y * Width + x] = p;
                }
                // The scrollbar thumb moves with the offset, so this strip differs in every frame.
                for (int x = Width - ScrollbarWidth; x < Width; x++)
                    f[y * Width + x] = Math.Abs(y - offset / 4) < 20 ? 0x888888u : 0xEEEEEEu;
            }
            return f;
        }
    }

    /// <summary>Checks a stitched image against the header, the whole page and the footer, ignoring the scrollbar strip.</summary>
    private static void AssertMatchesPage(FakeWindow w, uint[] image, int height)
    {
        Assert.Equal(w.Header + w.PageHeight + w.Footer, height);
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < Width - ScrollbarWidth; x++)
            {
                uint expected;
                if (y < w.Header)
                    expected = 0x203040u + (uint)x;
                else if (y >= height - w.Footer)
                    expected = 0x405060u + (uint)(x * 3);
                else
                    expected = w.Page[(y - w.Header) * Width + x];
                Assert.True(expected == image[y * Width + x], $"Pixel ({x}, {y}) differs.");
            }
        }
    }

    private static (uint[] Image, int Height) ScrollThrough(FakeWindow w, int step, ScrollStitcher s)
    {
        for (int offset = 0; ; offset = Math.Min(offset + step, w.MaxOffset))
        {
            StitchOutcome outcome = s.Add(w.Frame(offset));
            Assert.NotEqual(StitchOutcome.NoMatch, outcome);
            if (offset == w.MaxOffset)
                break;
        }
        uint[] image = s.Compose(out int height);
        return (image, height);
    }

    [Theory]
    [InlineData(37)]
    [InlineData(100)]
    [InlineData(150)]
    public void StitchesAPlainPage(int step)
    {
        var w = new FakeWindow(900);
        var (image, height) = ScrollThrough(w, step, new ScrollStitcher(Width, ViewHeight, 10_000));
        AssertMatchesPage(w, image, height);
    }

    [Fact]
    public void KeepsAStickyHeaderAndFooterOnce()
    {
        var w = new FakeWindow(700, header: 30, footer: 20);
        var (image, height) = ScrollThrough(w, 60, new ScrollStitcher(Width, ViewHeight, 10_000));
        AssertMatchesPage(w, image, height);
    }

    [Fact]
    public void HandlesBlankBandsBetweenContent()
    {
        var w = new FakeWindow(800, header: 25, blankGaps: true);
        var (image, height) = ScrollThrough(w, 50, new ScrollStitcher(Width, ViewHeight, 10_000));
        AssertMatchesPage(w, image, height);
    }

    [Fact]
    public void ReportsAnUnchangedFrame()
    {
        var w = new FakeWindow(600);
        var s = new ScrollStitcher(Width, ViewHeight, 10_000);
        Assert.Equal(StitchOutcome.First, s.Add(w.Frame(0)));
        Assert.Equal(StitchOutcome.Unchanged, s.Add(w.Frame(0)));
        Assert.Equal(ViewHeight, s.ImageHeight);
    }

    [Fact]
    public void IgnoresAFrameThatScrolledPastTheOverlap()
    {
        var w = new FakeWindow(900);
        var s = new ScrollStitcher(Width, ViewHeight, 10_000);
        s.Add(w.Frame(0));
        Assert.Equal(StitchOutcome.NoMatch, s.Add(w.Frame(400)));
        Assert.Equal(ViewHeight, s.ImageHeight);

        // After the miss, a frame that overlaps the last accepted one still joins correctly.
        Assert.Equal(StitchOutcome.Appended, s.Add(w.Frame(90)));
        Assert.Equal(ViewHeight + 90, s.ImageHeight);
    }

    [Fact]
    public void IgnoresAFrameThatScrolledUp()
    {
        var w = new FakeWindow(900);
        var s = new ScrollStitcher(Width, ViewHeight, 10_000);
        s.Add(w.Frame(100));
        Assert.Equal(StitchOutcome.NoMatch, s.Add(w.Frame(40)));
        Assert.Equal(ViewHeight, s.ImageHeight);
    }

    [Fact]
    public void StopsAtTheMaximumHeight()
    {
        var w = new FakeWindow(2000);
        var s = new ScrollStitcher(Width, ViewHeight, 500);
        s.Add(w.Frame(0));
        StitchOutcome last = StitchOutcome.First;
        for (int offset = 80; offset <= w.MaxOffset && last != StitchOutcome.LimitReached; offset += 80)
            last = s.Add(w.Frame(offset));
        Assert.Equal(StitchOutcome.LimitReached, last);
        Assert.True(s.IsFull);
        s.Compose(out int height);
        Assert.Equal(500, height);
    }
}
