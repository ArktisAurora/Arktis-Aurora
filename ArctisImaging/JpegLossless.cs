using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace Arctis.Imaging
{
    // Lossless JPEG (T.81 process 14, SOF3): Huffman-coded differences from one of seven predictors, 2-16 bits,
    // components unsubsampled; samples above 8 bits keep their high byte.
    internal static partial class JpegDecoder
    {
        // what a row of differences may overrun by, and the single entry of a zero difference coded as one 0 bit
        private const int Slack = 64, ZeroInOneBit = 63 << 16 | 1 << 8 | 1;

        private static void ReadLosslessFrame(ReadOnlySpan<byte> segment, ref Frame f)
        {
            if (f.seen) throw new ImageFormatException("JPEG has more than one frame");
            if (segment.Length < 6) throw new ImageFormatException("JPEG frame header is truncated");
            f.precision = segment[0];
            f.height = BinaryPrimitives.ReadUInt16BigEndian(segment.Slice(1));
            f.width = BinaryPrimitives.ReadUInt16BigEndian(segment.Slice(3));
            f.count = segment[5];
            if (f.precision < 2 || f.precision > 16) throw new ImageFormatException($"lossless JPEG precision {f.precision} is out of range");
            if (f.width == 0 || f.height == 0) throw new ImageFormatException("JPEG frame has no size");
            if (f.count != 1 && f.count != 3 && f.count != 4) throw new NotSupportedException($"{f.count}-component JPEG is not available");
            if (segment.Length < 6 + f.count * 3) throw new ImageFormatException("JPEG frame header is truncated");
            Span<Component> components = f.components;
            for (int i = 0; i < f.count; i++)
            {
                components[i].id = segment[6 + i * 3];
                int sampling = segment[7 + i * 3];
                if (sampling >> 4 != (segment[7] >> 4) || (sampling & 15) != (segment[7] & 15))
                    throw new NotSupportedException("subsampled lossless JPEG is not available");
            }
            _ = checked(f.count * f.width * f.height);
            f.lossless = true;
            f.seen = true;
        }

        // The samples of a frame no single scan covers, zero until a scan fills them.
        private static void RentSamples(ref Frame f)
        {
            int total = f.count * f.width * f.height;
            f.samples = ArrayPool<ushort>.Shared.Rent(total);
            f.samples.AsSpan(0, total).Clear();
        }

        // One scan: each sample is its prediction plus a Huffman-coded difference, modulo 2^16.
        private static int DecodeLossless(ReadOnlySpan<byte> data, int start, ref Frame f, ReadOnlySpan<int> scan, int predictor, int pt, in Target target)
        {
            if (predictor < 1 || predictor > 7 || pt >= f.precision) throw new ImageFormatException("lossless JPEG scan has an invalid predictor or point transform");
            f.pointTransform = pt;
            Bits bits = new Bits(data, start, f.unstuffed);
            int next = ScanEnd(data, bits.pos), count = scan.Length;

            // a scan of every component with nothing after it goes straight to the destination
            bool whole = count == f.count && (next + 4 > data.Length || data[next + 1] == 0xD9);
            for (int i = 0; i < count; i++)
            {
                f.components[scan[i]].scanned = true;
                whole &= scan[i] == i;
            }
            if (!whole && f.samples == null) RentSamples(ref f);
            switch (predictor)
            {
                case 1: DecodeScan<Predictor1>(ref bits, ref f, scan, target, whole); break;
                case 2: DecodeScan<Predictor2>(ref bits, ref f, scan, target, whole); break;
                case 3: DecodeScan<Predictor3>(ref bits, ref f, scan, target, whole); break;
                case 4: DecodeScan<Predictor4>(ref bits, ref f, scan, target, whole); break;
                case 5: DecodeScan<Predictor5>(ref bits, ref f, scan, target, whole); break;
                case 6: DecodeScan<Predictor6>(ref bits, ref f, scan, target, whole); break;
                default: DecodeScan<Predictor7>(ref bits, ref f, scan, target, whole); break;
            }
            f.written = whole;
            return next;
        }

        // the ushort form is exact modulo 2^16; the short forms need samples of 8 bits
        internal interface IPredictor
        {
            int Predict(int ra, int rb, int rc);
            Vector128<short> Predict(Vector128<short> ra, Vector128<short> rb, Vector128<short> rc);
            Vector128<ushort> Predict(Vector128<ushort> ra, Vector128<ushort> rb, Vector128<ushort> rc);
            Vector256<short> Predict(Vector256<short> ra, Vector256<short> rb, Vector256<short> rc);
            Vector512<short> Predict(Vector512<short> ra, Vector512<short> rb, Vector512<short> rc);
        }

        // T.81 table H.1: ra is left, rb above, rc above-left
        internal readonly struct Predictor1 : IPredictor
        {
            public int Predict(int ra, int rb, int rc) => ra;
            public Vector128<short> Predict(Vector128<short> ra, Vector128<short> rb, Vector128<short> rc) => ra;
            public Vector128<ushort> Predict(Vector128<ushort> ra, Vector128<ushort> rb, Vector128<ushort> rc) => ra;
            public Vector256<short> Predict(Vector256<short> ra, Vector256<short> rb, Vector256<short> rc) => ra;
            public Vector512<short> Predict(Vector512<short> ra, Vector512<short> rb, Vector512<short> rc) => ra;
        }

        internal readonly struct Predictor2 : IPredictor
        {
            public int Predict(int ra, int rb, int rc) => rb;
            public Vector128<short> Predict(Vector128<short> ra, Vector128<short> rb, Vector128<short> rc) => rb;
            public Vector128<ushort> Predict(Vector128<ushort> ra, Vector128<ushort> rb, Vector128<ushort> rc) => rb;
            public Vector256<short> Predict(Vector256<short> ra, Vector256<short> rb, Vector256<short> rc) => rb;
            public Vector512<short> Predict(Vector512<short> ra, Vector512<short> rb, Vector512<short> rc) => rb;
        }

        internal readonly struct Predictor3 : IPredictor
        {
            public int Predict(int ra, int rb, int rc) => rc;
            public Vector128<short> Predict(Vector128<short> ra, Vector128<short> rb, Vector128<short> rc) => rc;
            public Vector128<ushort> Predict(Vector128<ushort> ra, Vector128<ushort> rb, Vector128<ushort> rc) => rc;
            public Vector256<short> Predict(Vector256<short> ra, Vector256<short> rb, Vector256<short> rc) => rc;
            public Vector512<short> Predict(Vector512<short> ra, Vector512<short> rb, Vector512<short> rc) => rc;
        }

        internal readonly struct Predictor4 : IPredictor
        {
            public int Predict(int ra, int rb, int rc) => ra + rb - rc;
            public Vector128<short> Predict(Vector128<short> ra, Vector128<short> rb, Vector128<short> rc) => ra + rb - rc;
            public Vector128<ushort> Predict(Vector128<ushort> ra, Vector128<ushort> rb, Vector128<ushort> rc) => ra + rb - rc;
            public Vector256<short> Predict(Vector256<short> ra, Vector256<short> rb, Vector256<short> rc) => ra + rb - rc;
            public Vector512<short> Predict(Vector512<short> ra, Vector512<short> rb, Vector512<short> rc) => ra + rb - rc;
        }

        internal readonly struct Predictor5 : IPredictor
        {
            public int Predict(int ra, int rb, int rc) => ra + ((rb - rc) >> 1);
            public Vector128<short> Predict(Vector128<short> ra, Vector128<short> rb, Vector128<short> rc) => ra + ((rb - rc) >> 1);
            public Vector128<ushort> Predict(Vector128<ushort> ra, Vector128<ushort> rb, Vector128<ushort> rc) => ra + HalfDifference(rb, rc);
            public Vector256<short> Predict(Vector256<short> ra, Vector256<short> rb, Vector256<short> rc) => ra + ((rb - rc) >> 1);
            public Vector512<short> Predict(Vector512<short> ra, Vector512<short> rb, Vector512<short> rc) => ra + ((rb - rc) >> 1);
        }

        internal readonly struct Predictor6 : IPredictor
        {
            public int Predict(int ra, int rb, int rc) => rb + ((ra - rc) >> 1);
            public Vector128<short> Predict(Vector128<short> ra, Vector128<short> rb, Vector128<short> rc) => rb + ((ra - rc) >> 1);
            public Vector128<ushort> Predict(Vector128<ushort> ra, Vector128<ushort> rb, Vector128<ushort> rc) => rb + HalfDifference(ra, rc);
            public Vector256<short> Predict(Vector256<short> ra, Vector256<short> rb, Vector256<short> rc) => rb + ((ra - rc) >> 1);
            public Vector512<short> Predict(Vector512<short> ra, Vector512<short> rb, Vector512<short> rc) => rb + ((ra - rc) >> 1);
        }

        internal readonly struct Predictor7 : IPredictor
        {
            public int Predict(int ra, int rb, int rc) => (ra + rb) >> 1;
            public Vector128<short> Predict(Vector128<short> ra, Vector128<short> rb, Vector128<short> rc) => (ra + rb) >> 1;
            public Vector128<ushort> Predict(Vector128<ushort> ra, Vector128<ushort> rb, Vector128<ushort> rc) => (ra & rb) + ((ra ^ rb) >> 1);
            public Vector256<short> Predict(Vector256<short> ra, Vector256<short> rb, Vector256<short> rc) => (ra + rb) >> 1;
            public Vector512<short> Predict(Vector512<short> ra, Vector512<short> rb, Vector512<short> rc) => (ra + rb) >> 1;
        }

        // (a - b) >> 1 of 16-bit samples, modulo 2^16
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector128<ushort> HalfDifference(Vector128<ushort> a, Vector128<ushort> b) => (a >> 1) - (b >> 1) - (Vector128.AndNot(b, a) & Vector128<ushort>.One);

        // Rows of differences, each turned into samples over the row above it, then stored or written out.
        private static void DecodeScan<P>(ref Bits bits, ref Frame f, scoped ReadOnlySpan<int> scan, in Target target, bool whole) where P : struct, IPredictor
        {
            int width = f.width, height = f.height, count = scan.Length, row = width * count;
            int initial = 1 << (f.precision - f.pointTransform - 1), interval = f.restartInterval == 0 ? int.MaxValue : f.restartInterval;
            ushort[] work = ArrayPool<ushort>.Shared.Rent(2 * (row + Slack));
            ulong[] lookup = ArrayPool<ulong>.Shared.Rent(4 << (WholeBits - 1));
            byte[] scratch = whole ? ArrayPool<byte>.Shared.Rent(ScratchBytes(width, count)) : Array.Empty<byte>();
            try
            {
                Span<ushort> line = work.AsSpan(0, row + Slack), differences = work.AsSpan(row + Slack, row + Slack);
                Span<int> tables = stackalloc int[4];
                bool shared = true;
                for (int i = 0; i < count; i++)
                {
                    tables[i] = f.components[scan[i]].dc;
                    shared &= tables[i] == tables[0];
                }
                if (shared) BuildJoint(f.tables, tables[0], lookup);
                tables = tables.Slice(0, shared ? 1 : count);
                Span<uint> singles = MemoryMarshal.Cast<ulong, uint>(lookup.AsSpan(shared ? 1 << WholeBits : 0));
                for (int i = 0; i < tables.Length; i++) BuildSingle(f.tables, tables[i], singles.Slice(i << WholeBits, 1 << WholeBits));
                bool ycc = IsYcc(in f), fresh = true;
                int todo = interval, have = 0;
                for (int y = 0; y < height; y++)
                {
                    for (int x = 0; x < width;)
                    {
                        if (todo == 0)
                        {
                            bits.Restart();
                            todo = interval;
                            have = 0;
                            fresh = true;
                        }
                        int run = Math.Min(todo, width - x), need = run * count;
                        if (have < need) have = shared ? bits.Joint(lookup, singles, f.tables, tables[0], differences, have, need) : bits.Single(singles, f.tables, tables, differences, have, need);
                        Rebuild<P>(line.Slice(x * count), differences, run, count, fresh, initial);
                        have -= need;
                        if (have > 0) differences.Slice(need, have).CopyTo(differences);
                        todo -= run;
                        x += run;
                    }
                    fresh = false;
                    if (whole) WriteRow(in f, line.Slice(0, row), scratch, target.pixels.Slice(y * target.pitch), target.layout, ycc);
                    else Store(line, f.samples.AsSpan(y * width * f.count, width * f.count), scan, f.count);
                }
            }
            finally
            {
                ArrayPool<ushort>.Shared.Return(work);
                ArrayPool<ulong>.Shared.Return(lookup);
                if (scratch.Length > 0) ArrayPool<byte>.Shared.Return(scratch);
            }
        }

        // Up to three differences per 11-bit prefix, 16 bits each, then their length and count; 0 when none fits.
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        private static void BuildJoint(int[] tables, int t, Span<ulong> joint)
        {
            ReadOnlySpan<int> whole = tables.AsSpan(DcWholeAt + (t << WholeBits), 1 << WholeBits);
            for (int i = 0; i < whole.Length; i++)
            {
                int length = 0, n = 0;
                ulong entry = 0;
                for (int e = whole[i]; n < 3 && e != 0 && length + (e & 0xFF) <= WholeBits; e = whole[(i << length) & (whole.Length - 1)])
                {
                    entry |= (ulong)(ushort)(e >> 8) << (16 * n++);
                    length += e & 0xFF;
                }
                joint[i] = entry | (ulong)length << 48 | (ulong)n << 56;
            }
        }

        // The code of each 11-bit prefix: its length with its extra bits, its length alone, 63 less the extra bits.
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        private static void BuildSingle(int[] tables, int t, Span<uint> single)
        {
            for (int i = 0; i < single.Length; i++)
            {
                int entry = tables[SymbolFastAt + (t << FastBits) + (i >> (WholeBits - FastBits))];
                for (int l = FastBits + 1; entry == 0 && l <= WholeBits; l++)
                {
                    int code = i >> (WholeBits - l);
                    if (code <= tables[MaxCodeAt + t * 18 + l]) entry = l << 8 | tables[ValuesAt + t * 256 + code + tables[OffsetAt + t * 17 + l]];
                }
                int length = entry >> 8, size = entry & 0xFF;
                single[i] = entry == 0 || size > 15 ? 0 : (uint)(length + size | length << 8 | (63 - size) << 16);
            }
        }

        private ref partial struct Bits
        {
            // Fills differences up to at least need from one table: two joint lookups and a single one a refill.
            [MethodImpl(MethodImplOptions.AggressiveOptimization)]
            public int Joint(ReadOnlySpan<ulong> lookup, ReadOnlySpan<uint> singles, int[] tables, int t, Span<ushort> differences, int n, int need)
            {
                ref byte source = ref MemoryMarshal.GetReference(clean);
                ref ulong entries = ref MemoryMarshal.GetReference(lookup);
                ref uint single = ref MemoryMarshal.GetReference(singles);
                ref ushort d = ref MemoryMarshal.GetReference(differences);
                ulong b = buffer, notFlat = singles[0] ^ ZeroInOneBit;
                int held = count, from = at, last = end;
                while (n < need)
                {
                    b |= BinaryPrimitives.ReverseEndianness(Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref source, from))) >> held;
                    from = Math.Min(from + ((63 - held) >> 3), last);
                    held |= 56;

                    // 56 one-bit codes of a zero difference
                    if ((b >> 8 | notFlat) == 0)
                    {
                        Unsafe.InitBlockUnaligned(ref Unsafe.As<ushort, byte>(ref Unsafe.Add(ref d, n)), 0, 112);
                        n += 56;
                        b <<= 56;
                        held -= 56;
                        continue;
                    }
                    ulong e = Unsafe.Add(ref entries, (nint)(b >> (64 - WholeBits)));
                    Unsafe.WriteUnaligned(ref Unsafe.As<ushort, byte>(ref Unsafe.Add(ref d, n)), e);
                    ulong taken = e >> 48;
                    n += (int)(e >> 56);
                    b <<= (int)(e >> 48);
                    e = Unsafe.Add(ref entries, (nint)(b >> (64 - WholeBits)));
                    Unsafe.WriteUnaligned(ref Unsafe.As<ushort, byte>(ref Unsafe.Add(ref d, n)), e);
                    taken += e >> 48;
                    n += (int)(e >> 56);
                    b <<= (int)(e >> 48);
                    held -= (int)(taken & 0xFF);
                    uint one = Unsafe.Add(ref single, (nint)(b >> (64 - WholeBits)));
                    if (one != 0)
                    {
                        Unsafe.Add(ref d, n++) = Value(b, one);
                        b <<= (int)one;
                        held -= (int)(one & 0xFF);
                    }
                    else if (n < need)
                    {
                        buffer = b;
                        count = held;
                        at = from;
                        Unsafe.Add(ref d, n++) = (ushort)LongDifference(ref this, tables, t);
                        b = buffer;
                        held = count;
                        from = at;
                    }
                }
                buffer = b;
                count = held;
                at = from;
                return n;
            }

            // Fills differences up to at least need, two a refill, the components taking turns with their tables.
            [MethodImpl(MethodImplOptions.AggressiveOptimization)]
            public int Single(ReadOnlySpan<uint> singles, int[] tables, scoped ReadOnlySpan<int> turns, Span<ushort> differences, int n, int need)
            {
                ref byte source = ref MemoryMarshal.GetReference(clean);
                ref uint entries = ref MemoryMarshal.GetReference(singles);
                ref ushort d = ref MemoryMarshal.GetReference(differences);
                ulong b = buffer, notFlat = 0;
                int held = count, from = at, last = end, turn = n % turns.Length;
                for (int i = 0; i < turns.Length; i++) notFlat |= singles[i << WholeBits] ^ ZeroInOneBit;
                while (n < need)
                {
                    b |= BinaryPrimitives.ReverseEndianness(Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref source, from))) >> held;
                    from = Math.Min(from + ((63 - held) >> 3), last);
                    held |= 56;

                    // 56 one-bit codes of a zero difference
                    if ((b >> 8 | notFlat) == 0)
                    {
                        Unsafe.InitBlockUnaligned(ref Unsafe.As<ushort, byte>(ref Unsafe.Add(ref d, n)), 0, 112);
                        n += 56;
                        turn = n % turns.Length;
                        b <<= 56;
                        held -= 56;
                        continue;
                    }
                    for (int step = 0; step < 2; step++)
                    {
                        uint e = Unsafe.Add(ref entries, (turn << WholeBits) + (nint)(b >> (64 - WholeBits)));
                        if (e != 0)
                        {
                            Unsafe.Add(ref d, n++) = Value(b, e);
                            b <<= (int)e;
                            held -= (int)(e & 0xFF);
                        }
                        else if (n < need)
                        {
                            // may leave too few bits for another
                            step = 1;
                            buffer = b;
                            count = held;
                            at = from;
                            Unsafe.Add(ref d, n++) = (ushort)LongDifference(ref this, tables, turns[turn]);
                            b = buffer;
                            held = count;
                            from = at;
                        }
                        else break;
                        if (++turn >= turns.Length) turn = 0;
                    }
                }
                buffer = b;
                count = held;
                at = from;
                return n;
            }

            // the difference of a single entry: its extra bits as they are after a leading 1, else complemented and negated
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            private static ushort Value(ulong b, uint entry)
            {
                ulong extra = b << (int)(entry >> 8);
                long low = (long)~extra >> 63;
                return (ushort)(((long)((extra ^ (ulong)low) >> 1 >> (int)(entry >> 16)) ^ low) - low);
            }

            [MethodImpl(MethodImplOptions.NoInlining)]
            private static int LongDifference(ref Bits bits, int[] tables, int t) => Difference(ref bits, ref MemoryMarshal.GetArrayDataReference(tables), t);
        }

        // One row, or the rest of one after a restart: samples from differences over the row above, which it replaces.
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        private static void Rebuild<P>(Span<ushort> line, ReadOnlySpan<ushort> differences, int width, int count, bool fresh, int initial) where P : struct, IPredictor
        {
            ref ushort s = ref MemoryMarshal.GetReference(line), d = ref MemoryMarshal.GetReference(differences);
            if (count > 1 && Vector128.IsHardwareAccelerated)
            {
                Vector128<ushort> ra = fresh ? Vector128.Create((ushort)initial) : Pixel(ref s), rc = ra;
                ra += Pixel(ref d);
                for (int x = 1; x < width; x++)
                {
                    Vector128<ushort> rb = Pixel(ref Unsafe.Add(ref s, x * count));
                    Unsafe.WriteUnaligned(ref Unsafe.As<ushort, byte>(ref Unsafe.Add(ref s, (x - 1) * count)), ra.AsUInt64().ToScalar());
                    ra = (fresh ? ra : default(P).Predict(ra, rb, rc)) + Pixel(ref Unsafe.Add(ref d, x * count));
                    rc = rb;
                }
                Unsafe.WriteUnaligned(ref Unsafe.As<ushort, byte>(ref Unsafe.Add(ref s, (width - 1) * count)), ra.AsUInt64().ToScalar());
                return;
            }
            for (int i = 0; i < count; i++)
            {
                int rc = Unsafe.Add(ref s, i), ra = (ushort)((fresh ? initial : rc) + Unsafe.Add(ref d, i));
                Unsafe.Add(ref s, i) = (ushort)ra;
                if (fresh)
                    for (int x = i + count; x < width * count; x += count)
                    {
                        ra += Unsafe.Add(ref d, x);
                        Unsafe.Add(ref s, x) = (ushort)ra;
                    }
                else
                    for (int x = i + count; x < width * count; x += count)
                    {
                        int rb = Unsafe.Add(ref s, x);
                        ra = (ushort)(default(P).Predict(ra, rb, rc) + Unsafe.Add(ref d, x));
                        Unsafe.Add(ref s, x) = (ushort)ra;
                        rc = rb;
                    }
            }
        }

        // four samples, of which a pixel uses its first count
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector128<ushort> Pixel(ref ushort p) => Vector128.CreateScalarUnsafe(Unsafe.ReadUnaligned<ulong>(ref Unsafe.As<ushort, byte>(ref p))).AsUInt16();

        // The samples of a scan's components into the frame's pixels.
        private static void Store(ReadOnlySpan<ushort> line, Span<ushort> pixels, scoped ReadOnlySpan<int> scan, int count)
        {
            for (int i = 0; i < scan.Length; i++)
                for (int from = i, to = scan[i]; to < pixels.Length; from += scan.Length, to += count) pixels[to] = line[from];
        }

        // A frame whose scans did not write themselves out.
        private static void OutputLossless(ref Frame f, in Target target)
        {
            if (f.written) return;
            if (f.samples == null) RentSamples(ref f);
            int row = f.width * f.count;
            byte[] scratch = ArrayPool<byte>.Shared.Rent(ScratchBytes(f.width, f.count));
            try
            {
                bool ycc = IsYcc(in f);
                for (int y = 0; y < f.height; y++) WriteRow(in f, f.samples.AsSpan(y * row, row), scratch, target.pixels.Slice(y * target.pitch), target.layout, ycc);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(scratch);
            }
        }

        // a row's samples as bytes, then as RGBA8, then as bytes by component
        private static int ScratchBytes(int width, int count) => width * (count + 4 + count);

        // One row: samples shifted back by the point transform, reduced to 8 bits, then converted to the layout.
        private static void WriteRow(in Frame f, ReadOnlySpan<ushort> samples, Span<byte> scratch, Span<byte> destination, PixelLayout layout, bool ycc)
        {
            int width = f.width, count = f.count, max = (1 << f.precision) - 1, down = f.precision - 8;
            Span<byte> bytes = count == 1 && layout == PixelLayout.R8 ? destination.Slice(0, width) : scratch.Slice(0, samples.Length);
            if (down >= 0) Reduce(samples, bytes, f.pointTransform, max, down);
            else
                for (int x = 0; x < samples.Length; x++) bytes[x] = (byte)((((samples[x] << f.pointTransform) & max) * 255 + max / 2) / max);
            if (count == 1)
            {
                if (layout == PixelLayout.RG8) PixelRows.OpaqueGrey(bytes, destination, width);
                else if (layout != PixelLayout.R8) PixelRows.FromGrey(bytes, destination, width);
                return;
            }
            bool four = layout == PixelLayout.RGBA8 || layout == PixelLayout.BGRA8;
            if (count == 3 && !ycc && four)
            {
                PixelRows.FromRgb(bytes, destination, width, layout == PixelLayout.BGRA8);
                return;
            }
            Span<byte> rgba = layout == PixelLayout.RGBA8 ? destination.Slice(0, width * 4) : scratch.Slice(samples.Length, width * 4);
            if (count == 3 && !ycc) PixelRows.FromRgb(bytes, rgba, width, false);
            else
            {
                Span<byte> planes = scratch.Slice(samples.Length + width * 4, width * count);
                for (int i = 0; i < count; i++)
                    for (int from = i, to = i * width; from < bytes.Length; from += count, to++) planes[to] = bytes[from];
                ReadOnlySpan<byte> c0 = planes.Slice(0, width), c1 = planes.Slice(width, width), c2 = planes.Slice(width * 2, width);
                if (count == 4) ConvertCmykRow(c0, c1, c2, planes.Slice(width * 3, width), rgba, width, f.adobeTransform == 2, f.adobeTransform >= 0);
                else ConvertRow(c0, c1, c2, rgba, width, true);
            }
            if (layout != PixelLayout.RGBA8) PixelRows.FromRgba(rgba, destination, width, layout);
        }

        // one difference of table t: the whole-difference lookup, else the symbol and its bits
        private static int Difference(ref Bits bits, ref int tables, int t)
        {
            bits.Ensure();
            int entry = Unsafe.Add(ref tables, DcWholeAt + (t << WholeBits) + bits.Peek(WholeBits));
            if (entry != 0)
            {
                bits.Skip(entry & 0xFF);
                return entry >> 8;
            }
            int s = bits.Symbol(ref tables, t);
            if (s > 16) throw new ImageFormatException("lossless JPEG difference category is out of range");
            return s == 16 ? 32768 : bits.Receive(s);
        }

        // One row of ((v << pt) & max) >> down, narrowed to bytes; from and row are the same length.
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        private static void Reduce(ReadOnlySpan<ushort> from, Span<byte> row, int pt, int max, int down)
        {
            ref ushort s = ref MemoryMarshal.GetReference(from);
            ref byte d = ref MemoryMarshal.GetReference(row);
            nuint w = (nuint)row.Length, x = 0;
            if (Vector512.IsHardwareAccelerated)
            {
                Vector512<ushort> mask = Vector512.Create((ushort)max);
                for (; x + 64 <= w; x += 64)
                {
                    Vector512<ushort> a = ((Vector512.LoadUnsafe(ref s, x) << pt) & mask) >> down;
                    Vector512<ushort> b = ((Vector512.LoadUnsafe(ref s, x + 32) << pt) & mask) >> down;
                    Vector512.Narrow(a, b).StoreUnsafe(ref d, x);
                }
            }
            if (Vector256.IsHardwareAccelerated)
            {
                Vector256<ushort> mask = Vector256.Create((ushort)max);
                for (; x + 32 <= w; x += 32)
                {
                    Vector256<ushort> a = ((Vector256.LoadUnsafe(ref s, x) << pt) & mask) >> down;
                    Vector256<ushort> b = ((Vector256.LoadUnsafe(ref s, x + 16) << pt) & mask) >> down;
                    Vector256.Narrow(a, b).StoreUnsafe(ref d, x);
                }
            }
            if (Vector128.IsHardwareAccelerated)
            {
                Vector128<ushort> mask = Vector128.Create((ushort)max);
                for (; x + 16 <= w; x += 16)
                {
                    Vector128<ushort> a = ((Vector128.LoadUnsafe(ref s, x) << pt) & mask) >> down;
                    Vector128<ushort> b = ((Vector128.LoadUnsafe(ref s, x + 8) << pt) & mask) >> down;
                    Vector128.Narrow(a, b).StoreUnsafe(ref d, x);
                }
            }
            for (; x < w; x++) Unsafe.Add(ref d, x) = (byte)(((Unsafe.Add(ref s, x) << pt) & max) >> down);
        }
    }
}
