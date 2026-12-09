using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading;

namespace Framelet.Recording;

/// <summary>
/// Writes an animated GIF as frames arrive. Each frame stores only the rectangle that changed, with its own palette
/// and unchanged pixels left transparent, so screen recordings stay sharp and small.
/// </summary>
/// <remarks>
/// A frame of a playing video changes almost every pixel, so the encoder works on flat arrays: no dictionaries or
/// allocations per pixel. A 1080p frame that changed completely takes a few tens of milliseconds.
/// </remarks>
internal sealed class GifWriter : IDisposable
{
    private const int TransparentIndex = 255;
    private const int ColorMask = 0xFFFFFF;
    private const int Unchanged = -1;
    private readonly Stream _output;
    private long _length;

    /// <summary>How many bytes the GIF has so far, counting what is still buffered; safe to read from another thread.</summary>
    internal long Length => Interlocked.Read(ref _length);
    private readonly int _width;
    private readonly int _height;
    private readonly Palette _palette = new();
    private readonly Lzw _lzw = new();
    private byte[]? _shown;
    private byte[]? _pending;
    private byte[]? _spare;
    private int[] _colors = [];
    private byte[] _indices = [];
    private long _pendingTime;
    private bool _finished;

    internal GifWriter(Stream output, int width, int height)
    {
        if (width is < 1 or > ushort.MaxValue || height is < 1 or > ushort.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(width), "The recorded area does not fit in a GIF.");
        _output = output;
        _width = width;
        _height = height;

        Write("GIF89a"u8);
        WriteShort(width);
        WriteShort(height);
        // No global palette; every frame brings its own.
        _output.WriteByte(0);
        _output.WriteByte(0);
        _output.WriteByte(0);
        // Loop forever.
        Write([0x21, 0xFF, 0x0B]);
        Write("NETSCAPE2.0"u8);
        Write([0x03, 0x01, 0x00, 0x00, 0x00]);
        _length = _output.CanSeek ? _output.Position : 0;
    }

    internal int FrameCount { get; private set; }

    /// <summary>Adds a top-down BGRA frame shown from <paramref name="time"/> (100 ns units). Frames are written once the next one arrives.</summary>
    internal void AddFrame(ReadOnlySpan<byte> pixels, int stride, long time)
    {
        ObjectDisposedException.ThrowIf(_finished, this);
        var frame = _spare ?? new byte[_width * _height * 4];
        _spare = null;
        for (var y = 0; y < _height; y++)
            pixels.Slice(y * stride, _width * 4).CopyTo(frame.AsSpan(y * _width * 4));

        if (_pending is not null)
        {
            if (frame.AsSpan().SequenceEqual(_pending))
            {
                // The picture did not change, so the pending frame simply stays on screen longer.
                _spare = frame;
                return;
            }
            WritePending(time);
            if (_output.CanSeek)
                Interlocked.Exchange(ref _length, _output.Position);
        }
        _pending = frame;
        _pendingTime = time;
    }

    /// <summary>Writes the last frame, shown until <paramref name="end"/>, and closes the file.</summary>
    internal void Finish(long end)
    {
        if (_finished)
            return;
        if (_pending is not null)
            WritePending(Math.Max(end, _pendingTime + 100_000));
        _output.WriteByte(0x3B);
        _output.Flush();
        _finished = true;
    }

    public void Dispose()
    {
        _finished = true;
        _output.Dispose();
    }

