using System;
using System.Collections.Generic;

namespace Shottr.Capture;

/// <summary>What happened to a frame handed to <see cref="ScrollStitcher.Add"/>.</summary>
public enum StitchOutcome
{
    /// <summary>The frame was the first one, and it starts the image.</summary>
    First,

    /// <summary>The frame shows the same content as the last accepted frame, so nothing was added.</summary>
    Unchanged,

    /// <summary>The frame scrolled further down, and its new rows were added to the image.</summary>
    Appended,

    /// <summary>
    /// The frame could not be lined up with the last accepted frame. Either it scrolled up, or it
    /// scrolled so far that the two frames no longer overlap. The frame was ignored.
    /// </summary>
    NoMatch,

    /// <summary>The image reached its maximum height. The frame's rows were added up to that height.</summary>
    LimitReached,
}

/// <summary>
/// Joins screenshots of a scrolling area into one tall image. Each frame is a grab of the same
/// screen rectangle, taken after the content has scrolled down. Pixels are BGR32 values, one
/// uint per pixel, row by row.
/// </summary>
/// <remarks>
/// <para>
/// The stitcher looks for the vertical shift that lines the previous frame up with the new one.
/// It reduces each row to a brightness profile: the average brightness of a fixed number of
/// column bins. It then picks the shift where the profiles of the overlapping rows differ least.
/// Profiles tolerate small rendering differences. Many apps scroll by fractional pixels at
/// display scales above 100%, so the same line of text is drawn slightly differently after each
/// scroll, and an exact pixel comparison would never match.
/// </para>
/// <para>
/// Rows that stay exactly the same at the top and bottom of the first two frames (a sticky
/// header, a toolbar, a status bar) are treated as fixed. They appear once at the top or bottom
/// of the result and are left out of the matching. A strip at the right edge is also left out of
/// the matching, because the scrollbar there changes in every frame.
/// </para>
/// </remarks>
public sealed class ScrollStitcher
{
    /// <summary>Fixed rows at the top or bottom may cover at most this share of the frame height.</summary>
    private const double MaxFixedShare = 0.4;

    /// <summary>How many column bins make up a row's brightness profile.</summary>
    private const int MaxBins = 64;

    /// <summary>A row whose brightest and darkest bins differ by less than this is treated as blank.</summary>
    private const int BlankRowRange = 6;

    /// <summary>
    /// The largest average difference per bin, on a 0–255 brightness scale, at which two rows still
    /// count as the same content.
    /// </summary>
    private const double MaxAverageDifference = 6.0;

    /// <summary>How many of the best coarse candidates are checked again on every row.</summary>
    private const int RefineCandidates = 6;

    private readonly int _width;
    private readonly int _height;
    private readonly int _maxHeight;
    private readonly int _bins;
    private readonly int[] _binStart;

    private uint[]? _first;
    private Frame? _prev;
    private int _top = -1;
    private int _bottom = -1;
    private readonly List<uint[]> _chunks = new();
    private int _chunkRows;
    private bool _full;

    /// <summary>A frame's pixels with the per-row data the matching uses.</summary>
    private sealed class Frame
    {
        public required uint[] Pixels;
        public required ulong[] Hashes;
        public required byte[] Profiles; // height × bins
        public required bool[] Informative;
    }

    /// <param name="width">Frame width in pixels.</param>
    /// <param name="height">Frame height in pixels.</param>
    /// <param name="maxHeight">The tallest image the stitcher will build, in pixels.</param>
    public ScrollStitcher(int width, int height, int maxHeight)
    {
        if (width <= 0 || height <= 0)
            throw new ArgumentOutOfRangeException(nameof(width), "Frames must have a positive size.");
        _width = width;
        _height = height;
        _maxHeight = Math.Max(height, maxHeight);

        // Leave out the right edge, where the scrollbar usually sits, unless the frame is too narrow.
        int strip = Math.Max(20, width / 50);
        int bandRight = width - strip >= width / 2 ? width - strip : width;
        _bins = Math.Min(MaxBins, bandRight);
        _binStart = new int[_bins + 1];
        for (int b = 0; b <= _bins; b++)
            _binStart[b] = (int)((long)bandRight * b / _bins);
    }

