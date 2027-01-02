using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Arctis.Imaging
{
    // ADF: an RGBA8 distance-field atlas whose alpha is median(R,G,B). R, G and B are planes in 256² tiles, each texel
    // MED-predicted from left, up and up-left, the residual quantised to ±1, zero runs and literals under one canonical
    // Huffman code per plane. Layout: "ADF1", width, height, 3 x 537 code lengths, tile offsets, tile streams, 16 zero bytes.
    internal static unsafe class DistanceField
    {
        private const int Tile = 256, TileTexels = Tile * Tile, Near = 1, Step = 2 * Near + 1;
        private const int RunBase = 512, RunBuckets = 25, Alphabet = RunBase + RunBuckets, CodeBits = 12, RootSize = 1 << CodeBits;
        private const int HeaderEnd = 12, TablesEnd = HeaderEnd + 3 * Alphabet, Padding = 16, PlanePadding = 32;
        private const int RunFlag = 16;
        private const int Streams = 3, LongRun = 17, MaxResidual = 85, Rows = 16, WorkStride = 16 + Tile + 32, WorkPlane = (Rows + 1) * WorkStride;
        private const int ResidualBytes = 3 * TileTexels + Rows * Tile + 64, WorkBytes = 3 * WorkPlane + 6 * Rows * Rows;
        private const int Slots = 256 + 18, PlaneBytes = Tile * WorkStride, EncodeWork = 6 * WorkStride, EncodeBytes = EncodeWork + 3 * PlaneBytes;

        private static ReadOnlySpan<byte> Magic => "ADF1"u8;

        // Recognises the magic and reads the size; never throws.
        internal static bool TryReadHeader(ReadOnlySpan<byte> data, out ImageHeader header)
        {
            header = default;
            if (data.Length < HeaderEnd || !data.StartsWith(Magic)) return false;
            header = new ImageHeader(ImageFormat.Adf, (int)Math.Min(U32(data, 4), int.MaxValue), (int)Math.Min(U32(data, 8), int.MaxValue), 4, 8, true);
            return true;
        }

        #region encode
        // Two passes over the tiles: the first counts symbols for the codes and checks alpha, the second writes the streams.
        internal static void Encode(ReadOnlySpan<byte> rgba, int width, int height, int rowPitch, Stream output)
        {
            int tilesX = (width + Tile - 1) / Tile, tilesY = (height + Tile - 1) / Tile, tileCount = tilesX * tilesY;
            int[] counts = new int[3 * Slots];
            byte[] lengths = new byte[3 * Alphabet], head = new byte[TablesEnd + (tileCount + 1) * 4];
            ulong[] entries = new ulong[3 * Slots];
            byte[] scratch = ArrayPool<byte>.Shared.Rent(EncodeBytes);
            byte[]? body = null;
            try
            {
                fixed (byte* src = rgba, work = scratch)
                fixed (int* count = counts)
                fixed (ulong* entry = entries)
                {
                    byte* planes = work + EncodeWork;
                    for (int t = 0; t < tileCount; t++)
                    {
                        TileRect(t, tilesX, width, height, out int x0, out int y0, out int tw, out int th);
                        if (!Residuals(src + (long)y0 * rowPitch + x0 * 4, rowPitch, tw, th, work, planes)) Refuse(rgba, width, height, rowPitch);
                        for (int p = 0; p < 3; p++) CountPlane(planes + p * PlaneBytes, tw, th, count + p * Slots);
                    }

                    long bits = 0;
                    for (int p = 0; p < 3; p++) bits += BuildCode(counts.AsSpan(p * Slots, Slots), lengths.AsSpan(p * Alphabet, Alphabet), entries.AsSpan(p * Slots, Slots));
                    body = ArrayPool<byte>.Shared.Rent(checked((int)(bits / 8 + tileCount + 8)));
                    fixed (byte* start = body)
                    {
                        byte* at = start;
                        for (int t = 0; t < tileCount; t++)
                        {
                            TileRect(t, tilesX, width, height, out int x0, out int y0, out int tw, out int th);
                            Residuals(src + (long)y0 * rowPitch + x0 * 4, rowPitch, tw, th, work, planes);
                                BinaryPrimitives.WriteUInt32LittleEndian(head.AsSpan(TablesEnd + t * 4), (uint)(at - start));
                            ulong acc = 0;
                            int held = 0;
                            for (int p = 0; p < 3; p++) at = WritePlane(planes + p * PlaneBytes, tw, th, entry + p * Slots, at, ref acc, ref held);
                            if (held > 0) at++;
                        }

                        int size = (int)(at - start);
                        Magic.CopyTo(head);
                        BinaryPrimitives.WriteUInt32LittleEndian(head.AsSpan(4), (uint)width);
                        BinaryPrimitives.WriteUInt32LittleEndian(head.AsSpan(8), (uint)height);
                        lengths.CopyTo(head, HeaderEnd);
                        BinaryPrimitives.WriteUInt32LittleEndian(head.AsSpan(TablesEnd + tileCount * 4), (uint)size);
                        output.Write(head);
                        output.Write(body, 0, size);
                        output.Write(stackalloc byte[Padding]);
                    }
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(scratch);
                if (body != null) ArrayPool<byte>.Shared.Return(body);
            }
        }

        // Names the first pixel whose alpha is not the median.
        private static void Refuse(ReadOnlySpan<byte> rgba, int width, int height, int rowPitch)
        {
            for (int y = 0; y < height; y++)
            {
                ReadOnlySpan<byte> row = rgba.Slice(y * rowPitch, width * 4);
                for (int i = 0; i < row.Length; i += 4)
                    if (row[i + 3] != Median(row[i], row[i + 1], row[i + 2]))
                        throw new ArgumentException($"alpha at {i / 4},{y} is not the median of R, G and B");
            }
        }

        // Quantised residuals of a tile's three planes; false when an alpha is not the median. A texel is rebuilt as its nearest
        // multiple of 3, so MED runs on thirds. The row above and the column left of a plane count as zero.
        private static bool Residuals(byte* s, int rowPitch, int tw, int th, byte* work, byte* d)
        {
            Vector256<byte> order = Vector256.Create((byte)0, 4, 8, 12, 1, 5, 9, 13, 2, 6, 10, 14, 3, 7, 11, 15, 0, 4, 8, 12, 1, 5, 9, 13, 2, 6, 10, 14, 3, 7, 11, 15);
            Vector256<byte> wrong = Vector256<byte>.Zero;
            bool median = true;
            new Span<byte>(work, 6 * WorkStride).Clear();
            byte* row = work + 16, above = row + 3 * WorkStride;
            for (int y = 0; y < th; y++, s += rowPitch, d += WorkStride)
            {
                int x = 0;
                if (Avx2.IsSupported && tw >= 32)
                    for (int next = 0; x < tw; next += 32, x += 32)
                    {
                        x = Math.Min(next, tw - 32);
                        byte* q = s + x * 4;
                        Vector256<uint> p0 = Avx2.Shuffle(Load2(q, q + 64), order).AsUInt32(), p1 = Avx2.Shuffle(Load2(q + 16, q + 80), order).AsUInt32();
                        Vector256<uint> p2 = Avx2.Shuffle(Load2(q + 32, q + 96), order).AsUInt32(), p3 = Avx2.Shuffle(Load2(q + 48, q + 112), order).AsUInt32();
                        Vector256<ulong> rg0 = Avx2.UnpackLow(p0, p1).AsUInt64(), ba0 = Avx2.UnpackHigh(p0, p1).AsUInt64();
                        Vector256<ulong> rg1 = Avx2.UnpackLow(p2, p3).AsUInt64(), ba1 = Avx2.UnpackHigh(p2, p3).AsUInt64();
                        Vector256<byte> r = Avx2.UnpackLow(rg0, rg1).AsByte(), g = Avx2.UnpackHigh(rg0, rg1).AsByte();
                        Vector256<byte> b = Avx2.UnpackLow(ba0, ba1).AsByte(), a = Avx2.UnpackHigh(ba0, ba1).AsByte();
                        wrong |= a ^ Avx2.Max(Avx2.Min(r, g), Avx2.Min(Avx2.Max(r, g), b));
                        Third(r).Store(row + x);
                        Third(g).Store(row + WorkStride + x);
                        Third(b).Store(row + 2 * WorkStride + x);
                    }
                for (; x < tw; x++)
                {
                    byte r = s[x * 4], g = s[x * 4 + 1], b = s[x * 4 + 2];
                    median &= s[x * 4 + 3] == Median(r, g, b);
                    row[x] = (byte)((r + Near) / Step);
                    row[WorkStride + x] = (byte)((g + Near) / Step);
                    row[2 * WorkStride + x] = (byte)((b + Near) / Step);
                }
                for (int p = 0; p < 3; p++)
                {
                    byte* v = row + p * WorkStride, up = above + p * WorkStride, e = d + p * PlaneBytes;
                    if (Avx2.IsSupported)
                        for (x = 0; x < tw; x += 32)
                        {
                            Vector256<byte> left = Vector256.Load(v + x - 1), top = Vector256.Load(up + x);
                            Vector256<byte> low = Avx2.Min(left, top), high = Avx2.Max(left, top);
                            (Vector256.Load(v + x) - (high - Avx2.Min(Avx2.Max(Vector256.Load(up + x - 1), low), high) + low)).Store(e + x);
                        }
                    else
                        for (x = 0; x < tw; x++) e[x] = (byte)(v[x] - Med(v[x - 1], up[x], up[x - 1]));
                }
                byte* t = row;
                row = above;
                above = t;
            }
            return median && wrong == Vector256<byte>.Zero;
        }

        // Every byte over three, to the nearest.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector256<byte> Third(Vector256<byte> v)
        {
            Vector256<short> third = Vector256.Create((short)10923);
            Vector256<short> even = Avx2.MultiplyHighRoundScale(v.AsInt16() & Vector256.Create((short)255), third);
            Vector256<short> odd = Avx2.MultiplyHighRoundScale(Avx2.ShiftRightLogical(v.AsInt16(), 8), third);
            return (even | Avx2.ShiftLeftLogical(odd, 8)).AsByte();
        }

        // The texels of a row's next 64 whose residual is not zero, one bit each.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static ulong NonZero(byte* row, int left)
        {
            uint low = Vector256.Equals(Vector256.Load(row), Vector256<byte>.Zero).ExtractMostSignificantBits();
            uint high = Vector256.Equals(Vector256.Load(row + 32), Vector256<byte>.Zero).ExtractMostSignificantBits();
            ulong mask = ~(low | (ulong)high << 32);
            return left < 64 ? mask & ((1UL << left) - 1) : mask;
        }

        // Counts a plane's residuals by their byte and the zero runs before them by bit length; a run of none lands in slot 256.
        private static void CountPlane(byte* row, int tw, int th, int* counts)
        {
            int next = 0;
            for (int y = 0; y < th; y++, row += WorkStride)
                for (int x = 0; x < tw; x += 64)
                    for (ulong mask = NonZero(row + x, tw - x); mask != 0; mask &= mask - 1)
                    {
                        int column = x + BitOperations.TrailingZeroCount(mask), at = y * tw + column;
                        counts[256 + 32 - BitOperations.LeadingZeroCount((uint)(at - next))]++;
                        counts[row[column]]++;
                        next = at + 1;
                    }
            counts[256 + 32 - BitOperations.LeadingZeroCount((uint)(tw * th - next))]++;
        }

        // Writes a plane's symbols, every literal with the run before it; an entry is the bits to add the run to, and their number.
        private static byte* WritePlane(byte* row, int tw, int th, ulong* entries, byte* at, ref ulong acc, ref int held)
        {
            ulong buffer = acc;
            int bits = held, next = 0;
            for (int y = 0; y < th; y++, row += WorkStride)
                for (int x = 0; x < tw; x += 64)
                    for (ulong mask = NonZero(row + x, tw - x); mask != 0; mask &= mask - 1)
                    {
                        int column = x + BitOperations.TrailingZeroCount(mask), texel = y * tw + column;
                        uint run = (uint)(texel - next);
                        next = texel + 1;
                        ulong zeros = entries[256 + 32 - BitOperations.LeadingZeroCount(run)], literal = entries[row[column]];
                        int literalBits = (int)(literal >> 32), added = (int)(zeros >> 32) + literalBits;
                        buffer = buffer << added | (ulong)((uint)zeros + run) << literalBits | (uint)literal;
                        bits += added;
                        Unsafe.WriteUnaligned(at, BinaryPrimitives.ReverseEndianness(buffer << (64 - bits)));
                        at += bits >> 3;
                        bits &= 7;
                    }
            uint rest = (uint)(tw * th - next);
            if (rest > 0)
            {
                ulong zeros = entries[256 + 32 - BitOperations.LeadingZeroCount(rest)];
                buffer = buffer << (int)(zeros >> 32) | ((uint)zeros + rest);
                bits += (int)(zeros >> 32);
                Unsafe.WriteUnaligned(at, BinaryPrimitives.ReverseEndianness(buffer << (64 - bits)));
                at += bits >> 3;
                bits &= 7;
            }
            acc = buffer;
            held = bits;
            return at;
        }

        // One plane's code lengths and write entries from its counts; returns the bits its symbols take.
        private static long BuildCode(ReadOnlySpan<int> counts, Span<byte> lengths, Span<ulong> entries)
        {
            Span<int> perSymbol = stackalloc int[Alphabet];
            Span<uint> codes = stackalloc uint[Alphabet];
            perSymbol.Clear();
            for (int i = 0; i < Slots; i++)
                if (i != 256) perSymbol[SymbolOf(i)] += counts[i];
            BuildLengths(perSymbol, lengths);
            Canonical(lengths, codes);
            long bits = 0;
            for (int i = 0; i < Slots; i++)
            {
                if (i == 256 || counts[i] == 0) continue;
                int symbol = SymbolOf(i), extra = Math.Max(0, i - 257), length = lengths[symbol] + extra;
                uint first = i > 256 ? 1u << extra : 0;
                entries[i] = (ulong)length << 32 | (codes[symbol] << extra) - first;
                bits += (long)length * counts[i];
            }
            return bits;
        }

        // A slot is a residual's byte, or 256 plus a run's bit length.
        private static int SymbolOf(int slot) => slot > 256 ? RunBase + slot - 257 : (sbyte)slot << 1 ^ (sbyte)slot >> 31;

        // Huffman code lengths capped at CodeBits; counts are halved until the tree fits.
        private static void BuildLengths(ReadOnlySpan<int> counts, Span<byte> lengths)
        {
            int[] weights = counts.ToArray();
            int[] parent = new int[2 * Alphabet];
            int[] leaf = new int[Alphabet];
            PriorityQueue<int, long> queue = new PriorityQueue<int, long>(Alphabet);
            while (true)
            {
                lengths.Clear();
                int used = 0, only = 0;
                for (int s = 0; s < Alphabet; s++)
                    if (weights[s] > 0)
                    {
                        used++;
                        only = s;
                    }
                if (used == 0) return;
                if (used == 1)
                {
                    lengths[only] = 1;
                    return;
                }

                int nodes = 0;
                queue.Clear();
                for (int s = 0; s < Alphabet; s++)
                    if (weights[s] > 0)
                    {
                        leaf[s] = nodes;
                        parent[nodes] = -1;
                        queue.Enqueue(nodes++, weights[s]);
                    }
                while (queue.Count > 1)
                {
                    queue.TryDequeue(out int a, out long wa);
                    queue.TryDequeue(out int b, out long wb);
                    parent[nodes] = -1;
                    parent[a] = nodes;
                    parent[b] = nodes;
                    queue.Enqueue(nodes++, wa + wb);
                }

                int longest = 0;
                for (int s = 0; s < Alphabet; s++)
                    if (weights[s] > 0)
                    {
                        int depth = 0;
                        for (int node = leaf[s]; parent[node] >= 0; node = parent[node]) depth++;
                        lengths[s] = (byte)depth;
                        if (depth > longest) longest = depth;
                    }
                if (longest <= CodeBits) return;
                for (int s = 0; s < Alphabet; s++)
                    if (weights[s] > 0) weights[s] = Math.Max(1, weights[s] >> 1);
            }
        }

        // Canonical codes, shortest first and by symbol within a length; read most significant bit first.
        private static void Canonical(ReadOnlySpan<byte> lengths, Span<uint> codes)
        {
            Span<int> perLength = stackalloc int[CodeBits + 1];
            Span<uint> next = stackalloc uint[CodeBits + 1];
            perLength.Clear();
            for (int s = 0; s < lengths.Length; s++)
                if (lengths[s] > 0) perLength[lengths[s]]++;
            uint code = 0;
            for (int b = 1; b <= CodeBits; b++)
            {
                code = (code + (uint)perLength[b - 1]) << 1;
                next[b] = code;
            }
            for (int s = 0; s < lengths.Length; s++)
                if (lengths[s] > 0) codes[s] = next[lengths[s]]++;
        }
        #endregion

        #region decode
        internal static void Decode(ReadOnlySpan<byte> data, Span<byte> destination, int rowPitch, PixelLayout layout)
        {
            if (layout != PixelLayout.RGBA8) throw new NotSupportedException($"ADF decodes to RGBA8 only, not {layout}");
            int width = (int)Math.Min(U32(data, 4), int.MaxValue), height = (int)Math.Min(U32(data, 8), int.MaxValue);
            if (width == 0 || height == 0) throw new ImageFormatException($"ADF size {width}x{height} is empty");
            int tilesX = (width + Tile - 1) / Tile, tilesY = (height + Tile - 1) / Tile;
            long tileCount = (long)tilesX * tilesY, offsetsEnd = TablesEnd + (tileCount + 1) * 4;
            if (offsetsEnd + Padding > data.Length) throw new ImageFormatException("ADF tile index is truncated");

            long dataLength = data.Length - offsetsEnd - Padding;
            bool wave = Avx2.IsSupported;
            int[] entries = ArrayPool<int>.Shared.Rent(3 * RootSize + 1);
            byte[] planes = ArrayPool<byte>.Shared.Rent(wave ? Streams * ResidualBytes + WorkBytes : 3 * TileTexels + PlanePadding);
            try
            {
                for (int p = 0; p < 3; p++) BuildEntries(data.Slice(HeaderEnd + p * Alphabet, Alphabet), entries.AsSpan(p * RootSize, RootSize), wave);
                uint previous = 0;
                for (int t = 0; t <= tileCount; t++)
                {
                    uint offset = U32(data, TablesEnd + t * 4);
                    if (offset < previous || offset > dataLength) throw new ImageFormatException($"ADF tile {t} lies outside the file");
                    previous = offset;
                }

                fixed (byte* src = data) fixed (byte* dst = destination) fixed (byte* pb = planes) fixed (int* table = entries)
                {
                    byte* limit = src + data.Length - 8;
                    if (wave)
                    {
                        for (int i = 0; i < Streams && i < tileCount; i++) planes.AsSpan(i * ResidualBytes, 3 * Math.Min(Tile, width) * Math.Min(Tile, height)).Clear();
                        DecodeTiles(src, data.Length, (int)offsetsEnd, (uint*)table, pb, width, height, dst, rowPitch);
                        return;
                    }
                    for (int t = 0; t < tileCount; t++)
                    {
                        TileRect(t, tilesX, width, height, out int x0, out int y0, out int tw, out int th);
                        byte* input = src + offsetsEnd + U32(data, TablesEnd + t * 4);
                        DecodeTile(input, limit, table, pb, tw, th);
                        Interleave(pb, tw, tw * th, tw, th, dst + (long)y0 * rowPitch + x0 * 4, rowPitch);
                    }
                }
            }
            finally
            {
                ArrayPool<int>.Shared.Return(entries);
                ArrayPool<byte>.Shared.Return(planes);
            }
        }

        // Root table entries: bits 0-3 code length, bit 4 run, bits 8+ a run's bucket or a literal's residual times Step.
        // With wave, WaveEntry's layout; an unused code is a run past any plane's end.
        private static void BuildEntries(ReadOnlySpan<byte> lengths, Span<int> entries, bool wave)
        {
            Span<int> perLength = stackalloc int[CodeBits + 1];
            perLength.Clear();
            int kraft = 0;
            for (int s = 0; s < Alphabet; s++)
            {
                int length = lengths[s];
                if (length == 0) continue;
                if (length > CodeBits) throw new ImageFormatException($"ADF code length {length} exceeds {CodeBits}");
                perLength[length]++;
                kraft += RootSize >> length;
            }
            if (kraft > RootSize) throw new ImageFormatException("ADF code lengths are over-subscribed");

            Span<int> next = stackalloc int[CodeBits + 1];
            int code = 0;
            for (int b = 1; b <= CodeBits; b++)
            {
                code = (code + perLength[b - 1]) << 1;
                next[b] = code;
            }
            entries.Fill(wave ? (int)WaveEntry(0, LongRun, 0) : 0);
            for (int s = 0; s < Alphabet; s++)
            {
                int length = lengths[s];
                if (length == 0) continue;
                int residual = (s >> 1) ^ -(s & 1), entry;
                if (wave) entry = (int)(s >= RunBase ? WaveEntry(length, Math.Min(s - RunBase, LongRun), 0) : WaveEntry(length, 0, Math.Clamp(residual, -MaxResidual, MaxResidual)));
                else entry = s >= RunBase ? length | RunFlag | (s - RunBase) << 8 : length | residual * Step << 8;
                entries.Slice(next[length]++ << (CodeBits - length), 1 << (CodeBits - length)).Fill(entry);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        private static void DecodeTile(byte* input, byte* limit, int* table, byte* pb, int tw, int th)
        {
            int n = tw * th;
            bool wide = tw >= 16;
            ulong buf = 0;
            int cnt = 0;
            for (int p = 0; p < 3; p++)
            {
                int* root = table + p * RootSize;
                byte* plane = pb + p * n;
                int run = 0;
                for (int y = 0; y < th; y++)
                {
                    byte* cur = plane + y * tw, up = cur - tw;
                    int x = 0, left = 0;
                    while (x < tw)
                    {
                        if (run == 0)
                        {
                            buf |= BinaryPrimitives.ReverseEndianness(Unsafe.ReadUnaligned<ulong>(input)) >> cnt;
                            input += (63 - cnt) >> 3;
                            cnt |= 56;
                            if (input > limit) Corrupt();
                            int entry = root[buf >> (64 - CodeBits)], length = entry & 15;
                            if (length == 0) Corrupt();
                            buf <<= length;
                            cnt -= length;
                            if ((entry & RunFlag) != 0)
                            {
                                int k = entry >> 8;
                                run = 1 << k;
                                if (k > 0)
                                {
                                    run += (int)(buf >> (64 - k));
                                    buf <<= k;
                                    cnt -= k;
                                }
                                continue;
                            }
                            int pred = y == 0 ? left : (x == 0 ? up[0] : Med(left, up[x], up[x - 1]));
                            int v = pred + (entry >> 8);
                            left = v < 0 ? 0 : v > 255 ? 255 : v;
                            cur[x] = (byte)left;
                            x++;
                            continue;
                        }

                        int end = x + Math.Min(run, tw - x);
                        run -= end - x;
                        if (y == 0)
                        {
                            for (; x < end; x++) cur[x] = (byte)left;
                            continue;
                        }
                        // MED with left == up-left is up, so after a texel equal to its up neighbour the run copies the row above.
                        while (x < end && x > 0 && left != up[x - 1])
                        {
                            left = Med(left, up[x], up[x - 1]);
                            cur[x] = (byte)left;
                            x++;
                        }
                        if (x < end)
                        {
                            if (wide)
                            {
                                byte* s = up + x, d = cur + x;
                                int rem = end - x;
                                do
                                {
                                    Vector128.Store(Vector128.Load(s), d);
                                    s += 16;
                                    d += 16;
                                    rem -= 16;
                                } while (rem > 0);
                            }
                            else
                                for (int j = x; j < end; j++) cur[j] = up[j];
                            x = end;
                            left = up[x - 1];
                        }
                    }
                }
                if (run != 0) Corrupt();
            }
        }

        // Writes RGBA with A = median(R,G,B).
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        private static void Interleave(byte* pb, int stride, int planeBytes, int tw, int th, byte* dst, int rowPitch)
        {
            for (int y = 0; y < th; y++)
            {
                byte* r = pb + y * stride, g = r + planeBytes, b = g + planeBytes, o = dst + (long)y * rowPitch;
                int x = 0;
                if (Vector512.IsHardwareAccelerated && Avx512BW.IsSupported)
                {
                    // the unpacks leave each 128-bit lane's pixels in four vectors; qword permutes put them in order
                    Vector512<long> first = Vector512.Create(0L, 1, 8, 9, 2, 3, 10, 11), second = Vector512.Create(4L, 5, 12, 13, 6, 7, 14, 15);
                    Vector512<long> low = Vector512.Create(0L, 1, 2, 3, 8, 9, 10, 11), high = Vector512.Create(4L, 5, 6, 7, 12, 13, 14, 15);
                    for (; x + 64 <= tw; x += 64)
                    {
                        Vector512<byte> vr = Vector512.Load(r + x), vg = Vector512.Load(g + x), vb = Vector512.Load(b + x);
                        Vector512<byte> m = Avx512BW.Max(Avx512BW.Min(vr, vg), Avx512BW.Min(Avx512BW.Max(vr, vg), vb));
                        Vector512<ushort> rg0 = Avx512BW.UnpackLow(vr, vg).AsUInt16(), rg1 = Avx512BW.UnpackHigh(vr, vg).AsUInt16();
                        Vector512<ushort> bm0 = Avx512BW.UnpackLow(vb, m).AsUInt16(), bm1 = Avx512BW.UnpackHigh(vb, m).AsUInt16();
                        Vector512<long> v0 = Avx512BW.UnpackLow(rg0, bm0).AsInt64(), v1 = Avx512BW.UnpackHigh(rg0, bm0).AsInt64();
                        Vector512<long> v2 = Avx512BW.UnpackLow(rg1, bm1).AsInt64(), v3 = Avx512BW.UnpackHigh(rg1, bm1).AsInt64();
                        Vector512<long> a = Avx512F.PermuteVar8x64x2(v0, first, v1), c = Avx512F.PermuteVar8x64x2(v2, first, v3);
                        Vector512<long> e = Avx512F.PermuteVar8x64x2(v0, second, v1), h = Avx512F.PermuteVar8x64x2(v2, second, v3);
                        byte* d = o + x * 4;
                        Avx512F.PermuteVar8x64x2(a, low, c).AsByte().Store(d);
                        Avx512F.PermuteVar8x64x2(a, high, c).AsByte().Store(d + 64);
                        Avx512F.PermuteVar8x64x2(e, low, h).AsByte().Store(d + 128);
                        Avx512F.PermuteVar8x64x2(e, high, h).AsByte().Store(d + 192);
                    }
                }
                if (Vector256.IsHardwareAccelerated && Avx2.IsSupported)
                    for (; x + 32 <= tw; x += 32)
                    {
                        Vector256<byte> vr = Vector256.Load(r + x), vg = Vector256.Load(g + x), vb = Vector256.Load(b + x);
                        Vector256<byte> m = Avx2.Max(Avx2.Min(vr, vg), Avx2.Min(Avx2.Max(vr, vg), vb));
                        Vector256<ushort> rg0 = Avx2.UnpackLow(vr, vg).AsUInt16(), rg1 = Avx2.UnpackHigh(vr, vg).AsUInt16();
                        Vector256<ushort> bm0 = Avx2.UnpackLow(vb, m).AsUInt16(), bm1 = Avx2.UnpackHigh(vb, m).AsUInt16();
                        Vector256<byte> v0 = Avx2.UnpackLow(rg0, bm0).AsByte(), v1 = Avx2.UnpackHigh(rg0, bm0).AsByte();
                        Vector256<byte> v2 = Avx2.UnpackLow(rg1, bm1).AsByte(), v3 = Avx2.UnpackHigh(rg1, bm1).AsByte();
                        byte* d = o + x * 4;
                        Avx2.Permute2x128(v0, v1, 0x20).Store(d);
                        Avx2.Permute2x128(v2, v3, 0x20).Store(d + 32);
                        Avx2.Permute2x128(v0, v1, 0x31).Store(d + 64);
                        Avx2.Permute2x128(v2, v3, 0x31).Store(d + 96);
                    }
                if (Sse2.IsSupported)
                    for (; x + 16 <= tw; x += 16)
                    {
                        Vector128<byte> vr = Sse2.LoadVector128(r + x), vg = Sse2.LoadVector128(g + x), vb = Sse2.LoadVector128(b + x);
                        Vector128<byte> m = Sse2.Max(Sse2.Min(vr, vg), Sse2.Min(Sse2.Max(vr, vg), vb));
                        Vector128<ushort> rg0 = Sse2.UnpackLow(vr, vg).AsUInt16(), rg1 = Sse2.UnpackHigh(vr, vg).AsUInt16();
                        Vector128<ushort> bm0 = Sse2.UnpackLow(vb, m).AsUInt16(), bm1 = Sse2.UnpackHigh(vb, m).AsUInt16();
                        byte* d = o + x * 4;
                        Sse2.Store(d, Sse2.UnpackLow(rg0, bm0).AsByte());
                        Sse2.Store(d + 16, Sse2.UnpackHigh(rg0, bm0).AsByte());
                        Sse2.Store(d + 32, Sse2.UnpackLow(rg1, bm1).AsByte());
                        Sse2.Store(d + 48, Sse2.UnpackHigh(rg1, bm1).AsByte());
                    }
                for (; x < tw; x++)
                {
                    byte* d = o + x * 4;
                    d[0] = r[x];
                    d[1] = g[x];
                    d[2] = b[x];
                    d[3] = (byte)Median(r[x], g[x], b[x]);
                }
            }
        }

        // One tile being decoded: the next bit's position in the file, and where the current plane's residuals go.
        private struct TileStream
        {
            public long bit;
            public uint* root;
            public byte* at, end, residuals;
            public int tile, plane;
        }

        // Bits 0-5 code length, 8-13 63 minus the run bucket, 16-23 the residual, 27-31 the bits code and run take together.
        private static uint WaveEntry(int length, int bucket, int residual) => (uint)(length | (63 - bucket) << 8 | (residual & 255) << 16 | (length + bucket) << 27);

        // Decodes three tiles' streams side by side into zeroed residual planes, rebuilds each finished tile and starts the next.
        // A place with no tile left idles on the file's first bits, which its one entry maps to a zero residual of no bits.
        private static void DecodeTiles(byte* src, int length, int tilesAt, uint* table, byte* scratch, int width, int height, byte* dst, int rowPitch)
        {
            int tilesX = (width + Tile - 1) / Tile, tileCount = tilesX * ((height + Tile - 1) / Tile), next = 0, running = 0;
            byte* work = scratch + Streams * ResidualBytes;
            table[3 * RootSize] = WaveEntry(0, 0, 0);
            uint* idle = table + 3 * RootSize - (BinaryPrimitives.ReverseEndianness(Unsafe.ReadUnaligned<uint>(src)) >> (32 - CodeBits));
            TileStream* streams = stackalloc TileStream[Streams];
            for (int i = 0; i < Streams; i++)
            {
                streams[i].residuals = scratch + i * ResidualBytes;
                Begin(streams + i);
            }
            while (running > 0)
            {
                DecodePlanes(src, streams, length * 8L - 120);
                for (int i = 0; i < Streams; i++)
                {
                    TileStream* s = streams + i;
                    if (s->tile < 0) s->at = s->residuals;
                    if (s->at < s->end) continue;
                    if (s->at != s->end) Corrupt();
                    TileRect(s->tile, tilesX, width, height, out int x0, out int y0, out int tw, out int th);
                    if (++s->plane < 3)
                    {
                        s->root += RootSize;
                        s->end += tw * th;
                        continue;
                    }
                    Reconstruct(s->residuals, work, tw, th, dst + (long)y0 * rowPitch + x0 * 4, rowPitch);
                    running--;
                    Begin(s);
                }
            }

            void Begin(TileStream* s)
            {
                s->at = s->residuals;
                s->plane = 0;
                if (next == tileCount)
                {
                    s->tile = -1;
                    s->bit = 0;
                    s->root = idle;
                    s->end = s->residuals + 3 * TileTexels;
                    return;
                }
                TileRect(next, tilesX, width, height, out _, out _, out int tw, out int th);
                s->tile = next;
                s->bit = (tilesAt + (long)Unsafe.ReadUnaligned<uint>(src + TablesEnd + next * 4)) * 8;
                s->root = table;
                s->end = s->residuals + tw * th;
                next++;
                running++;
            }
        }

        // Runs until a stream reaches its plane's end. A literal is a run of one: write the residual (0 for a run), then step by
        // a 1 followed by the run's extra bits. Two symbols per load.
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        private static void DecodePlanes(byte* src, TileStream* streams, long lastBit)
        {
            const ulong one = 1UL << 63;
            long bitA = streams[0].bit, bitB = streams[1].bit, bitC = streams[2].bit;
            byte* a = streams[0].at, b = streams[1].at, c = streams[2].at, endA = streams[0].end, endB = streams[1].end, endC = streams[2].end;
            uint* rootA = streams[0].root, rootB = streams[1].root, rootC = streams[2].root;
            while (true)
            {
                if (bitA > lastBit || bitB > lastBit || bitC > lastBit) Corrupt();
                ulong bufA = BinaryPrimitives.ReverseEndianness(Unsafe.ReadUnaligned<ulong>(src + (bitA >> 3))) << (int)(bitA & 7);
                ulong bufB = BinaryPrimitives.ReverseEndianness(Unsafe.ReadUnaligned<ulong>(src + (bitB >> 3))) << (int)(bitB & 7);
                ulong bufC = BinaryPrimitives.ReverseEndianness(Unsafe.ReadUnaligned<ulong>(src + (bitC >> 3))) << (int)(bitC & 7);

                uint entryA = rootA[bufA >> (64 - CodeBits)], entryB = rootB[bufB >> (64 - CodeBits)], entryC = rootC[bufC >> (64 - CodeBits)];
                *a = (byte)(entryA >> 16);
                *b = (byte)(entryB >> 16);
                *c = (byte)(entryC >> 16);
                a += (bufA << (int)entryA >> 1 | one) >> (int)(entryA >> 8);
                b += (bufB << (int)entryB >> 1 | one) >> (int)(entryB >> 8);
                c += (bufC << (int)entryC >> 1 | one) >> (int)(entryC >> 8);
                bitA += entryA >> 27;
                bitB += entryB >> 27;
                bitC += entryC >> 27;
                if (a >= endA || b >= endB || c >= endC) break;

                bufA <<= (int)(entryA >> 27);
                bufB <<= (int)(entryB >> 27);
                bufC <<= (int)(entryC >> 27);
                entryA = rootA[bufA >> (64 - CodeBits)];
                entryB = rootB[bufB >> (64 - CodeBits)];
                entryC = rootC[bufC >> (64 - CodeBits)];
                *a = (byte)(entryA >> 16);
                *b = (byte)(entryB >> 16);
                *c = (byte)(entryC >> 16);
                a += (bufA << (int)entryA >> 1 | one) >> (int)(entryA >> 8);
                b += (bufB << (int)entryB >> 1 | one) >> (int)(entryB >> 8);
                c += (bufC << (int)entryC >> 1 | one) >> (int)(entryC >> 8);
                bitA += entryA >> 27;
                bitB += entryB >> 27;
                bitC += entryC >> 27;
                if (a >= endA || b >= endB || c >= endC)
                {
                    if (bitA - (entryA >> 27) > lastBit || bitB - (entryB >> 27) > lastBit || bitC - (entryC >> 27) > lastBit) Corrupt();
                    break;
                }
            }
            streams[0].bit = bitA;
            streams[0].at = a;
            streams[1].bit = bitB;
            streams[1].at = b;
            streams[2].bit = bitC;
            streams[2].at = c;
        }

        // Rebuilds a tile from its residuals and zeroes them. Sixteen rows run at once, each a texel behind the row above it:
        // lane i of step s is row i, column s - i.
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        private static void Reconstruct(byte* residuals, byte* work, int tw, int th, byte* dst, int rowPitch)
        {
            int n = tw * th, steps = tw + Rows - 1;
            byte* e0 = work + 3 * WorkPlane, e1 = e0 + Rows * Rows, e2 = e1 + Rows * Rows, v0 = e2 + Rows * Rows, v1 = v0 + Rows * Rows, v2 = v1 + Rows * Rows;
            byte* above = work + 16;
            for (int p = 0; p < 3; p++) new Span<byte>(work + p * WorkPlane, WorkStride).Clear();
            Vector128<sbyte> sign = Vector128.Create((sbyte)-128);
            Vector128<byte> lanes = Vector128.Create((byte)0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15);
            for (int y = 0; y < th; y += Rows)
            {
                byte* source = residuals + y * tw;
                Vector128<sbyte> r = sign, g = sign, b = sign, rc = sign, gc = sign, bc = sign;
                for (int x = 0; x < steps; x += Rows)
                {
                    Transpose(source + x, tw - 1, e0, Rows);
                    Transpose(source + n + x, tw - 1, e1, Rows);
                    Transpose(source + 2 * n + x, tw - 1, e2, Rows);
                    if (x == 0)
                        for (int s = 0; s < Rows; s++)
                        {
                            Vector128<byte> started = Vector128.LessThanOrEqual(lanes, Vector128.Create((byte)s));
                            (Vector128.Load(e0 + s * Rows) & started).Store(e0 + s * Rows);
                            (Vector128.Load(e1 + s * Rows) & started).Store(e1 + s * Rows);
                            (Vector128.Load(e2 + s * Rows) & started).Store(e2 + s * Rows);
                        }
                    byte* up = above + x - 15;
                    for (int s = 0; s < Rows * Rows; s += Rows, up++)
                    {
                        r = Next(r, ref rc, Vector128.Load(up).AsSByte() ^ sign, Vector128.Load(e0 + s).AsSByte());
                        g = Next(g, ref gc, Vector128.Load(up + WorkPlane).AsSByte() ^ sign, Vector128.Load(e1 + s).AsSByte());
                        b = Next(b, ref bc, Vector128.Load(up + 2 * WorkPlane).AsSByte() ^ sign, Vector128.Load(e2 + s).AsSByte());
                        (r ^ sign).AsByte().Store(v0 + s);
                        (g ^ sign).AsByte().Store(v1 + s);
                        (b ^ sign).AsByte().Store(v2 + s);
                    }
                    byte* o = above + WorkStride + x;
                    Transpose(v0, Rows, o, WorkStride - 1);
                    Transpose(v1, Rows, o + WorkPlane, WorkStride - 1);
                    Transpose(v2, Rows, o + 2 * WorkPlane, WorkStride - 1);
                }
                int rows = Math.Min(Rows, th - y);
                Interleave(above + WorkStride, WorkStride, WorkPlane, tw, rows, dst + (long)y * rowPitch, rowPitch);
                for (int p = 0; p < 3; p++)
                {
                    new Span<byte>(source + p * n, rows * tw).Clear();
                    Unsafe.CopyBlockUnaligned(above + p * WorkPlane, above + p * WorkPlane + Rows * WorkStride, Tile);
                }
            }
        }

        // One step of one plane, in signed bytes: MED of left, up and up-left, then the residual three times, each add saturating.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector128<sbyte> Next(Vector128<sbyte> left, ref Vector128<sbyte> corner, Vector128<sbyte> above, Vector128<sbyte> residual)
        {
            Vector128<sbyte> up = Ssse3.AlignRight(left, above, 15);
            Vector128<sbyte> low = Sse41.Min(left, up), high = Sse41.Max(left, up);
            Vector128<sbyte> v = high - Sse41.Min(Sse41.Max(corner, low), high) + low;
            corner = up;
            return Sse2.AddSaturate(Sse2.AddSaturate(Sse2.AddSaturate(v, residual), residual), residual);
        }

        // Transposes 16 x 16 bytes; a stride one short of the row's skews the block a texel per row.
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        private static void Transpose(byte* s, int stride, byte* d, int pitch)
        {
            byte* s8 = s + 8 * stride;
            Vector256<byte> a0 = Load2(s, s8), a1 = Load2(s + stride, s8 + stride);
            Vector256<byte> a2 = Load2(s + 2 * stride, s8 + 2 * stride), a3 = Load2(s + 3 * stride, s8 + 3 * stride);
            Vector256<byte> a4 = Load2(s + 4 * stride, s8 + 4 * stride), a5 = Load2(s + 5 * stride, s8 + 5 * stride);
            Vector256<byte> a6 = Load2(s + 6 * stride, s8 + 6 * stride), a7 = Load2(s + 7 * stride, s8 + 7 * stride);
            Vector256<byte> b0 = Avx2.UnpackLow(a0, a4), b1 = Avx2.UnpackHigh(a0, a4), b2 = Avx2.UnpackLow(a1, a5), b3 = Avx2.UnpackHigh(a1, a5);
            Vector256<byte> b4 = Avx2.UnpackLow(a2, a6), b5 = Avx2.UnpackHigh(a2, a6), b6 = Avx2.UnpackLow(a3, a7), b7 = Avx2.UnpackHigh(a3, a7);
            Vector256<byte> c0 = Avx2.UnpackLow(b0, b4), c1 = Avx2.UnpackHigh(b0, b4), c2 = Avx2.UnpackLow(b1, b5), c3 = Avx2.UnpackHigh(b1, b5);
            Vector256<byte> c4 = Avx2.UnpackLow(b2, b6), c5 = Avx2.UnpackHigh(b2, b6), c6 = Avx2.UnpackLow(b3, b7), c7 = Avx2.UnpackHigh(b3, b7);
            Store2(Avx2.UnpackLow(c0, c4), d, pitch);
            Store2(Avx2.UnpackHigh(c0, c4), d + 2 * pitch, pitch);
            Store2(Avx2.UnpackLow(c1, c5), d + 4 * pitch, pitch);
            Store2(Avx2.UnpackHigh(c1, c5), d + 6 * pitch, pitch);
            Store2(Avx2.UnpackLow(c2, c6), d + 8 * pitch, pitch);
            Store2(Avx2.UnpackHigh(c2, c6), d + 10 * pitch, pitch);
            Store2(Avx2.UnpackLow(c3, c7), d + 12 * pitch, pitch);
            Store2(Avx2.UnpackHigh(c3, c7), d + 14 * pitch, pitch);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector256<byte> Load2(byte* low, byte* high) => Avx.InsertVector128(Vector128.Load(low).ToVector256Unsafe(), Vector128.Load(high), 1);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void Store2(Vector256<byte> v, byte* d, int pitch)
        {
            Vector256<byte> rows = Avx2.Permute4x64(v.AsUInt64(), 0b11_01_10_00).AsByte();
            rows.GetLower().Store(d);
            rows.GetUpper().Store(d + pitch);
        }

        [DoesNotReturn]
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void Corrupt() => throw new ImageFormatException("ADF tile stream is corrupt");
        #endregion

        #region primitives
        private static void TileRect(int t, int tilesX, int width, int height, out int x0, out int y0, out int tw, out int th)
        {
            x0 = t % tilesX * Tile;
            y0 = t / tilesX * Tile;
            tw = Math.Min(Tile, width - x0);
            th = Math.Min(Tile, height - y0);
        }

        // MED: clamp(a + b - c, min(a, b), max(a, b)); min and max by sign mask, without branches.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int Med(int a, int b, int c)
        {
            int d = a - b, s = d >> 31;
            int mn = b + (d & s), mx = a - (d & s);
            int g = a + b - c;
            int lo = g - mn;
            g = mn + (lo & ~(lo >> 31));
            int hi = g - mx;
            return mx + (hi & (hi >> 31));
        }

        private static int Median(int a, int b, int c) => Math.Max(Math.Min(a, b), Math.Min(Math.Max(a, b), c));

        private static uint U32(ReadOnlySpan<byte> data, int at) => BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(at));
        #endregion
    }
}