    private void WritePending(long nextTime)
    {
        var frame = _pending!;
        var delay = (int)Math.Clamp((nextTime - _pendingTime + 50_000) / 100_000, 2, ushort.MaxValue);
        var (left, top, right, bottom) = _shown is null ? (0, 0, _width - 1, _height - 1) : ChangedArea(_shown, frame);
        var width = right - left + 1;
        var height = bottom - top + 1;
        var count = width * height;
        if (_colors.Length < count)
        {
            _colors = new int[count];
            _indices = new byte[count];
        }

        // BGRA read as a little-endian int is 0xAARRGGBB; the low 24 bits are the color.
        var after = MemoryMarshal.Cast<byte, int>(frame.AsSpan());
        var before = _shown is null ? ReadOnlySpan<int>.Empty : MemoryMarshal.Cast<byte, int>(_shown.AsSpan());
        var colors = _colors.AsSpan(0, count);
        for (var y = 0; y < height; y++)
        {
            var source = (top + y) * _width + left;
            var target = colors.Slice(y * width, width);
            for (var x = 0; x < width; x++)
            {
                var color = after[source + x] & ColorMask;
                target[x] = before.IsEmpty || (before[source + x] & ColorMask) != color ? color : Unchanged;
            }
        }

        var table = _palette.Build(colors);
        var indices = _indices.AsSpan(0, count);
        _palette.Map(_colors, _indices, count, left, top, width);

        // Graphic control: keep the previous frame underneath, index 255 is transparent.
        Write([0x21, 0xF9, 0x04, 0x05]);
        WriteShort(delay);
        Write([TransparentIndex, 0x00]);
        _output.WriteByte(0x2C);
        WriteShort(left);
        WriteShort(top);
        WriteShort(width);
        WriteShort(height);
        _output.WriteByte(0x80 | 7); // local palette of 256 entries
        _output.Write(table);
        _lzw.Encode(_output, indices);

        _spare = _shown;
        _shown = frame;
        _pending = null;
        FrameCount++;
    }

    private (int Left, int Top, int Right, int Bottom) ChangedArea(byte[] shown, byte[] frame)
    {
        var before = MemoryMarshal.Cast<byte, int>(shown.AsSpan());
        var after = MemoryMarshal.Cast<byte, int>(frame.AsSpan());
        int left = _width, top = -1, right = -1, bottom = -1;
        for (var y = 0; y < _height; y++)
        {
            var was = before.Slice(y * _width, _width);
            var now = after.Slice(y * _width, _width);
            var first = was.CommonPrefixLength(now);
            if (first == _width)
                continue;
            var last = _width - 1;
            while (was[last] == now[last])
                last--;
            if (top < 0)
                top = y;
            bottom = y;
            left = Math.Min(left, first);
            right = Math.Max(right, last);
        }
        // Nothing changed only when two frames were equal, which AddFrame skips; keep one pixel to stay valid.
        return right < 0 ? (0, 0, 0, 0) : (left, top, right, bottom);
    }

    private void Write(ReadOnlySpan<byte> bytes) => _output.Write(bytes);

    private void WriteShort(int value)
    {
        _output.WriteByte((byte)value);
        _output.WriteByte((byte)(value >> 8));
    }

    /// <summary>
    /// Picks up to 255 colors. Interfaces usually have few colors, which are kept exactly. For photos, video and
    /// gradients, large single-color areas such as a white page keep their exact color, Wu's quantizer splits the
    /// rest by variance, and a light ordered dither smooths gradients where no palette color is close.
    /// </summary>
    private sealed class Palette
    {
        private const int Slots = 512;
        private const int Bins = 1 << 18;
        private const int MaximumExact = 48;
        // Pixels close to a palette color are not dithered: flat areas and text stay clean.
        private const int CloseEnough = 6;
        private const int DitherStrength = 14;
        private static readonly int[] Bayer = CreateBayer();
        private readonly int[] _slots = new int[Slots];
        private readonly byte[] _slotIndex = new byte[Slots];
        private readonly int[] _binCount = new int[Bins];
        private readonly int[] _candidate = new int[Bins];
        private readonly int[] _votes = new int[Bins];
        private readonly int[] _exactCount = new int[Bins];
        private readonly int[] _used = new int[Bins];
        private readonly int[] _reservedFrame = new int[Bins];
        private readonly byte[] _reservedIndex = new byte[Bins];
        private static readonly int Workers = Math.Clamp(Environment.ProcessorCount / 2, 1, 6);
        private readonly int[] _nearest = new int[Bins];
        private readonly int[] _paletteColors = new int[TransparentIndex];
        // Padded to whole vectors; 256 is a multiple of every vector width.
        private readonly int[] _searchRed = new int[256];
        private readonly int[] _searchGreen = new int[256];
        private readonly int[] _searchBlue = new int[256];
        private readonly Wu _wu = new();
        private readonly byte[] _table = new byte[256 * 3];
        private int _paletteSize;
        private int _frame;
        private bool _exact;

