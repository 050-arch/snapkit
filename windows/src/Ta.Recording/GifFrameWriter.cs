using System.Buffers;
using System.Collections.Concurrent;

namespace Ta.Recording;

/// <summary>录屏往哪写：视频（<see cref="Mp4FrameWriter"/>）或动图（<see cref="GifFrameWriter"/>）。</summary>
internal interface IFrameWriter : IAsyncDisposable
{
    bool Write(ReadOnlySpan<byte> bgra, TimeSpan timestamp);

    Task CompleteAsync();

    int WrittenFrames { get; }

    int DroppedFrames { get; }
}

/// <summary>
/// 把一串 BGRA 帧写成循环播放的 GIF。每帧只存和上一帧不同的那一块，没变的像素留透明；
/// 画面不动时不加帧，只把上一帧的停留时间延长 —— 屏幕内容这样存最省。
/// </summary>
public sealed class GifFrameWriter : IFrameWriter
{
    /// <summary>最长边上限（像素）；再大的区域等比缩小，不然文件大得发不出去。</summary>
    public const int MaxSide = 1000;

    private const int MaxQueuedFrames = 6;

    private readonly BlockingCollection<(int[] Pixels, TimeSpan Time)> _queue = new(MaxQueuedFrames);
    private readonly int _sourceWidth;
    private readonly int _sourceHeight;
    private readonly Stream _file;
    private readonly Task _worker;
    private TimeSpan _last = TimeSpan.MinValue;
    private int _written;
    private int _dropped;

    public GifFrameWriter(string path, int width, int height)
    {
        _sourceWidth = width;
        _sourceHeight = height;
        var scale = Math.Min(1.0, (double)MaxSide / Math.Max(width, height));
        Width = Math.Max(1, (int)Math.Round(width * scale));
        Height = Math.Max(1, (int)Math.Round(height * scale));

        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        _file = new BufferedStream(File.Create(path), 1 << 16);
        _worker = Task.Factory.StartNew(Work, TaskCreationOptions.LongRunning);
    }

    public int Width { get; }

    public int Height { get; }

    public int WrittenFrames => _written;

    public int DroppedFrames => _dropped;

    public bool Write(ReadOnlySpan<byte> bgra, TimeSpan timestamp)
    {
        if (bgra.Length != _sourceWidth * _sourceHeight * 4)
        {
            throw new ArgumentException($"帧长度 {bgra.Length} 与 {_sourceWidth}×{_sourceHeight} 不符");
        }

        if (_worker.IsFaulted)
        {
            // 磁盘满之类：让录制停下来报错。
            _worker.GetAwaiter().GetResult();
        }

        if (_queue.IsAddingCompleted || timestamp <= _last)
        {
            return false;
        }

        if (_queue.Count >= MaxQueuedFrames)
        {
            Interlocked.Increment(ref _dropped);
            return false;
        }

        _last = timestamp;
        var pixels = ArrayPool<int>.Shared.Rent(Width * Height);
        Scale(bgra, pixels);
        _queue.Add((pixels, timestamp));
        return true;
    }