    public int FrameWidth => _width;
    public int FrameHeight => _height;

    /// <summary>How many frames have added content to the image, the first frame included.</summary>
    public int AcceptedFrames { get; private set; }

    /// <summary>The height of the image <see cref="Compose"/> would return now.</summary>
    public int ImageHeight => _first == null ? 0 : _height + _chunkRows;

    /// <summary>True once the image has reached its maximum height.</summary>
    public bool IsFull => _full;

    /// <summary>The shift, in pixels, between the last two accepted frames. Zero before the second frame.</summary>
    public int LastShift { get; private set; }

    /// <summary>Adds the next frame. The array must hold exactly width × height pixels.</summary>
    public StitchOutcome Add(uint[] pixels)
    {
        if (pixels.Length != _width * _height)
            throw new ArgumentException("The frame does not match the stitcher's size.", nameof(pixels));

        Frame frame = Analyze(pixels);
        if (_prev == null)
        {
            _first = pixels;
            _prev = frame;
            AcceptedFrames = 1;
            return StitchOutcome.First;
        }
        if (_full)
            return StitchOutcome.LimitReached;
        if (_prev.Hashes.AsSpan().SequenceEqual(frame.Hashes))
            return StitchOutcome.Unchanged;

        int top = _top, bottom = _bottom;
        if (top < 0)
            (top, bottom) = FindFixedRows(_prev.Hashes, frame.Hashes);

        int? found = FindShift(_prev, frame, top, bottom);
        if (found is not int shift)
            return StitchOutcome.NoMatch;
        // The content did not move. Something else changed, such as a blinking caret or an animation.
        if (shift == 0)
            return StitchOutcome.Unchanged;

        // The first successful match settles which rows are fixed for the rest of the capture.
        _top = top;
        _bottom = bottom;

        // The new rows are the last `shift` rows above the fixed footer.
        int rows = Math.Min(shift, _maxHeight - ImageHeight);
        int start = _height - bottom - shift;
        var chunk = new uint[rows * _width];
        Array.Copy(pixels, start * _width, chunk, 0, chunk.Length);
        _chunks.Add(chunk);
        _chunkRows += rows;

        _prev = frame;
        LastShift = shift;
        AcceptedFrames++;

        if (ImageHeight >= _maxHeight)
        {
            _full = true;
            return StitchOutcome.LimitReached;
        }
        return StitchOutcome.Appended;
    }

    /// <summary>
    /// Builds the stitched image: the first frame down to the fixed footer, then every added
    /// strip, then the fixed footer as it looks in the last accepted frame.
    /// </summary>
    public uint[] Compose(out int height)
    {
        if (_first == null || _prev == null)
        {
            height = 0;
            return Array.Empty<uint>();
        }
        int footer = Math.Max(0, _bottom);
        height = ImageHeight;
        var result = new uint[_width * height];

        int body = _height - footer;
        Array.Copy(_first, 0, result, 0, body * _width);
        int offset = body * _width;
        foreach (uint[] chunk in _chunks)
        {
            Array.Copy(chunk, 0, result, offset, chunk.Length);
            offset += chunk.Length;
        }
        Array.Copy(_prev.Pixels, body * _width, result, offset, footer * _width);
        return result;
    }

    // ---- Row data ---------------------------------------------------------------------------