        /// <summary>Builds the palette for the changed pixels; the returned table is reused by the next frame.</summary>
        internal byte[] Build(ReadOnlySpan<int> colors)
        {
            Array.Clear(_table);
            // Kept below 2^23 so it fits beside a palette index in one int.
            _frame = (_frame + 1) & 0x7FFFFF;
            if (_frame == 0)
            {
                Array.Clear(_nearest);
                Array.Clear(_reservedFrame);
                _frame = 1;
            }
            if (TryExact(colors))
                return _table;

            // Pass 1: the color histogram for Wu, and the count and most common exact color of each 6-bit bin.
            var used = 0;
            var pixels = 0;
            _wu.Clear();
            foreach (var color in colors)
            {
                if (color < 0)
                    continue;
                pixels++;
                _wu.Add(color, 1);
                var bin = Bin(color);
                if (_binCount[bin]++ == 0)
                {
                    _used[used++] = bin;
                    _candidate[bin] = color;
                    _votes[bin] = 1;
                }
                else if (_candidate[bin] == color)
                    _votes[bin]++;
                else if (--_votes[bin] < 0)
                {
                    _candidate[bin] = color;
                    _votes[bin] = 1;
                }
            }

            // Pass 2, only when some bins are busy: exact counts of their most common colors.
            var heavy = Math.Max(32, pixels / 400);
            var anyHeavy = false;
            for (var i = 0; i < used && !anyHeavy; i++)
                anyHeavy = _binCount[_used[i]] >= heavy;
            if (anyHeavy)
            {
                foreach (var color in colors)
                {
                    if (color < 0)
                        continue;
                    var bin = Bin(color);
                    if (_binCount[bin] >= heavy && _candidate[bin] == color)
                        _exactCount[bin]++;
                }
            }

            // Colors that cover a large area get their own exact entry, so a white page stays white.
            var exactBins = new List<int>();
            for (var i = 0; i < used; i++)
            {
                var bin = _used[i];
                if (_exactCount[bin] >= heavy)
                    exactBins.Add(bin);
            }
            exactBins.Sort((a, b) => _exactCount[b].CompareTo(_exactCount[a]));
            if (exactBins.Count > MaximumExact)
                exactBins.RemoveRange(MaximumExact, exactBins.Count - MaximumExact);
            _paletteSize = 0;
            foreach (var bin in exactBins)
            {
                _wu.Add(_candidate[bin], -_exactCount[bin]);
                _reservedFrame[bin] = _frame;
                _reservedIndex[bin] = (byte)_paletteSize;
                _paletteColors[_paletteSize++] = _candidate[bin];
            }
            for (var i = 0; i < used; i++)
            {
                var bin = _used[i];
                _binCount[bin] = 0;
                _exactCount[bin] = 0;
            }

            _paletteSize += _wu.Build(_paletteColors.AsSpan(_paletteSize, TransparentIndex - _paletteSize));
            for (var i = 0; i < _paletteSize; i++)
            {
                _table[i * 3] = (byte)(_paletteColors[i] >> 16);
                _table[i * 3 + 1] = (byte)(_paletteColors[i] >> 8);
                _table[i * 3 + 2] = (byte)_paletteColors[i];
            }
            return _table;
        }