    public async Task CompleteAsync()
    {
        if (!_queue.IsAddingCompleted)
        {
            _queue.CompleteAdding();
        }

        await _worker.ConfigureAwait(false);
        await _file.DisposeAsync().ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await CompleteAsync().ConfigureAwait(false);
        }
        catch
        {
            // 写文件的错误由 CompleteAsync 的调用方拿到，这里只保证释放。
            try
            {
                await _file.DisposeAsync().ConfigureAwait(false);
            }
            catch (IOException)
            {
            }
        }
    }

    /// <summary>缩到输出大小（面积平均），像素变成 0xRRGGBB。</summary>
    private void Scale(ReadOnlySpan<byte> bgra, int[] output)
    {
        if (Width == _sourceWidth && Height == _sourceHeight)
        {
            for (int i = 0, p = 0; i < Width * Height; i++, p += 4)
            {
                output[i] = bgra[p] | (bgra[p + 1] << 8) | (bgra[p + 2] << 16);
            }

            return;
        }

        for (var y = 0; y < Height; y++)
        {
            var top = y * _sourceHeight / Height;
            var bottom = Math.Max(top + 1, (y + 1) * _sourceHeight / Height);
            for (var x = 0; x < Width; x++)
            {
                var left = x * _sourceWidth / Width;
                var right = Math.Max(left + 1, (x + 1) * _sourceWidth / Width);
                int r = 0, g = 0, b = 0;
                for (var sy = top; sy < bottom; sy++)
                {
                    var p = ((sy * _sourceWidth) + left) * 4;
                    for (var sx = left; sx < right; sx++, p += 4)
                    {
                        b += bgra[p];
                        g += bgra[p + 1];
                        r += bgra[p + 2];
                    }
                }

                var n = (right - left) * (bottom - top);
                output[(y * Width) + x] = (b / n) | ((g / n) << 8) | ((r / n) << 16);
            }
        }
    }

    private void Work()
    {
        WriteHeader();
        int[]? previous = null;
        var indexes = new byte[Width * Height];
        (byte[] Image, bool Transparent, int At)? pending = null;
        var lastSeen = 0;

        void Emit(int until)
        {
            if (pending is { } frame)
            {
                // 播放器会把太短的停留当成 0.1 秒，至少给 0.02 秒。
                var delay = Math.Clamp(until - frame.At, 2, ushort.MaxValue);
                _file.Write([0x21, 0xF9, 4, (byte)(0x04 | (frame.Transparent ? 1 : 0)), (byte)delay, (byte)(delay >> 8), 255, 0]);
                _file.Write(frame.Image);
                Interlocked.Increment(ref _written);
            }
        }

        foreach (var (pixels, time) in _queue.GetConsumingEnumerable())
        {
            lastSeen = (int)Math.Round(time.TotalMilliseconds / 10);
            if (Changed(previous, pixels) is { } box)
            {
                Emit(lastSeen);
                pending = (Encode(previous, pixels, box, indexes), previous is not null, lastSeen);
                if (previous is not null)
                {
                    ArrayPool<int>.Shared.Return(previous);
                }

                previous = pixels;
            }
            else
            {
                ArrayPool<int>.Shared.Return(pixels);
            }
        }

        Emit(lastSeen + 10);
        _file.WriteByte(0x3B);
        _file.Flush();
    }

    private void WriteHeader()
    {
        _file.Write("GIF89a"u8);
        _file.Write([(byte)Width, (byte)(Width >> 8), (byte)Height, (byte)(Height >> 8), 0x70, 0, 0]);
        _file.Write([0x21, 0xFF, 11]);
        _file.Write("NETSCAPE2.0"u8);
        _file.Write([3, 1, 0, 0, 0]); // 一直循环
    }

    /// <summary>和上一帧不同的那一块；一点没变返回 null。</summary>
    private (int Left, int Top, int Right, int Bottom)? Changed(int[]? previous, int[] pixels)
    {
        if (previous is null)
        {
            return (0, 0, Width, Height);
        }

        int left = Width, right = 0, top = -1, bottom = 0;
        for (var y = 0; y < Height; y++)
        {
            ReadOnlySpan<int> a = previous.AsSpan(y * Width, Width);
            ReadOnlySpan<int> b = pixels.AsSpan(y * Width, Width);
            var same = a.CommonPrefixLength(b);
            if (same == Width)
            {
                continue;
            }

            top = top < 0 ? y : top;
            bottom = y + 1;
            left = Math.Min(left, same);
            var end = Width;
            while (a[end - 1] == b[end - 1])
            {
                end--;
            }

            right = Math.Max(right, end);
        }

        return top < 0 ? null : (left, top, right, bottom);
    }

    /// <summary>一帧的图像块：位置 + 自己的调色板 + LZW 数据。</summary>
    private byte[] Encode(int[]? previous, int[] pixels, (int Left, int Top, int Right, int Bottom) box, byte[] indexes)
    {
        var (w, h) = (box.Right - box.Left, box.Bottom - box.Top);
        var palette = GifPalette.Of(previous, pixels, Width, box);
        var n = 0;
        for (var y = box.Top; y < box.Bottom; y++)
        {
            for (int x = box.Left, i = (y * Width) + box.Left; x < box.Right; x++, i++)
            {
                indexes[n++] = previous is not null && previous[i] == pixels[i]
                    ? GifPalette.Transparent
                    : palette.IndexOf(pixels[i]);
            }
        }

        var output = new MemoryStream();
        output.Write([0x2C, (byte)box.Left, (byte)(box.Left >> 8), (byte)box.Top, (byte)(box.Top >> 8),
            (byte)w, (byte)(w >> 8), (byte)h, (byte)(h >> 8), 0x87]); // 自带 256 色调色板
        output.Write(palette.Bytes);
        GifLzw.Write(output, indexes.AsSpan(0, n));
        return output.ToArray();
    }
}

