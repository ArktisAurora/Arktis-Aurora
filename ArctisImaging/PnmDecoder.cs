using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Arctis.Imaging
{
    // Netpbm: PBM, PGM and PPM, plain (P1-P3) or raw (P4-P6), and PAM (P7); samples are scaled from maxval to 8 bits.
    internal static class PnmDecoder
    {
        private struct Info
        {
            public int kind, width, height, maxval, depth, rasterStart;
        }

        internal static bool TryReadHeader(ReadOnlySpan<byte> data, out ImageHeader header)
        {
            header = default;
            if (!TryReadInfo(data, out Info info)) return false;
            header = new ImageHeader(ImageFormat.Pnm, info.width, info.height, info.depth, info.maxval > 255 ? 16 : 8, info.depth == 2 || info.depth == 4);
            return true;
        }

        internal static void Decode(ReadOnlySpan<byte> data, Span<byte> destination, int pitch, PixelLayout layout)
        {
            if (!TryReadInfo(data, out Info info)) throw new ImageFormatException("Netpbm header is invalid");
            int width = info.width, depth = info.depth, maxval = info.maxval;
            bool bits = info.kind == 1 || info.kind == 4, plain = info.kind <= 3, wide = maxval > 255;
            long rowBytes = bits ? (width + 7) / 8 : (long)width * depth * (wide ? 2 : 1);
            if (!plain && info.rasterStart + rowBytes * info.height > data.Length) throw new ImageFormatException("Netpbm raster runs past the end");
            if (bits)
            {
                DecodeBits(data, in info, destination, pitch, layout);
                return;
            }

            // samples that need no scaling, and scaled samples that are already the output
            int samples = width * depth, pos = info.rasterStart, have = 0;
            bool direct = !plain && maxval == 255, whole = depth == ImageCodec.BytesPerPixel(layout) && layout != PixelLayout.BGRA8;
            byte[] line = ArrayPool<byte>.Shared.Rent(direct ? 0 : samples), rgba = ArrayPool<byte>.Shared.Rent(depth == 3 ? width * 4 : 0);
            ushort[] values = ArrayPool<ushort>.Shared.Rent(plain ? samples + TextSlack : 0);
            try
            {
                for (int y = 0; y < info.height; y++)
                {
                    Span<byte> row = destination.Slice(y * pitch), scaled = whole ? row : line;
                    ReadOnlySpan<byte> src = plain ? default : data.Slice(info.rasterStart + (int)(y * rowBytes));
                    if (direct)
                    {
                        WriteRow(src, row, width, depth, layout, rgba);
                        continue;
                    }
                    if (plain)
                    {
                        while (have < samples)
                        {
                            have = ReadText(data, ref pos, values, have, samples, wide);
                            if (have < samples) values[have++] = (ushort)Math.Min(ReadNumber(data, ref pos), 65535);
                        }
                        ScaleRow(MemoryMarshal.AsBytes(values.AsSpan(0, samples)), scaled, samples, maxval, true, false);
                        have -= samples;
                        values.AsSpan(samples, have).CopyTo(values);
                    }
                    else if (maxval == 65535) PixelRows.Narrow16(src, scaled.Slice(0, samples));
                    else ScaleRow(src, scaled, samples, maxval, wide, true);
                    if (!whole) WriteRow(line, row, width, depth, layout, rgba);
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(line);
                ArrayPool<byte>.Shared.Return(rgba);
                ArrayPool<ushort>.Shared.Return(values);
            }
        }

        // PBM rows, plain or raw: a set bit is black.
        private static void DecodeBits(ReadOnlySpan<byte> data, in Info info, Span<byte> destination, int pitch, PixelLayout layout)
        {
            int width = info.width, rowBytes = (width + 7) / 8, pos = info.rasterStart;
            bool plain = info.kind == 1;
            Span<byte> tables = stackalloc byte[48];
            tables.Clear();
            tables[0] = tables[16] = tables[32] = 255;
            byte[] line = ArrayPool<byte>.Shared.Rent(rowBytes + 64), idx = ArrayPool<byte>.Shared.Rent(width + 64);
            try
            {
                for (int y = 0; y < info.height; y++)
                {
                    if (plain) ReadBits(data, ref pos, idx, width);
                    else
                    {
                        data.Slice(info.rasterStart + y * rowBytes, rowBytes).CopyTo(line);
                        PixelRows.BitIndices(line, rowBytes, 1, idx, width);
                    }
                    PixelRows.LookupIndices(idx, tables, width, destination.Slice(y * pitch), layout);
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(line);
                ArrayPool<byte>.Shared.Return(idx);
            }
        }

        // One row of 8-bit samples into the layout; rgba is scratch for width pixels when depth is 3.
        private static void WriteRow(ReadOnlySpan<byte> src, Span<byte> row, int width, int depth, PixelLayout layout, Span<byte> rgba)
        {
            bool bgra = layout == PixelLayout.BGRA8, colour = bgra || layout == PixelLayout.RGBA8;
            if (depth == 4) PixelRows.FromRgba(src, row, width, layout);
            else if (depth == 3 && colour) PixelRows.FromRgb(src, row, width, bgra);
            else if (depth == 3)
            {
                PixelRows.FromRgb(src, rgba, width, false);
                PixelRows.FromRgba(rgba, row, width, layout);
            }
            else if (depth == ImageCodec.BytesPerPixel(layout)) src.Slice(0, width * depth).CopyTo(row);
            else if (depth == 2) PixelRows.FromGreyAlpha(src, row, width, !colour);
            else if (colour) PixelRows.FromGrey(src, row, width);
            else PixelRows.OpaqueGrey(src, row, width);
        }

        // Scales count samples from maxval to 8 bits: (min(v, maxval) * 255 + maxval / 2) / maxval. Wide samples are
        // 16-bit, big-endian when swap is set.
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        private static void ScaleRow(ReadOnlySpan<byte> src, Span<byte> dst, int count, int maxval, bool wide, bool swap)
        {
            if (src.Length < (wide ? count * 2 : count) || dst.Length < count) throw new ArgumentException("src or dst is shorter than count samples");
            ref byte s = ref MemoryMarshal.GetReference(src);
            ref byte d = ref MemoryMarshal.GetReference(dst);
            nuint n = (nuint)count, i = 0;

            // numerators stay under 2^24, so a single-precision divide truncates exactly
            if (Vector256.IsHardwareAccelerated && Avx2.IsSupported && n >= 32)
            {
                Vector128<byte> pairs = swap
                    ? Vector128.Create((byte)1, 0, 3, 2, 5, 4, 7, 6, 9, 8, 11, 10, 13, 12, 15, 14)
                    : Vector128.Create((byte)0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15);
                Vector256<byte> order = Vector256.Create(pairs, pairs);
                Vector256<ushort> top = Vector256.Create((ushort)maxval);
                Vector256<int> round = Vector256.Create(maxval / 2);
                Vector256<float> by = Vector256.Create((float)maxval);
                while (true)
                {
                    Vector256<ushort> a, b;
                    if (wide)
                    {
                        a = Avx2.Shuffle(Vector256.LoadUnsafe(ref s, i * 2), order).AsUInt16();
                        b = Avx2.Shuffle(Vector256.LoadUnsafe(ref s, i * 2 + 32), order).AsUInt16();
                    }
                    else
                    {
                        a = Avx2.ConvertToVector256Int16(Vector128.LoadUnsafe(ref s, i)).AsUInt16();
                        b = Avx2.ConvertToVector256Int16(Vector128.LoadUnsafe(ref s, i + 16)).AsUInt16();
                    }
                    a = Avx2.Min(a, top);
                    b = Avx2.Min(b, top);
                    if (maxval != 255)
                    {
                        a = Scale(a, round, by);
                        b = Scale(b, round, by);
                    }
                    Avx2.Permute4x64(Avx2.PackUnsignedSaturate(a.AsInt16(), b.AsInt16()).AsUInt64(), 0xD8).AsByte().StoreUnsafe(ref d, i);
                    if (i + 32 == n) return;
                    i = Math.Min(i + 32, n - 32);
                }
            }
            for (; i < n; i++)
            {
                int v = !wide ? Unsafe.Add(ref s, i) : Unsafe.ReadUnaligned<ushort>(ref Unsafe.Add(ref s, i * 2));
                if (wide && swap && BitConverter.IsLittleEndian) v = BinaryPrimitives.ReverseEndianness((ushort)v);
                Unsafe.Add(ref d, i) = v >= maxval ? (byte)255 : (byte)((v * 255 + maxval / 2) / maxval);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector256<ushort> Scale(Vector256<ushort> v, Vector256<int> round, Vector256<float> by)
        {
            Vector256<int> lo = Avx2.UnpackLow(v, Vector256<ushort>.Zero).AsInt32(), hi = Avx2.UnpackHigh(v, Vector256<ushort>.Zero).AsInt32();
            Vector256<float> x = Avx.ConvertToVector256Single((lo << 8) - lo + round), y = Avx.ConvertToVector256Single((hi << 8) - hi + round);
            return Avx2.PackUnsignedSaturate(Avx.ConvertToVector256Int32WithTruncation(x / by), Avx.ConvertToVector256Int32WithTruncation(y / by));
        }

        // Room past a row for the samples of one vector of text and its whole-vector store.
        private const int TextSlack = 16;

        // Appends samples from text until the row is full, 255 standing for any three-digit number above it, or 65535 for
        // any five-digit one when wide is set. Stops early at a comment, a bad byte, a longer number or the end of the
        // data; pos is left at a number's start or between two.
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        private static int ReadText(ReadOnlySpan<byte> data, ref int pos, Span<ushort> values, int have, int wanted, bool wide)
        {
            if (pos < data.Length && IsSpace(data[pos])) pos++;
            if (!Vector128.IsHardwareAccelerated || have >= wanted) return have;
            if (pos < 8 || values.Length < wanted + TextSlack) throw new ArgumentException("no room before the text or after the wanted samples");
            ref byte s = ref MemoryMarshal.GetReference(data);
            ref byte p = ref MemoryMarshal.GetArrayDataReference(packs);
            ref ushort d = ref MemoryMarshal.GetReference(values);
            nint at = pos, end = data.Length - 16;
            Vector128<byte> digit = Vector128.Create((byte)(256 - '0')), nine = Vector128.Create((byte)9), sign = Vector128.Create((byte)128);
            Vector128<byte> white = Vector128.Create((byte)32, 0, 0, 0, 0, 0, 0, 0, 0, 9, 10, 11, 12, 13, 0, 0);
            Vector128<byte> ones = Vector128.Create((byte)0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 0, 0, 0, 0, 0, 0);
            Vector128<byte> tens = Vector128.Create((byte)0, 10, 20, 30, 40, 50, 60, 70, 80, 90, 0, 0, 0, 0, 0, 0);
            Vector128<byte> hundreds = Vector128.Create((byte)0, 100, 200, 255, 255, 255, 255, 255, 255, 255, 0, 0, 0, 0, 0, 0);
            Vector128<byte> one = Vector128<byte>.One, hundred = Vector128.Create((byte)100);
            while (have < wanted && at <= end)
            {
                // every byte is taken as the one after a number, d1 its last digit; whitespace less '0' has the sign bit set
                Vector128<byte> v = Vector128.LoadUnsafe(ref Unsafe.Add(ref s, at)), d0 = v + digit;
                Vector128<byte> d1 = Vector128.LoadUnsafe(ref Unsafe.Add(ref s, at - 1)) + digit, d2 = Vector128.LoadUnsafe(ref Unsafe.Add(ref s, at - 2)) + digit;
                Vector128<byte> d3 = Vector128.LoadUnsafe(ref Unsafe.Add(ref s, at - 3)) + digit, d4 = Vector128.LoadUnsafe(ref Unsafe.Add(ref s, at - 4)) + digit;
                Vector128<byte> known = Vector128.Equals(Look(white, v), v) | Vector128.Equals(Vector128.Min(d0, nine), d0);
                Vector128<byte> two = d1 + Look(tens, d2), gap3 = d2 | d3, gap = d1 | gap3 | d4;
                Vector128<byte> last = Vector128.LessThan((d0 & ~d1).AsSByte(), Vector128<sbyte>.Zero).AsByte();
                Vector128<ushort> number;
                if (!wide) number = Pairs(AddSaturate(two, Look(hundreds, d3 | d2 & sign)) & last, one);
                else
                {
                    Vector128<byte> d5 = Vector128.LoadUnsafe(ref Unsafe.Add(ref s, at - 5)) + digit, d6 = Vector128.LoadUnsafe(ref Unsafe.Add(ref s, at - 6)) + digit;
                    Vector128<byte> four = Look(ones, d3 | d2 & sign) + Look(tens, d4 | gap3 & sign), five = Look(ones, d5 | (gap3 | d4) & sign);
                    gap |= d5 | d6;
                    Vector128<ushort> top = Pairs(five & last, one);
                    number = AddSaturate(Pairs(two & last, one) + Pairs(four & last, hundred), top * 10000) | Vector128.GreaterThan(top, Vector128.Create((ushort)6));
                }
                if ((known & gap).ExtractMostSignificantBits() != 0xFFFF) break;

                // two numbers never end in one pair of bytes, so eight lanes hold them all; the full ones move to the front
                Vector128<short> full = (last.AsUInt16() | last.AsUInt16() << 8).AsInt16();
                uint mask = Vector128.Narrow(full >> 8, full >> 8).AsByte().ExtractMostSignificantBits() & 255;
                Look(number.AsByte(), Vector128.LoadUnsafe(ref p, mask * 16)).AsUInt16().StoreUnsafe(ref d, (nuint)have);
                have += BitOperations.PopCount(mask);
                at += 16;
            }
            while (at > pos && data[(int)at - 1] >= (byte)'0' && data[(int)at - 1] <= (byte)'9') at--;
            pos = (int)at;
            return have;
        }

        private static readonly byte[] packs = BuildPacks();

        // For each mask of eight 16-bit lanes, the byte shuffle that moves the set lanes to the front.
        private static byte[] BuildPacks()
        {
            byte[] packs = new byte[4096];
            for (int mask = 0; mask < 256; mask++)
                for (int lane = 0, at = mask * 16; lane < 8; lane++)
                {
                    if ((mask >> lane & 1) == 0) continue;
                    packs[at++] = (byte)(lane * 2);
                    packs[at++] = (byte)(lane * 2 + 1);
                }
            return packs;
        }

        // Table lookup per byte; an index with its top bit set gives 0.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector128<byte> Look(Vector128<byte> table, Vector128<byte> index) => Ssse3.IsSupported ? Ssse3.Shuffle(table, index) : Vector128.Shuffle(table, index);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector128<T> AddSaturate<T>(Vector128<T> a, Vector128<T> b) => a + Vector128.Min(b, ~a);

        // The sum of each pair of bytes, of which one is zero, times weight.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector128<ushort> Pairs(Vector128<byte> v, Vector128<byte> weight)
        {
            if (Ssse3.IsSupported) return Ssse3.MultiplyAddAdjacent(v, weight.AsSByte()).AsUInt16();
            return ((v.AsUInt16() | v.AsUInt16() >> 8) & Vector128.Create((ushort)255)) * (ushort)weight.ToScalar();
        }

        // One row of plain PBM digits as 0 or 1 per pixel; idx has 8 bytes of slack.
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        private static void ReadBits(ReadOnlySpan<byte> data, ref int pos, Span<byte> idx, int width)
        {
            if (idx.Length < width + 8) throw new ArgumentException("idx has no slack after width pixels");
            ref byte s = ref MemoryMarshal.GetReference(data);
            ref byte p = ref MemoryMarshal.GetArrayDataReference(packs);
            ref byte d = ref MemoryMarshal.GetReference(idx);
            Vector128<byte> white = Vector128.Create((byte)32, 0, 0, 0, 0, 0, 0, 0, 0, 9, 10, 11, 12, 13, 0, 0);
            int x = 0;
            while (x < width)
            {
                // 16 bytes of digits and whitespace, the digits moved together
                if (Vector128.IsHardwareAccelerated && x + 16 <= width && pos + 16 <= data.Length)
                {
                    Vector128<byte> v = Vector128.LoadUnsafe(ref s, (nuint)pos), bit = v - Vector128.Create((byte)'0');
                    Vector128<byte> digits = Vector128.Equals(Vector128.Min(bit, Vector128<byte>.One), bit);
                    if ((digits | Vector128.Equals(Look(white, v), v)) == Vector128<byte>.AllBitsSet)
                    {
                        uint mask = digits.ExtractMostSignificantBits();
                        Vector128<ushort> lo = Look(Vector128.WidenLower(bit).AsByte(), Vector128.LoadUnsafe(ref p, (mask & 255) * 16)).AsUInt16();
                        Vector128<ushort> hi = Look(Vector128.WidenUpper(bit).AsByte(), Vector128.LoadUnsafe(ref p, (mask >> 8) * 16)).AsUInt16();
                        Unsafe.WriteUnaligned(ref Unsafe.Add(ref d, x), Vector128.Narrow(lo, lo).AsUInt64().ToScalar());
                        x += BitOperations.PopCount(mask & 255);
                        Unsafe.WriteUnaligned(ref Unsafe.Add(ref d, x), Vector128.Narrow(hi, hi).AsUInt64().ToScalar());
                        x += BitOperations.PopCount(mask >> 8);
                        pos += 16;
                        continue;
                    }
                }
                Unsafe.Add(ref d, x++) = (byte)ReadBit(data, ref pos);
            }
        }

        private static bool TryReadInfo(ReadOnlySpan<byte> data, out Info info)
        {
            info = default;
            if (data.Length < 3 || data[0] != (byte)'P' || data[1] < (byte)'1' || data[1] > (byte)'7' || !IsSpace(data[2])) return false;
            info.kind = data[1] - '0';
            int pos = 2;
            if (info.kind == 7) return TryReadPam(data, ref info);

            info.width = ReadHeaderNumber(data, ref pos);
            info.height = ReadHeaderNumber(data, ref pos);
            bool bits = info.kind == 1 || info.kind == 4;
            info.maxval = bits ? 1 : ReadHeaderNumber(data, ref pos);
            info.depth = info.kind == 3 || info.kind == 6 ? 3 : 1;
            if (info.width <= 0 || info.height <= 0 || info.maxval <= 0 || info.maxval > 65535 || pos >= data.Length || !IsSpace(data[pos])) return false;
            info.rasterStart = pos + 1;
            return true;
        }

        // PAM header lines up to ENDHDR; a missing DEPTH or TUPLTYPE takes what the other implies.
        private static bool TryReadPam(ReadOnlySpan<byte> data, ref Info info)
        {
            int pos = 3;
            info.depth = 0;
            int tupleDepth = 0;
            while (pos < data.Length)
            {
                int end = data.Slice(pos).IndexOf((byte)'\n');
                if (end < 0) return false;
                ReadOnlySpan<byte> line = data.Slice(pos, end).TrimEnd((byte)'\r');
                pos += end + 1;
                if (line.Length == 0 || line[0] == (byte)'#') continue;
                if (line.SequenceEqual("ENDHDR"u8))
                {
                    if (info.depth == 0) info.depth = tupleDepth;
                    info.rasterStart = pos;
                    return info.width > 0 && info.height > 0 && info.maxval > 0 && info.maxval <= 65535 && info.depth >= 1 && info.depth <= 4;
                }
                int space = line.IndexOf((byte)' ');
                if (space < 0) return false;
                ReadOnlySpan<byte> key = line.Slice(0, space), value = line.Slice(space + 1).Trim((byte)' ');
                if (key.SequenceEqual("TUPLTYPE"u8))
                {
                    tupleDepth = value.SequenceEqual("BLACKANDWHITE"u8) || value.SequenceEqual("GRAYSCALE"u8) ? 1
                        : value.SequenceEqual("BLACKANDWHITE_ALPHA"u8) || value.SequenceEqual("GRAYSCALE_ALPHA"u8) ? 2
                        : value.SequenceEqual("RGB"u8) ? 3 : value.SequenceEqual("RGB_ALPHA"u8) ? 4 : 0;
                    continue;
                }
                int p = 0, n = ReadHeaderNumber(value, ref p);
                if (key.SequenceEqual("WIDTH"u8)) info.width = n;
                else if (key.SequenceEqual("HEIGHT"u8)) info.height = n;
                else if (key.SequenceEqual("DEPTH"u8)) info.depth = n;
                else if (key.SequenceEqual("MAXVAL"u8)) info.maxval = n;
            }
            return false;
        }

        // A decimal number after whitespace and comments; -1 when there is none.
        private static int ReadHeaderNumber(ReadOnlySpan<byte> data, ref int pos)
        {
            SkipSpace(data, ref pos);
            if (pos >= data.Length || data[pos] < (byte)'0' || data[pos] > (byte)'9') return -1;
            long n = 0;
            for (; pos < data.Length && data[pos] >= (byte)'0' && data[pos] <= (byte)'9'; pos++)
                if ((n = n * 10 + data[pos] - '0') > int.MaxValue) return -1;
            return (int)n;
        }

        private static int ReadNumber(ReadOnlySpan<byte> data, ref int pos)
        {
            int n = ReadHeaderNumber(data, ref pos);
            if (n < 0) throw new ImageFormatException("Netpbm raster is truncated or holds a non-number");
            return n;
        }

        // Plain PBM digits need no whitespace between them.
        private static int ReadBit(ReadOnlySpan<byte> data, ref int pos)
        {
            SkipSpace(data, ref pos);
            if (pos >= data.Length || (data[pos] != (byte)'0' && data[pos] != (byte)'1')) throw new ImageFormatException("PBM raster is truncated or holds a non-bit");
            return data[pos++] - '0';
        }

        private static void SkipSpace(ReadOnlySpan<byte> data, ref int pos)
        {
            while (pos < data.Length)
            {
                if (data[pos] == (byte)'#')
                    while (pos < data.Length && data[pos] != (byte)'\n') pos++;
                else if (IsSpace(data[pos])) pos++;
                else return;
            }
        }

        private static bool IsSpace(byte b) => b == (byte)' ' || b == (byte)'\t' || b == (byte)'\n' || b == (byte)'\r' || b == 0x0B || b == 0x0C;
    }
}