        /// <summary>Maps the changed rectangle at (<paramref name="left"/>, <paramref name="top"/>) to palette indices.</summary>
        internal void Map(int[] colorArray, byte[] indexArray, int count, int left, int top, int width)
        {
            if (_exact)
            {
                var colors = colorArray.AsSpan(0, count);
                var indices = indexArray.AsSpan(0, count);
                var last = Unchanged;
                var index = (byte)TransparentIndex;
                for (var i = 0; i < colors.Length; i++)
                {
                    var color = colors[i];
                    if (color != last)
                    {
                        last = color;
                        index = color < 0 ? (byte)TransparentIndex : _slotIndex[Find(color)];
                    }
                    indices[i] = index;
                }
                return;
            }

            PrepareSearch();
            // Busy frames are split into bands of rows on a few cores; small changes stay on this thread.
            var height = count / width;
            const int band = 32;
            var bands = (height + band - 1) / band;
            if (count < 200_000)
                MapRows(colorArray, indexArray, left, top, width, 0, height);
            else
                Parallel.For(0, bands, new ParallelOptions { MaxDegreeOfParallelism = Workers },
                    part => MapRows(colorArray, indexArray, left, top, width, part * band, Math.Min(height, (part + 1) * band)));
        }

        private void MapRows(int[] colors, byte[] indices, int left, int top, int width, int firstRow, int endRow)
        {
            var previous = Unchanged;
            var previousIndex = (byte)TransparentIndex;
            var previousDithers = false;
            for (var row = firstRow; row < endRow; row++)
            {
                // The pattern is tied to the screen position, so unchanged areas look the same in every frame.
                var pattern = Bayer.AsSpan(((top + row) & 7) << 3, 8);
                var line = colors.AsSpan(row * width, width);
                var output = indices.AsSpan(row * width, width);
                for (var column = 0; column < width; column++)
                {
                    var color = line[column];
                    if (color != previous)
                    {
                        previous = color;
                        previousDithers = false;
                        if (color < 0)
                            previousIndex = TransparentIndex;
                        else
                        {
                            var bin = Bin(color);
                            if (_reservedFrame[bin] == _frame && _candidate[bin] == color)
                                previousIndex = _reservedIndex[bin];
                            else
                            {
                                previousIndex = Nearest(bin);
                                previousDithers = Distance(color, _paletteColors[previousIndex]) > CloseEnough;
                            }
                        }
                    }
                    if (!previousDithers)
                    {
                        output[column] = previousIndex;
                        continue;
                    }
                    var offset = pattern[(left + column) & 7];
                    output[column] = Nearest(Bin(Shift(color >> 16, offset) << 16 | Shift(color >> 8, offset) << 8 | Shift(color, offset)));
                }
            }
        }

        /// <summary>Splits the palette into channel arrays padded with colors that never win, for <see cref="Nearest"/>.</summary>
        private void PrepareSearch()
        {
            Array.Fill(_searchRed, 10_000);
            Array.Fill(_searchGreen, 10_000);
            Array.Fill(_searchBlue, 10_000);
            for (var i = 0; i < _paletteSize; i++)
            {
                _searchRed[i] = _paletteColors[i] >> 16 & 0xFF;
                _searchGreen[i] = _paletteColors[i] >> 8 & 0xFF;
                _searchBlue[i] = _paletteColors[i] & 0xFF;
            }
        }

        /// <summary>The palette color nearest to the middle of a 6-bit bin, remembered for the rest of the frame.</summary>
        private byte Nearest(int bin)
        {
            // Frame and index share one int, so threads mapping other rows never see half an update.
            var known = _nearest[bin];
            if (known >> 8 == _frame)
                return (byte)known;
            var red = new Vector<int>((bin >> 12) * 4 + 2);
            var green = new Vector<int>((bin >> 6 & 0x3F) * 4 + 2);
            var blue = new Vector<int>((bin & 0x3F) * 4 + 2);
            var bestDistance = new Vector<int>(int.MaxValue);
            var bestIndex = Vector<int>.Zero;
            var index = Vector<int>.Indices;
            var step = new Vector<int>(Vector<int>.Count);
            for (var i = 0; i < _paletteSize; i += Vector<int>.Count)
            {
                var dr = new Vector<int>(_searchRed, i) - red;
                var dg = new Vector<int>(_searchGreen, i) - green;
                var db = new Vector<int>(_searchBlue, i) - blue;
                // Green counts most and blue least, roughly as the eye sees them.
                var distance = dr * dr * 3 + dg * dg * 4 + db * db * 2;
                var closer = Vector.LessThan(distance, bestDistance);
                bestDistance = Vector.ConditionalSelect(closer, distance, bestDistance);
                bestIndex = Vector.ConditionalSelect(closer, index, bestIndex);
                index += step;
            }
            var best = 0;
            var smallest = int.MaxValue;
            for (var lane = 0; lane < Vector<int>.Count; lane++)
            {
                if (bestDistance[lane] < smallest || (bestDistance[lane] == smallest && bestIndex[lane] < best))
                {
                    smallest = bestDistance[lane];
                    best = bestIndex[lane];
                }
            }
            _nearest[bin] = _frame << 8 | best;
            return (byte)best;
        }