    private Frame Analyze(uint[] pixels)
    {
        var hashes = new ulong[_height];
        var profiles = new byte[_height * _bins];
        var informative = new bool[_height];
        for (int y = 0; y < _height; y++)
        {
            int row = y * _width;
            ulong h = 14695981039346656037UL;
            int lo = 255, hi = 0;
            for (int b = 0; b < _bins; b++)
            {
                int from = _binStart[b], to = _binStart[b + 1];
                int sum = 0;
                for (int x = from; x < to; x++)
                {
                    uint p = pixels[row + x] & 0xFFFFFF; // the unused alpha byte of BGR32 carries no meaning
                    h = (h ^ p) * 1099511628211UL;
                    // Approximate luma from the blue, green and red bytes.
                    sum += ((int)(p & 0xFF) * 29 + (int)((p >> 8) & 0xFF) * 150 + (int)((p >> 16) & 0xFF) * 77) >> 8;
                }
                int avg = sum / (to - from);
                profiles[y * _bins + b] = (byte)avg;
                lo = Math.Min(lo, avg);
                hi = Math.Max(hi, avg);
            }
            hashes[y] = h;
            informative[y] = hi - lo >= BlankRowRange;
        }
        return new Frame { Pixels = pixels, Hashes = hashes, Profiles = profiles, Informative = informative };
    }

    /// <summary>Counts the rows at the top and bottom that are exactly the same in both frames.</summary>
    private (int Top, int Bottom) FindFixedRows(ulong[] prev, ulong[] next)
    {
        int limit = (int)(_height * MaxFixedShare);
        int top = 0;
        while (top < limit && prev[top] == next[top])
            top++;
        int bottom = 0;
        while (bottom < limit && prev[_height - 1 - bottom] == next[_height - 1 - bottom])
            bottom++;
        return (top, bottom);
    }

    // ---- Matching ---------------------------------------------------------------------------

    /// <summary>
    /// Finds how far the content moved up between the frames. Returns the shift in pixels, 0 when
    /// the content did not move, or null when no shift lines the frames up well enough.
    /// </summary>
    private int? FindShift(Frame prev, Frame next, int top, int bottom)
    {
        int middle = _height - top - bottom;
        // The frames must still share a fair slice of content to be trusted.
        int minOverlap = Math.Max(8, middle / 10);
        int maxShift = middle - minOverlap;
        if (maxShift < 0)
            return null;

        // A coarse pass on every fourth row ranks the shifts. The best few are then checked on every row.
        var candidates = new List<(double Cost, int Shift)>();
        for (int shift = 0; shift <= maxShift; shift++)
        {
            double cost = Cost(prev, next, top, middle, shift, step: 4);
            if (!double.IsNaN(cost))
                candidates.Add((cost, shift));
        }
        candidates.Sort();

        int? best = null;
        double bestCost = double.MaxValue;
        for (int i = 0; i < candidates.Count && i < RefineCandidates; i++)
        {
            int shift = candidates[i].Shift;
            double cost = Cost(prev, next, top, middle, shift, step: 1);
            if (!double.IsNaN(cost) && cost < bestCost)
            {
                bestCost = cost;
                best = shift;
            }
        }
        return bestCost <= MaxAverageDifference ? best : null;
    }

    /// <summary>
    /// The average difference per bin between the overlapping rows at the given shift, counting
    /// only rows that carry content in at least one of the two frames. Returns NaN when too few
    /// rows carry content to judge the shift.
    /// </summary>
    private double Cost(Frame prev, Frame next, int top, int middle, int shift, int step)
    {
        int overlap = middle - shift;
        long total = 0;
        int rows = 0;
        for (int y = top; y < top + overlap; y += step)
        {
            int a = y + shift;
            if (!prev.Informative[a] && !next.Informative[y])
                continue;
            int pa = a * _bins, pb = y * _bins;
            int diff = 0;
            for (int b = 0; b < _bins; b++)
                diff += Math.Abs(prev.Profiles[pa + b] - next.Profiles[pb + b]);
            total += diff;
            rows++;
        }
        // Blank rows match any shift, so a judgment needs a minimum of rows with content.
        int needed = Math.Max(2, overlap / step / 20);
        if (rows < needed)
            return double.NaN;
        return total / (double)(rows * _bins);
    }
}