/// <summary>一帧的调色板：颜色不超过 255 种时一种不差，更多时按中位切分合并。第 255 号留给透明。</summary>
internal sealed class GifPalette
{
    public const byte Transparent = 255;

    private readonly Dictionary<int, byte>? _exact;
    private readonly byte[]? _cells;

    private GifPalette(Dictionary<int, byte>? exact, byte[]? cells)
    {
        _exact = exact;
        _cells = cells;
    }

    /// <summary>256 色 × RGB。</summary>
    public byte[] Bytes { get; } = new byte[256 * 3];

    private static int Cell(int rgb) => ((rgb >> 9) & 0x7C00) | ((rgb >> 6) & 0x3E0) | ((rgb >> 3) & 0x1F);

    public byte IndexOf(int rgb) => _exact is not null ? _exact[rgb] : _cells![Cell(rgb)];

    public static GifPalette Of(int[]? previous, int[] pixels, int width, (int Left, int Top, int Right, int Bottom) box)
    {
        var exact = new Dictionary<int, byte>();
        var count = new int[32768];
        var sums = new long[32768 * 3];
        var fits = true;
        var lastColor = -1;
        for (var y = box.Top; y < box.Bottom; y++)
        {
            for (int x = box.Left, i = (y * width) + box.Left; x < box.Right; x++, i++)
            {
                var rgb = pixels[i];
                if (previous is not null && previous[i] == rgb)
                {
                    continue;
                }

                if (fits && rgb != lastColor && !exact.ContainsKey(rgb))
                {
                    if (exact.Count == Transparent)
                    {
                        fits = false;
                    }
                    else
                    {
                        exact[rgb] = (byte)exact.Count;
                    }
                }

                lastColor = rgb;
                var c = Cell(rgb);
                count[c]++;
                sums[c * 3] += rgb >> 16;
                sums[(c * 3) + 1] += (rgb >> 8) & 0xFF;
                sums[(c * 3) + 2] += rgb & 0xFF;
            }
        }

        if (!fits)
        {
            return MedianCut(count, sums);
        }

        var palette = new GifPalette(exact, null);
        foreach (var (rgb, index) in exact)
        {
            palette.Set(index, rgb >> 16, (rgb >> 8) & 0xFF, rgb & 0xFF);
        }

        return palette;
    }

    private void Set(int index, int r, int g, int b)
    {
        Bytes[index * 3] = (byte)r;
        Bytes[(index * 3) + 1] = (byte)g;
        Bytes[(index * 3) + 2] = (byte)b;
    }

    private static int Channel(int cell, int channel) => (cell >> (10 - (channel * 5))) & 31;