        private static int Distance(int a, int b)
            => Math.Abs((a >> 16 & 0xFF) - (b >> 16 & 0xFF)) + Math.Abs((a >> 8 & 0xFF) - (b >> 8 & 0xFF)) + Math.Abs((a & 0xFF) - (b & 0xFF));

        private static int Shift(int channel, int offset) => Math.Clamp((channel & 0xFF) + offset, 0, 255);

        private static int[] CreateBayer()
        {
            int[] order = [0, 32, 8, 40, 2, 34, 10, 42, 48, 16, 56, 24, 50, 18, 58, 26, 12, 44, 4, 36, 14, 46, 6, 38,
                60, 28, 52, 20, 62, 30, 54, 22, 3, 35, 11, 43, 1, 33, 9, 41, 51, 19, 59, 27, 49, 17, 57, 25, 15, 47, 7, 39,
                13, 45, 5, 37, 63, 31, 55, 23, 61, 29, 53, 21];
            return [.. order.Select(value => (int)Math.Round((value + 0.5) / 64 * DitherStrength - DitherStrength / 2.0))];
        }

        /// <summary>Collects the exact colors, or returns false as soon as there are more than fit in the palette.</summary>
        private bool TryExact(ReadOnlySpan<int> colors)
        {
            Array.Fill(_slots, Unchanged);
            _exact = false;
            var distinct = 0;
            var last = Unchanged;
            foreach (var color in colors)
            {
                if (color == last || color < 0)
                    continue;
                last = color;
                var slot = Find(color);
                if (_slots[slot] == color)
                    continue;
                if (distinct == TransparentIndex)
                    return false;
                _slots[slot] = color;
                _slotIndex[slot] = (byte)distinct;
                _table[distinct * 3] = (byte)(color >> 16);
                _table[distinct * 3 + 1] = (byte)(color >> 8);
                _table[distinct * 3 + 2] = (byte)color;
                distinct++;
            }
            _exact = true;
            return true;
        }

        /// <summary>The slot that holds <paramref name="color"/>, or the empty slot where it would go.</summary>
        private int Find(int color)
        {
            var slot = (int)((uint)color * 2654435761u >> 23);
            while (_slots[slot] != color && _slots[slot] != Unchanged)
                slot = (slot + 1) & (Slots - 1);
            return slot;
        }

        private static int Bin(int color) => (color >> 6 & 0x3F000) | (color >> 4 & 0xFC0) | (color >> 2 & 0x3F);
    }

    /// <summary>
    /// Xiaolin Wu's color quantizer: a 32×32×32 histogram is cut into boxes, each time splitting the box whose colors
    /// vary most at the point that leaves the least variance. Smooth areas keep many close shades instead of bands.
    /// </summary>
    private sealed class Wu
    {
        private const int Side = 33;
        private const int Size = Side * Side * Side;
        private readonly long[] _weight = new long[Size];
        private readonly long[] _red = new long[Size];
        private readonly long[] _green = new long[Size];
        private readonly long[] _blue = new long[Size];
        private readonly long[] _squares = new long[Size];

        internal void Clear()
        {
            Array.Clear(_weight);
            Array.Clear(_red);
            Array.Clear(_green);
            Array.Clear(_blue);
            Array.Clear(_squares);
        }

