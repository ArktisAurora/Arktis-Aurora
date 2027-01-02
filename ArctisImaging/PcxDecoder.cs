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
    // ZSoft PCX: 1-bit with 1-4 planes, 2/4/8-bit indexed, 8-bit with 3 or 4 planes; plain or RLE scanlines.
    internal static class PcxDecoder
    {
        // a block of runs can end 32 runs of 63 bytes past the line, and whole-vector stores 64 bytes past that
        private const int HeaderSize = 128, TrailerSize = 769, LineSlack = 32 * 63 + 128;

        // bit deposit and extract in hardware; AMD families 15h to 18h, up to Zen 2, run them as microcode
        private static readonly bool FastDeposit = Bmi2.X64.IsSupported && CpuFamily() is < 0x15 or > 0x18;

        private struct Info
        {
            public int bits, planes, bytesPerLine, width, height, encoding;
        }

        internal static bool TryReadHeader(ReadOnlySpan<byte> data, out ImageHeader header)
        {
            header = default;
            if (!TryReadInfo(data, out Info info)) return false;
            bool rgb = info.bits == 8 && info.planes >= 3;
            header = new ImageHeader(ImageFormat.Pcx, info.width, info.height, rgb ? info.planes : 3, 8, info.planes == 4 && info.bits == 8);
            return true;
        }

        internal static void Decode(ReadOnlySpan<byte> data, Span<byte> destination, int pitch, PixelLayout layout)
        {
            if (!TryReadInfo(data, out Info info)) throw new ImageFormatException("PCX header is invalid");
            int width = info.width, bits = info.bits, planes = info.planes, bpl = info.bytesPerLine;
            int lineBytes = planes * bpl;
            bool rgb = bits == 8 && planes >= 3;

            Span<uint> palette = stackalloc uint[256];
            bool trailer = bits == 8 && planes == 1 && data.Length >= HeaderSize + TrailerSize && data[data.Length - TrailerSize] == 0x0C;
            for (int i = 0; i < 256; i++)
            {
                if (trailer)
                {
                    ReadOnlySpan<byte> e = data.Slice(data.Length - TrailerSize + 1 + i * 3);
                    palette[i] = e[0] | (uint)e[1] << 8 | (uint)e[2] << 16 | 0xFF000000u;
                }
                else if (bits == 8) palette[i] = (uint)i * 0x010101u | 0xFF000000u;
                else if (bits == 1 && planes == 1) palette[i] = i == 0 ? 0xFF000000u : 0xFFFFFFFFu;
                else if (i < 16)
                {
                    ReadOnlySpan<byte> e = data.Slice(16 + i * 3);
                    palette[i] = e[0] | (uint)e[1] << 8 | (uint)e[2] << 16 | 0xFF000000u;
                }
                else palette[i] = 0xFF000000u;
            }

            bool packed = bits < 8, bgra = layout == PixelLayout.BGRA8, luma = layout == PixelLayout.R8 || layout == PixelLayout.RG8;
            bool grey = bits == 8 && planes == 1;
            for (int i = 0; grey && i < 256; i++) grey = palette[i] == ((uint)i * 0x010101u | 0xFF000000u);
            if (bgra && !rgb)
                for (int i = 0; i < 256; i++)
                {
                    uint c = palette[i];
                    palette[i] = c & 0xFF00FF00u | (c >> 16 & 0xFFu) | (c & 0xFFu) << 16;
                }

            // sub-byte palette as three 16-byte channel tables in destination byte order; R8/RG8 keep luma in the first
            Span<byte> tables = stackalloc byte[48];
            for (int i = 0; packed && i < 16; i++)
            {
                uint c = palette[i];
                tables[i] = luma ? PixelRows.Luma((byte)c, (byte)(c >> 8), (byte)(c >> 16)) : (byte)c;
                tables[16 + i] = (byte)(c >> 8);
                tables[32 + i] = (byte)(c >> 16);
            }

            // 8-bit colour goes to R8/RG8 through blocks of RGBA8; everything else straight into the destination
            bool viaRgba = luma && !packed && !grey;
            int step = viaRgba ? 256 : width, size = layout == PixelLayout.R8 ? 1 : 2;
            Span<byte> rgba = stackalloc byte[1024];
            byte[] line = ArrayPool<byte>.Shared.Rent(lineBytes + LineSlack);
            byte[]? idx = packed ? ArrayPool<byte>.Shared.Rent(width + 256) : null;
            try
            {
                int pos = HeaderSize, end = trailer ? data.Length - TrailerSize : data.Length, filled = lineBytes, runLeft = 0;
                byte runValue = 0;
                for (int y = 0; y < info.height; y++)
                {
                    ReadLine(data, ref pos, end, line, ref filled, lineBytes, info.encoding == 1, ref runLeft, ref runValue);
                    Span<byte> row = destination.Slice(y * pitch);
                    if (packed)
                    {
                        if (bits == 1) PixelRows.BitIndices(line, bpl, planes, idx, width);
                        else PixelRows.PackedIndices(line, bits, idx, width);
                        PixelRows.LookupIndices(idx, tables, width, row, layout);
                        continue;
                    }
                    if (grey)
                    {
                        if (layout == PixelLayout.R8) line.AsSpan(0, width).CopyTo(row);
                        else if (luma) PixelRows.OpaqueGrey(line, row, width);
                        else PixelRows.FromGrey(line, row, width);
                        continue;
                    }
                    for (int x = 0; x < width; x += step)
                    {
                        int count = Math.Min(step, width - x);
                        Span<byte> pixels = viaRgba ? rgba : row;
                        if (rgb) InterleavePlanes(line.AsSpan(x), bpl, count, planes == 4, pixels, bgra);
                        else PixelRows.LookupRow(line.AsSpan(x), palette, count, pixels);
                        if (viaRgba) PixelRows.FromRgba(rgba, row.Slice(x * size), count, layout);
                    }
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(line);
                if (idx != null) ArrayPool<byte>.Shared.Return(idx);
            }
        }

        // Fills the first n bytes of line with one scanline's plane lines; the bytes from n to filled are the next one's.
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        private static void ReadLine(ReadOnlySpan<byte> data, ref int pos, int end, Span<byte> line, ref int filled, int n, bool rle, ref int runLeft, ref byte runValue)
        {
            if (line.Length < n + LineSlack) throw new ArgumentException("line has no slack after n bytes");
            int p = pos, i = filled - n;
            if (i > 0) line.Slice(n, i).CopyTo(line);
            filled = Math.Max(i, n);
            if (i >= n) return;
            if (!rle)
            {
                if (end - p < n) throw new ImageFormatException("PCX scanlines run past the end");
                data.Slice(p, n).CopyTo(line);
                pos = p + n;
                return;
            }
            ref byte s = ref MemoryMarshal.GetReference(data);
            ref byte d = ref MemoryMarshal.GetReference(line);
            if (runLeft > 0)
            {
                i = Math.Min(runLeft, n);
                line.Slice(0, i).Fill(runValue);
                runLeft -= i;
            }

            // store a vector of input as literals, keep the bytes before its first code, then decode that code
            if (Vector512.IsHardwareAccelerated && Avx512BW.IsSupported)
            {
                Vector512<byte> code = Vector512.Create((byte)0xC0);
                for (int last = end - 65; i < n && p <= last;)
                {
                    Vector512<byte> v = Vector512.LoadUnsafe(ref s, (nuint)p);
                    v.StoreUnsafe(ref d, (nuint)i);
                    int k = Math.Min(BitOperations.TrailingZeroCount(Vector512.GreaterThanOrEqual(v, code).ExtractMostSignificantBits()), n - i);
                    i += k;
                    p += k;
                    if (k < 64 && i < n) StoreRun(ref s, ref d, ref p, ref i, n, ref runLeft, ref runValue);
                }
            }
            if (Vector256.IsHardwareAccelerated && Avx2.IsSupported)
            {
                ReadBlocks(ref s, ref d, ref p, ref i, n, end);
                filled = Math.Max(i, n);
            }
            if (Vector128.IsHardwareAccelerated)
            {
                Vector128<byte> code = Vector128.Create((byte)0xC0);
                for (int last = end - 17; i < n && p <= last;)
                {
                    Vector128<byte> v = Vector128.LoadUnsafe(ref s, (nuint)p);
                    v.StoreUnsafe(ref d, (nuint)i);
                    int k = Math.Min(BitOperations.TrailingZeroCount(Vector128.GreaterThanOrEqual(v, code).ExtractMostSignificantBits() | 0x10000u), n - i);
                    i += k;
                    p += k;
                    if (k < 16 && i < n) StoreRun(ref s, ref d, ref p, ref i, n, ref runLeft, ref runValue);
                }
            }
            while (i < n)
            {
                if (p >= end) throw new ImageFormatException("PCX scanlines run past the end");
                byte b = Unsafe.Add(ref s, p++);
                if (b < 0xC0)
                {
                    Unsafe.Add(ref d, i++) = b;
                    continue;
                }
                if (p >= end) throw new ImageFormatException("PCX scanlines run past the end");
                byte v = Unsafe.Add(ref s, p++);
                int count = b & 0x3F, take = Math.Min(count, n - i);
                if (take == 1) Unsafe.Add(ref d, i) = v;
                else line.Slice(i, take).Fill(v);
                i += take;
                if (take < count)
                {
                    runLeft = count - take;
                    runValue = v;
                }
            }
            pos = p;
        }

        // Decodes 64 input bytes at a time while line is short of n bytes, ending up to 2016 bytes past n.
        [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
        private static void ReadBlocks(ref byte s, ref byte d, ref int pos, ref int filled, int n, int end)
        {
            const ulong Odd = 0xAAAAAAAAAAAAAAAA;
            Vector256<byte> top = Vector256.Create((byte)0xC0), single = Vector256.Create((byte)0xC1);
            bool deposit = FastDeposit;
            nint p = pos, i = filled, last = end - 130;
            Span<byte> scratch = stackalloc byte[192];
            ref byte packed = ref MemoryMarshal.GetReference(scratch), block = ref packed;
            while (i < n && p <= last)
            {
                block = ref Unsafe.Add(ref s, p);
                Vector256<byte> a = Vector256.LoadUnsafe(ref block), b = Vector256.LoadUnsafe(ref block, 32);
                ulong high = Vector256.GreaterThanOrEqual(a, top).ExtractMostSignificantBits() | (ulong)Vector256.GreaterThanOrEqual(b, top).ExtractMostSignificantBits() << 32;

                // in a stretch of bytes >= 0xC0 every other one is a code, the rest are its values
                ulong codes = (((high << 1 | Odd) - high) ^ Odd) & high;
                nint from = 0, size = 64;
                p += 64 + (nint)(codes >> 63);

                // where many codes are runs of one, drop those and leave their values as literals
                ulong ones = codes & (Vector256.Equals(a, single).ExtractMostSignificantBits() | (ulong)Vector256.Equals(b, single).ExtractMostSignificantBits() << 32);
                if (Bmi2.X64.IsSupported && deposit && BitOperations.PopCount(ones) > 5)
                {
                    ulong keep = ~ones;
                    size = 0;
                    for (int k = 0; k < 64; k += 8)
                    {
                        ulong bytes = Bmi2.X64.ParallelBitDeposit(keep >> k, 0x0101010101010101) * 0xFF;
                        Unsafe.WriteUnaligned(ref Unsafe.Add(ref packed, size), Bmi2.X64.ParallelBitExtract(Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref block, k)), bytes));
                        size += BitOperations.PopCount(bytes) >> 3;
                    }
                    Unsafe.Add(ref packed, size) = Unsafe.Add(ref block, 64);
                    size += (nint)(ones >> 63);
                    codes = Bmi2.X64.ParallelBitExtract(codes & keep, keep);
                    block = ref packed;
                }
                for (; codes != 0; codes &= codes - 1)
                {
                    nint at = BitOperations.TrailingZeroCount(codes);
                    Vector256.LoadUnsafe(ref Unsafe.Add(ref block, from)).StoreUnsafe(ref Unsafe.Add(ref d, i));
                    if (at - from > 32) Vector256.LoadUnsafe(ref Unsafe.Add(ref block, from + 32)).StoreUnsafe(ref Unsafe.Add(ref d, i + 32));
                    i += at - from;
                    Vector256<byte> fill = Vector256.Create(Unsafe.Add(ref block, at + 1));
                    fill.StoreUnsafe(ref Unsafe.Add(ref d, i));
                    fill.StoreUnsafe(ref Unsafe.Add(ref d, i + 32));
                    i += Unsafe.Add(ref block, at) & 0x3F;
                    from = at + 2;
                }
                if (from >= size) continue;
                Vector256.LoadUnsafe(ref Unsafe.Add(ref block, from)).StoreUnsafe(ref Unsafe.Add(ref d, i));
                Vector256.LoadUnsafe(ref Unsafe.Add(ref block, from + 32)).StoreUnsafe(ref Unsafe.Add(ref d, i + 32));
                i += size - from;
            }
            pos = (int)p;
            filled = (int)i;
        }

        private static int CpuFamily()
        {
            int eax = X86Base.CpuId(1, 0).Eax;
            return (eax >> 8 & 15) + (eax >> 20 & 255);
        }

        // Decodes the run code at p into line at i with whole-vector stores; a run past n carries to the next line.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void StoreRun(ref byte s, ref byte d, ref int p, ref int i, int n, ref int runLeft, ref byte runValue)
        {
            int count = Unsafe.Add(ref s, p) & 0x3F;
            byte value = Unsafe.Add(ref s, p + 1);
            p += 2;
            Vector128<byte> fill = Vector128.Create(value);
            fill.StoreUnsafe(ref d, (nuint)i);
            if (count > 16)
            {
                fill.StoreUnsafe(ref d, (nuint)i + 16);
                fill.StoreUnsafe(ref d, (nuint)i + 32);
                fill.StoreUnsafe(ref d, (nuint)i + 48);
            }
            int take = Math.Min(count, n - i);
            i += take;
            if (take < count)
            {
                runLeft = count - take;
                runValue = value;
            }
        }

        // Interleaves the R, G, B (and A) plane lines of one scanline into RGBA8, or BGRA8 when bgra is set.
        [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
        private static void InterleavePlanes(ReadOnlySpan<byte> line, int bpl, int width, bool alpha, Span<byte> row, bool bgra)
        {
            if (bpl < width || line.Length < bpl * (alpha ? 3 : 2) + width || row.Length < width * 4) throw new ArgumentException("line or row is shorter than width pixels");
            ref byte first = ref MemoryMarshal.GetReference(line);
            ref byte r = ref bgra ? ref Unsafe.Add(ref first, 2 * bpl) : ref first;
            ref byte g = ref Unsafe.Add(ref first, bpl);
            ref byte b = ref bgra ? ref first : ref Unsafe.Add(ref first, 2 * bpl);
            ref byte a = ref alpha ? ref Unsafe.Add(ref first, 3 * bpl) : ref first;
            ref byte d = ref MemoryMarshal.GetReference(row);
            nuint w = (nuint)width, x = 0;

            // zero-extend bytes to (r | g << 8) and (b | a << 8) shorts, then those to (rg | ba << 16) pixels
            if (Vector512.IsHardwareAccelerated && Avx512BW.IsSupported)
            {
                Vector512<ushort> opaque = Vector512.Create((ushort)0xFF00);
                for (; x + 64 <= w; x += 64)
                {
                    Vector512<byte> vr = Vector512.LoadUnsafe(ref r, x), vg = Vector512.LoadUnsafe(ref g, x), vb = Vector512.LoadUnsafe(ref b, x);
                    Vector512<byte> va = alpha ? Vector512.LoadUnsafe(ref a, x) : default;
                    Vector512<ushort> rgL = Vector512.WidenLower(vr) | Vector512.WidenLower(vg) << 8, rgH = Vector512.WidenUpper(vr) | Vector512.WidenUpper(vg) << 8;
                    Vector512<ushort> baL = Vector512.WidenLower(vb) | (alpha ? Vector512.WidenLower(va) << 8 : opaque);
                    Vector512<ushort> baH = Vector512.WidenUpper(vb) | (alpha ? Vector512.WidenUpper(va) << 8 : opaque);
                    nuint di = x * 4;
                    (Vector512.WidenLower(rgL) | Vector512.WidenLower(baL) << 16).AsByte().StoreUnsafe(ref d, di);
                    (Vector512.WidenUpper(rgL) | Vector512.WidenUpper(baL) << 16).AsByte().StoreUnsafe(ref d, di + 64);
                    (Vector512.WidenLower(rgH) | Vector512.WidenLower(baH) << 16).AsByte().StoreUnsafe(ref d, di + 128);
                    (Vector512.WidenUpper(rgH) | Vector512.WidenUpper(baH) << 16).AsByte().StoreUnsafe(ref d, di + 192);
                }
            }
            if (Vector256.IsHardwareAccelerated && Avx2.IsSupported)
            {
                Vector256<ushort> opaque = Vector256.Create((ushort)0xFF00);
                for (; x + 32 <= w; x += 32)
                {
                    Vector256<byte> vr = Vector256.LoadUnsafe(ref r, x), vg = Vector256.LoadUnsafe(ref g, x), vb = Vector256.LoadUnsafe(ref b, x);
                    Vector256<byte> va = alpha ? Vector256.LoadUnsafe(ref a, x) : default;
                    Vector256<ushort> rgL = Vector256.WidenLower(vr) | Vector256.WidenLower(vg) << 8, rgH = Vector256.WidenUpper(vr) | Vector256.WidenUpper(vg) << 8;
                    Vector256<ushort> baL = Vector256.WidenLower(vb) | (alpha ? Vector256.WidenLower(va) << 8 : opaque);
                    Vector256<ushort> baH = Vector256.WidenUpper(vb) | (alpha ? Vector256.WidenUpper(va) << 8 : opaque);
                    nuint di = x * 4;
                    (Vector256.WidenLower(rgL) | Vector256.WidenLower(baL) << 16).AsByte().StoreUnsafe(ref d, di);
                    (Vector256.WidenUpper(rgL) | Vector256.WidenUpper(baL) << 16).AsByte().StoreUnsafe(ref d, di + 32);
                    (Vector256.WidenLower(rgH) | Vector256.WidenLower(baH) << 16).AsByte().StoreUnsafe(ref d, di + 64);
                    (Vector256.WidenUpper(rgH) | Vector256.WidenUpper(baH) << 16).AsByte().StoreUnsafe(ref d, di + 96);
                }
            }
            if (Vector128.IsHardwareAccelerated)
            {
                Vector128<ushort> opaque = Vector128.Create((ushort)0xFF00);
                for (; x + 16 <= w; x += 16)
                {
                    Vector128<byte> vr = Vector128.LoadUnsafe(ref r, x), vg = Vector128.LoadUnsafe(ref g, x), vb = Vector128.LoadUnsafe(ref b, x);
                    Vector128<byte> va = alpha ? Vector128.LoadUnsafe(ref a, x) : default;
                    Vector128<ushort> rgL = Vector128.WidenLower(vr) | Vector128.WidenLower(vg) << 8, rgH = Vector128.WidenUpper(vr) | Vector128.WidenUpper(vg) << 8;
                    Vector128<ushort> baL = Vector128.WidenLower(vb) | (alpha ? Vector128.WidenLower(va) << 8 : opaque);
                    Vector128<ushort> baH = Vector128.WidenUpper(vb) | (alpha ? Vector128.WidenUpper(va) << 8 : opaque);
                    nuint di = x * 4;
                    (Vector128.WidenLower(rgL) | Vector128.WidenLower(baL) << 16).AsByte().StoreUnsafe(ref d, di);
                    (Vector128.WidenUpper(rgL) | Vector128.WidenUpper(baL) << 16).AsByte().StoreUnsafe(ref d, di + 16);
                    (Vector128.WidenLower(rgH) | Vector128.WidenLower(baH) << 16).AsByte().StoreUnsafe(ref d, di + 32);
                    (Vector128.WidenUpper(rgH) | Vector128.WidenUpper(baH) << 16).AsByte().StoreUnsafe(ref d, di + 48);
                }
            }
            for (; x < w; x++)
            {
                Unsafe.Add(ref d, x * 4) = Unsafe.Add(ref r, x);
                Unsafe.Add(ref d, x * 4 + 1) = Unsafe.Add(ref g, x);
                Unsafe.Add(ref d, x * 4 + 2) = Unsafe.Add(ref b, x);
                Unsafe.Add(ref d, x * 4 + 3) = alpha ? Unsafe.Add(ref a, x) : (byte)255;
            }
        }

        private static bool TryReadInfo(ReadOnlySpan<byte> data, out Info info)
        {
            info = default;
            if (data.Length < HeaderSize || data[0] != 0x0A || data[1] > 5 || data[2] > 1) return false;
            info.encoding = data[2];
            info.bits = data[3];
            info.planes = data[65];
            info.bytesPerLine = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(66));
            int xmin = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(4)), ymin = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(6));
            int xmax = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(8)), ymax = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(10));
            info.width = xmax - xmin + 1;
            info.height = ymax - ymin + 1;
            bool known = info.bits == 1 ? info.planes >= 1 && info.planes <= 4
                : info.bits == 2 || info.bits == 4 ? info.planes == 1
                : info.bits == 8 && (info.planes == 1 || info.planes == 3 || info.planes == 4);
            return known && info.width > 0 && info.height > 0 && info.bytesPerLine * 8L >= (long)info.width * info.bits;
        }
    }
}
