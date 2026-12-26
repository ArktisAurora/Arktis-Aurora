using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Arctis.Imaging
{
    // WebP in its simple or extended RIFF container: lossless (VP8L), lossy (VP8) with or without an ALPH plane, and
    // the first frame of an animation on a transparent canvas.
    internal static class WebpDecoder
    {
        private const int Lossless = 0, Lossy = 1;
        private const int Predictor = 0, CrossColour = 1, SubtractGreen = 2, ColourIndexing = 3;
        private const int RootBits = 8, MaxCodeLength = 15;
        private const int LiteralCodes = 256, LengthCodes = 24, DistanceCodes = 40, CodeLengthCodes = 19;
        private const uint CacheMultiplier = 0x1E35A7BD;

        private static ReadOnlySpan<byte> CodeLengthOrder => new byte[] { 17, 18, 0, 1, 2, 3, 4, 5, 16, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15 };

        // the 120 short distance codes as dy << 4 | (8 - dx)
        private static ReadOnlySpan<byte> CodeToPlane => new byte[]
        {
            0x18, 0x07, 0x17, 0x19, 0x28, 0x06, 0x27, 0x29, 0x16, 0x1a, 0x26, 0x2a, 0x38, 0x05, 0x37, 0x39, 0x15, 0x1b, 0x36, 0x3a,
            0x25, 0x2b, 0x48, 0x04, 0x47, 0x49, 0x14, 0x1c, 0x35, 0x3b, 0x46, 0x4a, 0x24, 0x2c, 0x58, 0x45, 0x4b, 0x34, 0x3c, 0x03,
            0x57, 0x59, 0x13, 0x1d, 0x56, 0x5a, 0x23, 0x2d, 0x44, 0x4c, 0x55, 0x5b, 0x33, 0x3d, 0x68, 0x02, 0x67, 0x69, 0x12, 0x1e,
            0x66, 0x6a, 0x22, 0x2e, 0x54, 0x5c, 0x43, 0x4d, 0x65, 0x6b, 0x32, 0x3e, 0x78, 0x01, 0x77, 0x79, 0x53, 0x5d, 0x11, 0x1f,
            0x64, 0x6c, 0x42, 0x4e, 0x76, 0x7a, 0x21, 0x2f, 0x75, 0x7b, 0x31, 0x3f, 0x63, 0x6d, 0x52, 0x5e, 0x00, 0x74, 0x7c, 0x41,
            0x4f, 0x10, 0x20, 0x62, 0x6e, 0x30, 0x73, 0x7d, 0x51, 0x5f, 0x40, 0x72, 0x7e, 0x61, 0x6f, 0x50, 0x71, 0x7f, 0x60, 0x70
        };

        // the canvas, and where the image (or an animation's first frame) sits on it
        private struct Container
        {
            public int kind, width, height, payloadAt, payloadLength, alphaAt, alphaLength;
            public int frameX, frameY, frameWidth, frameHeight;
            public bool alpha;
        }

        private struct Transform
        {
            public int type, bits, xsize;
            public uint[]? data;
        }

        // LSB-first bit reader that reads zeros past the end and counts them
        private ref struct Bits
        {
            public ReadOnlySpan<byte> data;
            public int pos, count, overread;
            public ulong buffer;

            [MethodImpl(MethodImplOptions.NoInlining)]
            public void Refill()
            {
                while (count < 56)
                {
                    if (pos < data.Length) buffer |= (ulong)data[pos++] << count;
                    else overread += 8;
                    count += 8;
                }
            }

            public uint Read(int n)
            {
                if (count < n) Refill();
                uint v = (uint)(buffer & ((1UL << n) - 1));
                buffer >>= n;
                count -= n;
                return v;
            }

            public void Skip(int n)
            {
                buffer >>= n;
                count -= n;
            }
        }

        internal static bool TryReadHeader(ReadOnlySpan<byte> data, out ImageHeader header)
        {
            header = default;
            if (!TryReadContainer(data, out Container c)) return false;
            header = new ImageHeader(ImageFormat.Webp, c.width, c.height, c.alpha ? 4 : 3, 8, c.alpha);
            return true;
        }

        internal static void Decode(ReadOnlySpan<byte> data, Span<byte> destination, int pitch, PixelLayout layout)
        {
            if (!TryReadContainer(data, out Container c)) throw new ImageFormatException("WebP container is invalid");
            ReadOnlySpan<byte> stream = data.Slice(c.payloadAt, c.payloadLength);
            int fw = c.frameWidth, fh = c.frameHeight, size = ImageCodec.BytesPerPixel(layout);
            Span<byte> frame = destination.Slice(c.frameY * pitch + c.frameX * size);
            if (c.kind == Lossless) DecodeLossless(stream, fw, fh, frame, pitch, layout);
            else if (c.alphaLength == 0) Vp8Decoder.Decode(stream, fw, fh, default, frame, pitch, layout);
            else
            {
                byte[] plane = ArrayPool<byte>.Shared.Rent(fw * fh);
                try
                {
                    try
                    {
                        DecodeAlpha(data.Slice(c.alphaAt, c.alphaLength), fw, fh, plane);
                    }
                    catch
                    {
                        // damage in the picture itself is reported first
                        Vp8Decoder.Decode(stream, fw, fh, default, frame, pitch, layout);
                        throw;
                    }
                    Vp8Decoder.Decode(stream, fw, fh, plane.AsSpan(0, fw * fh), frame, pitch, layout);
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(plane);
                }
            }
            if (fw != c.width || fh != c.height) ClearAround(c, destination, pitch, size);
        }

        private static void DecodeLossless(ReadOnlySpan<byte> stream, int width, int height, Span<byte> destination, int pitch, PixelLayout layout)
        {
            Bits br = LosslessReader(stream, width, height);
            DecodeImage(ref br, width, height, destination, pitch, layout, false);
        }

        // Checks a VP8L header against the frame size and returns a reader past it.
        private static Bits LosslessReader(ReadOnlySpan<byte> stream, int width, int height)
        {
            uint size = BinaryPrimitives.ReadUInt32LittleEndian(stream.Slice(1));
            int w = (int)(size & 0x3FFF) + 1, h = (int)(size >> 14 & 0x3FFF) + 1;
            if (w != width || h != height) throw new ImageFormatException($"WebP image is {w}x{h} inside a {width}x{height} frame");
            return new Bits { data = stream.Slice(5) };
        }

        // Makes the canvas around a smaller frame transparent, which is zero in every layout.
        private static void ClearAround(in Container c, Span<byte> destination, int pitch, int size)
        {
            for (int y = 0; y < c.height; y++)
            {
                Span<byte> row = destination.Slice(y * pitch, c.width * size);
                if (y < c.frameY || y >= c.frameY + c.frameHeight) row.Clear();
                else
                {
                    row.Slice(0, c.frameX * size).Clear();
                    row.Slice((c.frameX + c.frameWidth) * size).Clear();
                }
            }
        }

        #region alpha
        // Decodes an ALPH chunk, raw or VP8L-coded and then unfiltered, into a plane.
        private static void DecodeAlpha(ReadOnlySpan<byte> chunk, int width, int height, byte[] plane)
        {
            int method = chunk[0] & 3, filter = chunk[0] >> 2 & 3;
            if (method > 1 || (chunk[0] >> 4 & 3) > 1 || chunk[0] >> 6 != 0) throw new ImageFormatException($"WebP alpha header 0x{chunk[0]:X2} is invalid");
            int count = width * height;
            if (method == 0)
            {
                if (chunk.Length - 1 < count) throw new ImageFormatException("WebP alpha plane is truncated");
                chunk.Slice(1, count).CopyTo(plane);
            }
            else
            {
                Bits br = new Bits { data = chunk.Slice(1) };
                DecodeImage(ref br, width, height, plane, width, PixelLayout.R8, true);
            }
            for (int y = 0; y < height; y++) Unfilter(filter, y > 0 ? plane.AsSpan((y - 1) * width, width) : default, plane.AsSpan(y * width, width));
        }

        // Undoes one row's horizontal, vertical or gradient prediction in place; above is the unfiltered row before it,
        // empty on the first row, where every filter predicts from the left.
        private static void Unfilter(int filter, ReadOnlySpan<byte> above, Span<byte> row)
        {
            if (filter == 0) return;
            if (above.IsEmpty || filter == 1)
            {
                int pred = above.IsEmpty ? 0 : above[0], x = 0;
                for (; x + 16 <= row.Length; x += 16)
                {
                    // running sums over 2, 4, 8 and then 16 samples
                    Vector128<byte> v = Vector128.Create<byte>(row.Slice(x));
                    v += Vector128.Shuffle(v, Vector128.Create((byte)255, 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14));
                    v += Vector128.Shuffle(v, Vector128.Create((byte)255, 255, 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13));
                    v += Vector128.Shuffle(v, Vector128.Create((byte)255, 255, 255, 255, 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11));
                    v += Vector128.Shuffle(v, Vector128.Create((byte)255, 255, 255, 255, 255, 255, 255, 255, 0, 1, 2, 3, 4, 5, 6, 7));
                    v += Vector128.Create((byte)pred);
                    v.CopyTo(row.Slice(x));
                    pred = row[x + 15];
                }
                for (; x < row.Length; x++) pred = row[x] = (byte)(pred + row[x]);
                return;
            }
            if (filter == 2)
            {
                int x = 0;
                for (; x + Vector<byte>.Count <= row.Length; x += Vector<byte>.Count) (new Vector<byte>(above.Slice(x)) + new Vector<byte>(row.Slice(x))).CopyTo(row.Slice(x));
                for (; x < row.Length; x++) row[x] = (byte)(above[x] + row[x]);
                return;
            }
            UndoGradient(above, row);
        }

        private static void UndoGradient(ReadOnlySpan<byte> above, Span<byte> row)
        {
            int left = above[0], topLeft = above[0];
            for (int i = 0; i < row.Length; i++)
            {
                int top = above[i], g = left + top - topLeft;
                left = row[i] = (byte)(row[i] + (g < 0 ? 0 : g > 255 ? 255 : g));
                topLeft = top;
            }
        }
        #endregion

        // Decodes a VP8L image stream, transforms and then the entropy-coded image, into the destination layout. A plane is
        // one byte per pixel, the green channel.
        private static void DecodeImage(ref Bits br, int width, int height, Span<byte> destination, int pitch, PixelLayout layout, bool plane)
        {
            Transform[] transforms = new Transform[4];
            int transformCount = 0, seen = 0, xsize = width;
            uint[] pixels = Array.Empty<uint>();
            try
            {
                while (br.Read(1) == 1)
                {
                    int type = (int)br.Read(2);
                    if ((seen & 1 << type) != 0) throw new ImageFormatException($"WebP repeats transform {type}");
                    seen |= 1 << type;
                    Transform t = new Transform { type = type, xsize = xsize };
                    if (type == Predictor || type == CrossColour)
                    {
                        t.bits = (int)br.Read(3) + 2;
                        int blocks = DivRoundUp(xsize, t.bits) * DivRoundUp(height, t.bits);
                        t.data = ArrayPool<uint>.Shared.Rent(blocks);
                        DecodeEntropyImage(ref br, DivRoundUp(xsize, t.bits), DivRoundUp(height, t.bits), false, t.data.AsSpan(0, blocks));
                    }
                    else if (type == ColourIndexing)
                    {
                        int colours = (int)br.Read(8) + 1;
                        t.bits = colours > 16 ? 0 : colours > 4 ? 1 : colours > 2 ? 2 : 3;
                        t.data = ArrayPool<uint>.Shared.Rent(256);
                        Array.Clear(t.data, 0, 256);
                        DecodeEntropyImage(ref br, colours, 1, false, t.data.AsSpan(0, colours));
                        for (int i = 1; i < colours; i++) t.data[i] = AddPixels(t.data[i], t.data[i - 1]);
                        xsize = DivRoundUp(xsize, t.bits);
                    }
                    transforms[transformCount++] = t;
                }

                pixels = ArrayPool<uint>.Shared.Rent(xsize * height);
                DecodeEntropyImage(ref br, xsize, height, true, pixels.AsSpan(0, xsize * height));
                if (br.overread > br.count) throw new ImageFormatException("WebP lossless stream ends early");
                UndoTransforms(transforms, transformCount, pixels, xsize, width, height, destination, pitch, layout, plane);
            }
            finally
            {
                ReturnData(transforms);
                if (pixels.Length > 0) ArrayPool<uint>.Shared.Return(pixels);
            }
        }

        private static void ReturnData(Transform[] transforms)
        {
            foreach (Transform t in transforms)
                if (t.data != null) ArrayPool<uint>.Shared.Return(t.data);
        }

        // Runs the transforms backwards over each row of the coded image, xsize pixels wide, and writes it out.
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        private static unsafe void UndoTransforms(Transform[] transforms, int transformCount, uint[] pixels, int xsize, int width, int height, Span<byte> destination, int pitch,
            PixelLayout layout, bool plane)
        {
            uint[] expanded = Array.Empty<uint>(), scratch = Array.Empty<uint>();
            byte[] indexTable = Array.Empty<byte>();
            try
            {
                // a palette undone last writes the destination itself, one undone earlier a whole image for the predictor
                scratch = ArrayPool<uint>.Shared.Rent(Math.Max(width, 256));
                int size = plane ? 1 : ImageCodec.BytesPerPixel(layout), entry = 0;
                for (int i = 0; i < transformCount; i++)
                {
                    ref Transform t = ref transforms[i];
                    if (t.type != ColourIndexing) continue;
                    entry = (i == 0 ? size : 4) << t.bits;
                    indexTable = ArrayPool<byte>.Shared.Rent(256 * entry);
                    fixed (uint* colours = t.data, spare = scratch) BuildIndexTable(colours, spare, i == 0 ? layout : PixelLayout.BGRA8, i == 0 && plane, t.bits, entry, indexTable);
                    if (i > 0) expanded = ArrayPool<uint>.Shared.Rent(t.xsize * height);
                }

                fixed (uint* first = pixels, wide = expanded, spare = scratch)
                fixed (byte* table = indexTable)
                    for (int y = 0; y < height; y++)
                    {
                        Span<byte> target = destination.Slice(y * pitch, width * size);
                        uint* row = first + y * xsize;
                        bool keep = false, written = false;
                        for (int i = transformCount - 1; i >= 0; i--)
                        {
                            ref Transform t = ref transforms[i];
                            if (t.type == ColourIndexing)
                            {
                                uint* to = wide + y * t.xsize;
                                fixed (byte* d = target) ExpandIndices(row, table, entry, i == 0 ? d : (byte*)to, i == 0 ? target.Length : t.xsize * 4);
                                written = i == 0;
                                row = to;
                                keep = false;
                                continue;
                            }

                            // the next row's predictor reads this one's output, so later transforms write to the spare row
                            uint* next = keep ? spare : row;
                            fixed (uint* elements = t.data)
                                switch (t.type)
                                {
                                    case Predictor:
                                        uint* modes = elements + (y >> t.bits) * DivRoundUp(t.xsize, t.bits);
                                        if (y > 0) UndoPredictor(row, t.xsize, modes, t.bits);
                                        else
                                        {
                                            row[0] = AddPixels(row[0], 0xFF000000u);
                                            PredictLeft(row, 1, t.xsize);
                                        }
                                        keep = true;
                                        continue;
                                    case CrossColour: UndoCrossColour(row, next, t.xsize, elements + (y >> t.bits) * DivRoundUp(t.xsize, t.bits), t.bits); break;
                                    case SubtractGreen: AddGreen(row, next, t.xsize); break;
                                }
                            row = next;
                        }
                        if (!written) WriteRow(row, spare, target, width, layout, plane);
                    }
            }
            finally
            {
                if (expanded.Length > 0) ArrayPool<uint>.Shared.Return(expanded);
                if (scratch.Length > 0) ArrayPool<uint>.Shared.Return(scratch);
                if (indexTable.Length > 0) ArrayPool<byte>.Shared.Return(indexTable);
            }
        }

        #region entropy-coded images
        // Decodes xsize by ysize ARGB pixels: colour cache, then (main image only) meta prefix codes, prefix codes, LZ77 data.
        private static void DecodeEntropyImage(ref Bits br, int xsize, int ysize, bool main, Span<uint> pixels)
        {
            int cacheBits = 0;
            if (br.Read(1) == 1)
            {
                cacheBits = (int)br.Read(4);
                if (cacheBits < 1 || cacheBits > 11) throw new ImageFormatException($"WebP colour cache of {cacheBits} bits");
            }

            int prefixBits = 0, prefixXsize = 0, groups = 1;
            uint[] meta = Array.Empty<uint>();
            uint[] tables = Array.Empty<uint>(), cache = Array.Empty<uint>();
            int[] starts = Array.Empty<int>(), sorted = Array.Empty<int>();
            byte[] lengths = Array.Empty<byte>();
            try
            {
                if (main && br.Read(1) == 1)
                {
                    prefixBits = (int)br.Read(3) + 2;
                    prefixXsize = DivRoundUp(xsize, prefixBits);
                    int metaCount = prefixXsize * DivRoundUp(ysize, prefixBits);
                    meta = ArrayPool<uint>.Shared.Rent(metaCount);
                    DecodeEntropyImage(ref br, prefixXsize, DivRoundUp(ysize, prefixBits), false, meta.AsSpan(0, metaCount));
                    for (int i = 0; i < metaCount; i++)
                    {
                        meta[i] = meta[i] >> 8 & 0xFFFF;
                        if (meta[i] >= groups) groups = (int)meta[i] + 1;
                    }
                }

                int cacheSize = cacheBits > 0 ? 1 << cacheBits : 0;
                int greenCodes = LiteralCodes + LengthCodes + cacheSize;
                starts = ArrayPool<int>.Shared.Rent(groups * 5);
                lengths = ArrayPool<byte>.Shared.Rent(greenCodes);
                sorted = ArrayPool<int>.Shared.Rent(greenCodes);
                tables = ArrayPool<uint>.Shared.Rent(groups * 5 * (1 << RootBits));
                int used = 0;
                for (int g = 0; g < groups; g++)
                    for (int k = 0; k < 5; k++)
                    {
                        int alphabet = k == 0 ? greenCodes : k == 4 ? DistanceCodes : LiteralCodes;
                        ReadCodeLengths(ref br, alphabet, lengths, sorted);
                        int size = BuildTable(default, false, lengths.AsSpan(0, alphabet), sorted);
                        if (size == 0) throw new ImageFormatException("WebP prefix code is not a complete tree");
                        if (used + size > tables.Length)
                        {
                            uint[] grown = ArrayPool<uint>.Shared.Rent(Math.Max(tables.Length * 2, used + size));
                            tables.AsSpan(0, used).CopyTo(grown);
                            ArrayPool<uint>.Shared.Return(tables);
                            tables = grown;
                        }
                        BuildTable(tables.AsSpan(used, size), true, lengths.AsSpan(0, alphabet), sorted);
                        starts[g * 5 + k] = used;
                        used += size;
                    }

                if (cacheSize > 0)
                {
                    cache = ArrayPool<uint>.Shared.Rent(cacheSize);
                    Array.Clear(cache, 0, cacheSize);
                }
                DecodePixels(ref br, xsize, pixels, tables, starts, meta, prefixBits, prefixXsize, cache, cacheBits);
            }
            finally
            {
                if (meta.Length > 0) ArrayPool<uint>.Shared.Return(meta);
                if (tables.Length > 0) ArrayPool<uint>.Shared.Return(tables);
                if (cache.Length > 0) ArrayPool<uint>.Shared.Return(cache);
                if (starts.Length > 0) ArrayPool<int>.Shared.Return(starts);
                if (sorted.Length > 0) ArrayPool<int>.Shared.Return(sorted);
                if (lengths.Length > 0) ArrayPool<byte>.Shared.Return(lengths);
            }
        }

        // Literals, back-references and colour cache hits until every pixel is written.
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        private static unsafe void DecodePixels(ref Bits br, int xsize, Span<uint> output, uint[] tableArray, int[] starts, uint[] meta, int prefixBits, int prefixXsize,
            uint[] cacheArray, int cacheBits)
        {
            int total = output.Length, pos = 0, x = 0, y = 0;
            int cacheShift = 32 - cacheBits;
            bool hasMeta = meta.Length > 0, hasCache = cacheArray.Length > 0;
            int at = br.pos, last = br.data.Length - 8, count = br.count;
            ulong bits = br.buffer;
            fixed (byte* data = br.data)
            fixed (uint* pixels = output, tables = tableArray, cache = cacheArray)
            {
                while (pos < total)
                {
                    // one prefix code group runs to the end of its block's row
                    int group = 0, stop = total, from = pos;
                    if (hasMeta)
                    {
                        while (x >= xsize)
                        {
                            x -= xsize;
                            y++;
                        }
                        int block = x >> prefixBits;
                        group = (int)meta[(y >> prefixBits) * prefixXsize + block] * 5;
                        stop = pos + Math.Min((block + 1) << prefixBits, xsize) - x;
                    }
                    uint* greens = tables + starts[group], reds = tables + starts[group + 1], blues = tables + starts[group + 2], alphas = tables + starts[group + 3];
                    uint* distances = tables + starts[group + 4];

                    // a one-symbol code reads no bits
                    bool fixedAlpha = (byte)*alphas == 0, fixedColour = fixedAlpha && (byte)*reds == 0 && (byte)*blues == 0;
                    uint alpha = (*alphas >> 8) << 24, colour = alpha | (*reds >> 8) << 16 | *blues >> 8;

                    while (pos < stop)
                    {
                        if (at <= last)
                        {
                            bits |= Load(data + at) << count;
                            at += (63 - count) >> 3;
                            count |= 56;
                        }
                        else RefillSlow(ref br, ref bits, ref count, ref at);

                        uint e = Lookup(greens, ref bits, ref count);
                        uint argb;
                        if (e < LiteralCodes)
                        {
                            if (fixedColour) argb = colour | e << 8;
                            else
                            {
                                argb = e << 8 | Lookup(reds, ref bits, ref count) << 16;
                                argb |= Lookup(blues, ref bits, ref count);
                                if (fixedAlpha) argb |= alpha;
                                else
                                {
                                    if (count < MaxCodeLength) RefillSlow(ref br, ref bits, ref count, ref at);
                                    argb |= Lookup(alphas, ref bits, ref count) << 24;
                                }
                            }
                            pixels[pos++] = argb;
                            if (hasCache) cache[(argb * CacheMultiplier) >> cacheShift] = argb;
                        }
                        else if (e >= LiteralCodes + LengthCodes)
                        {
                            // the entry is already in its slot, except a zero read from a slot never written
                            argb = cache[e - LiteralCodes - LengthCodes];
                            pixels[pos++] = argb;
                            if (argb == 0) cache[0] = 0;
                        }
                        else
                        {
                            int length = PrefixValue(e - LiteralCodes, ref bits, ref count);
                            uint prefix = Lookup(distances, ref bits, ref count);
                            if (count < 18) RefillSlow(ref br, ref bits, ref count, ref at);
                            int distance = PlaneDistance(xsize, PrefixValue(prefix, ref bits, ref count));
                            if (distance > pos || length > total - pos) throw new ImageFormatException($"WebP back-reference of {length} at distance {distance} from pixel {pos}");
                            CopyPixels(pixels + pos, distance, length, total - pos);
                            if (hasCache) InsertPixels(pixels + pos, Math.Min(distance, length), length, cache, cacheShift);
                            pos += length;
                        }
                    }
                    x += pos - from;
                }
            }
            br.pos = at;
            br.count = count;
            br.buffer = bits;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static unsafe ulong Load(byte* p) => BitConverter.IsLittleEndian ? *(ulong*)p : BinaryPrimitives.ReverseEndianness(*(ulong*)p);

        // The byte-wise refill, for the last bytes of the stream.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void RefillSlow(ref Bits br, ref ulong bits, ref int count, ref int at)
        {
            br.buffer = bits;
            br.count = count;
            br.pos = at;
            br.Refill();
            bits = br.buffer;
            count = br.count;
            at = br.pos;
        }

        // Reads one symbol; the caller made sure of MaxCodeLength bits.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static unsafe uint Lookup(uint* table, ref ulong bits, ref int count)
        {
            uint index = (byte)bits, e = table[index];
            int n = (byte)e;
            if (n > RootBits)
            {
                bits >>= RootBits;
                count -= RootBits;
                e = table[index + (e >> 8) + ((uint)bits & ((1u << (n - RootBits)) - 1))];
                n = (byte)e;
            }
            bits >>= n;
            count -= n;
            return e >> 8;
        }

        // A length or distance: the prefix symbol picks a range, extra bits pick within it.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int PrefixValue(uint prefix, ref ulong bits, ref int count)
        {
            if (prefix < 4) return (int)prefix + 1;
            int extra = (int)(prefix - 2) >> 1;
            uint value = ((2 + (prefix & 1)) << extra) + ((uint)bits & ((1u << extra) - 1)) + 1;
            bits >>= extra;
            count -= extra;
            return (int)value;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int PlaneDistance(int xsize, int code)
        {
            if (code > 120) return code - 120;
            int v = CodeToPlane[code - 1];
            int distance = (v >> 4) * xsize + 8 - (v & 15);
            return distance >= 1 ? distance : 1;
        }

        // Copies length pixels from distance back. Whole vectors run past length, up to room pixels.
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        private static unsafe void CopyPixels(uint* target, int distance, int length, int room)
        {
            uint* source = target - distance;
            int i = 0;
            if (distance >= 8)
                for (; i < length && i + 8 <= room; i += 8) Vector256.Load(source + i).Store(target + i);
            else if (distance == 1)
                for (Vector256<uint> v = Vector256.Create(*source); i < length && i + 8 <= room; i += 8) v.Store(target + i);
            for (; i < length; i++) target[i] = source[i];
        }

        // Puts copied pixels into the colour cache: the last count of length, which holds every colour of an overlapping copy.
        // A pixel equal to the one before it changes nothing, so flat stretches are stepped over.
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        private static unsafe void InsertPixels(uint* pixels, int count, int length, uint* cache, int shift)
        {
            for (int i = length - count; i < length; i++)
            {
                while (i + 8 <= length && Vector256.EqualsAll(Vector256.Load(pixels + i), Vector256.Load(pixels + i - 1))) i += 8;
                if (i == length) break;
                uint argb = pixels[i];
                cache[(argb * CacheMultiplier) >> shift] = argb;
            }
        }
        #endregion

        #region prefix codes
        // Reads one prefix code's lengths, simple (one or two symbols) or coded through the code-length code.
        private static void ReadCodeLengths(ref Bits br, int alphabet, byte[] lengths, int[] sorted)
        {
            Array.Clear(lengths, 0, alphabet);
            if (br.Read(1) == 1)
            {
                int symbols = (int)br.Read(1) + 1;
                int first = (int)br.Read(br.Read(1) == 1 ? 8 : 1);
                if (first >= alphabet) throw new ImageFormatException($"WebP prefix symbol {first} is outside an alphabet of {alphabet}");
                lengths[first] = 1;
                if (symbols == 2)
                {
                    int second = (int)br.Read(8);
                    if (second >= alphabet) throw new ImageFormatException($"WebP prefix symbol {second} is outside an alphabet of {alphabet}");
                    lengths[second] = 1;
                }
                return;
            }

            Span<byte> codeLengthLengths = stackalloc byte[CodeLengthCodes];
            codeLengthLengths.Clear();
            int count = (int)br.Read(4) + 4;
            for (int i = 0; i < count; i++) codeLengthLengths[CodeLengthOrder[i]] = (byte)br.Read(3);
            Span<uint> codeLengthTable = stackalloc uint[1 << RootBits];
            if (BuildTable(codeLengthTable, true, codeLengthLengths, sorted) == 0) throw new ImageFormatException("WebP code-length code is not a complete tree");

            int maxSymbol = alphabet;
            if (br.Read(1) == 1)
            {
                int lengthBits = 2 + 2 * (int)br.Read(3);
                maxSymbol = 2 + (int)br.Read(lengthBits);
                if (maxSymbol > alphabet) throw new ImageFormatException($"WebP code reads {maxSymbol} lengths for an alphabet of {alphabet}");
            }

            int previous = 8, symbol = 0;
            while (symbol < alphabet && maxSymbol-- > 0)
            {
                int code = ReadSymbol(ref br, codeLengthTable);
                if (code < 16)
                {
                    lengths[symbol++] = (byte)code;
                    if (code != 0) previous = code;
                    continue;
                }
                int repeat = code == 16 ? (int)br.Read(2) + 3 : code == 17 ? (int)br.Read(3) + 3 : (int)br.Read(7) + 11;
                if (symbol + repeat > alphabet) throw new ImageFormatException($"WebP code-length repeat runs past an alphabet of {alphabet}");
                lengths.AsSpan(symbol, repeat).Fill(code == 16 ? (byte)previous : (byte)0);
                symbol += repeat;
            }
        }

        // Builds the two-level lookup table for these code lengths; 0 when they are not a complete tree.
        private static int BuildTable(Span<uint> table, bool fill, ReadOnlySpan<byte> lengths, int[] sorted)
        {
            Span<int> count = stackalloc int[MaxCodeLength + 1];
            Span<int> offset = stackalloc int[MaxCodeLength + 2];
            count.Clear();
            for (int s = 0; s < lengths.Length; s++) count[lengths[s]]++;
            int symbols = lengths.Length - count[0];
            if (symbols == 0) return 0;
            offset[1] = 0;
            for (int len = 1; len <= MaxCodeLength; len++) offset[len + 1] = offset[len] + count[len];
            for (int s = 0; s < lengths.Length; s++)
                if (lengths[s] > 0) sorted[offset[lengths[s]]++] = s;

            int rootSize = 1 << RootBits;
            if (symbols == 1)
            {
                if (fill) table.Slice(0, rootSize).Fill((uint)sorted[0] << 8);
                return rootSize;
            }

            int total = rootSize, key = 0, symbol = 0, nodes = 1, open = 1;
            for (int len = 1, step = 2; len <= RootBits; len++, step <<= 1)
            {
                open <<= 1;
                nodes += open;
                open -= count[len];
                if (open < 0) return 0;
                for (; count[len] > 0; count[len]--)
                {
                    if (fill) Replicate(table, key, step, rootSize, (uint)(sorted[symbol] << 8 | len));
                    symbol++;
                    key = NextKey(key, len);
                }
            }

            int low = -1, mask = rootSize - 1, sub = 0, subSize = rootSize;
            for (int len = RootBits + 1, step = 2; len <= MaxCodeLength; len++, step <<= 1)
            {
                open <<= 1;
                nodes += open;
                open -= count[len];
                if (open < 0) return 0;
                for (; count[len] > 0; count[len]--)
                {
                    if ((key & mask) != low)
                    {
                        sub += subSize;
                        int subBits = NextTableBits(count, len);
                        subSize = 1 << subBits;
                        total += subSize;
                        low = key & mask;
                        if (fill) table[low] = (uint)((sub - low) << 8 | subBits + RootBits);
                    }
                    if (fill) Replicate(table.Slice(sub), key >> RootBits, step, subSize, (uint)(sorted[symbol] << 8 | len - RootBits));
                    symbol++;
                    key = NextKey(key, len);
                }
            }
            return nodes == 2 * symbols - 1 ? total : 0;
        }

        // Writes value at key, key + step, ... below end.
        private static void Replicate(Span<uint> table, int key, int step, int end, uint value)
        {
            do
            {
                end -= step;
                table[key + end] = value;
            }
            while (end > 0);
        }

        // The next bit-reversed code of this length.
        private static int NextKey(int key, int len)
        {
            int step = 1 << (len - 1);
            while ((key & step) != 0) step >>= 1;
            return step != 0 ? (key & (step - 1)) + step : key;
        }

        // Bits of the second-level table that the codes from this length on need.
        private static int NextTableBits(ReadOnlySpan<int> count, int len)
        {
            int left = 1 << (len - RootBits);
            while (len < MaxCodeLength)
            {
                left -= count[len];
                if (left <= 0) break;
                len++;
                left <<= 1;
            }
            return len - RootBits;
        }

        private static int ReadSymbol(ref Bits br, scoped ReadOnlySpan<uint> table)
        {
            if (br.count < MaxCodeLength) br.Refill();
            uint v = (uint)br.buffer;
            int index = (int)(v & ((1 << RootBits) - 1));
            uint e = table[index];
            int n = (byte)e;
            if (n > RootBits)
            {
                br.Skip(RootBits);
                index += (int)(e >> 8) + (int)((v >> RootBits) & ((1u << (n - RootBits)) - 1));
                e = table[index];
                n = (byte)e;
            }
            br.Skip(n);
            return (int)(e >> 8);
        }
        #endregion

        #region inverse transforms
        // Undoes the predictor on one row in place. The row above ends where this one starts, so the last pixel's top-right
        // is this row's first pixel, as VP8L defines it.
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        private static unsafe void UndoPredictor(uint* row, int width, uint* modes, int bits)
        {
            uint* up = row - width;
            row[0] = AddPixels(row[0], up[0]);
            for (int x = 1; x < width;)
            {
                int block = x >> bits, next = block + 1;
                uint mode = modes[block] >> 8 & 15;
                while (next << bits < width && (modes[next] >> 8 & 15) == mode) next++;
                int end = Math.Min(next << bits, width);
                switch (mode)
                {
                    case 1: PredictLeft(row, x, end); break;
                    case 2: PredictAbove(row, x, end, up, up); break;
                    case 3: PredictAbove(row, x, end, up + 1, up + 1); break;
                    case 4: PredictAbove(row, x, end, up - 1, up - 1); break;
                    case 5: PredictAverage3(row, x, end, up + 1, up, up); break;
                    case 6: PredictAverage(row, x, end, up - 1); break;
                    case 7: PredictAverage(row, x, end, up); break;
                    case 8: PredictAbove(row, x, end, up - 1, up); break;
                    case 9: PredictAbove(row, x, end, up, up + 1); break;
                    case 10: PredictAverage3(row, x, end, up - 1, up, up + 1); break;
                    case 11: PredictSelect(row, x, end, up); break;
                    case 12: PredictGradient(row, x, end, up); break;
                    case 13: PredictHalfGradient(row, x, end, up); break;
                    default:
                        for (; x < end; x++) row[x] = AddPixels(row[x], 0xFF000000u);
                        break;
                }
                x = end;
            }
        }

        // L
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        private static unsafe void PredictLeft(uint* row, int x, int end)
        {
            uint left = row[x - 1];
            for (; x < end; x++) row[x] = left = AddPixels(row[x], left);
        }

        // The average of two pixels above; passing one twice copies it.
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        private static unsafe void PredictAbove(uint* row, int x, int end, uint* a, uint* b)
        {
            if (Vector256.IsHardwareAccelerated)
                for (Vector256<uint> high = Vector256.Create(0xFEFEFEFEu); x + 8 <= end; x += 8)
                {
                    Vector256<uint> p = Vector256.Load(a + x), q = Vector256.Load(b + x);
                    Vector256<uint> average = ((p ^ q) & high) >> 1;
                    (Vector256.Load(row + x).AsByte() + average.AsByte() + (p & q).AsByte()).AsUInt32().Store(row + x);
                }
            if (Vector128.IsHardwareAccelerated)
                for (Vector128<uint> high = Vector128.Create(0xFEFEFEFEu); x + 4 <= end; x += 4)
                {
                    Vector128<uint> p = Vector128.Load(a + x), q = Vector128.Load(b + x);
                    Vector128<uint> average = ((p ^ q) & high) >> 1;
                    (Vector128.Load(row + x).AsByte() + average.AsByte() + (p & q).AsByte()).AsUInt32().Store(row + x);
                }
            for (; x < end; x++) row[x] = AddPixels(row[x], Average2(a[x], b[x]));
        }

        // Average(L, a). The left pixel is carried inverted: ~average(l, a) is the rounded-up average of ~l and ~a.
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        private static unsafe void PredictAverage(uint* row, int x, int end, uint* a)
        {
            if (Sse2.IsSupported)
            {
                Vector128<byte> left = Pixel(~row[x - 1]);
                for (; x < end; x++)
                {
                    left = Sse2.Subtract(Sse2.Average(left, Pixel(~a[x])), Pixel(row[x]));
                    row[x] = ~left.AsUInt32().ToScalar();
                }
            }
            for (; x < end; x++) row[x] = AddPixels(row[x], Average2(row[x - 1], a[x]));
        }

        // Average(Average(L, a), Average(b, c)), inverted like PredictAverage.
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        private static unsafe void PredictAverage3(uint* row, int x, int end, uint* a, uint* b, uint* c)
        {
            if (Sse2.IsSupported)
            {
                Vector128<byte> left = Pixel(~row[x - 1]);
                for (; x < end; x++)
                {
                    Vector128<byte> right = Sse2.Average(Pixel(~b[x]), Pixel(~c[x]));
                    left = Sse2.Subtract(Sse2.Average(Sse2.Average(left, Pixel(~a[x])), right), Pixel(row[x]));
                    row[x] = ~left.AsUInt32().ToScalar();
                }
            }
            for (; x < end; x++) row[x] = AddPixels(row[x], Average2(Average2(row[x - 1], a[x]), Average2(b[x], c[x])));
        }

        // Select(T, L, TL): both outcomes are ready before the distances pick one.
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        private static unsafe void PredictSelect(uint* row, int x, int end, uint* up)
        {
            if (Sse41.IsSupported)
            {
                Vector128<byte> left = Pixel(row[x - 1]), corner = Pixel(up[x - 1]);
                for (; x < end; x++)
                {
                    Vector128<byte> top = Pixel(up[x]), residual = Pixel(row[x]);
                    Vector128<int> toTop = Sse2.SumAbsoluteDifferences(left, corner).AsInt32(), toLeft = Sse2.SumAbsoluteDifferences(top, corner).AsInt32();
                    Vector128<byte> pickLeft = Sse2.CompareGreaterThan(toTop, toLeft).AsByte();
                    left = Sse41.BlendVariable(Sse2.Add(top, residual), Sse2.Add(left, residual), pickLeft);
                    row[x] = left.AsUInt32().ToScalar();
                    corner = top;
                }
            }
            for (; x < end; x++) row[x] = AddPixels(row[x], Select(up[x], row[x - 1], up[x - 1]));
        }

        // Clamp(L + T - TL): of the two saturating steps one is always zero.
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        private static unsafe void PredictGradient(uint* row, int x, int end, uint* up)
        {
            if (Sse2.IsSupported)
            {
                Vector128<byte> left = Pixel(row[x - 1]), corner = Pixel(up[x - 1]);
                for (; x < end; x++)
                {
                    Vector128<byte> top = Pixel(up[x]);
                    Vector128<byte> rise = Sse2.SubtractSaturate(top, corner), fall = Sse2.SubtractSaturate(corner, top);
                    left = Sse2.Add(Sse2.SubtractSaturate(Sse2.AddSaturate(left, rise), fall), Pixel(row[x]));
                    row[x] = left.AsUInt32().ToScalar();
                    corner = top;
                }
            }
            for (; x < end; x++) row[x] = AddPixels(row[x], ClampAddSubtractFull(row[x - 1], up[x], up[x - 1]));
        }

        // Clamp(A + (A - TL) / 2) with A = Average(L, T), inverted like PredictAverage; m is the rounded-up average of A and TL.
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        private static unsafe void PredictHalfGradient(uint* row, int x, int end, uint* up)
        {
            if (Sse2.IsSupported)
            {
                Vector128<byte> left = Pixel(~row[x - 1]), corner = Pixel(~up[x - 1]);
                for (; x < end; x++)
                {
                    Vector128<byte> top = Pixel(~up[x]);
                    Vector128<byte> average = Sse2.Average(left, top), m = Sse2.Average(average, corner);
                    Vector128<byte> rise = Sse2.SubtractSaturate(average, m), fall = Sse2.SubtractSaturate(corner, m);
                    left = Sse2.Subtract(Sse2.SubtractSaturate(Sse2.AddSaturate(average, rise), fall), Pixel(row[x]));
                    row[x] = ~left.AsUInt32().ToScalar();
                    corner = top;
                }
            }
            for (; x < end; x++) row[x] = AddPixels(row[x], ClampAddSubtractHalf(Average2(row[x - 1], up[x]), up[x - 1]));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector128<byte> Pixel(uint argb) => Vector128.CreateScalar(argb).AsByte();

        // Undoes the colour transform on one row; the products are (multiplier << 3) * (channel << 8) >> 16.
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        private static unsafe void UndoCrossColour(uint* source, uint* target, int width, uint* elements, int bits)
        {
            for (int x = 0; x < width; elements++)
            {
                uint m = *elements;
                int greenToRed = (sbyte)m, greenToBlue = (sbyte)(m >> 8), redToBlue = (sbyte)(m >> 16);
                int end = Math.Min(x + (1 << bits), width);
                uint byGreen = (uint)(greenToRed << 19) | (uint)(greenToBlue << 3) & 0xFFFF, byRed = (uint)(redToBlue << 19);
                if (Avx2.IsSupported)
                {
                    Vector256<short> green = Vector256.Create(byGreen).AsInt16(), red = Vector256.Create(byRed).AsInt16();
                    Vector256<uint> kept = Vector256.Create(0xFF00FF00u);
                    for (; x + 8 <= end; x += 8)
                    {
                        Vector256<uint> v = Avx.LoadVector256(source + x), g = v & Vector256.Create(0x0000FF00u);
                        Vector256<byte> t = Avx2.Add(v.AsByte(), Avx2.MultiplyHigh((g | g << 16).AsInt16(), green).AsByte());
                        Vector256<ushort> high = Avx2.ShiftLeftLogical(t.AsUInt16(), 8);
                        Vector256<byte> b = Avx2.Add(high.AsByte(), Avx2.ShiftRightLogical(Avx2.MultiplyHigh(high.AsInt16(), red).AsUInt32(), 8).AsByte());
                        Avx.Store(target + x, v & kept | Avx2.ShiftRightLogical(b.AsUInt16(), 8).AsUInt32());
                    }
                }
                if (Sse2.IsSupported)
                {
                    Vector128<short> green = Vector128.Create(byGreen).AsInt16(), red = Vector128.Create(byRed).AsInt16();
                    Vector128<uint> kept = Vector128.Create(0xFF00FF00u);
                    for (; x + 4 <= end; x += 4)
                    {
                        Vector128<uint> v = Sse2.LoadVector128(source + x), g = v & Vector128.Create(0x0000FF00u);
                        Vector128<byte> t = Sse2.Add(v.AsByte(), Sse2.MultiplyHigh((g | g << 16).AsInt16(), green).AsByte());
                        Vector128<ushort> high = Sse2.ShiftLeftLogical(t.AsUInt16(), 8);
                        Vector128<byte> b = Sse2.Add(high.AsByte(), Sse2.ShiftRightLogical(Sse2.MultiplyHigh(high.AsInt16(), red).AsUInt32(), 8).AsByte());
                        Sse2.Store(target + x, v & kept | Sse2.ShiftRightLogical(b.AsUInt16(), 8).AsUInt32());
                    }
                }
                for (; x < end; x++)
                {
                    uint argb = source[x];
                    int green = (sbyte)(argb >> 8);
                    int red = (int)(argb >> 16 & 0xFF) + (greenToRed * green >> 5) & 0xFF;
                    int blue = (int)(argb & 0xFF) + (greenToBlue * green >> 5) + (redToBlue * (sbyte)red >> 5) & 0xFF;
                    target[x] = argb & 0xFF00FF00u | (uint)red << 16 | (uint)blue;
                }
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        private static unsafe void AddGreen(uint* source, uint* target, int width)
        {
            int x = 0;
            if (Vector256.IsHardwareAccelerated)
                for (; x + 8 <= width; x += 8)
                {
                    Vector256<uint> v = Vector256.Load(source + x), g = v >> 8 & Vector256.Create(0xFFu);
                    (v.AsByte() + (g | g << 16).AsByte()).AsUInt32().Store(target + x);
                }
            if (Vector128.IsHardwareAccelerated)
                for (; x + 4 <= width; x += 4)
                {
                    Vector128<uint> v = Vector128.Load(source + x), g = v >> 8 & Vector128.Create(0xFFu);
                    (v.AsByte() + (g | g << 16).AsByte()).AsUInt32().Store(target + x);
                }
            for (; x < width; x++)
            {
                uint green = source[x] >> 8 & 0xFF;
                target[x] = AddPixels(source[x], green << 16 | green);
            }
        }

        // For each of the 256 packed pixels, the 1 << bits colours it stands for in the given layout, entry bytes in all:
        // its lowest index's colour, then the start of the entry for the indices above it.
        private static unsafe void BuildIndexTable(uint* colours, uint* spare, PixelLayout layout, bool plane, int bits, int entry, Span<byte> table)
        {
            Span<byte> palette = stackalloc byte[256 * 4];
            WriteRow(colours, spare, palette, 256, layout, plane);
            int size = entry >> bits, bitsPerIndex = 8 >> bits, mask = (1 << bitsPerIndex) - 1;
            for (int at = 0; at < entry; at += size) palette.Slice(0, size).CopyTo(table.Slice(at));
            for (int packed = 1; packed < 256; packed++)
            {
                Span<byte> to = table.Slice(packed * entry, entry);
                palette.Slice((packed & mask) * size, size).CopyTo(to);
                table.Slice((packed >> bitsPerIndex) * entry, entry - size).CopyTo(to.Slice(size));
            }
        }

        // Unpacks a row of palette indices through a BuildIndexTable table of entry bytes per packed pixel.
        private static unsafe void ExpandIndices(uint* packed, byte* table, int entry, byte* target, int bytes)
        {
            int whole = bytes / entry;
            switch (entry)
            {
                case 1: Expand(packed, table, target, whole); break;
                case 2: Expand(packed, (ushort*)table, (ushort*)target, whole); break;
                case 4: Expand(packed, (uint*)table, (uint*)target, whole); break;
                case 8: Expand(packed, (ulong*)table, (ulong*)target, whole); break;
                case 16: Expand(packed, (Vector128<byte>*)table, (Vector128<byte>*)target, whole); break;
                default: Expand(packed, (Vector256<byte>*)table, (Vector256<byte>*)target, whole); break;
            }
            int rest = bytes - whole * entry;
            if (rest > 0) new ReadOnlySpan<byte>(table + (packed[whole] >> 8 & 0xFF) * entry, rest).CopyTo(new Span<byte>(target + whole * entry, rest));
        }

        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        private static unsafe void Expand<T>(uint* packed, T* table, T* target, int count) where T : unmanaged
        {
            for (int i = 0; i < count; i++) target[i] = table[(byte)(packed[i] >> 8)];
        }

        // One B,G,R,A row into the destination layout, or its green channel for a plane. spare holds width pixels and
        // may be the row itself.
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        private static unsafe void WriteRow(uint* row, uint* spare, Span<byte> target, int width, PixelLayout layout, bool plane)
        {
            if (plane)
            {
                for (int x = 0; x < width; x++) target[x] = (byte)(row[x] >> 8);
                return;
            }
            ReadOnlySpan<byte> bgra = new ReadOnlySpan<byte>(row, width * 4);
            if (layout != PixelLayout.R8 && layout != PixelLayout.RG8)
            {
                PixelRows.Row32(bgra, target, width, layout, false);
                return;
            }
            Span<byte> rgba = new Span<byte>(spare, width * 4);
            ImageOps.CopySwizzled(bgra, rgba);
            PixelRows.FromRgba(rgba, target, width, layout);
        }

        private static uint AddPixels(uint a, uint b) => (a & 0xFF00FF00u) + (b & 0xFF00FF00u) & 0xFF00FF00u | (a & 0x00FF00FFu) + (b & 0x00FF00FFu) & 0x00FF00FFu;

        private static uint Average2(uint a, uint b) => (((a ^ b) & 0xFEFEFEFEu) >> 1) + (a & b);

        // The top or left pixel, whichever is nearer the gradient estimate L + T - TL.
        private static uint Select(uint t, uint l, uint tl)
        {
            int towardTop = 0;
            for (int shift = 0; shift < 32; shift += 8)
            {
                int tc = (int)(t >> shift & 0xFF), lc = (int)(l >> shift & 0xFF), tlc = (int)(tl >> shift & 0xFF);
                towardTop += Math.Abs(lc - tlc) - Math.Abs(tc - tlc);
            }
            return towardTop <= 0 ? t : l;
        }

        private static uint ClampAddSubtractFull(uint a, uint b, uint c)
        {
            uint result = 0;
            for (int shift = 0; shift < 32; shift += 8)
                result |= (uint)Math.Clamp((int)(a >> shift & 0xFF) + (int)(b >> shift & 0xFF) - (int)(c >> shift & 0xFF), 0, 255) << shift;
            return result;
        }

        private static uint ClampAddSubtractHalf(uint a, uint b)
        {
            uint result = 0;
            for (int shift = 0; shift < 32; shift += 8)
            {
                int ac = (int)(a >> shift & 0xFF), bc = (int)(b >> shift & 0xFF);
                result |= (uint)Math.Clamp(ac + (ac - bc) / 2, 0, 255) << shift;
            }
            return result;
        }

        private static int DivRoundUp(int value, int bits) => (value + (1 << bits) - 1) >> bits;
        #endregion

        #region container
        // Finds the image chunk in a simple (VP8 / VP8L) or extended (VP8X) file; in an animation, the first frame's.
        private static bool TryReadContainer(ReadOnlySpan<byte> data, out Container c)
        {
            c = default;
            if (data.Length < 20 || !IsTag(data, 0, "RIFF") || !IsTag(data, 8, "WEBP")) return false;
            long end = Math.Min(data.Length, 8L + BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(4)));
            int at = 12;
            bool extended = false, animated = false;
            while (at + 8 <= end)
            {
                uint size = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(at + 4));
                int payload = at + 8;
                if (payload + (long)size > end) return false;
                if (IsTag(data, at, "VP8X") && at == 12)
                {
                    if (size < 10) return false;
                    byte flags = data[payload];
                    c.width = c.frameWidth = (int)ReadUInt24(data, payload + 4) + 1;
                    c.height = c.frameHeight = (int)ReadUInt24(data, payload + 7) + 1;
                    c.alpha = (flags & 0x10) != 0;
                    animated = (flags & 0x02) != 0;
                    extended = true;
                }
                else if (animated && IsTag(data, at, "ANMF"))
                {
                    // the frame's own chunks follow its 16-byte header; the walk ends inside it
                    if (size < 16) return false;
                    c.frameX = (int)ReadUInt24(data, payload) * 2;
                    c.frameY = (int)ReadUInt24(data, payload + 3) * 2;
                    c.frameWidth = (int)ReadUInt24(data, payload + 6) + 1;
                    c.frameHeight = (int)ReadUInt24(data, payload + 9) + 1;
                    if (c.frameX + c.frameWidth > c.width || c.frameY + c.frameHeight > c.height) return false;
                    animated = false;
                    end = payload + size;
                    at = payload + 16;
                    continue;
                }
                else if (IsTag(data, at, "ALPH"))
                {
                    c.alphaAt = payload;
                    c.alphaLength = (int)size;
                }
                else if (IsTag(data, at, "VP8L"))
                {
                    if (size < 5 || data[payload] != 0x2F) return false;
                    uint bits = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(payload + 1));
                    if (bits >> 29 != 0) return false;
                    if (!extended)
                    {
                        c.width = c.frameWidth = (int)(bits & 0x3FFF) + 1;
                        c.height = c.frameHeight = (int)(bits >> 14 & 0x3FFF) + 1;
                        c.alpha = (bits >> 28 & 1) != 0;
                    }
                    c.kind = Lossless;
                    c.payloadAt = payload;
                    c.payloadLength = (int)size;
                    return true;
                }
                else if (IsTag(data, at, "VP8 "))
                {
                    if (size < 10 || data[payload + 3] != 0x9D || data[payload + 4] != 0x01 || data[payload + 5] != 0x2A) return false;
                    if (!extended)
                    {
                        c.width = c.frameWidth = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(payload + 6)) & 0x3FFF;
                        c.height = c.frameHeight = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(payload + 8)) & 0x3FFF;
                    }
                    c.alpha |= c.alphaLength > 0;
                    c.kind = Lossy;
                    c.payloadAt = payload;
                    c.payloadLength = (int)size;
                    return c.width > 0 && c.height > 0;
                }
                else if (!extended) return false;
                at = payload + (int)size + (int)(size & 1);
            }
            return false;
        }

        private static bool IsTag(ReadOnlySpan<byte> data, int at, string tag) =>
            data[at] == tag[0] && data[at + 1] == tag[1] && data[at + 2] == tag[2] && data[at + 3] == tag[3];

        private static uint ReadUInt24(ReadOnlySpan<byte> data, int at) => data[at] | (uint)data[at + 1] << 8 | (uint)data[at + 2] << 16;
        #endregion
    }
}