        /// <summary>Adds <paramref name="count"/> pixels of a color; a negative count takes them out again.</summary>
        internal void Add(int color, int count)
        {
            int red = color >> 16 & 0xFF, green = color >> 8 & 0xFF, blue = color & 0xFF;
            var at = Index((red >> 3) + 1, (green >> 3) + 1, (blue >> 3) + 1);
            _weight[at] += count;
            _red[at] += red * count;
            _green[at] += green * count;
            _blue[at] += blue * count;
            _squares[at] += (long)(red * red + green * green + blue * blue) * count;
        }

        /// <summary>Writes up to <c>colors.Length</c> colors and returns how many there are.</summary>
        internal int Build(Span<int> colors)
        {
            if (colors.Length == 0)
                return 0;
            Accumulate();
            var boxes = new Box[colors.Length];
            var variance = new double[colors.Length];
            boxes[0] = new Box { R1 = 32, G1 = 32, B1 = 32 };
            var count = 1;
            var next = 0;
            while (count < colors.Length)
            {
                if (Cut(ref boxes[next], ref boxes[count]))
                {
                    variance[next] = boxes[next].Volume > 1 ? Variance(boxes[next]) : 0;
                    variance[count] = boxes[count].Volume > 1 ? Variance(boxes[count]) : 0;
                    count++;
                }
                else
                    variance[next] = 0;

                next = 0;
                for (var i = 1; i < count; i++)
                {
                    if (variance[i] > variance[next])
                        next = i;
                }
                if (variance[next] <= 0)
                    break;
            }

            var written = 0;
            for (var i = 0; i < count; i++)
            {
                var weight = Volume(boxes[i], _weight);
                if (weight <= 0)
                    continue;
                colors[written++] = (int)(Volume(boxes[i], _red) / weight) << 16 | (int)(Volume(boxes[i], _green) / weight) << 8
                    | (int)(Volume(boxes[i], _blue) / weight);
            }
            return written;
        }

        private static int Index(int red, int green, int blue) => (red * Side + green) * Side + blue;

        /// <summary>Turns the histogram into running sums, so any box is summed from its eight corners.</summary>
        private void Accumulate()
        {
            var weightArea = new long[Side];
            var redArea = new long[Side];
            var greenArea = new long[Side];
            var blueArea = new long[Side];
            var squareArea = new long[Side];
            for (var r = 1; r < Side; r++)
            {
                Array.Clear(weightArea);
                Array.Clear(redArea);
                Array.Clear(greenArea);
                Array.Clear(blueArea);
                Array.Clear(squareArea);
                for (var g = 1; g < Side; g++)
                {
                    long weightLine = 0, redLine = 0, greenLine = 0, blueLine = 0;
                    long squareLine = 0;
                    for (var b = 1; b < Side; b++)
                    {
                        var at = Index(r, g, b);
                        var below = Index(r - 1, g, b);
                        weightLine += _weight[at];
                        redLine += _red[at];
                        greenLine += _green[at];
                        blueLine += _blue[at];
                        squareLine += _squares[at];
                        weightArea[b] += weightLine;
                        redArea[b] += redLine;
                        greenArea[b] += greenLine;
                        blueArea[b] += blueLine;
                        squareArea[b] += squareLine;
                        _weight[at] = _weight[below] + weightArea[b];
                        _red[at] = _red[below] + redArea[b];
                        _green[at] = _green[below] + greenArea[b];
                        _blue[at] = _blue[below] + blueArea[b];
                        _squares[at] = _squares[below] + squareArea[b];
                    }
                }
            }
        }

        private static long Volume(in Box box, long[] moment)
            => moment[Index(box.R1, box.G1, box.B1)] - moment[Index(box.R1, box.G1, box.B0)]
                - moment[Index(box.R1, box.G0, box.B1)] + moment[Index(box.R1, box.G0, box.B0)]
                - moment[Index(box.R0, box.G1, box.B1)] + moment[Index(box.R0, box.G1, box.B0)]
                + moment[Index(box.R0, box.G0, box.B1)] - moment[Index(box.R0, box.G0, box.B0)];