    private static GifPalette MedianCut(int[] count, long[] sums)
    {
        var cells = Enumerable.Range(0, count.Length).Where(c => count[c] > 0).ToArray();
        var queue = new PriorityQueue<(int From, int To, int Channel), double>();
        var done = new List<(int From, int To)>();

        // 每次切“颜色差得最开、像素又多”的那一堆；面积开方，免得大片底色把小块的颜色挤没。
        void Push(int from, int to)
        {
            var channel = 0;
            var range = 0;
            var total = 0L;
            for (var ch = 0; ch < 3; ch++)
            {
                int lo = 31, hi = 0;
                for (var i = from; i < to; i++)
                {
                    var v = Channel(cells[i], ch);
                    lo = Math.Min(lo, v);
                    hi = Math.Max(hi, v);
                }

                if (hi - lo > range)
                {
                    (channel, range) = (ch, hi - lo);
                }
            }

            for (var i = from; i < to; i++)
            {
                total += count[cells[i]];
            }

            if (range == 0)
            {
                done.Add((from, to));
            }
            else
            {
                queue.Enqueue((from, to, channel), -range * Math.Sqrt(total));
            }
        }

        Push(0, cells.Length);
        while (queue.Count > 0 && queue.Count + done.Count < Transparent)
        {
            var (from, to, channel) = queue.Dequeue();
            Array.Sort(cells, from, to - from, Comparer<int>.Create((a, b) => Channel(a, channel) - Channel(b, channel)));
            long total = 0, seen = 0;
            for (var i = from; i < to; i++)
            {
                total += count[cells[i]];
            }

            var cut = from + 1;
            for (var i = from; i < to - 1; i++)
            {
                seen += count[cells[i]];
                cut = i + 1;
                if (seen * 2 >= total)
                {
                    break;
                }
            }

            Push(from, cut);
            Push(cut, to);
        }

        done.AddRange(queue.UnorderedItems.Select(item => (item.Element.From, item.Element.To)));
        var map = new byte[count.Length];
        var palette = new GifPalette(null, map);
        for (var index = 0; index < done.Count; index++)
        {
            long r = 0, g = 0, b = 0, n = 0;
            for (var i = done[index].From; i < done[index].To; i++)
            {
                var c = cells[i];
                map[c] = (byte)index;
                n += count[c];
                r += sums[c * 3];
                g += sums[(c * 3) + 1];
                b += sums[(c * 3) + 2];
            }

            palette.Set(index, (int)(r / n), (int)(g / n), (int)(b / n));
        }

        return palette;
    }
}

/// <summary>GIF 的 LZW 压缩（8 位像素）。</summary>
internal static class GifLzw
{
    private const int Clear = 256;
    private const int End = 257;
    private const int TableSize = 1 << 14;

    public static void Write(Stream output, ReadOnlySpan<byte> pixels)
    {
        output.WriteByte(8);
        var block = new byte[256];
        var blockLength = 0;
        var bits = 0;
        var bitCount = 0;
        var size = 9;
        var next = End + 1;
        var keys = new int[TableSize];
        var codes = new short[TableSize];

        void FlushBlock()
        {
            block[0] = (byte)blockLength;
            output.Write(block, 0, blockLength + 1);
            blockLength = 0;
        }

        void PutByte(byte value)
        {
            block[++blockLength] = value;
            if (blockLength == 255)
            {
                FlushBlock();
            }
        }

        void Code(int code)
        {
            bits |= code << bitCount;
            bitCount += size;
            while (bitCount >= 8)
            {
                PutByte((byte)bits);
                bits >>= 8;
                bitCount -= 8;
            }
        }

        Code(Clear);
        var prefix = (int)pixels[0];
        for (var i = 1; i < pixels.Length; i++)
        {
            var key = ((prefix << 8) | pixels[i]) + 1;
            var slot = (int)(((uint)key * 2654435769u) >> 18);
            while (keys[slot] != 0 && keys[slot] != key)
            {
                slot = (slot + 1) & (TableSize - 1);
            }

            if (keys[slot] == key)
            {
                prefix = codes[slot];
                continue;
            }

            Code(prefix);
            if (next < 4096)
            {
                keys[slot] = key;
                codes[slot] = (short)next;
                if (next == 1 << size)
                {
                    size++;
                }

                next++;
            }
            else
            {
                Code(Clear);
                Array.Clear(keys);
                size = 9;
                next = End + 1;
            }

            prefix = pixels[i];
        }

        Code(prefix);
        Code(End);
        if (bitCount > 0)
        {
            PutByte((byte)bits);
        }

        if (blockLength > 0)
        {
            FlushBlock();
        }

        output.WriteByte(0);
    }
}
