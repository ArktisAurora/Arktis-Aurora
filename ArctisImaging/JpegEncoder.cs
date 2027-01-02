using System;
using System.Buffers;
using System.Buffers.Binary;
using System.IO;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Arctis.Imaging
{
    // Baseline JPEG (T.81) written the way libjpeg-turbo writes it: its YCbCr formulas, downsampling and edge padding,
    // islow forward DCT, the Annex K quantisers scaled by quality, standard or two-pass optimal Huffman tables.
    internal static partial class JpegEncoder
    {
        private const int ConstBits = 13, Pass1Bits = 2;

        // one pooled run: quantisers (natural order) for tables 0-1, then code and length per symbol for
        // DC0, AC0, DC1, AC1, then the optimal-table scratch (code sizes, chains, counts per length)
        private const int QuantAt = 0, CodeAt = 2 * 64, SizeAt = CodeAt + 4 * 256, CodeSizeAt = SizeAt + 4 * 256;
        private const int OthersAt = CodeSizeAt + 257, BitsAt = OthersAt + 257, TablesLength = BitsAt + 257;

        // for the baseline encoder, after the shared tables: per quantiser table 8 rows of 16-bit bias, reciprocal and scale,
        // each row twice; then per symbol its code with room for its extra bits, and at LengthShift the length of both
        private const int DividersAt = TablesLength, DividersLength = 3 * 64, EntriesAt = DividersAt + 2 * DividersLength, LengthShift = 27;

        // a Huffman spec per table: 16 counts per length, then up to 256 symbols
        private const int SpecLength = 16 + 256;

        private struct Component
        {
            // blocks an MCU, one MCU row's plane, blocks in the picture, the first block in an MCU
            public int h, v, width, height, planeStart, blocksX, blocksY, firstBlock, table;
        }

        [InlineArray(3)]
        private struct Components
        {
            private Component element;
        }

        private static ReadOnlySpan<byte> Natural => new byte[]
        {
            0, 1, 8, 16, 9, 2, 3, 10, 17, 24, 32, 25, 18, 11, 4, 5, 12, 19, 26, 33, 40, 48, 41, 34, 27, 20, 13, 6, 7, 14, 21, 28,
            35, 42, 49, 56, 57, 50, 43, 36, 29, 22, 15, 23, 30, 37, 44, 51, 58, 59, 52, 45, 38, 31, 39, 46, 53, 60, 61, 54, 47, 55, 62, 63
        };

        // Natural the other way round
        private static ReadOnlySpan<byte> ZigZag => new byte[]
        {
            0, 1, 5, 6, 14, 15, 27, 28, 2, 4, 7, 13, 16, 26, 29, 42, 3, 8, 12, 17, 25, 30, 41, 43, 9, 11, 18, 24, 31, 40, 44, 53,
            10, 19, 23, 32, 39, 45, 52, 54, 20, 22, 33, 38, 46, 51, 55, 60, 21, 34, 37, 47, 50, 56, 59, 61, 35, 36, 48, 49, 57, 58, 62, 63
        };

        // One MCU row at a time: samples into planes, planes into coefficients, coefficients into bits. Optimal tables need
        // every symbol counted first, so with them the whole picture's coefficients are kept.
        internal static unsafe void Encode(ReadOnlySpan<byte> pixels, int width, int height, int pitch, PixelLayout layout, Stream output, in JpegSettings settings)
        {
            bool grey = layout == PixelLayout.R8 || layout == PixelLayout.RG8;
            int count = grey ? 1 : 3;
            int hmax = grey || settings.Subsampling == ChromaSubsampling.S444 ? 1 : 2;
            int vmax = grey || settings.Subsampling != ChromaSubsampling.S420 ? 1 : 2;
            int mcusX = (width + 8 * hmax - 1) / (8 * hmax), mcusY = (height + 8 * vmax - 1) / (8 * vmax);
            Components comps = default;
            int planeBytes = 0, mcuBlocks = 0;
            for (int i = 0; i < count; i++)
            {
                ref Component c = ref comps[i];
                c.h = i == 0 ? hmax : 1;
                c.v = i == 0 ? vmax : 1;
                c.width = mcusX * c.h * 8;
                c.height = c.v * 8;
                c.blocksX = (width * c.h + 8 * hmax - 1) / (8 * hmax);
                c.blocksY = (height * c.v + 8 * vmax - 1) / (8 * vmax);
                c.planeStart = planeBytes;
                c.firstBlock = mcuBlocks;
                c.table = i == 0 ? 0 : 1;
                planeBytes += c.width * c.height;
                mcuBlocks += c.h * c.v;
            }

            int tableCount = grey ? 1 : 2, rowBlocks = mcusX * mcuBlocks, keptBlocks = settings.Optimize ? rowBlocks * mcusY : rowBlocks;
            byte[] planes = ArrayPool<byte>.Shared.Rent(planeBytes + 4 * comps[0].width + 8);
            short[] coefficients = ArrayPool<short>.Shared.Rent(keptBlocks * 64);
            ulong[] masks = ArrayPool<ulong>.Shared.Rent(keptBlocks);
            int[] tables = ArrayPool<int>.Shared.Rent(EntriesAt + 4 * 256);
            byte[] specs = ArrayPool<byte>.Shared.Rent(4 * SpecLength);
            byte[] chunk = ArrayPool<byte>.Shared.Rent(1 << 16);
            long[]? freq = null;
            try
            {
                Quantisers(tables, settings.Quality, tableCount);
                Writer w = new Writer(output, chunk);
                fixed (byte* source = pixels, plane = planes)
                fixed (short* blocks = coefficients)
                fixed (ulong* nonzero = masks)
                {
                    if (settings.Optimize)
                    {
                        for (int row = 0; row < mcusY; row++)
                        {
                            Sample(source, width, height, pitch, layout, ref comps, count, vmax, row, plane, plane + planeBytes);
                            TransformRow(plane, blocks + row * rowBlocks * 64, nonzero + row * rowBlocks, tables, ref comps, count, mcuBlocks, mcusX, row);
                        }
                        freq = ArrayPool<long>.Shared.Rent(4 * 257);
                        Array.Clear(freq, 0, 4 * 257);
                        CountSymbols(blocks, nonzero, ref comps, count, mcusX * mcusY, freq);
                        for (int s = 0; s < 2 * tableCount; s++) Optimal(freq.AsSpan(s * 257, 257), tables, specs.AsSpan(s * SpecLength, SpecLength));
                    }
                    else
                    {
                        for (int s = 0; s < 2 * tableCount; s++) Standard(s, specs.AsSpan(s * SpecLength, SpecLength));
                    }
                    Entries(tables, specs, 2 * tableCount);
                    Headers(ref w, width, height, ref comps, count, tableCount, tables, specs);

                    int* predictions = stackalloc int[3] { 0, 0, 0 };
                    if (settings.Optimize) WriteBlocks(blocks, nonzero, ref comps, count, mcusX * mcusY, tables, predictions, ref w);
                    else for (int row = 0; row < mcusY; row++)
                    {
                        Sample(source, width, height, pitch, layout, ref comps, count, vmax, row, plane, plane + planeBytes);
                        TransformRow(plane, blocks, nonzero, tables, ref comps, count, mcuBlocks, mcusX, row);
                        WriteBlocks(blocks, nonzero, ref comps, count, mcusX, tables, predictions, ref w);
                    }
                }
                w.Pad();
                w.Word(0xFFD9);
                w.Flush();
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(planes);
                ArrayPool<short>.Shared.Return(coefficients);
                ArrayPool<ulong>.Shared.Return(masks);
                ArrayPool<int>.Shared.Return(tables);
                ArrayPool<byte>.Shared.Return(specs);
                ArrayPool<byte>.Shared.Return(chunk);
                if (freq != null) ArrayPool<long>.Shared.Return(freq);
            }
        }

        #region sampling
        // One MCU row's planes: every image row converted, its last pixel repeated to the plane's width, chroma averaged from
        // full-size rows in scratch. Below the picture the last image row fills up a row pair, then the last plane row repeats.
        private static unsafe void Sample(byte* pixels, int width, int height, int pitch, PixelLayout layout, ref Components comps, int count, int vmax, int mcuRow, byte* planes, byte* scratch)
        {
            int fullWidth = comps[0].width, top = mcuRow * 8 * vmax, groups = Math.Min(8, (height - top + vmax - 1) / vmax);
            bool halved = count == 3 && comps[1].width != fullWidth;
            byte* luma = planes, blue = planes + comps[1].planeStart, red = planes + comps[2].planeStart;
            for (int g = 0; g < groups; g++)
            {
                for (int r = 0; r < vmax; r++, luma += fullWidth)
                {
                    byte* source = pixels + (long)Math.Min(top + g * vmax + r, height - 1) * pitch;
                    if (count == 1)
                    {
                        if (layout == PixelLayout.R8) new ReadOnlySpan<byte>(source, width).CopyTo(new Span<byte>(luma, width));
                        else PixelRows.FromGreyAlpha(new ReadOnlySpan<byte>(source, width * 2), new Span<byte>(luma, width), width, true);
                    }
                    else
                    {
                        byte* cb = halved ? scratch + r * fullWidth : blue + g * fullWidth, cr = halved ? cb + 2 * fullWidth : red + g * fullWidth;
                        ConvertRow(source, width, layout == PixelLayout.BGRA8, luma, cb, cr);
                        new Span<byte>(cb + width, fullWidth - width).Fill(cb[width - 1]);
                        new Span<byte>(cr + width, fullWidth - width).Fill(cr[width - 1]);
                    }
                    new Span<byte>(luma + width, fullWidth - width).Fill(luma[width - 1]);
                }
                if (!halved) continue;
                Halve(scratch, scratch + (vmax - 1) * fullWidth, blue + g * comps[1].width, comps[1].width, vmax);
                Halve(scratch + 2 * fullWidth, scratch + (vmax + 1) * fullWidth, red + g * comps[1].width, comps[1].width, vmax);
            }
            for (int i = 0; i < count; i++)
            {
                ref Component c = ref comps[i];
                ReadOnlySpan<byte> last = new ReadOnlySpan<byte>(planes + c.planeStart + (groups * c.v - 1) * c.width, c.width);
                for (int y = groups * c.v; y < c.height; y++) last.CopyTo(new Span<byte>(planes + c.planeStart + y * c.width, c.width));
            }
        }

        // libjpeg's 16.16 RGB to YCbCr. Green's luminance weight does not fit a signed word, so it is split over two.
        private static unsafe void ConvertRow(byte* source, int width, bool bgra, byte* luma, byte* blue, byte* red)
        {
            int x = 0;
            if (Vector256.IsHardwareAccelerated && Avx2.IsSupported)
            {
                Vector256<int> order = Vector256.Create(0, 4, 1, 5, 2, 6, 3, 7);
                for (; x + 32 <= width; x += 32)
                {
                    Convert8(source + x * 4, bgra, out Vector256<int> y0, out Vector256<int> b0, out Vector256<int> r0);
                    Convert8(source + x * 4 + 32, bgra, out Vector256<int> y1, out Vector256<int> b1, out Vector256<int> r1);
                    Convert8(source + x * 4 + 64, bgra, out Vector256<int> y2, out Vector256<int> b2, out Vector256<int> r2);
                    Convert8(source + x * 4 + 96, bgra, out Vector256<int> y3, out Vector256<int> b3, out Vector256<int> r3);
                    Avx2.PermuteVar8x32(Avx2.PackUnsignedSaturate(Avx2.PackSignedSaturate(y0, y1), Avx2.PackSignedSaturate(y2, y3)).AsInt32(), order).AsByte().Store(luma + x);
                    Avx2.PermuteVar8x32(Avx2.PackUnsignedSaturate(Avx2.PackSignedSaturate(b0, b1), Avx2.PackSignedSaturate(b2, b3)).AsInt32(), order).AsByte().Store(blue + x);
                    Avx2.PermuteVar8x32(Avx2.PackUnsignedSaturate(Avx2.PackSignedSaturate(r0, r1), Avx2.PackSignedSaturate(r2, r3)).AsInt32(), order).AsByte().Store(red + x);
                }
            }
            int first = bgra ? 2 : 0;
            for (byte* p = source + x * 4; x < width; x++, p += 4)
            {
                int R = p[first], G = p[1], B = p[2 - first];
                luma[x] = (byte)((19595 * R + 38470 * G + 7471 * B + 32768) >> 16);
                blue[x] = (byte)((-11059 * R - 21709 * G + 32768 * B + 8421375) >> 16);
                red[x] = (byte)((32768 * R - 27439 * G - 5329 * B + 8421375) >> 16);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static unsafe void Convert8(byte* source, bool bgra, out Vector256<int> luma, out Vector256<int> blue, out Vector256<int> red)
        {
            // per pixel the first or third byte and the green one, as two words
            Vector256<byte> pixels = Vector256.Load(source);
            Vector256<short> firstGreen = Avx2.Shuffle(pixels, Vector256.Create(0x80018000u, 0x80058004u, 0x80098008u, 0x800D800Cu, 0x80018000u, 0x80058004u, 0x80098008u, 0x800D800Cu).AsByte()).AsInt16();
            Vector256<short> thirdGreen = Avx2.Shuffle(pixels, Vector256.Create(0x80018002u, 0x80058006u, 0x8009800Au, 0x800D800Eu, 0x80018002u, 0x80058006u, 0x8009800Au, 0x800D800Eu).AsByte()).AsInt16();
            Vector256<short> redGreen = bgra ? thirdGreen : firstGreen, blueGreen = bgra ? firstGreen : thirdGreen;
            Vector256<int> half = Vector256.Create(8421375);
            luma = Avx2.MultiplyAddAdjacent(redGreen, Vector256.Create(19235 << 16 | 19595).AsInt16()) + Avx2.MultiplyAddAdjacent(blueGreen, Vector256.Create(19235 << 16 | 7471).AsInt16()) + Vector256.Create(32768) >>> 16;
            blue = Avx2.MultiplyAddAdjacent(redGreen, Vector256.Create(-21709 << 16 | -11059 & 0xFFFF).AsInt16()) + (blueGreen.AsInt32() << 16 >>> 1) + half >>> 16;
            red = Avx2.MultiplyAddAdjacent(blueGreen, Vector256.Create(-27439 << 16 | -5329 & 0xFFFF).AsInt16()) + (redGreen.AsInt32() << 16 >>> 1) + half >>> 16;
        }

        // libjpeg's h2v1 (bias 0, 1, ...) and h2v2 (bias 1, 2, ...) averages, over one row or two.
        private static unsafe void Halve(byte* top, byte* below, byte* target, int width, int rows)
        {
            int x = 0, bias = rows == 1 ? 0 : 1, flip = rows == 1 ? 1 : 3;
            if (Vector256.IsHardwareAccelerated)
            {
                Vector256<ushort> biases = Vector256.Create((uint)((bias ^ flip) << 16 | bias)).AsUInt16();
                for (; x + 32 <= width; x += 32)
                {
                    Vector256<ushort> a = Pairs(top + 2 * x), b = Pairs(top + 2 * x + 32);
                    if (rows == 2)
                    {
                        a += Pairs(below + 2 * x);
                        b += Pairs(below + 2 * x + 32);
                    }
                    Vector256.Narrow(a + biases >> rows, b + biases >> rows).Store(target + x);
                }
            }
            for (; x < width; x++, bias ^= flip)
            {
                int sum = top[2 * x] + top[2 * x + 1];
                if (rows == 2) sum += below[2 * x] + below[2 * x + 1];
                target[x] = (byte)((sum + bias) >> rows);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static unsafe Vector256<ushort> Pairs(byte* row)
        {
            Vector256<ushort> v = Vector256.Load(row).AsUInt16();
            return (v & Vector256.Create((ushort)255)) + (v >> 8);
        }
        #endregion

        #region transform
        private static void Quantisers(int[] tables, int quality, int tableCount)
        {
            int scale = quality < 50 ? 5000 / quality : 200 - quality * 2;
            ReadOnlySpan<byte> basic = BasicQuantisers;
            for (int i = 0; i < tableCount * 64; i++) tables[QuantAt + i] = Math.Clamp((basic[i] * scale + 50) / 100, 1, 255);

            // libjpeg-turbo's reciprocals: (x + bias) * reciprocal >> 16, then * scale >> 16, rounds x / 8q to nearest
            Span<ushort> dividers = MemoryMarshal.Cast<int, ushort>(tables.AsSpan(DividersAt, 2 * DividersLength));
            for (int i = 0; i < tableCount * 64; i++)
            {
                int d = tables[QuantAt + i] << 3, shift = 16 + BitOperations.Log2((uint)d), bias = d >> 1;
                int reciprocal = (1 << shift) / d, rest = (1 << shift) % d;
                if (rest == 0)
                {
                    reciprocal >>= 1;
                    shift--;
                }
                else if (rest <= bias) bias++;
                else reciprocal++;
                int at = (i >> 6) * 2 * DividersLength + (i & 63) + (i & 56);
                for (int lane = 0; lane < 16; lane += 8)
                {
                    dividers[at + lane] = (ushort)bias;
                    dividers[at + lane + 128] = (ushort)reciprocal;
                    dividers[at + lane + 256] = (ushort)(1 << (32 - shift));
                }
            }
        }

        // One MCU row's blocks in MCU order, quantised: the nonzero coefficients in zig-zag order, and a bit for each. Blocks
        // past a component's edge are libjpeg's dummies: no AC, and the DC of the block before them.
        private static unsafe void TransformRow(byte* planes, short* blocks, ulong* masks, int[] tables, ref Components comps, int count, int mcuBlocks, int mcusX, int mcuRow)
        {
            Span<int> ws = stackalloc int[64];
            short* natural = stackalloc short[2 * 64];
            for (int i = 0; i < count; i++)
            {
                ref Component c = ref comps[i];
                ReadOnlySpan<int> quant = tables.AsSpan(QuantAt + c.table * 64, 64);
                for (int by = 0; by < c.v; by++)
                {
                    int first = c.firstBlock + by * c.h, blocksX = mcuRow * c.v + by < c.blocksY ? c.blocksX : 0, bx = 0;
                    byte* plane = planes + c.planeStart + by * 8 * c.width;
                    if (Vector256.IsHardwareAccelerated && Avx2.IsSupported)
                        fixed (int* dividers = tables)
                            for (; bx < blocksX; bx += 2)
                            {
                                TransformPair(plane + bx * 8, c.width, (ushort*)(dividers + DividersAt + c.table * DividersLength), natural, out ulong left, out ulong right);
                                int k = bx / c.h * mcuBlocks + first + bx % c.h, next = (bx + 1) / c.h * mcuBlocks + first + (bx + 1) % c.h;
                                masks[k] = Order(natural, left, blocks + k * 64);
                                if (bx + 1 < blocksX) masks[next] = Order(natural + 8, right, blocks + next * 64);
                            }
                    for (; bx < blocksX; bx++)
                    {
                        Fdct(new ReadOnlySpan<byte>(plane + bx * 8, 7 * c.width + 8), c.width, ws);
                        ulong nonzero = Quantise(ws, quant, natural);
                        int k = bx / c.h * mcuBlocks + first + bx % c.h;
                        masks[k] = Order(natural, nonzero, blocks + k * 64);
                    }
                    for (bx = blocksX; bx < mcusX * c.h; bx++)
                    {
                        int k = bx / c.h * mcuBlocks + first + bx % c.h;
                        masks[k] = 0;
                        blocks[k * 64] = blocks[(k - 1) * 64];
                    }
                }
            }
        }

        // Stores a block's nonzero coefficients, and its DC, at their zig-zag places; rows of natural are 16 apart.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static unsafe ulong Order(short* natural, ulong nonzero, short* block)
        {
            ref byte zigzag = ref MemoryMarshal.GetReference(ZigZag);
            ulong mask = 0;
            block[0] = natural[0];
            for (; nonzero != 0; nonzero &= nonzero - 1)
            {
                int n = BitOperations.TrailingZeroCount(nonzero), z = Unsafe.Add(ref zigzag, n);
                block[z] = natural[n + (n & 56)];
                mask |= 1UL << z;
            }
            return mask;
        }

        // Fdct and Quantise for two blocks side by side, one in each 128-bit lane, in 16 bits as libjpeg-turbo does it.
        private static unsafe void TransformPair(byte* samples, int stride, ushort* dividers, short* natural, out ulong left, out ulong right)
        {
            Vector256<short> centre = Vector256.Create((short)128);
            Vector256<short> r0 = Avx2.ConvertToVector256Int16(samples) - centre, r1 = Avx2.ConvertToVector256Int16(samples + stride) - centre;
            Vector256<short> r2 = Avx2.ConvertToVector256Int16(samples + 2 * stride) - centre, r3 = Avx2.ConvertToVector256Int16(samples + 3 * stride) - centre;
            samples += 4 * stride;
            Vector256<short> r4 = Avx2.ConvertToVector256Int16(samples) - centre, r5 = Avx2.ConvertToVector256Int16(samples + stride) - centre;
            Vector256<short> r6 = Avx2.ConvertToVector256Int16(samples + 2 * stride) - centre, r7 = Avx2.ConvertToVector256Int16(samples + 3 * stride) - centre;
            for (int pass = 0; pass < 2; pass++)
            {
                // the lines a pass runs over become the lanes
                Vector256<int> a0 = Avx2.UnpackLow(r0, r1).AsInt32(), a1 = Avx2.UnpackHigh(r0, r1).AsInt32(), a2 = Avx2.UnpackLow(r2, r3).AsInt32(), a3 = Avx2.UnpackHigh(r2, r3).AsInt32();
                Vector256<int> a4 = Avx2.UnpackLow(r4, r5).AsInt32(), a5 = Avx2.UnpackHigh(r4, r5).AsInt32(), a6 = Avx2.UnpackLow(r6, r7).AsInt32(), a7 = Avx2.UnpackHigh(r6, r7).AsInt32();
                Vector256<long> b0 = Avx2.UnpackLow(a0, a2).AsInt64(), b1 = Avx2.UnpackHigh(a0, a2).AsInt64(), b2 = Avx2.UnpackLow(a1, a3).AsInt64(), b3 = Avx2.UnpackHigh(a1, a3).AsInt64();
                Vector256<long> b4 = Avx2.UnpackLow(a4, a6).AsInt64(), b5 = Avx2.UnpackHigh(a4, a6).AsInt64(), b6 = Avx2.UnpackLow(a5, a7).AsInt64(), b7 = Avx2.UnpackHigh(a5, a7).AsInt64();
                r0 = Avx2.UnpackLow(b0, b4).AsInt16();
                r1 = Avx2.UnpackHigh(b0, b4).AsInt16();
                r2 = Avx2.UnpackLow(b1, b5).AsInt16();
                r3 = Avx2.UnpackHigh(b1, b5).AsInt16();
                r4 = Avx2.UnpackLow(b2, b6).AsInt16();
                r5 = Avx2.UnpackHigh(b2, b6).AsInt16();
                r6 = Avx2.UnpackLow(b3, b7).AsInt16();
                r7 = Avx2.UnpackHigh(b3, b7).AsInt16();

                Vector256<short> tmp0 = r0 + r7, tmp7 = r0 - r7, tmp1 = r1 + r6, tmp6 = r1 - r6, tmp2 = r2 + r5, tmp5 = r2 - r5, tmp3 = r3 + r4, tmp4 = r3 - r4;
                Vector256<short> tmp10 = tmp0 + tmp3, tmp13 = tmp0 - tmp3, tmp11 = tmp1 + tmp2, tmp12 = tmp1 - tmp2;
                if (pass == 0)
                {
                    r0 = tmp10 + tmp11 << Pass1Bits;
                    r4 = tmp10 - tmp11 << Pass1Bits;
                }
                else
                {
                    r0 = tmp10 + tmp11 + Vector256.Create((short)2) >> Pass1Bits;
                    r4 = tmp10 - tmp11 + Vector256.Create((short)2) >> Pass1Bits;
                }

                // Fdct's sums of products, gathered by their two inputs
                int shift = pass == 0 ? ConstBits - Pass1Bits : ConstBits + Pass1Bits;
                Vector256<int> round = Vector256.Create(1 << (shift - 1)), zero = Vector256<int>.Zero;
                Vector128<int> by = Vector128.CreateScalar(shift);
                r2 = Rotate(tmp12, tmp13, 4433, 10703, round, round, by);
                r6 = Rotate(tmp12, tmp13, -10704, 4433, round, round, by);
                Vector256<short> z3 = tmp4 + tmp6, z4 = tmp5 + tmp7;
                Vector256<short> zLow = Avx2.UnpackLow(z3, z4), zHigh = Avx2.UnpackHigh(z3, z4);
                Vector256<int> z3Low = Products(zLow, -6436, 9633) + round, z3High = Products(zHigh, -6436, 9633) + round;
                Vector256<int> z4Low = Products(zLow, 9633, 6437) + round, z4High = Products(zHigh, 9633, 6437) + round;
                r7 = Rotate(tmp4, tmp7, -4927, -7373, z3Low, z3High, by);
                r1 = Rotate(tmp4, tmp7, -7373, 4926, z4Low, z4High, by);
                r5 = Rotate(tmp5, tmp6, -4176, -20995, z4Low, z4High, by);
                r3 = Rotate(tmp5, tmp6, -20995, 4177, z3Low, z3High, by);
            }

            Vector256<byte> n0 = Divide(r0, r1, dividers, natural), n1 = Divide(r2, r3, dividers + 32, natural + 32);
            Vector256<byte> n2 = Divide(r4, r5, dividers + 64, natural + 64), n3 = Divide(r6, r7, dividers + 96, natural + 96);
            uint m0 = ~n0.ExtractMostSignificantBits(), m1 = ~n1.ExtractMostSignificantBits(), m2 = ~n2.ExtractMostSignificantBits(), m3 = ~n3.ExtractMostSignificantBits();
            left = m0 & 0xFFFF | m1 << 16 | (ulong)(m2 & 0xFFFF | m3 << 16) << 32;
            right = m0 >> 16 | m1 & 0xFFFF0000 | (ulong)(m2 >> 16 | m3 & 0xFFFF0000) << 32;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector256<int> Products(Vector256<short> pairs, int first, int second) => Avx2.MultiplyAddAdjacent(pairs, Vector256.Create(second << 16 | first & 0xFFFF).AsInt16());

        // (a * first + b * second + low or high) >> by
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector256<short> Rotate(Vector256<short> a, Vector256<short> b, int first, int second, Vector256<int> low, Vector256<int> high, Vector128<int> by) =>
            Avx2.PackSignedSaturate(Avx2.ShiftRightArithmetic(Products(Avx2.UnpackLow(a, b), first, second) + low, by), Avx2.ShiftRightArithmetic(Products(Avx2.UnpackHigh(a, b), first, second) + high, by));

        // Quantises two rows of both blocks and stores them; gives a byte for each coefficient, all ones where it is 0.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static unsafe Vector256<byte> Divide(Vector256<short> r0, Vector256<short> r1, ushort* dividers, short* natural)
        {
            Vector256<ushort> a = Avx2.MultiplyHigh(Avx2.MultiplyHigh(Avx2.Abs(r0) + Vector256.Load(dividers), Vector256.Load(dividers + 128)), Vector256.Load(dividers + 256));
            Vector256<ushort> b = Avx2.MultiplyHigh(Avx2.MultiplyHigh(Avx2.Abs(r1) + Vector256.Load(dividers + 16), Vector256.Load(dividers + 144)), Vector256.Load(dividers + 272));
            Avx2.Sign(a.AsInt16(), r0).Store(natural);
            Avx2.Sign(b.AsInt16(), r1).Store(natural + 16);
            return Avx2.PackSignedSaturate(Vector256.Equals(a, Vector256<ushort>.Zero).AsInt16(), Vector256.Equals(b, Vector256<ushort>.Zero).AsInt16()).AsByte();
        }

        // libjpeg's jfdctint (islow): output scaled up by 8.
        private static void Fdct(ReadOnlySpan<byte> samples, int stride, Span<int> ws)
        {
            for (int row = 0; row < 8; row++)
            {
                ReadOnlySpan<byte> s = samples.Slice(row * stride, 8);
                Span<int> d = ws.Slice(row * 8, 8);
                int tmp0 = s[0] + s[7] - 256, tmp7 = s[0] - s[7];
                int tmp1 = s[1] + s[6] - 256, tmp6 = s[1] - s[6];
                int tmp2 = s[2] + s[5] - 256, tmp5 = s[2] - s[5];
                int tmp3 = s[3] + s[4] - 256, tmp4 = s[3] - s[4];
                int tmp10 = tmp0 + tmp3, tmp13 = tmp0 - tmp3, tmp11 = tmp1 + tmp2, tmp12 = tmp1 - tmp2;
                d[0] = (tmp10 + tmp11) << Pass1Bits;
                d[4] = (tmp10 - tmp11) << Pass1Bits;
                int z1 = (tmp12 + tmp13) * 4433;
                d[2] = Descale(z1 + tmp13 * 6270, ConstBits - Pass1Bits);
                d[6] = Descale(z1 - tmp12 * 15137, ConstBits - Pass1Bits);
                Odd(tmp4, tmp5, tmp6, tmp7, out d[1], out d[3], out d[5], out d[7], ConstBits - Pass1Bits);
            }
            for (int col = 0; col < 8; col++)
            {
                int tmp0 = ws[col] + ws[56 + col], tmp7 = ws[col] - ws[56 + col];
                int tmp1 = ws[8 + col] + ws[48 + col], tmp6 = ws[8 + col] - ws[48 + col];
                int tmp2 = ws[16 + col] + ws[40 + col], tmp5 = ws[16 + col] - ws[40 + col];
                int tmp3 = ws[24 + col] + ws[32 + col], tmp4 = ws[24 + col] - ws[32 + col];
                int tmp10 = tmp0 + tmp3, tmp13 = tmp0 - tmp3, tmp11 = tmp1 + tmp2, tmp12 = tmp1 - tmp2;
                ws[col] = Descale(tmp10 + tmp11, Pass1Bits);
                ws[32 + col] = Descale(tmp10 - tmp11, Pass1Bits);
                int z1 = (tmp12 + tmp13) * 4433;
                ws[16 + col] = Descale(z1 + tmp13 * 6270, ConstBits + Pass1Bits);
                ws[48 + col] = Descale(z1 - tmp12 * 15137, ConstBits + Pass1Bits);
                Odd(tmp4, tmp5, tmp6, tmp7, out ws[8 + col], out ws[24 + col], out ws[40 + col], out ws[56 + col], ConstBits + Pass1Bits);
            }
        }

        private static void Odd(int tmp4, int tmp5, int tmp6, int tmp7, out int d1, out int d3, out int d5, out int d7, int shift)
        {
            int z1 = tmp4 + tmp7, z2 = tmp5 + tmp6, z3 = tmp4 + tmp6, z4 = tmp5 + tmp7;
            int z5 = (z3 + z4) * 9633;
            tmp4 *= 2446;
            tmp5 *= 16819;
            tmp6 *= 25172;
            tmp7 *= 12299;
            z1 *= -7373;
            z2 *= -20995;
            z3 = z3 * -16069 + z5;
            z4 = z4 * -3196 + z5;
            d7 = Descale(tmp4 + z1 + z3, shift);
            d5 = Descale(tmp5 + z2 + z4, shift);
            d3 = Descale(tmp6 + z2 + z3, shift);
            d1 = Descale(tmp7 + z1 + z4, shift);
        }

        private static int Descale(int x, int n) => (x + (1 << (n - 1))) >> n;

        // Rounds |x| / 8q to nearest, half away from zero, into rows 16 apart; gives a bit for each one that is not 0.
        private static unsafe ulong Quantise(ReadOnlySpan<int> ws, ReadOnlySpan<int> quant, short* natural)
        {
            ulong nonzero = 0;
            for (int n = 0; n < 64; n++)
            {
                int d = quant[n] << 3, x = ws[n], q = (Math.Abs(x) + (d >> 1)) / d;
                natural[n + (n & 56)] = (short)(x < 0 ? -q : q);
                if (q != 0) nonzero |= 1UL << n;
            }
            return nonzero;
        }
        #endregion

        #region entropy coding
        // Counts the symbols WriteBlocks will write.
        private static unsafe void CountSymbols(short* blocks, ulong* masks, ref Components comps, int count, int mcus, long[] freq)
        {
            int* predictions = stackalloc int[3] { 0, 0, 0 };
            for (; mcus > 0; mcus--)
                for (int i = 0; i < count; i++)
                {
                    ref Component c = ref comps[i];
                    Span<long> dc = freq.AsSpan(2 * c.table * 257, 257), ac = freq.AsSpan((2 * c.table + 1) * 257, 257);
                    for (int b = c.h * c.v; b > 0; b--, blocks += 64)
                    {
                        dc[Length(blocks[0] - predictions[i])]++;
                        predictions[i] = blocks[0];
                        int last = 0;
                        for (ulong rest = *masks++ & ~1UL; rest != 0; rest &= rest - 1)
                        {
                            int z = BitOperations.TrailingZeroCount(rest), run = z - last - 1;
                            last = z;
                            ac[0xF0] += run >> 4;
                            ac[(run & 15) << 4 | Length(blocks[z])]++;
                        }
                        if (last != 63) ac[0]++;
                    }
                }
        }

        // Per symbol its code moved up past its extra bits, and the length of both.
        private static void Entries(int[] tables, byte[] specs, int tableCount)
        {
            for (int s = 0; s < tableCount; s++)
            {
                Span<int> code = tables.AsSpan(CodeAt + s * 256, 256), size = tables.AsSpan(SizeAt + s * 256, 256), entries = tables.AsSpan(EntriesAt + s * 256, 256);
                Codes(specs.AsSpan(s * SpecLength, SpecLength), code, size);
                for (int symbol = 0; symbol < 256; symbol++) entries[symbol] = code[symbol] << (symbol & 15) | (size[symbol] + (symbol & 15)) << LengthShift;
            }
        }

        // Writes blocks in order: a symbol is its code, then the low bits of the value, one less when it is negative.
        private static unsafe void WriteBlocks(short* blocks, ulong* masks, ref Components comps, int count, int mcus, int[] tables, int* predictions, ref Writer w)
        {
            const int BlockBytes = 2 * 8 * 64;
            ulong bits = w.bits;
            int filled = w.count, at = w.at;
            fixed (byte* chunk = w.chunk)
            fixed (int* entries = &tables[EntriesAt])
            {
                for (; mcus > 0; mcus--)
                    for (int i = 0; i < count; i++)
                    {
                        ref Component c = ref comps[i];
                        uint* dc = (uint*)entries + 2 * c.table * 256, ac = dc + 256;
                        for (int b = c.h * c.v; b > 0; b--, blocks += 64)
                        {
                            if (at + BlockBytes > w.chunk.Length)
                            {
                                w.at = at;
                                w.Flush();
                                at = 0;
                            }
                            int v = blocks[0] - predictions[i], negative = v >> 31, size = 32 - BitOperations.LeadingZeroCount((uint)((v ^ negative) - negative));
                            predictions[i] = blocks[0];
                            uint e = dc[size];
                            Put(e & (1 << LengthShift) - 1 | (uint)(v + negative & (1 << size) - 1), (int)(e >> LengthShift), ref bits, ref filled, chunk, ref at);
                            int last = 0;
                            for (ulong rest = *masks++ & ~1UL; rest != 0; rest &= rest - 1)
                            {
                                int z = BitOperations.TrailingZeroCount(rest), run = z - last - 1;
                                last = z;
                                for (; run > 15; run -= 16) Put(ac[0xF0] & (1 << LengthShift) - 1, (int)(ac[0xF0] >> LengthShift), ref bits, ref filled, chunk, ref at);
                                v = blocks[z];
                                negative = v >> 31;
                                size = 32 - BitOperations.LeadingZeroCount((uint)((v ^ negative) - negative));
                                e = ac[run << 4 | size];
                                Put(e & (1 << LengthShift) - 1 | (uint)(v + negative & (1 << size) - 1), (int)(e >> LengthShift), ref bits, ref filled, chunk, ref at);
                            }
                            if (last != 63) Put(ac[0] & (1 << LengthShift) - 1, (int)(ac[0] >> LengthShift), ref bits, ref filled, chunk, ref at);
                        }
                    }
            }
            w.at = at;
            w.bits = bits;
            w.count = filled;
            w.Put(0, 0);
        }

        // Adds up to 32 bits to fewer than 32, and writes 4 bytes once there are as many.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static unsafe void Put(uint value, int length, ref ulong bits, ref int filled, byte* chunk, ref int at)
        {
            bits = bits << length | value;
            filled += length;
            if (filled < 32) return;
            filled -= 32;
            uint four = (uint)(bits >> filled);
            if ((~four - 0x01010101u & four & 0x80808080u) != 0)
            {
                at += PutStuffed(four, chunk + at);
                return;
            }
            Unsafe.WriteUnaligned(chunk + at, BitConverter.IsLittleEndian ? BinaryPrimitives.ReverseEndianness(four) : four);
            at += 4;
        }

        // Four bytes, a 0 after each 0xFF.
        private static unsafe int PutStuffed(uint four, byte* target)
        {
            int n = 0;
            for (int shift = 24; shift >= 0; shift -= 8)
            {
                byte b = (byte)(four >> shift);
                target[n++] = b;
                if (b == 0xFF) target[n++] = 0;
            }
            return n;
        }

        private static int Length(int v) => v == 0 ? 0 : 32 - BitOperations.LeadingZeroCount((uint)Math.Abs(v));

        private static void Standard(int s, Span<byte> spec)
        {
            ReadOnlySpan<byte> counts = s switch { 0 => DcLuminanceCounts, 1 => AcLuminanceCounts, 2 => DcChrominanceCounts, _ => AcChrominanceCounts };
            ReadOnlySpan<byte> values = (s & 1) == 0 ? DcValues : s == 1 ? AcLuminanceValues : AcChrominanceValues;
            counts.CopyTo(spec);
            values.CopyTo(spec.Slice(16));
        }

        // libjpeg's jpeg_gen_optimal_table (T.81 K.2), with a pseudo-symbol 256 so no code is all ones.
        private static void Optimal(Span<long> freq, int[] tables, Span<byte> spec)
        {
            Span<int> codeSize = tables.AsSpan(CodeSizeAt, 257), others = tables.AsSpan(OthersAt, 257), bits = tables.AsSpan(BitsAt, 257);
            codeSize.Clear();
            others.Fill(-1);
            freq[256] = 1;
            // the symbols still to merge, in order; the later of two equal counts is the smaller
            Span<int> live = bits;
            int left = 0;
            for (int i = 0; i <= 256; i++)
                if (freq[i] != 0) live[left++] = i;
            while (true)
            {
                int c1 = -1, c2 = -1, second = 0, first = 0;
                long v1 = 1000000000L, v2 = v1;
                for (int i = 0; i < left; i++)
                {
                    long f = freq[live[i]];
                    if (f <= v1)
                    {
                        (v2, c2, second) = (v1, c1, first);
                        (v1, c1, first) = (f, live[i], i);
                    }
                    else if (f <= v2) (v2, c2, second) = (f, live[i], i);
                }
                if (c2 < 0) break;
                freq[c1] += freq[c2];
                left--;
                live.Slice(second + 1, left - second).CopyTo(live.Slice(second));
                codeSize[c1]++;
                while (others[c1] >= 0)
                {
                    c1 = others[c1];
                    codeSize[c1]++;
                }
                others[c1] = c2;
                codeSize[c2]++;
                while (others[c2] >= 0)
                {
                    c2 = others[c2];
                    codeSize[c2]++;
                }
            }

            bits.Clear();
            int symbols = 0;
            for (int i = 0; i <= 256; i++)
            {
                if (codeSize[i] == 0) continue;
                bits[codeSize[i]]++;
                if (i < 256) symbols++;
            }
            // lengths past 16 move up the tree in pairs
            for (int i = 256; i > 16; i--)
                while (bits[i] > 0)
                {
                    int j = i - 2;
                    while (bits[j] == 0) j--;
                    bits[i] -= 2;
                    bits[i - 1]++;
                    bits[j + 1] += 2;
                    bits[j]--;
                }
            int longest = 16;
            while (bits[longest] == 0) longest--;
            bits[longest]--;
            for (int l = 1; l <= 16; l++) spec[l - 1] = (byte)bits[l];
            int p = 16;
            for (int l = 1; p < 16 + symbols; l++)
                for (int j = 0; j < 256; j++)
                    if (codeSize[j] == l) spec[p++] = (byte)j;
        }

        // Canonical codes from a spec's counts per length.
        private static void Codes(ReadOnlySpan<byte> spec, Span<int> code, Span<int> size)
        {
            int next = 0, p = 16;
            for (int l = 1; l <= 16; l++, next <<= 1)
                for (int n = spec[l - 1]; n > 0; n--, p++)
                {
                    code[spec[p]] = next++;
                    size[spec[p]] = l;
                }
        }

        private static void Headers(ref Writer w, int width, int height, ref Components comps, int count, int tableCount, int[] tables, byte[] specs)
        {
            w.Word(0xFFD8);
            ReadOnlySpan<byte> jfif = new byte[] { 0xFF, 0xE0, 0, 16, (byte)'J', (byte)'F', (byte)'I', (byte)'F', 0, 1, 1, 0, 0, 1, 0, 1, 0, 0 };
            for (int i = 0; i < jfif.Length; i++) w.Byte(jfif[i]);

            ReadOnlySpan<byte> natural = Natural;
            for (int t = 0; t < tableCount; t++)
            {
                w.Word(0xFFDB);
                w.Word(67);
                w.Byte(t);
                for (int z = 0; z < 64; z++) w.Byte(tables[QuantAt + t * 64 + natural[z]]);
            }

            w.Word(0xFFC0);
            w.Word(8 + 3 * count);
            w.Byte(8);
            w.Word(height);
            w.Word(width);
            w.Byte(count);
            for (int i = 0; i < count; i++)
            {
                w.Byte(i + 1);
                w.Byte(comps[i].h << 4 | comps[i].v);
                w.Byte(comps[i].table);
            }

            for (int s = 0; s < 2 * tableCount; s++)
            {
                ReadOnlySpan<byte> spec = specs.AsSpan(s * SpecLength, SpecLength);
                int n = 0;
                for (int l = 0; l < 16; l++) n += spec[l];
                w.Word(0xFFC4);
                w.Word(19 + n);
                w.Byte((s & 1) << 4 | s >> 1);
                for (int i = 0; i < 16 + n; i++) w.Byte(spec[i]);
            }

            w.Word(0xFFDA);
            w.Word(6 + 2 * count);
            w.Byte(count);
            for (int i = 0; i < count; i++)
            {
                w.Byte(i + 1);
                w.Byte(comps[i].table << 4 | comps[i].table);
            }
            w.Byte(0);
            w.Byte(63);
            w.Byte(0);
        }

        // Bytes through a pooled chunk to the stream; entropy bits MSB first, a 0xFF followed by a stuffed 0x00.
        private ref struct Writer
        {
            private readonly Stream output;
            public readonly byte[] chunk;
            public int at, count;
            public ulong bits;

            public Writer(Stream output, byte[] chunk)
            {
                this.output = output;
                this.chunk = chunk;
            }

            public void Byte(int b)
            {
                chunk[at++] = (byte)b;
                if (at == chunk.Length) Flush();
            }

            public void Word(int w)
            {
                Byte(w >> 8);
                Byte(w);
            }

            public void Put(int code, int size)
            {
                bits = bits << size | (uint)code;
                count += size;
                while (count >= 8)
                {
                    count -= 8;
                    int b = (int)(bits >> count) & 0xFF;
                    Byte(b);
                    if (b == 0xFF) Byte(0);
                }
            }

            // Fills the last byte with one bits.
            public void Pad()
            {
                if ((count & 7) != 0) Put((1 << (8 - count)) - 1, 8 - count);
            }

            public void Flush()
            {
                output.Write(chunk, 0, at);
                at = 0;
            }
        }
        #endregion

        #region standard tables
        // T.81 Annex K: luminance then chrominance quantisers in natural order, and the four Huffman specs
        private static ReadOnlySpan<byte> BasicQuantisers => new byte[]
        {
            16, 11, 10, 16, 24, 40, 51, 61, 12, 12, 14, 19, 26, 58, 60, 55, 14, 13, 16, 24, 40, 57, 69, 56, 14, 17, 22, 29, 51, 87, 80, 62,
            18, 22, 37, 56, 68, 109, 103, 77, 24, 35, 55, 64, 81, 104, 113, 92, 49, 64, 78, 87, 103, 121, 120, 101, 72, 92, 95, 98, 112, 100, 103, 99,
            17, 18, 24, 47, 99, 99, 99, 99, 18, 21, 26, 66, 99, 99, 99, 99, 24, 26, 56, 99, 99, 99, 99, 99, 47, 66, 99, 99, 99, 99, 99, 99,
            99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99
        };

        private static ReadOnlySpan<byte> DcLuminanceCounts => new byte[] { 0, 1, 5, 1, 1, 1, 1, 1, 1, 0, 0, 0, 0, 0, 0, 0 };
        private static ReadOnlySpan<byte> DcChrominanceCounts => new byte[] { 0, 3, 1, 1, 1, 1, 1, 1, 1, 1, 1, 0, 0, 0, 0, 0 };
        private static ReadOnlySpan<byte> DcValues => new byte[] { 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11 };
        private static ReadOnlySpan<byte> AcLuminanceCounts => new byte[] { 0, 2, 1, 3, 3, 2, 4, 3, 5, 5, 4, 4, 0, 0, 1, 0x7D };
        private static ReadOnlySpan<byte> AcChrominanceCounts => new byte[] { 0, 2, 1, 2, 4, 4, 3, 4, 7, 5, 4, 4, 0, 1, 2, 0x77 };

        private static ReadOnlySpan<byte> AcLuminanceValues => new byte[]
        {
            0x01, 0x02, 0x03, 0x00, 0x04, 0x11, 0x05, 0x12, 0x21, 0x31, 0x41, 0x06, 0x13, 0x51, 0x61, 0x07,
            0x22, 0x71, 0x14, 0x32, 0x81, 0x91, 0xA1, 0x08, 0x23, 0x42, 0xB1, 0xC1, 0x15, 0x52, 0xD1, 0xF0,
            0x24, 0x33, 0x62, 0x72, 0x82, 0x09, 0x0A, 0x16, 0x17, 0x18, 0x19, 0x1A, 0x25, 0x26, 0x27, 0x28,
            0x29, 0x2A, 0x34, 0x35, 0x36, 0x37, 0x38, 0x39, 0x3A, 0x43, 0x44, 0x45, 0x46, 0x47, 0x48, 0x49,
            0x4A, 0x53, 0x54, 0x55, 0x56, 0x57, 0x58, 0x59, 0x5A, 0x63, 0x64, 0x65, 0x66, 0x67, 0x68, 0x69,
            0x6A, 0x73, 0x74, 0x75, 0x76, 0x77, 0x78, 0x79, 0x7A, 0x83, 0x84, 0x85, 0x86, 0x87, 0x88, 0x89,
            0x8A, 0x92, 0x93, 0x94, 0x95, 0x96, 0x97, 0x98, 0x99, 0x9A, 0xA2, 0xA3, 0xA4, 0xA5, 0xA6, 0xA7,
            0xA8, 0xA9, 0xAA, 0xB2, 0xB3, 0xB4, 0xB5, 0xB6, 0xB7, 0xB8, 0xB9, 0xBA, 0xC2, 0xC3, 0xC4, 0xC5,
            0xC6, 0xC7, 0xC8, 0xC9, 0xCA, 0xD2, 0xD3, 0xD4, 0xD5, 0xD6, 0xD7, 0xD8, 0xD9, 0xDA, 0xE1, 0xE2,
            0xE3, 0xE4, 0xE5, 0xE6, 0xE7, 0xE8, 0xE9, 0xEA, 0xF1, 0xF2, 0xF3, 0xF4, 0xF5, 0xF6, 0xF7, 0xF8,
            0xF9, 0xFA
        };

        private static ReadOnlySpan<byte> AcChrominanceValues => new byte[]
        {
            0x00, 0x01, 0x02, 0x03, 0x11, 0x04, 0x05, 0x21, 0x31, 0x06, 0x12, 0x41, 0x51, 0x07, 0x61, 0x71,
            0x13, 0x22, 0x32, 0x81, 0x08, 0x14, 0x42, 0x91, 0xA1, 0xB1, 0xC1, 0x09, 0x23, 0x33, 0x52, 0xF0,
            0x15, 0x62, 0x72, 0xD1, 0x0A, 0x16, 0x24, 0x34, 0xE1, 0x25, 0xF1, 0x17, 0x18, 0x19, 0x1A, 0x26,
            0x27, 0x28, 0x29, 0x2A, 0x35, 0x36, 0x37, 0x38, 0x39, 0x3A, 0x43, 0x44, 0x45, 0x46, 0x47, 0x48,
            0x49, 0x4A, 0x53, 0x54, 0x55, 0x56, 0x57, 0x58, 0x59, 0x5A, 0x63, 0x64, 0x65, 0x66, 0x67, 0x68,
            0x69, 0x6A, 0x73, 0x74, 0x75, 0x76, 0x77, 0x78, 0x79, 0x7A, 0x82, 0x83, 0x84, 0x85, 0x86, 0x87,
            0x88, 0x89, 0x8A, 0x92, 0x93, 0x94, 0x95, 0x96, 0x97, 0x98, 0x99, 0x9A, 0xA2, 0xA3, 0xA4, 0xA5,
            0xA6, 0xA7, 0xA8, 0xA9, 0xAA, 0xB2, 0xB3, 0xB4, 0xB5, 0xB6, 0xB7, 0xB8, 0xB9, 0xBA, 0xC2, 0xC3,
            0xC4, 0xC5, 0xC6, 0xC7, 0xC8, 0xC9, 0xCA, 0xD2, 0xD3, 0xD4, 0xD5, 0xD6, 0xD7, 0xD8, 0xD9, 0xDA,
            0xE2, 0xE3, 0xE4, 0xE5, 0xE6, 0xE7, 0xE8, 0xE9, 0xEA, 0xF2, 0xF3, 0xF4, 0xF5, 0xF6, 0xF7, 0xF8,
            0xF9, 0xFA
        };
        #endregion
    }
}