        private double Variance(in Box box)
        {
            double red = Volume(box, _red), green = Volume(box, _green), blue = Volume(box, _blue);
            double squares = _squares[Index(box.R1, box.G1, box.B1)] - _squares[Index(box.R1, box.G1, box.B0)]
                - _squares[Index(box.R1, box.G0, box.B1)] + _squares[Index(box.R1, box.G0, box.B0)]
                - _squares[Index(box.R0, box.G1, box.B1)] + _squares[Index(box.R0, box.G1, box.B0)]
                + _squares[Index(box.R0, box.G0, box.B1)] - _squares[Index(box.R0, box.G0, box.B0)];
            var weight = Volume(box, _weight);
            return weight <= 0 ? 0 : squares - (red * red + green * green + blue * blue) / weight;
        }

        /// <summary>The part of a box sum that does not depend on where the box is cut along <paramref name="axis"/>.</summary>
        private static long Bottom(in Box box, int axis, long[] moment) => axis switch
        {
            0 => -moment[Index(box.R0, box.G1, box.B1)] + moment[Index(box.R0, box.G1, box.B0)]
                + moment[Index(box.R0, box.G0, box.B1)] - moment[Index(box.R0, box.G0, box.B0)],
            1 => -moment[Index(box.R1, box.G0, box.B1)] + moment[Index(box.R1, box.G0, box.B0)]
                + moment[Index(box.R0, box.G0, box.B1)] - moment[Index(box.R0, box.G0, box.B0)],
            _ => -moment[Index(box.R1, box.G1, box.B0)] + moment[Index(box.R1, box.G0, box.B0)]
                + moment[Index(box.R0, box.G1, box.B0)] - moment[Index(box.R0, box.G0, box.B0)]
        };

        /// <summary>The part of a box sum at the cut <paramref name="position"/> along <paramref name="axis"/>.</summary>
        private static long Top(in Box box, int axis, int position, long[] moment) => axis switch
        {
            0 => moment[Index(position, box.G1, box.B1)] - moment[Index(position, box.G1, box.B0)]
                - moment[Index(position, box.G0, box.B1)] + moment[Index(position, box.G0, box.B0)],
            1 => moment[Index(box.R1, position, box.B1)] - moment[Index(box.R1, position, box.B0)]
                - moment[Index(box.R0, position, box.B1)] + moment[Index(box.R0, position, box.B0)],
            _ => moment[Index(box.R1, box.G1, position)] - moment[Index(box.R1, box.G0, position)]
                - moment[Index(box.R0, box.G1, position)] + moment[Index(box.R0, box.G0, position)]
        };

        private double Maximize(in Box box, int axis, int first, int last, out int cut,
            long wholeRed, long wholeGreen, long wholeBlue, long wholeWeight)
        {
            long baseRed = Bottom(box, axis, _red), baseGreen = Bottom(box, axis, _green);
            long baseBlue = Bottom(box, axis, _blue), baseWeight = Bottom(box, axis, _weight);
            var best = 0.0;
            cut = -1;
            for (var position = first; position < last; position++)
            {
                double halfRed = baseRed + Top(box, axis, position, _red);
                double halfGreen = baseGreen + Top(box, axis, position, _green);
                double halfBlue = baseBlue + Top(box, axis, position, _blue);
                double halfWeight = baseWeight + Top(box, axis, position, _weight);
                if (halfWeight == 0)
                    continue;
                var score = (halfRed * halfRed + halfGreen * halfGreen + halfBlue * halfBlue) / halfWeight;
                halfRed = wholeRed - halfRed;
                halfGreen = wholeGreen - halfGreen;
                halfBlue = wholeBlue - halfBlue;
                halfWeight = wholeWeight - halfWeight;
                if (halfWeight == 0)
                    continue;
                score += (halfRed * halfRed + halfGreen * halfGreen + halfBlue * halfBlue) / halfWeight;
                if (score > best)
                {
                    best = score;
                    cut = position;
                }
            }
            return best;
        }

