using System;
using System.Buffers;
using System.Buffers.Binary;
using System.IO;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Arctis.Imaging
{
    // Lossless JPEG (T.81 process 14, SOF3) written the way libjpeg-turbo writes it: 8-bit grey or RGB, one predictor,
    // no point transform or restarts, one optimal Huffman table shared by every component.
    internal static partial class JpegEncoder
    {
        // after the shared tables, per 8-bit difference at d + 510: its count, then (code << 6) | length with extra bits
        private const int CombinedAt = TablesLength, Widest = 510, LengthCount = 10;
        // differences worked on in one go unless a row has more, and the bytes stuffed in one go
        private const int StripLength = 1 << 18, StuffLength = 1 << 14;

        private static ReadOnlySpan<byte> JfifMarker => new byte[] { 0xFF, 0xE0, 0, 16, (byte)'J', (byte)'F', (byte)'I', (byte)'F', 0, 1, 1, 0, 0, 1, 0, 1, 0, 0 };
        private static ReadOnlySpan<byte> AdobeMarker => new byte[] { 0xFF, 0xEE, 0, 14, (byte)'A', (byte)'d', (byte)'o', (byte)'b', (byte)'e', 0, 100, 0, 0, 0, 0, 0 };

        // Two walks over the rows' differences: one counts their lengths for the table, one writes them.
        internal static unsafe void EncodeLossless(ReadOnlySpan<byte> pixels, int width, int height, int pitch, PixelLayout layout, Stream output, in JpegLosslessSettings settings)
        {
            bool grey = layout == PixelLayout.R8 || layout == PixelLayout.RG8;
            int count = grey ? 1 : 3, step = ImageCodec.BytesPerPixel(layout);
            int predictor = settings.Predictor, rowBytes = width * step, stripRows = Math.Clamp(StripLength / rowBytes, 1, height), stripLength = stripRows * rowBytes;
            short[] differences = ArrayPool<short>.Shared.Rent(stripLength);
            long[] freq = ArrayPool<long>.Shared.Rent(257);
            int[] tables = ArrayPool<int>.Shared.Rent(CombinedAt + 2 * Widest + 1);
            byte[] spec = ArrayPool<byte>.Shared.Rent(SpecLength);
            byte[] chunk = ArrayPool<byte>.Shared.Rent(1 << 16);
            byte[] unstuffed = ArrayPool<byte>.Shared.Rent((int)(stripLength * 19L / 8) + 32);
            try
            {
                fixed (byte* source = pixels)
                fixed (short* strip = differences)
                fixed (byte* raw = unstuffed)
                fixed (int* combined = &tables[CombinedAt + Widest])
                {
                    tables.AsSpan(CombinedAt, 2 * Widest + 1).Clear();
                    long* reaching = stackalloc long[LengthCount + 1];
                    new Span<long>(reaching, LengthCount + 1).Clear();
                    for (int y = 0; y < height; y += stripRows)
                    {
                        int rows = Math.Min(stripRows, height - y);
                        Differences(predictor, source, y, rows, rowBytes, pitch, step, strip);
                        CountLengths(strip, rows * rowBytes, step, reaching, combined);
                    }
                    Array.Clear(freq, 0, 257);
                    for (int l = 0; l < LengthCount; l++) freq[l] = reaching[l] - reaching[l + 1];
                    freq[0] += combined[0];
                    for (int l = 1; l < LengthCount; l++)
                        for (int d = 1 << l - 1; d < 1 << l && d <= Widest; d++) freq[l] += combined[d] + combined[-d];
                    Span<byte> huffman = spec.AsSpan(0, SpecLength);
                    Optimal(freq.AsSpan(0, 257), tables, huffman);
                    Codes(huffman, tables.AsSpan(CodeAt, 256), tables.AsSpan(SizeAt, 256));
                    combined[0] = tables[CodeAt] << 6 | tables[SizeAt];
                    for (int l = 1; l < LengthCount; l++)
                    {
                        // a negative difference's extra bits are the positive one's, inverted
                        int code = tables[CodeAt + l] << l, length = tables[SizeAt + l] + l;
                        for (int d = 1 << l - 1; d < 1 << l && d <= Widest; d++)
                        {
                            combined[d] = (code | d) << 6 | length;
                            combined[-d] = (code | d ^ (1 << l) - 1) << 6 | length;
                        }
                    }

                    Writer w = new Writer(output, chunk);
                    LosslessHeaders(ref w, width, height, count, predictor, huffman);
                    for (int y = 0; y < height; y += stripRows)
                    {
                        int rows = Math.Min(stripRows, height - y);
                        Differences(predictor, source, y, rows, rowBytes, pitch, step, strip);
                        switch (layout)
                        {
                            case PixelLayout.R8: WriteStrip<Grey>(strip, rows * width, combined, raw, ref w); break;
                            case PixelLayout.RG8: WriteStrip<GreyAlpha>(strip, rows * width, combined, raw, ref w); break;
                            case PixelLayout.BGRA8: WriteStrip<Bgra>(strip, rows * width, combined, raw, ref w); break;
                            default: WriteStrip<Rgba>(strip, rows * width, combined, raw, ref w); break;
                        }
                    }
                    w.Pad();
                    w.Word(0xFFD9);
                    w.Flush();
                }
            }
            finally
            {
                ArrayPool<short>.Shared.Return(differences);
                ArrayPool<long>.Shared.Return(freq);
                ArrayPool<int>.Shared.Return(tables);
                ArrayPool<byte>.Shared.Return(spec);
                ArrayPool<byte>.Shared.Return(chunk);
                ArrayPool<byte>.Shared.Return(unstuffed);
            }
        }

        // Rows of bytes minus their predictions, in the source's own layout without the pitch; alpha is never read.
        private static unsafe void Differences(int predictor, byte* source, int y, int rows, int rowBytes, int pitch, int step, short* differences)
        {
            if (y == 0)
            {
                for (int x = 0; x < rowBytes; x++) differences[x] = (short)(source[x] - (x < step ? 128 : source[x - step]));
                y++;
                rows--;
                differences += rowBytes;
            }
            byte* row = source + (long)y * pitch;
            switch (predictor)
            {
                case 1: PredictRows<JpegDecoder.Predictor1>(row, rows, rowBytes, pitch, step, differences); break;
                case 2: PredictRows<JpegDecoder.Predictor2>(row, rows, rowBytes, pitch, step, differences); break;
                case 3: PredictRows<JpegDecoder.Predictor3>(row, rows, rowBytes, pitch, step, differences); break;
                case 4: PredictRows<JpegDecoder.Predictor4>(row, rows, rowBytes, pitch, step, differences); break;
                case 5: PredictRows<JpegDecoder.Predictor5>(row, rows, rowBytes, pitch, step, differences); break;
                case 6: PredictRows<JpegDecoder.Predictor6>(row, rows, rowBytes, pitch, step, differences); break;
                default: PredictRows<JpegDecoder.Predictor7>(row, rows, rowBytes, pitch, step, differences); break;
            }
        }

        // Rows that have one above: the first pixel minus the one above, the rest minus P(left, above, above-left).
        private static unsafe void PredictRows<P>(byte* row, int rows, int rowBytes, int pitch, int step, short* d) where P : struct, JpegDecoder.IPredictor
        {
            nuint from = (nuint)step, end = (nuint)rowBytes;
            for (; rows > 0; rows--, row += pitch, d += rowBytes)
            {
                byte* up = row - pitch;
                for (int i = 0; i < step; i++) d[i] = (short)(row[i] - up[i]);
                nuint x = from;
                if (Vector512.IsHardwareAccelerated)
                    for (; x + 64 <= end; x += 64)
                    {
                        (Vector512<ushort> s0, Vector512<ushort> s1) = Vector512.Widen(Vector512.LoadUnsafe(ref *row, x));
                        (Vector512<ushort> a0, Vector512<ushort> a1) = Vector512.Widen(Vector512.LoadUnsafe(ref *row, x - from));
                        (Vector512<ushort> b0, Vector512<ushort> b1) = Vector512.Widen(Vector512.LoadUnsafe(ref *up, x));
                        (Vector512<ushort> c0, Vector512<ushort> c1) = Vector512.Widen(Vector512.LoadUnsafe(ref *up, x - from));
                        (s0.AsInt16() - default(P).Predict(a0.AsInt16(), b0.AsInt16(), c0.AsInt16())).StoreUnsafe(ref *d, x);
                        (s1.AsInt16() - default(P).Predict(a1.AsInt16(), b1.AsInt16(), c1.AsInt16())).StoreUnsafe(ref *d, x + 32);
                    }
                if (Vector256.IsHardwareAccelerated)
                    for (; x + 32 <= end; x += 32)
                    {
                        (Vector256<ushort> s0, Vector256<ushort> s1) = Vector256.Widen(Vector256.LoadUnsafe(ref *row, x));
                        (Vector256<ushort> a0, Vector256<ushort> a1) = Vector256.Widen(Vector256.LoadUnsafe(ref *row, x - from));
                        (Vector256<ushort> b0, Vector256<ushort> b1) = Vector256.Widen(Vector256.LoadUnsafe(ref *up, x));
                        (Vector256<ushort> c0, Vector256<ushort> c1) = Vector256.Widen(Vector256.LoadUnsafe(ref *up, x - from));
                        (s0.AsInt16() - default(P).Predict(a0.AsInt16(), b0.AsInt16(), c0.AsInt16())).StoreUnsafe(ref *d, x);
                        (s1.AsInt16() - default(P).Predict(a1.AsInt16(), b1.AsInt16(), c1.AsInt16())).StoreUnsafe(ref *d, x + 16);
                    }
                if (Vector128.IsHardwareAccelerated)
                    for (; x + 16 <= end; x += 16)
                    {
                        (Vector128<ushort> s0, Vector128<ushort> s1) = Vector128.Widen(Vector128.LoadUnsafe(ref *row, x));
                        (Vector128<ushort> a0, Vector128<ushort> a1) = Vector128.Widen(Vector128.LoadUnsafe(ref *row, x - from));
                        (Vector128<ushort> b0, Vector128<ushort> b1) = Vector128.Widen(Vector128.LoadUnsafe(ref *up, x));
                        (Vector128<ushort> c0, Vector128<ushort> c1) = Vector128.Widen(Vector128.LoadUnsafe(ref *up, x - from));
                        (s0.AsInt16() - default(P).Predict(a0.AsInt16(), b0.AsInt16(), c0.AsInt16())).StoreUnsafe(ref *d, x);
                        (s1.AsInt16() - default(P).Predict(a1.AsInt16(), b1.AsInt16(), c1.AsInt16())).StoreUnsafe(ref *d, x + 8);
                    }
                for (; x < end; x++)
                    d[x] = (short)(row[x] - default(P).Predict(row[x - from], up[x], up[x - from]));
            }
        }

        // Adds how many written differences are l bits long or more to reaching[l]; the tail counts by value.
        private static unsafe void CountLengths(short* strip, int length, int step, long* reaching, int* values)
        {
            int x = 0;
            if (Avx2.IsSupported)
            {
                Vector256<ushort> used = Used(step).AsUInt16();
                Vector256<byte> zero = Vector256<byte>.Zero;
                while (x + 32 <= length)
                {
                    Vector256<byte> n1 = zero, n2 = zero, n3 = zero, n4 = zero, n5 = zero, n6 = zero, n7 = zero, n8 = zero, n9 = zero;
                    int start = x, end = Math.Min(length, x + 255 * 32);
                    for (; x + 32 <= end; x += 32)
                    {
                        Vector256<ushort> a = Avx2.Abs(Vector256.Load(strip + x)) & used, b = Avx2.Abs(Vector256.Load(strip + x + 16)) & used;
                        if ((a | b) == Vector256<ushort>.Zero) continue;
                        n9 += Avx2.PackUnsignedSaturate((a >> 8).AsInt16(), (b >> 8).AsInt16());
                        Vector256<sbyte> size = (Avx2.PackUnsignedSaturate(a.AsInt16(), b.AsInt16()) ^ Vector256.Create((byte)128)).AsSByte();
                        n1 -= Avx2.CompareGreaterThan(size, Vector256.Create((sbyte)(0 - 128))).AsByte();
                        n2 -= Avx2.CompareGreaterThan(size, Vector256.Create((sbyte)(1 - 128))).AsByte();
                        n3 -= Avx2.CompareGreaterThan(size, Vector256.Create((sbyte)(3 - 128))).AsByte();
                        n4 -= Avx2.CompareGreaterThan(size, Vector256.Create((sbyte)(7 - 128))).AsByte();
                        n5 -= Avx2.CompareGreaterThan(size, Vector256.Create((sbyte)(15 - 128))).AsByte();
                        n6 -= Avx2.CompareGreaterThan(size, Vector256.Create((sbyte)(31 - 128))).AsByte();
                        n7 -= Avx2.CompareGreaterThan(size, Vector256.Create((sbyte)(63 - 128))).AsByte();
                        n8 -= Avx2.CompareGreaterThan(size, Vector256.Create((sbyte)(127 - 128))).AsByte();
                    }
                    reaching[0] += step == 4 ? (x - start) / 4 * 3 : (x - start) / step;
                    reaching[1] += Total(n1);
                    reaching[2] += Total(n2);
                    reaching[3] += Total(n3);
                    reaching[4] += Total(n4);
                    reaching[5] += Total(n5);
                    reaching[6] += Total(n6);
                    reaching[7] += Total(n7);
                    reaching[8] += Total(n8);
                    reaching[9] += Total(n9);
                }
            }
            for (; x < length; x += step)
            {
                values[strip[x]]++;
                if (step != 4) continue;
                values[strip[x + 1]]++;
                values[strip[x + 2]]++;
            }
        }

        private static long Total(Vector256<byte> counts) => Vector256.Sum(Avx2.SumAbsoluteDifferences(counts, Vector256<byte>.Zero).AsInt64());

        // Ones over the differences that are written.
        private static Vector256<short> Used(int step) => step == 4 ? Vector256.Create(0x0000FFFFFFFFFFFFL).AsInt16() : step == 2 ? Vector256.Create(0x0000FFFF).AsInt16() : Vector256<short>.AllBitsSet;

        // Where three written differences sit from the first one's pixel, and the bytes of a pixel.
        private interface IGroup
        {
            int First { get; }
            int Second { get; }
            int Third { get; }
            int Step { get; }
        }

        private readonly struct Rgba : IGroup
        {
            public int First => 0;
            public int Second => 1;
            public int Third => 2;
            public int Step => 4;
        }

        private readonly struct Bgra : IGroup
        {
            public int First => 2;
            public int Second => 1;
            public int Third => 0;
            public int Step => 4;
        }

        private readonly struct Grey : IGroup
        {
            public int First => 0;
            public int Second => 1;
            public int Third => 2;
            public int Step => 1;
        }

        private readonly struct GreyAlpha : IGroup
        {
            public int First => 0;
            public int Second => 2;
            public int Third => 4;
            public int Step => 2;
        }

        // Writes the differences of count pixels: their bits to raw, then raw's bytes to the writer.
        private static unsafe void WriteStrip<G>(short* strip, int count, int* combined, byte* raw, ref Writer w) where G : struct, IGroup
        {
            G g = default(G);
            int step = g.Step;
            short* end = strip + count * step, last = step == 4 ? end : end - count % 3 * step;
            byte* rawEnd = WriteGroups<G>(strip, last, combined, raw, ref w);
            for (; last < end; last += step) Emit((uint)combined[*last] >> 6, (uint)combined[*last] & 63, ref w.bits, ref w.count, ref rawEnd);
            new Span<byte>(rawEnd, 16).Clear();
            fixed (byte* chunk = w.chunk)
                while (raw < rawEnd)
                {
                    if (w.at + 2 * StuffLength + 64 > w.chunk.Length) w.Flush();
                    byte* target = Stuff(ref raw, rawEnd - raw > StuffLength ? raw + StuffLength : rawEnd, chunk + w.at);
                    // zeros past the end came along
                    if (raw > rawEnd) target -= raw - rawEnd;
                    w.at = (int)(target - chunk);
                }
        }

        // Writes the differences from row to end, a group at a time or, where they are all 0, several.
        private static unsafe byte* WriteGroups<G>(short* row, short* end, int* combined, byte* target, ref Writer w) where G : struct, IGroup
        {
            G g = default(G);
            int stride = g.Step == 4 ? 4 : 3 * g.Step, flatGroups = 16 / stride, zero = combined[0], flatLength = 3 * flatGroups * (zero & 63);
            short* lastFlat = Vector256.IsHardwareAccelerated && flatLength <= 57 ? end - 16 : row - 1;
            ulong flatBits = 0;
            if (flatLength <= 57)
                for (int i = 3 * flatGroups; i > 0; i--) flatBits = flatBits << zero | (uint)zero >> 6;
            // a one-bit code for 0 is a 0 bit
            int most = flatLength == 3 * flatGroups ? 57 / flatLength : 1;
            Vector256<short> used = Used(g.Step);
            ulong bits = w.bits;
            int filled = w.count;
            while (row < end)
            {
                short* until = end;
                if (row <= lastFlat)
                {
                    until = row + flatGroups * stride;
                    if ((Vector256.Load(row) & used) == Vector256<short>.Zero)
                    {
                        int n = 1;
                        for (; n < most && until <= lastFlat && (Vector256.Load(until) & used) == Vector256<short>.Zero; n++) until += flatGroups * stride;
                        Emit(flatBits, (uint)(n * flatLength), ref bits, ref filled, ref target);
                        row = until;
                        continue;
                    }
                }
                for (; row < until; row += stride)
                {
                    uint a = (uint)combined[row[g.First]], b = (uint)combined[row[g.Second]], c = (uint)combined[row[g.Third]];
                    Emit(((ulong)(a >> 6) << (int)b | b >> 6) << (int)c | c >> 6, a + b + c & 63, ref bits, ref filled, ref target);
                }
            }
            w.bits = bits;
            w.count = filled;
            return target;
        }

        // Adds up to 57 bits to fewer than 8 and writes the whole bytes.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static unsafe void Emit(ulong value, uint length, ref ulong bits, ref int filled, ref byte* target)
        {
            bits = bits << (int)length | value;
            uint total = (uint)filled + length;
            ulong bytes = bits << -(int)total;
            Unsafe.WriteUnaligned(target, BitConverter.IsLittleEndian ? BinaryPrimitives.ReverseEndianness(bytes) : bytes);
            target += total >> 3;
            filled = (int)(total & 7);
        }

        // Copies bytes with a 0 after each 0xFF until source reaches end; may go 15 bytes past it.
        private static unsafe byte* Stuff(ref byte* source, byte* end, byte* target)
        {
            byte* from = source;
            if (Vector128.IsHardwareAccelerated)
                while (from < end)
                {
                    Vector128<byte> v = Vector128.Load(from);
                    v.Store(target);
                    uint full = Vector128.Equals(v, Vector128<byte>.AllBitsSet).ExtractMostSignificantBits();
                    int n = full == 0 ? 16 : BitOperations.TrailingZeroCount(full) + 1;
                    from += n;
                    target += n;
                    if (full != 0) *target++ = 0;
                }
            for (; from < end; from++)
            {
                *target++ = *from;
                if (*from == 0xFF) *target++ = 0;
            }
            source = from;
            return target;
        }

        private static void LosslessHeaders(ref Writer w, int width, int height, int count, int predictor, ReadOnlySpan<byte> spec)
        {
            w.Word(0xFFD8);
            ReadOnlySpan<byte> app = count == 1 ? JfifMarker : AdobeMarker;
            for (int i = 0; i < app.Length; i++) w.Byte(app[i]);
            ReadOnlySpan<byte> ids = count == 1 ? "\u0001"u8 : "RGB"u8;

            w.Word(0xFFC3);
            w.Word(8 + 3 * count);
            w.Byte(8);
            w.Word(height);
            w.Word(width);
            w.Byte(count);
            for (int i = 0; i < count; i++)
            {
                w.Byte(ids[i]);
                w.Byte(0x11);
                w.Byte(0);
            }

            int n = 0;
            for (int l = 0; l < 16; l++) n += spec[l];
            w.Word(0xFFC4);
            w.Word(19 + n);
            w.Byte(0);
            for (int i = 0; i < 16 + n; i++) w.Byte(spec[i]);

            w.Word(0xFFDA);
            w.Word(6 + 2 * count);
            w.Byte(count);
            for (int i = 0; i < count; i++)
            {
                w.Byte(ids[i]);
                w.Byte(0);
            }
            w.Byte(predictor);
            w.Byte(0);
            w.Byte(0);
        }
    }
}
