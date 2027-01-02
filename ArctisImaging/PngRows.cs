using System;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Arctis.Imaging
{
    // Unfilters rows of 8-bit RGB or RGBA straight to RGBA8 or BGRA8. The row above is held in the same order and
    // becomes the row just done; RGB carries its opaque alpha through every filter from the start values. Rows of one
    // to eight bytes per pixel of any other kind are unfiltered as they are stored.
    internal static unsafe class PngRows
    {
        // two to four Paeth rows in a row
        internal struct Run
        {
            public byte* src, above, dst, spare;
            public long pitch;
            public int stride, step, width, count;
            public bool bgra;
        }

        internal static bool IsSupported => Sse41.IsSupported;

        // The value left of a row's first pixel and above a pass's first row.
        internal static uint Edge(int step) => step == 3 ? 0xFF000000u : 0u;

        // Unfilters one row of step bytes per pixel; src starts after the filter byte and is read up to 4 past its end.
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        internal static void Unfilter(byte type, byte* src, int step, byte* above, byte* dst, int width, bool bgra)
        {
            switch (type)
            {
                case 0: None(src, step, above, dst, width, bgra); break;
                case 1: Sub(src, step, above, dst, width, bgra); break;
                case 2: Up(src, step, above, dst, width, bgra); break;
                case 3: Average(src, step, above, dst, width, bgra); break;
                case 4: Paeth(src, step, above, dst, width, bgra); break;
                default: throw new ImageFormatException($"PNG row filter {type} is invalid");
            }
        }

        #region single rows
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        private static void None(byte* src, int step, byte* above, byte* dst, int width, bool bgra)
        {
            Vector128<byte> order = Order(step, bgra), edge = Vector128.Create(Edge(step)).AsByte();
            int x = 0;
            for (; x + 4 <= width; x += 4)
                Store4(Load4(src + x * step, order) | edge, above, dst, x);
            for (; x < width; x++)
                Store1(Load1(src + x * step, order) | edge, above, dst, x);
        }

        // A running sum over four pixels at a time.
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        private static void Sub(byte* src, int step, byte* above, byte* dst, int width, bool bgra)
        {
            Vector128<byte> order = Order(step, bgra), a = Vector128.Create(Edge(step)).AsByte();
            int x = 0;
            for (; x + 4 <= width; x += 4)
            {
                Vector128<byte> v = Load4(src + x * step, order);
                v += Sse2.ShiftLeftLogical128BitLane(v, 4);
                v += Sse2.ShiftLeftLogical128BitLane(v, 8);
                v += a;
                Store4(v, above, dst, x);
                a = Sse2.Shuffle(v.AsUInt32(), 0xFF).AsByte();
            }
            for (; x < width; x++)
            {
                a += Load1(src + x * step, order);
                Store1(a, above, dst, x);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        private static void Up(byte* src, int step, byte* above, byte* dst, int width, bool bgra)
        {
            Vector128<byte> order = Order(step, bgra);
            int x = 0;
            for (; x + 4 <= width; x += 4)
                Store4(Load4(src + x * step, order) + Sse2.LoadVector128(above + x * 4), above, dst, x);
            for (; x < width; x++)
                Store1(Load1(src + x * step, order) + Held1(above, x), above, dst, x);
        }

        // Average on complements: ~(x + ((a + b) >> 1)) is pavgb(~a, ~b) - x.
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        private static void Average(byte* src, int step, byte* above, byte* dst, int width, bool bgra)
        {
            Vector128<byte> order = Order(step, bgra), a = ~Vector128.Create(Edge(step)).AsByte();
            int x = 0;
            for (; x + 4 <= width; x += 4)
            {
                Vector128<byte> b = ~Sse2.LoadVector128(above + x * 4), v = Load4(src + x * step, order);
                Vector128<byte> p0 = Sse2.Average(a, b) - v;
                Vector128<byte> p1 = Sse2.Average(p0, Sse2.ShiftRightLogical128BitLane(b, 4)) - Sse2.ShiftRightLogical128BitLane(v, 4);
                Vector128<byte> p2 = Sse2.Average(p1, Sse2.ShiftRightLogical128BitLane(b, 8)) - Sse2.ShiftRightLogical128BitLane(v, 8);
                a = Sse2.Average(p2, Sse2.ShiftRightLogical128BitLane(b, 12)) - Sse2.ShiftRightLogical128BitLane(v, 12);
                Vector128<ulong> low = Sse2.UnpackLow(p0.AsUInt32(), p1.AsUInt32()).AsUInt64(), high = Sse2.UnpackLow(p2.AsUInt32(), a.AsUInt32()).AsUInt64();
                Store4(~Sse2.UnpackLow(low, high).AsByte(), above, dst, x);
            }
            for (; x < width; x++)
            {
                a = Sse2.Average(a, ~Held1(above, x)) - Load1(src + x * step, order);
                Store1(~a, above, dst, x);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        private static void Paeth(byte* src, int step, byte* above, byte* dst, int width, bool bgra)
        {
            Vector128<byte> order = Order(step, bgra), a = Vector128.Create(Edge(step)).AsByte(), c = a;
            int x = 0;
            while (x < width)
            {
                if (x + 4 <= width)
                {
                    // four pixels with nothing added under a flat row above repeat the left one
                    Vector128<byte> changed = Load4(src + x * step, order) | (Sse2.LoadVector128(above + x * 4) ^ Sse2.Shuffle(c.AsUInt32(), 0).AsByte());
                    if (Sse41.TestZ(changed, changed))
                    {
                        Store4(Sse2.Shuffle(a.AsUInt32(), 0).AsByte(), above, dst, x);
                        x += 4;
                        continue;
                    }
                }
                int end = Math.Min(x + 4, width);
                for (; x < end; x++)
                {
                    Vector128<byte> b = Held1(above, x);
                    a = Predict(a, b, c) + Load1(src + x * step, order);
                    c = b;
                    Store1(a, above, dst, x);
                }
            }
        }
        #endregion

        #region packed rows
        // Unfilters two to four Paeth rows in one register, a pixel of each, row k running k pixels behind row 0.
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        internal static void PaethRows(in Run run)
        {
            int step = run.step, stride = run.stride, width = run.width, count = run.count;
            bool bgra = run.bgra;
            byte* above = run.above;
            byte* s0 = run.src, s1 = s0 + stride, s2 = count > 2 ? s1 + stride : s0, s3 = count > 3 ? s2 + stride : s0;
            byte* d0 = run.dst, d1 = d0 + run.pitch, d2 = count > 2 ? d1 + run.pitch : run.spare, d3 = count > 3 ? d2 + run.pitch : run.spare;
            Vector128<byte> order = Order(step, bgra), edgeA = Vector128.Create(Edge(step)).AsByte(), edgeC = edgeA;

            int x = 0;
            for (; x < 3; x++) PaethStep(in run, x, ref edgeA, ref edgeC);

            Vector128<byte> a = edgeA, c = edgeC;
            for (; x + 4 <= width; x += 4)
            {
                Vector128<uint> r0 = Load4(s0 + x * step, order).AsUInt32(), r1 = Load4(s1 + (x - 1) * step, order).AsUInt32();
                Vector128<uint> r2 = Load4(s2 + (x - 2) * step, order).AsUInt32(), r3 = Load4(s3 + (x - 3) * step, order).AsUInt32();
                Vector128<byte> up = Sse2.LoadVector128(above + x * 4);
                Vector128<byte> b = Ssse3.AlignRight(a, Sse2.ShiftLeftLogical128BitLane(up, 12), 12);
                Vector128<byte> w0, w1, w2, w3;

                // nothing added and nothing changing above: every row repeats its last pixel
                Vector128<byte> changed = (r0 | r1 | r2 | r3).AsByte() | (b ^ c) | (up ^ Sse2.Shuffle(up.AsUInt32(), 0).AsByte());
                if (Sse41.TestZ(changed, changed))
                {
                    w0 = Sse2.Shuffle(a.AsUInt32(), 0x00).AsByte();
                    w1 = Sse2.Shuffle(a.AsUInt32(), 0x55).AsByte();
                    w2 = Sse2.Shuffle(a.AsUInt32(), 0xAA).AsByte();
                    w3 = Sse2.Shuffle(a.AsUInt32(), 0xFF).AsByte();
                }
                else
                {
                    // rows to steps
                    Vector128<ulong> low01 = Sse2.UnpackLow(r0, r1).AsUInt64(), low23 = Sse2.UnpackLow(r2, r3).AsUInt64();
                    Vector128<ulong> high01 = Sse2.UnpackHigh(r0, r1).AsUInt64(), high23 = Sse2.UnpackHigh(r2, r3).AsUInt64();

                    Vector128<byte> p0 = Predict(a, b, c) + Sse2.UnpackLow(low01, low23).AsByte();
                    c = b;
                    b = Ssse3.AlignRight(p0, Sse2.ShiftLeftLogical128BitLane(up, 8), 12);
                    Vector128<byte> p1 = Predict(p0, b, c) + Sse2.UnpackHigh(low01, low23).AsByte();
                    c = b;
                    b = Ssse3.AlignRight(p1, Sse2.ShiftLeftLogical128BitLane(up, 4), 12);
                    Vector128<byte> p2 = Predict(p1, b, c) + Sse2.UnpackLow(high01, high23).AsByte();
                    c = b;
                    b = Ssse3.AlignRight(p2, up, 12);
                    a = Predict(p2, b, c) + Sse2.UnpackHigh(high01, high23).AsByte();
                    c = b;

                    // steps back to rows
                    low01 = Sse2.UnpackLow(p0.AsUInt32(), p1.AsUInt32()).AsUInt64();
                    low23 = Sse2.UnpackLow(p2.AsUInt32(), a.AsUInt32()).AsUInt64();
                    high01 = Sse2.UnpackHigh(p0.AsUInt32(), p1.AsUInt32()).AsUInt64();
                    high23 = Sse2.UnpackHigh(p2.AsUInt32(), a.AsUInt32()).AsUInt64();
                    w0 = Sse2.UnpackLow(low01, low23).AsByte();
                    w1 = Sse2.UnpackHigh(low01, low23).AsByte();
                    w2 = Sse2.UnpackLow(high01, high23).AsByte();
                    w3 = Sse2.UnpackHigh(high01, high23).AsByte();
                }
                Sse2.Store(d0 + x * 4, w0);
                Sse2.Store(d1 + (x - 1) * 4, w1);
                Sse2.Store(d2 + (x - 2) * 4, w2);
                Sse2.Store(d3 + (x - 3) * 4, w3);
                Sse2.Store(above + (x - count + 1) * 4, count == 4 ? w3 : count == 3 ? w2 : w1);
            }

            edgeA = a;
            edgeC = c;
            for (; x < width + count - 1; x++) PaethStep(in run, x, ref edgeA, ref edgeC);
        }

        // One step of PaethRows where some rows have not begun or have ended; a missing pixel adds nothing.
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        private static void PaethStep(in Run run, int x, ref Vector128<byte> a, ref Vector128<byte> c)
        {
            uint* line = stackalloc uint[4] { 0, 0, 0, 0 };
            Vector128<byte> order = Order(run.step, run.bgra);
            for (int k = 0; k < run.count; k++)
                if (x - k >= 0 && x - k < run.width)
                    line[k] = Load1(run.src + (long)k * run.stride + (x - k) * run.step, order).AsUInt32().ToScalar();

            uint up = x < run.width ? ((uint*)run.above)[x] : 0u;
            Vector128<byte> b = Sse2.ShiftLeftLogical128BitLane(a, 4) | Vector128.CreateScalar(up).AsByte();
            a = Predict(a, b, c) + Vector128.Load(line).AsByte();
            c = b;

            a.AsUInt32().Store(line);
            for (int k = 0; k < run.count; k++)
                if (x - k >= 0 && x - k < run.width)
                {
                    ((uint*)(run.dst + k * run.pitch))[x - k] = line[k];
                    if (k == run.count - 1) ((uint*)run.above)[x - k] = line[k];
                }
        }
        #endregion

        #region rows as stored
        // Unfilters one row of three to eight bytes per pixel, eight bytes read and written at every pixel: the bytes past
        // it are written again by the next. src, up and dst need eight bytes after the row; dst must not be up.
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        internal static void UnfilterWide(byte type, byte* src, byte* up, byte* dst, int bpp, int bytes)
        {
            Vector128<byte> a = Vector128<byte>.Zero;
            if (type == 1)
            {
                for (int i = 0; i < bytes; i += bpp)
                {
                    a += Load8(src + i);
                    *(ulong*)(dst + i) = a.AsUInt64().ToScalar();
                }
                return;
            }
            if (type == 3)
            {
                a = Vector128<byte>.AllBitsSet;
                for (int i = 0; i < bytes; i += bpp)
                {
                    a = Sse2.Average(a, ~Load8(up + i)) - Load8(src + i);
                    *(ulong*)(dst + i) = ~a.AsUInt64().ToScalar();
                }
                return;
            }

            Vector128<short> left = Vector128<short>.Zero, c = left;
            for (int i = 0; i < bytes; i += bpp)
            {
                Vector128<short> b = Sse41.ConvertToVector128Int16(Load8(up + i));
                left = (Predict(left + b, left, b, c).AsByte() + Sse41.ConvertToVector128Int16(Load8(src + i)).AsByte()).AsInt16();
                *(ulong*)(dst + i) = Sse2.PackUnsignedSaturate(left, left).AsUInt64().ToScalar();
                c = b;
            }
        }

        // Unfilters one Sub row of one or two bytes per pixel: a running sum over sixteen bytes at a time. src and dst
        // need sixteen bytes after the row.
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        internal static void SubNarrow(byte* src, byte* dst, int bpp, int bytes)
        {
            Vector128<byte> last = bpp == 1 ? Vector128.Create((byte)15) : Vector128.Create((ushort)0x0F0E).AsByte(), a = Vector128<byte>.Zero;
            for (int i = 0; i < bytes; i += 16)
            {
                Vector128<byte> v = Sse2.LoadVector128(src + i);
                if (bpp == 1) v += Sse2.ShiftLeftLogical128BitLane(v, 1);
                v += Sse2.ShiftLeftLogical128BitLane(v, 2);
                v += Sse2.ShiftLeftLogical128BitLane(v, 4);
                v += Sse2.ShiftLeftLogical128BitLane(v, 8);
                v += a;
                Sse2.Store(dst + i, v);
                a = Ssse3.Shuffle(v, last);
            }
        }

        // The rows SerialRows takes at a time.
        internal static int SerialCount(int bpp) => 8 / bpp;

        // Unfilters count consecutive Average or Paeth rows of one or two bytes per pixel in one register, a pixel of each,
        // row k running k pixels behind row 0. src is row 0's filter byte; dst holds SerialCount row pointers, those past
        // count all to spare memory. up, dst and spare need sixteen bytes after a row, src eight after the last one.
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        internal static void SerialRows(byte* src, int stride, byte* up, byte** dst, int count, int bpp)
        {
            int rows = 8 / bpp, bytes = stride - 1;
            byte** s = stackalloc byte*[8];
            short* kinds = stackalloc short[8];
            for (int k = 0; k < 8; k++) kinds[k] = src[(long)(k / bpp < count ? k / bpp : 0) * stride] == 3 ? (short)-1 : (short)0;
            for (int k = 0; k < rows; k++) s[k] = src + (long)(k < count ? k : 0) * stride + 1;

            Vector128<byte> pairs = Vector128.Create((byte)0, 8, 1, 9, 2, 10, 3, 11, 4, 12, 5, 13, 6, 14, 7, 15);
            Vector128<byte> quads = Vector128.Create((byte)0, 1, 8, 9, 2, 3, 10, 11, 4, 5, 12, 13, 6, 7, 14, 15);
            Vector128<short> averages = Vector128.Load(kinds), a = Vector128<short>.Zero, c = a;
            Vector128<short>* line = stackalloc Vector128<short>[8];
            int end = bytes + (count - 1) * bpp;
            for (int i = 0; i < end; i += 8)
            {
                byte* u = up + i;
                Vector128<byte> r0 = Take(s[0], i), r1 = Take(s[1], i - bpp), r2 = Take(s[2], i - 2 * bpp), r3 = Take(s[3], i - 3 * bpp);
                Vector128<byte> r4 = default, r5 = default, r6 = default, r7 = default;
                if (bpp == 1)
                {
                    r4 = Take(s[4], i - 4);
                    r5 = Take(s[5], i - 5);
                    r6 = Take(s[6], i - 6);
                    r7 = Take(s[7], i - 7);
                }

                // nothing added and nothing changing above: every row repeats its last pixel
                ulong ahead = *(ulong*)u;
                if (i > 0 && ahead == BitOperations.RotateLeft(ahead, 8 * bpp))
                {
                    Vector128<short> b = Enter(a, u, bpp);
                    Vector128<short> changed = (r0 | r1 | r2 | r3 | r4 | r5 | r6 | r7).AsInt16() | (b ^ c) | ((a ^ b) & averages);
                    if (Sse41.TestZ(changed, changed))
                    {
                        ulong held = Sse2.PackUnsignedSaturate(a, a).AsUInt64().ToScalar();
                        for (int k = 0; k < rows; k++, held >>= 8 * bpp)
                            *(ulong*)(dst[k] + i - k * bpp) = bpp == 1 ? (byte)held * 0x0101010101010101ul : (ushort)held * 0x0001000100010001ul;
                        continue;
                    }
                }

                if (bpp == 1)
                {
                    // rows to steps, two steps a register
                    Vector128<ushort> t0 = Sse2.UnpackLow(r0, r1).AsUInt16(), t1 = Sse2.UnpackLow(r2, r3).AsUInt16();
                    Vector128<ushort> t2 = Sse2.UnpackLow(r4, r5).AsUInt16(), t3 = Sse2.UnpackLow(r6, r7).AsUInt16();
                    Vector128<uint> u0 = Sse2.UnpackLow(t0, t1).AsUInt32(), u1 = Sse2.UnpackHigh(t0, t1).AsUInt32();
                    Vector128<uint> u2 = Sse2.UnpackLow(t2, t3).AsUInt32(), u3 = Sse2.UnpackHigh(t2, t3).AsUInt32();
                    Widen(Sse2.UnpackLow(u0, u2).AsByte(), line);
                    Widen(Sse2.UnpackHigh(u0, u2).AsByte(), line + 2);
                    Widen(Sse2.UnpackLow(u1, u3).AsByte(), line + 4);
                    Widen(Sse2.UnpackHigh(u1, u3).AsByte(), line + 6);
                }
                else
                {
                    Vector128<uint> t0 = Sse2.UnpackLow(r0.AsUInt16(), r1.AsUInt16()).AsUInt32(), t1 = Sse2.UnpackLow(r2.AsUInt16(), r3.AsUInt16()).AsUInt32();
                    Widen(Sse2.UnpackLow(t0, t1).AsByte(), line);
                    Widen(Sse2.UnpackHigh(t0, t1).AsByte(), line + 2);
                }

                for (int k = 0; k < rows; k++, u += bpp)
                {
                    Vector128<short> b = Enter(a, u, bpp);
                    Vector128<short> sum = a + b;
                    a = (Sse41.BlendVariable(Predict(sum, a, b, c), sum >>> 1, averages).AsByte() + line[k].AsByte()).AsInt16();
                    c = b;
                    line[k] = a;
                }

                // steps back to rows
                if (bpp == 1)
                {
                    Vector128<ushort> t0 = Ssse3.Shuffle(Pack(line), pairs).AsUInt16(), t1 = Ssse3.Shuffle(Pack(line + 2), pairs).AsUInt16();
                    Vector128<ushort> t2 = Ssse3.Shuffle(Pack(line + 4), pairs).AsUInt16(), t3 = Ssse3.Shuffle(Pack(line + 6), pairs).AsUInt16();
                    Vector128<uint> u0 = Sse2.UnpackLow(t0, t1).AsUInt32(), u1 = Sse2.UnpackHigh(t0, t1).AsUInt32();
                    Vector128<uint> u2 = Sse2.UnpackLow(t2, t3).AsUInt32(), u3 = Sse2.UnpackHigh(t2, t3).AsUInt32();
                    Put(Sse2.UnpackLow(u0, u2).AsUInt64(), dst[0], i, dst[1], i - 1);
                    Put(Sse2.UnpackHigh(u0, u2).AsUInt64(), dst[2], i - 2, dst[3], i - 3);
                    Put(Sse2.UnpackLow(u1, u3).AsUInt64(), dst[4], i - 4, dst[5], i - 5);
                    Put(Sse2.UnpackHigh(u1, u3).AsUInt64(), dst[6], i - 6, dst[7], i - 7);
                }
                else
                {
                    Vector128<uint> t0 = Ssse3.Shuffle(Pack(line), quads).AsUInt32(), t1 = Ssse3.Shuffle(Pack(line + 2), quads).AsUInt32();
                    Put(Sse2.UnpackLow(t0, t1).AsUInt64(), dst[0], i, dst[1], i - 2);
                    Put(Sse2.UnpackHigh(t0, t1).AsUInt64(), dst[2], i - 4, dst[3], i - 6);
                }
            }
        }

        // Writes width pixels of size bytes from indices (0-15) into a table of 32-bit entries, entry bytes past size unused.
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        internal static void Lookup16(byte* indices, uint* table, int width, byte* dst, int size)
        {
            // the table's bytes by place: every entry's first, second, third, fourth
            Vector128<byte> gather = Vector128.Create((byte)0, 4, 8, 12, 1, 5, 9, 13, 2, 6, 10, 14, 3, 7, 11, 15);
            Vector128<uint> e0 = Ssse3.Shuffle(Vector128.Load((byte*)table), gather).AsUInt32(), e1 = Ssse3.Shuffle(Vector128.Load((byte*)table + 16), gather).AsUInt32();
            Vector128<uint> e2 = Ssse3.Shuffle(Vector128.Load((byte*)table + 32), gather).AsUInt32(), e3 = Ssse3.Shuffle(Vector128.Load((byte*)table + 48), gather).AsUInt32();
            Vector128<ulong> l0 = Sse2.UnpackLow(e0, e1).AsUInt64(), l1 = Sse2.UnpackLow(e2, e3).AsUInt64(), h0 = Sse2.UnpackHigh(e0, e1).AsUInt64(), h1 = Sse2.UnpackHigh(e2, e3).AsUInt64();
            Vector128<byte> t0 = Sse2.UnpackLow(l0, l1).AsByte(), t1 = Sse2.UnpackHigh(l0, l1).AsByte(), t2 = Sse2.UnpackLow(h0, h1).AsByte(), t3 = Sse2.UnpackHigh(h0, h1).AsByte();

            int x = 0;
            for (; x + 16 <= width; x += 16)
            {
                Vector128<byte> i = Vector128.Load(indices + x), v0 = Ssse3.Shuffle(t0, i);
                if (size == 1)
                {
                    v0.Store(dst + x);
                    continue;
                }
                Vector128<byte> v1 = Ssse3.Shuffle(t1, i);
                Vector128<ushort> low = Sse2.UnpackLow(v0, v1).AsUInt16(), high = Sse2.UnpackHigh(v0, v1).AsUInt16();
                if (size == 2)
                {
                    low.AsByte().Store(dst + x * 2);
                    high.AsByte().Store(dst + x * 2 + 16);
                    continue;
                }
                Vector128<byte> v2 = Ssse3.Shuffle(t2, i), v3 = Ssse3.Shuffle(t3, i);
                Vector128<ushort> low2 = Sse2.UnpackLow(v2, v3).AsUInt16(), high2 = Sse2.UnpackHigh(v2, v3).AsUInt16();
                byte* d = dst + x * 4;
                Sse2.UnpackLow(low, low2).AsByte().Store(d);
                Sse2.UnpackHigh(low, low2).AsByte().Store(d + 16);
                Sse2.UnpackLow(high, high2).AsByte().Store(d + 32);
                Sse2.UnpackHigh(high, high2).AsByte().Store(d + 48);
            }
            for (; x < width; x++)
            {
                uint entry = table[indices[x]];
                if (size == 4) ((uint*)dst)[x] = entry;
                else if (size == 2) ((ushort*)dst)[x] = (ushort)entry;
                else dst[x] = (byte)entry;
            }
        }

        // The pixels above a step: the row above's at the lowest place, then each row's last one.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector128<short> Enter(Vector128<short> a, byte* u, int bpp) => bpp == 1
            ? Ssse3.AlignRight(a, Sse2.ShiftLeftLogical128BitLane(Vector128.CreateScalar((uint)*u).AsInt16(), 14), 14)
            : Ssse3.AlignRight(a, Sse2.ShiftLeftLogical128BitLane(Vector128.CreateScalar(u[0] | (uint)u[1] << 16).AsInt16(), 12), 12);

        // Eight bytes from at, those before the row zero.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector128<byte> Take(byte* row, int at) => Vector128.CreateScalarUnsafe(at < 0 ? *(ulong*)row << (-at * 8) : *(ulong*)(row + at)).AsByte();

        // Writes the two halves of v at their places, dropping the bytes before a row.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void Put(Vector128<ulong> v, byte* low, int lowAt, byte* high, int highAt)
        {
            if (highAt < 0)
            {
                if (lowAt < 0) *(ulong*)low = v.ToScalar() >> (-lowAt * 8);
                else *(ulong*)(low + lowAt) = v.ToScalar();
                *(ulong*)high = v.GetElement(1) >> (-highAt * 8);
                return;
            }
            Sse2.StoreScalar((long*)(low + lowAt), v.AsInt64());
            Sse2.StoreHigh((double*)(high + highAt), v.AsDouble());
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void Widen(Vector128<byte> v, Vector128<short>* to)
        {
            to[0] = Sse2.UnpackLow(v, Vector128<byte>.Zero).AsInt16();
            to[1] = Sse2.UnpackHigh(v, Vector128<byte>.Zero).AsInt16();
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector128<byte> Pack(Vector128<short>* from) => Sse2.PackUnsignedSaturate(from[0], from[1]);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector128<byte> Load8(byte* p) => Vector128.CreateScalarUnsafe(*(ulong*)p).AsByte();

        // The Paeth predictor on 16-bit lanes, sum being a + b: the nearer end when c lies outside a and b, else by where
        // 3c - a - b falls.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector128<short> Predict(Vector128<short> sum, Vector128<short> a, Vector128<short> b, Vector128<short> c)
        {
            Vector128<short> place = c + c + c - sum, low = Sse2.Min(a, b), high = Sse2.Max(a, b);
            Vector128<short> inner = Sse41.BlendVariable(low, c, Sse2.CompareGreaterThan(high, place));
            return Sse41.BlendVariable(high, inner, Sse2.CompareGreaterThan(place, low));
        }
        #endregion

        #region pixels
        // four stored pixels to four of 32 bits in the output's order, a missing alpha zero
        private static Vector128<byte> Order(int step, bool bgra)
        {
            Vector128<byte> order = step == 3
                ? Vector128.Create((byte)0, 1, 2, 255, 3, 4, 5, 255, 6, 7, 8, 255, 9, 10, 11, 255)
                : Vector128.Create((byte)0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15);
            return bgra ? Ssse3.Shuffle(order, Vector128.Create((byte)2, 1, 0, 3, 6, 5, 4, 7, 10, 9, 8, 11, 14, 13, 12, 15)) : order;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector128<byte> Load4(byte* p, Vector128<byte> order) => Ssse3.Shuffle(Sse2.LoadVector128(p), order);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector128<byte> Load1(byte* p, Vector128<byte> order) => Ssse3.Shuffle(Vector128.CreateScalar(*(uint*)p).AsByte(), order);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector128<byte> Held1(byte* above, int x) => Vector128.CreateScalarUnsafe(((uint*)above)[x]).AsByte();

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void Store4(Vector128<byte> v, byte* above, byte* dst, int x)
        {
            Sse2.Store(dst + x * 4, v);
            Sse2.Store(above + x * 4, v);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void Store1(Vector128<byte> v, byte* above, byte* dst, int x)
        {
            uint pixel = v.AsUInt32().ToScalar();
            ((uint*)dst)[x] = pixel;
            ((uint*)above)[x] = pixel;
        }

        // The Paeth predictor on bytes: c can win only between a and b, where pc is |pa - pb|.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector128<byte> Predict(Vector128<byte> a, Vector128<byte> b, Vector128<byte> c)
        {
            Vector128<byte> maxB = Sse2.Max(b, c), maxA = Sse2.Max(a, c);
            Vector128<byte> pa = maxB - Sse2.Min(b, c), pb = maxA - Sse2.Min(a, c);
            Vector128<byte> opposite = Vector128.Equals(maxB, b) ^ Vector128.Equals(maxA, a);
            Vector128<byte> least = Sse2.Min(pa, pb), pc = Sse2.Max(pa, pb) - least;
            Vector128<byte> useC = Sse2.AndNot(Vector128.Equals(Sse2.Min(least, pc), least), opposite);
            return Sse41.BlendVariable(Sse41.BlendVariable(b, a, Vector128.Equals(least, pa)), c, useC);
        }
        #endregion
    }
}