        private bool Cut(ref Box first, ref Box second)
        {
            long red = Volume(first, _red), green = Volume(first, _green), blue = Volume(first, _blue), weight = Volume(first, _weight);
            var bestRed = Maximize(first, 0, first.R0 + 1, first.R1, out var cutRed, red, green, blue, weight);
            var bestGreen = Maximize(first, 1, first.G0 + 1, first.G1, out var cutGreen, red, green, blue, weight);
            var bestBlue = Maximize(first, 2, first.B0 + 1, first.B1, out var cutBlue, red, green, blue, weight);

            second.R1 = first.R1;
            second.G1 = first.G1;
            second.B1 = first.B1;
            if (bestRed >= bestGreen && bestRed >= bestBlue)
            {
                if (cutRed < 0)
                    return false;
                second.R0 = first.R1 = cutRed;
                second.G0 = first.G0;
                second.B0 = first.B0;
            }
            else if (bestGreen >= bestBlue)
            {
                second.G0 = first.G1 = cutGreen;
                second.R0 = first.R0;
                second.B0 = first.B0;
            }
            else
            {
                second.B0 = first.B1 = cutBlue;
                second.R0 = first.R0;
                second.G0 = first.G0;
            }
            first.Volume = (first.R1 - first.R0) * (first.G1 - first.G0) * (first.B1 - first.B0);
            second.Volume = (second.R1 - second.R0) * (second.G1 - second.G0) * (second.B1 - second.B0);
            return true;
        }

        private struct Box
        {
            internal int R0, R1, G0, G1, B0, B1, Volume;
        }
    }

    /// <summary>GIF's LZW with 8-bit symbols. The string table is a hash on flat arrays.</summary>
    private sealed class Lzw
    {
        private const int Bits = 8;
        private const int Clear = 1 << Bits;
        private const int End = Clear + 1;
        private const int MaximumCode = 4096;
        private const int TableSize = 8192;
        private readonly int[] _keys = new int[TableSize];
        private readonly short[] _codes = new short[TableSize];
        private readonly byte[] _block = new byte[256];
        private Stream? _output;
        private int _blockLength;
        private int _buffer;
        private int _buffered;
        private int _codeSize;

        internal void Encode(Stream output, ReadOnlySpan<byte> indices)
        {
            output.WriteByte(Bits);
            _output = output;
            _blockLength = _buffer = _buffered = 0;
            _codeSize = Bits + 1;
            Array.Fill(_keys, -1);
            var nextCode = End + 1;

            Emit(Clear);
            int current = indices[0];
            for (var index = 1; index < indices.Length; index++)
            {
                int symbol = indices[index];
                // The current code is below 4096, so code and symbol fit in 20 bits.
                var key = (current << 8) | symbol;
                var slot = (int)((uint)key * 2654435761u >> 19);
                int found;
                while ((found = _keys[slot]) != key && found >= 0)
                    slot = (slot + 1) & (TableSize - 1);
                if (found == key)
                {
                    current = _codes[slot];
                    continue;
                }
                Emit(current);
                if (nextCode < MaximumCode)
                {
                    _keys[slot] = key;
                    _codes[slot] = (short)nextCode++;
                    if (nextCode > 1 << _codeSize && _codeSize < 12)
                        _codeSize++;
                }
                else
                {
                    Emit(Clear);
                    Array.Fill(_keys, -1);
                    nextCode = End + 1;
                    _codeSize = Bits + 1;
                }
                current = symbol;
            }
            Emit(current);
            Emit(End);
            if (_buffered > 0)
            {
                _block[++_blockLength] = (byte)_buffer;
                if (_blockLength == 255)
                    Flush();
            }
            Flush();
            output.WriteByte(0);
            _output = null;
        }

        private void Emit(int code)
        {
            _buffer |= code << _buffered;
            _buffered += _codeSize;
            while (_buffered >= 8)
            {
                _block[++_blockLength] = (byte)_buffer;
                _buffer >>= 8;
                _buffered -= 8;
                if (_blockLength == 255)
                    Flush();
            }
        }

        private void Flush()
        {
            if (_blockLength == 0)
                return;
            _block[0] = (byte)_blockLength;
            _output!.Write(_block, 0, _blockLength + 1);
            _blockLength = 0;
        }
    }
}
