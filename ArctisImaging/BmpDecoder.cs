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
    // Windows bitmaps: core, info and V4/V5 headers; 1/4/8-bit palettes, RLE4/RLE8, 16/24/32-bit, plain or bit fields.
    internal static class BmpDecoder
    {
        internal const int FileHeaderSize = 14;
        private const uint Rgb = 0, Rle8 = 1, Rle4 = 2, BitFields = 3, AlphaBitFields = 6;

        private struct Info
        {
            public int headerSize, width, height, bitCount, paletteCount, masksAfterHeader;
            public bool topDown;
            public uint compression, rMask, gMask, bMask, aMask;
        }

        internal static bool TryReadFileHeader(ReadOnlySpan<byte> data, out ImageHeader header)
        {
            header = default;
            if (data.Length < FileHeaderSize + 12 || data[0] != (byte)'B' || data[1] != (byte)'M') return false;
            if (!TryReadDibHeader(data.Slice(FileHeaderSize), out ImageHeader dib)) return false;
            header = new ImageHeader(ImageFormat.Bmp, dib.Width, dib.Height, dib.Channels, dib.BitDepth, dib.HasAlpha);
            return true;
        }

        internal static bool TryReadDibHeader(ReadOnlySpan<byte> dib, out ImageHeader header)
        {
            header = default;
            if (!TryReadInfo(dib, out Info info)) return false;
            int channels = info.bitCount == 32 ? 4 : 3;
            int depth = info.bitCount == 16 ? 5 : 8;
            header = new ImageHeader(ImageFormat.Dib, info.width, info.height, channels, depth, info.bitCount == 32);
            return true;
        }

        // Decodes pixel rows; pixelOffset is from the start of the DIB header, or -1 to follow the palette.
        internal static void Decode(ReadOnlySpan<byte> dib, int pixelOffset, Span<byte> destination, int pitch, PixelLayout layout) =>
            Decode(dib, pixelOffset, destination, pitch, layout, false);

        // An icon entry's DIB: its header holds twice the height, and a 1-bit AND mask follows the colour rows.
        internal static void DecodeIcon(ReadOnlySpan<byte> dib, Span<byte> destination, int pitch, PixelLayout layout) =>
            Decode(dib, -1, destination, pitch, layout, true);

        private static void Decode(ReadOnlySpan<byte> dib, int pixelOffset, Span<byte> destination, int pitch, PixelLayout layout, bool icon)
        {
            if (!TryReadInfo(dib, out Info info)) throw new ImageFormatException("bitmap header is invalid");
            if (icon)
            {
                info.height /= 2;
                info.topDown = false;
            }
            bool rle = info.compression == Rle8 || info.compression == Rle4;
            if (info.compression != Rgb && info.compression != BitFields && info.compression != AlphaBitFields && !rle)
                throw new NotSupportedException($"bitmap compression {info.compression} is not supported");
            if ((info.compression == BitFields || info.compression == AlphaBitFields) && info.bitCount != 16 && info.bitCount != 32)
                throw new ImageFormatException("bitmap bit fields need 16 or 32 bits per pixel");
            if (rle && info.bitCount != (info.compression == Rle8 ? 8 : 4))
                throw new ImageFormatException($"bitmap RLE{(info.compression == Rle8 ? 8 : 4)} needs {(info.compression == Rle8 ? 8 : 4)} bits per pixel");

            int entrySize = info.headerSize == 12 ? 3 : 4;
            int paletteStart = info.headerSize + info.masksAfterHeader;
            if (pixelOffset < 0) pixelOffset = paletteStart + info.paletteCount * entrySize;
            long stride = ((long)info.width * info.bitCount + 31) / 32 * 4;
            long rowBytes = ((long)info.width * info.bitCount + 7) / 8;
            if (pixelOffset < paletteStart || (rle ? pixelOffset > dib.Length : pixelOffset + stride * (info.height - 1) + rowBytes > dib.Length))
                throw new ImageFormatException("bitmap pixel data runs past the end");
            if (paletteStart + (long)info.paletteCount * entrySize > dib.Length) throw new ImageFormatException("bitmap palette runs past the end");

            // palette entries as destination pixels; entries past the count are opaque black
            Span<uint> palette = stackalloc uint[256];
            for (int i = 0; info.bitCount <= 8 && i < 256; i++)
            {
                int r = 0, g = 0, b = 0;
                if (i < info.paletteCount)
                {
                    ReadOnlySpan<byte> e = dib.Slice(paletteStart + i * entrySize);
                    r = e[2];
                    g = e[1];
                    b = e[0];
                }
                palette[i] = layout switch
                {
                    PixelLayout.BGRA8 => (uint)(b | g << 8 | r << 16) | 0xFF000000u,
                    PixelLayout.R8 => PixelRows.Luma(r, g, b),
                    PixelLayout.RG8 => PixelRows.Luma(r, g, b) | 0xFF00u,
                    _ => (uint)(r | g << 8 | b << 16) | 0xFF000000u,
                };
            }
            Span<byte> tables = stackalloc byte[256];
            bool grey = info.bitCount <= 8 && FillTables(palette, tables, info.bitCount, layout);
            if (rle)
            {
                DecodeRle(dib.Slice(pixelOffset), info, palette, tables, grey, destination, pitch, layout);
                return;
            }

            ReadOnlySpan<byte> pixels = dib.Slice(pixelOffset);

            // a 32-bit bitmap whose alpha is all zero has no alpha, not a transparent picture, so it decodes opaque
            bool anyAlpha = info.bitCount == 32 && info.aMask != 0 && layout != PixelLayout.R8 && PixelRows.HasAnyAlpha(pixels.Slice(0, (int)stride * info.height), info.aMask);
            if (info.bitCount == 32 && !anyAlpha) info.aMask = 0;
            if (info.bitCount <= 8) DecodeIndexed(pixels, info, (int)stride, palette, tables, grey, destination, pitch, layout);
            else DecodeRows(pixels, info, (int)stride, destination, pitch, layout);

            // an icon's AND mask gives the alpha unless its 32-bit colour rows carry alpha of their own
            long maskStart = pixelOffset + stride * info.height, maskStride = ((long)info.width + 31) / 32 * 4;
            if (icon && !anyAlpha && maskStart + maskStride * info.height <= dib.Length)
                for (int row = 0; row < info.height; row++)
                    ApplyMask(dib.Slice((int)(maskStart + row * maskStride)), destination.Slice((info.height - 1 - row) * pitch), info.width, layout, info.aMask == 0);
        }

        // Rows of 16, 24 or 32-bit pixels straight into the destination.
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        private static void DecodeRows(ReadOnlySpan<byte> pixels, in Info info, int stride, Span<byte> destination, int pitch, PixelLayout layout)
        {
            int width = info.width, height = info.height, bits = info.bitCount, bytes = bits / 8, size = ImageCodec.BytesPerPixel(layout);
            bool opaque = info.aMask == 0;
            bool bgra = bits == 32 && info.rMask == 0x00FF0000 && info.gMask == 0x0000FF00 && info.bMask == 0x000000FF && (opaque || info.aMask == 0xFF000000);
            bool wideGreen = info.gMask == 0x07E0;
            bool direct16 = bits == 16 && opaque && info.bMask == 0x1F && (info.rMask == 0x7C00 && info.gMask == 0x03E0 || info.rMask == 0xF800 && wideGreen);

            bool direct = bits == 24 || bgra || direct16;
            Fields fields = default;
            if (!direct) ReadFields(info, layout, ref fields);

            // luma is taken from RGBA8 pixels, 256 at a time, except where RowFields writes it itself
            bool viaRgba = size < 4 && (direct || fields.wholeBytes || fields.runs16);
            PixelLayout made = viaRgba ? PixelLayout.RGBA8 : layout;
            int step = viaRgba ? 256 : width;
            Span<byte> rgba = stackalloc byte[1024];
            for (int row = 0; row < height; row++)
            {
                ReadOnlySpan<byte> line = pixels.Slice(row * stride);
                Span<byte> output = destination.Slice((info.topDown ? row : height - 1 - row) * pitch);
                for (int x = 0; x < width; x += step)
                {
                    int count = Math.Min(step, width - x);
                    ReadOnlySpan<byte> src = line.Slice(x * bytes);
                    Span<byte> dst = viaRgba ? rgba : output;
                    if (bits == 24) PixelRows.Row24(src, dst, count, made);
                    else if (bgra) PixelRows.Row32(src, dst, count, made, opaque);
                    else if (direct16) PixelRows.Row16(src, dst, count, made, wideGreen);
                    else FieldRow(src, dst, count, bits == 32, fields, size);
                    if (viaRgba) PixelRows.FromRgba(rgba, output.Slice(x * size), count, layout);
                }
            }
        }

        // The channels of a bit-field pixel in destination order: first and third land in bytes 0 and 2, red and blue for luma.
        private struct Fields
        {
            public Field first, g, third, a;
            public bool wholeBytes, runs16;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void ReadFields(in Info info, PixelLayout layout, ref Fields f)
        {
            Field r = new Field(info.rMask), b = new Field(info.bMask);
            f.first = layout == PixelLayout.BGRA8 ? b : r;
            f.g = new Field(info.gMask);
            f.third = layout == PixelLayout.BGRA8 ? r : b;
            f.a = new Field(info.aMask);
            f.wholeBytes = info.bitCount == 32 && r.at >= 0 && f.g.at >= 0 && b.at >= 0 && (info.aMask == 0 || f.a.at >= 0);
            f.runs16 = Avx2.IsSupported && info.bitCount == 16 && r.isRun16 && f.g.isRun16 && b.isRun16 && f.a.isRun16;
        }

        // One row of bit-field pixels through the fastest kernel its masks allow.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void FieldRow(ReadOnlySpan<byte> src, Span<byte> dst, int width, bool wide, in Fields f, int size)
        {
            if (f.wholeBytes) OrderRow(src, dst, width, f.first.at, f.g.at, f.third.at, f.a.at);
            else if (f.runs16) RowFields16(src, dst, width, f.first, f.g, f.third, f.a);
            else RowFields(src, dst, width, wide, f.first, f.g, f.third, f.a, size);
        }

        // Rows of 1/4/8-bit palette indices straight into the destination.
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        private static void DecodeIndexed(ReadOnlySpan<byte> pixels, in Info info, int stride, ReadOnlySpan<uint> palette, ReadOnlySpan<byte> tables, bool grey, Span<byte> destination, int pitch, PixelLayout layout)
        {
            int bits = info.bitCount, width = info.width, height = info.height, size = ImageCodec.BytesPerPixel(layout);
            int rowBytes = (width * bits + 7) >> 3;

            byte[]? line = bits < 8 ? ArrayPool<byte>.Shared.Rent(rowBytes + 64) : null;
            byte[]? idx = bits < 8 ? ArrayPool<byte>.Shared.Rent(width + 256) : null;
            try
            {
                for (int row = 0; row < height; row++)
                {
                    ReadOnlySpan<byte> src = pixels.Slice(row * stride, rowBytes);
                    Span<byte> dst = destination.Slice((info.topDown ? row : height - 1 - row) * pitch);
                    if (bits == 8)
                    {
                        Lookup(src, palette, tables, grey, width, dst, size);
                        continue;
                    }
                    src.CopyTo(line);
                    if (bits == 1) PixelRows.BitIndices(line, rowBytes, 1, idx, width);
                    else PixelRows.PackedIndices(line, 4, idx, width);
                    PixelRows.LookupIndices(idx, tables, width, dst, layout);
                }
            }
            finally
            {
                if (line != null) ArrayPool<byte>.Shared.Return(line);
                if (idx != null) ArrayPool<byte>.Shared.Return(idx);
            }
        }

        // 32-bit pixels with their bytes c0, c1, c2 and a in that order; a negative a writes opaque alpha.
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        private static void OrderRow(ReadOnlySpan<byte> src, Span<byte> dst, int width, int c0, int c1, int c2, int a)
        {
            if (src.Length < width * 4 || dst.Length < width * 4) throw new ArgumentException("src or dst is shorter than width pixels");
            ref byte s = ref MemoryMarshal.GetReference(src);
            ref byte d = ref MemoryMarshal.GetReference(dst);
            nuint n = (nuint)width * 4, i = 0;
            uint opaque = a < 0 ? 0xFF000000u : 0;
            if (Ssse3.IsSupported)
            {
                Vector128<byte> order = (Vector128.Create((uint)(c0 | c1 << 8 | c2 << 16) | (a < 0 ? 0x80u : (uint)a) << 24) + Vector128.Create(0u, 0x04040404u, 0x08080808u, 0x0C0C0C0Cu)).AsByte();
                Vector128<byte> alpha = Vector128.Create(opaque).AsByte();
                if (Avx2.IsSupported)
                {
                    Vector256<byte> order2 = Vector256.Create(order, order), alpha2 = Vector256.Create(alpha, alpha);
                    for (; i + 64 <= n; i += 64)
                    {
                        Vector256<byte> v0 = Vector256.LoadUnsafe(ref s, i), v1 = Vector256.LoadUnsafe(ref s, i + 32);
                        (Avx2.Shuffle(v0, order2) | alpha2).StoreUnsafe(ref d, i);
                        (Avx2.Shuffle(v1, order2) | alpha2).StoreUnsafe(ref d, i + 32);
                    }
                }
                for (; i + 16 <= n; i += 16) (Ssse3.Shuffle(Vector128.LoadUnsafe(ref s, i), order) | alpha).StoreUnsafe(ref d, i);
            }
            for (; i < n; i += 4)
            {
                ref byte p = ref Unsafe.Add(ref s, i);
                uint v = Unsafe.Add(ref p, c0) | (uint)Unsafe.Add(ref p, c1) << 8 | (uint)Unsafe.Add(ref p, c2) << 16 | opaque;
                if (a >= 0) v |= (uint)Unsafe.Add(ref p, a) << 24;
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref d, i), v);
            }
        }

        // 16-bit pixels whose fields are single runs of bits, as pixels of four bytes.
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        private static void RowFields16(ReadOnlySpan<byte> src, Span<byte> dst, int width, in Field first, in Field g, in Field third, in Field a)
        {
            if (src.Length < width * 2 || dst.Length < width * 4) throw new ArgumentException("src or dst is shorter than width pixels");
            ref byte s = ref MemoryMarshal.GetReference(src);
            ref byte d = ref MemoryMarshal.GetReference(dst);
            Vector128<ushort> up0 = Vector128.CreateScalar(first.toTop), up1 = Vector128.CreateScalar(g.toTop), up2 = Vector128.CreateScalar(third.toTop), up3 = Vector128.CreateScalar(a.toTop);
            Vector256<ushort> top0 = Vector256.Create(first.top), top1 = Vector256.Create(g.top), top2 = Vector256.Create(third.top), top3 = Vector256.Create(a.top);
            Vector256<ushort> widen0 = Vector256.Create(first.widen), widen1 = Vector256.Create(g.widen), widen2 = Vector256.Create(third.widen), widen3 = Vector256.Create(a.widen);
            Vector256<ushort> opaque = Vector256.Create(a.mask == 0 ? (ushort)255 : (ushort)0);

            // a field shifted to the top of its lane times 256 * (1 + 2^-n + 2^-2n + ...) has its replicated byte in the high half
            int x = 0;
            for (; x + 16 <= width; x += 16)
            {
                Vector256<ushort> v = Avx2.Permute4x64(Vector256.LoadUnsafe(ref s, (nuint)x * 2).AsUInt64(), 0xD8).AsUInt16();
                Vector256<ushort> c0 = Avx2.MultiplyHigh(Avx2.ShiftLeftLogical(v, up0) & top0, widen0);
                Vector256<ushort> c1 = Avx2.MultiplyHigh(Avx2.ShiftLeftLogical(v, up1) & top1, widen1);
                Vector256<ushort> c2 = Avx2.MultiplyHigh(Avx2.ShiftLeftLogical(v, up2) & top2, widen2);
                Vector256<ushort> c3 = Avx2.MultiplyHigh(Avx2.ShiftLeftLogical(v, up3) & top3, widen3) | opaque;
                Vector256<ushort> lo = c0 | c1 << 8, hi = c2 | c3 << 8;
                Avx2.UnpackLow(lo, hi).AsByte().StoreUnsafe(ref d, (nuint)x * 4);
                Avx2.UnpackHigh(lo, hi).AsByte().StoreUnsafe(ref d, (nuint)x * 4 + 32);
            }
            if (x < width) RowFields(src.Slice(x * 2), dst.Slice(x * 4), width - x, false, first, g, third, a, 4);
        }

        // Writes width bit-field pixels of 16 or 32 bits as pixels of size bytes; first and third are the channels
        // that land in bytes 0 and 2, red and blue for luma.
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        private static void RowFields(ReadOnlySpan<byte> src, Span<byte> dst, int width, bool wide, in Field first, in Field g, in Field third, in Field a, int size)
        {
            if (src.Length < width * (wide ? 4 : 2) || dst.Length < width * size) throw new ArgumentException("src or dst is shorter than width pixels");
            ref byte s = ref MemoryMarshal.GetReference(src);
            ref byte d = ref MemoryMarshal.GetReference(dst);
            nuint x = 0, w = (nuint)width;

            // each tier loads its pixels as 32-bit lanes, 16-bit pixels widened, then extracts and packs two vectors
            if (Vector512.IsHardwareAccelerated)
                for (; x + 32 <= w; x += 32)
                {
                    Vector512<uint> v0, v1;
                    if (wide)
                    {
                        v0 = Vector512.LoadUnsafe(ref Unsafe.As<byte, uint>(ref s), x);
                        v1 = Vector512.LoadUnsafe(ref Unsafe.As<byte, uint>(ref s), x + 16);
                    }
                    else (v0, v1) = Vector512.Widen(Vector512.LoadUnsafe(ref Unsafe.As<byte, ushort>(ref s), x));
                    Emit(v0, ref d, x, first, g, third, a, size);
                    Emit(v1, ref d, x + 16, first, g, third, a, size);
                }
            if (Vector256.IsHardwareAccelerated)
                for (; x + 16 <= w; x += 16)
                {
                    Vector256<uint> v0, v1;
                    if (wide)
                    {
                        v0 = Vector256.LoadUnsafe(ref Unsafe.As<byte, uint>(ref s), x);
                        v1 = Vector256.LoadUnsafe(ref Unsafe.As<byte, uint>(ref s), x + 8);
                    }
                    else (v0, v1) = Vector256.Widen(Vector256.LoadUnsafe(ref Unsafe.As<byte, ushort>(ref s), x));
                    Emit(v0, ref d, x, first, g, third, a, size);
                    Emit(v1, ref d, x + 8, first, g, third, a, size);
                }
            if (Vector128.IsHardwareAccelerated)
                for (; x + 8 <= w; x += 8)
                {
                    Vector128<uint> v0, v1;
                    if (wide)
                    {
                        v0 = Vector128.LoadUnsafe(ref Unsafe.As<byte, uint>(ref s), x);
                        v1 = Vector128.LoadUnsafe(ref Unsafe.As<byte, uint>(ref s), x + 4);
                    }
                    else (v0, v1) = Vector128.Widen(Vector128.LoadUnsafe(ref Unsafe.As<byte, ushort>(ref s), x));
                    Emit(v0, ref d, x, first, g, third, a, size);
                    Emit(v1, ref d, x + 4, first, g, third, a, size);
                }
            for (; x < w; x++)
            {
                uint v = wide ? Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref s, x * 4)) : Unsafe.ReadUnaligned<ushort>(ref Unsafe.Add(ref s, x * 2));
                byte c0 = first.Extract(v), c1 = g.Extract(v), c2 = third.Extract(v), alpha = a.mask == 0 ? (byte)255 : a.Extract(v);
                if (size == 4) Unsafe.WriteUnaligned(ref Unsafe.Add(ref d, x * 4), c0 | (uint)c1 << 8 | (uint)c2 << 16 | (uint)alpha << 24);
                else if (size == 2) Unsafe.WriteUnaligned(ref Unsafe.Add(ref d, x * 2), (ushort)(PixelRows.Luma(c0, c1, c2) | alpha << 8));
                else Unsafe.Add(ref d, x) = PixelRows.Luma(c0, c1, c2);
            }
        }

        // One vector of pixels from 32-bit lanes into the destination at pixel x.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void Emit(Vector512<uint> v, ref byte d, nuint x, in Field first, in Field g, in Field third, in Field a, int size)
        {
            Vector512<uint> c0 = first.Extract(v), c1 = g.Extract(v), c2 = third.Extract(v);
            if (size == 1)
            {
                Vector512<ushort> grey = Vector512.Narrow(Luma(c0, c1, c2), Luma(c0, c1, c2));
                Vector512.Narrow(grey, grey).GetLower().GetLower().StoreUnsafe(ref d, x);
                return;
            }
            Vector512<uint> alpha = a.mask == 0 ? Vector512.Create(255u) : a.Extract(v);
            if (size == 4)
            {
                (c0 | c1 << 8 | c2 << 16 | alpha << 24).StoreUnsafe(ref Unsafe.As<byte, uint>(ref d), x);
                return;
            }
            Vector512<uint> pair = Luma(c0, c1, c2) | alpha << 8;
            Vector512.Narrow(pair, pair).GetLower().StoreUnsafe(ref Unsafe.As<byte, ushort>(ref d), x);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void Emit(Vector256<uint> v, ref byte d, nuint x, in Field first, in Field g, in Field third, in Field a, int size)
        {
            Vector256<uint> c0 = first.Extract(v), c1 = g.Extract(v), c2 = third.Extract(v);
            if (size == 1)
            {
                Vector256<ushort> grey = Vector256.Narrow(Luma(c0, c1, c2), Luma(c0, c1, c2));
                Vector256.Narrow(grey, grey).GetLower().GetLower().StoreUnsafe(ref d, x);
                return;
            }
            Vector256<uint> alpha = a.mask == 0 ? Vector256.Create(255u) : a.Extract(v);
            if (size == 4)
            {
                (c0 | c1 << 8 | c2 << 16 | alpha << 24).StoreUnsafe(ref Unsafe.As<byte, uint>(ref d), x);
                return;
            }
            Vector256<uint> pair = Luma(c0, c1, c2) | alpha << 8;
            Vector256.Narrow(pair, pair).GetLower().StoreUnsafe(ref Unsafe.As<byte, ushort>(ref d), x);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void Emit(Vector128<uint> v, ref byte d, nuint x, in Field first, in Field g, in Field third, in Field a, int size)
        {
            Vector128<uint> c0 = first.Extract(v), c1 = g.Extract(v), c2 = third.Extract(v);
            if (size == 1)
            {
                Vector128<ushort> grey = Vector128.Narrow(Luma(c0, c1, c2), Luma(c0, c1, c2));
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref d, x), Vector128.Narrow(grey, grey).AsUInt32().ToScalar());
                return;
            }
            Vector128<uint> alpha = a.mask == 0 ? Vector128.Create(255u) : a.Extract(v);
            if (size == 4)
            {
                (c0 | c1 << 8 | c2 << 16 | alpha << 24).StoreUnsafe(ref Unsafe.As<byte, uint>(ref d), x);
                return;
            }
            Vector128<uint> pair = Luma(c0, c1, c2) | alpha << 8;
            Vector128.Narrow(pair, pair).GetLower().StoreUnsafe(ref Unsafe.As<byte, ushort>(ref d), x);
        }

        // Rec. 709 luma of 8-bit red, green and blue lanes, as PixelRows.Luma.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector512<uint> Luma(Vector512<uint> r, Vector512<uint> g, Vector512<uint> b) => (r * (uint)PixelRows.LumaR + g * (uint)PixelRows.LumaG + b * (uint)PixelRows.LumaB + Vector512.Create(32768u)) >> 16;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector256<uint> Luma(Vector256<uint> r, Vector256<uint> g, Vector256<uint> b) => (r * (uint)PixelRows.LumaR + g * (uint)PixelRows.LumaG + b * (uint)PixelRows.LumaB + Vector256.Create(32768u)) >> 16;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector128<uint> Luma(Vector128<uint> r, Vector128<uint> g, Vector128<uint> b) => (r * (uint)PixelRows.LumaR + g * (uint)PixelRows.LumaG + b * (uint)PixelRows.LumaB + Vector128.Create(32768u)) >> 16;

        // RLE8 or RLE4 runs, literal runs and escapes into a row of indices, looked up into the destination at each escape;
        // pixels a delta or end of line skips are cleared to transparent black, and a stream cut short decodes what it holds.
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        private static void DecodeRle(ReadOnlySpan<byte> src, in Info info, ReadOnlySpan<uint> palette, ReadOnlySpan<byte> tables, bool grey, Span<byte> destination, int pitch, PixelLayout layout)
        {
            int width = info.width, size = ImageCodec.BytesPerPixel(layout);
            if (destination.Length < (long)(info.height - 1) * pitch + width * size) throw new ArgumentException("destination is shorter than the bitmap");
            bool four = info.compression == Rle4;
            // a run or literal starts before width and writes at most 255 pixels plus a vector
            byte[] indices = ArrayPool<byte>.Shared.Rent(width + 320);
            try
            {
                ref byte s = ref MemoryMarshal.GetReference(src);
                ref byte line = ref MemoryMarshal.GetArrayDataReference(indices);
                Vector128<byte> low = Vector128.Create((byte)15);
                long filled = 0;
                int i = 0, x = 0, row = 0, from = 0, round = four ? 3 : 1, halve = four ? 2 : 1;
                while (i + 1 < src.Length && row < info.height)
                {
                    // short runs and literals: a run repeats its index byte, a literal reads its own bytes, and a mask picks,
                    // so neither is a branch; both write 32 indices
                    while (x < width && i + 34 <= src.Length)
                    {
                        int op = Unsafe.ReadUnaligned<ushort>(ref Unsafe.Add(ref s, (nuint)i)), value = op >> 8, run = op & 255;
                        int isLiteral = (run - 1) >> 31, length = run | value & isLiteral;
                        if (length > 32 || op < 0x300 && run == 0) break;
                        Vector128<byte> pick = Vector128.Create(isLiteral).AsByte(), repeat = Vector128.Create((byte)value);
                        Vector128<byte> p0 = Vector128.ConditionalSelect(pick, Vector128.LoadUnsafe(ref s, (nuint)i + 2), repeat);
                        ref byte d = ref Unsafe.Add(ref line, (nuint)x);
                        if (four) StoreNibbles(p0, low, ref d);
                        else
                        {
                            p0.StoreUnsafe(ref d);
                            Vector128.ConditionalSelect(pick, Vector128.LoadUnsafe(ref s, (nuint)i + 18), repeat).StoreUnsafe(ref d, 16);
                        }
                        x += length;
                        i += 2 + ((value + round >> halve << 1) & isLiteral);
                    }
                    x = Math.Min(x, width);
                    if (i + 1 >= src.Length) break;

                    int n = Unsafe.Add(ref s, i), v = Unsafe.Add(ref s, i + 1);
                    i += 2;
                    if (n == 0 && v < 3)
                    {
                        if (v == 1 || v == 2 && i + 1 >= src.Length) break;
                        FlushRle(indices, from, Math.Min(x, width), row, ref filled, info, palette, tables, grey, destination, pitch, layout);
                        if (v == 0)
                        {
                            x = 0;
                            row++;
                        }
                        else
                        {
                            x = Math.Min(x + src[i], width);
                            row += src[i + 1];
                            i += 2;
                        }
                        from = x;
                        continue;
                    }

                    int count = n > 0 ? n : v, bytes = n > 0 ? 0 : four ? (v + 1) >> 1 : v;
                    if (x < width)
                    {
                        ref byte d = ref Unsafe.Add(ref line, x);
                        if (n >= 128 && size == 4 && !four)
                        {
                            FlushRle(indices, from, x, row, ref filled, info, palette, tables, grey, destination, pitch, layout);
                            from = Math.Min(x + n, width);
                            MemoryMarshal.Cast<byte, uint>(Reach(destination, ref filled, x, row, from - x, info, pitch, size)).Fill(palette[v]);
                        }
                        else if (n > 0)
                        {
                            Vector128<byte> repeat = Vector128.Create((byte)v);
                            for (int k = 0; k < n; k += 32)
                                if (four) StoreNibbles(repeat, low, ref Unsafe.Add(ref d, k));
                                else Vector256.Create(repeat, repeat).StoreUnsafe(ref d, (nuint)k);
                        }
                        else
                        {
                            if (i + bytes > src.Length) throw new ImageFormatException("bitmap RLE literal runs past the end");
                            if (!four) src.Slice(i, count).CopyTo(indices.AsSpan(x));
                            else
                            {
                                int k = 0;
                                for (; k < count && i + (k >> 1) + 16 <= src.Length; k += 32) StoreNibbles(Vector128.LoadUnsafe(ref s, (nuint)(i + (k >> 1))), low, ref Unsafe.Add(ref d, k));
                                for (; k < count; k++) Unsafe.Add(ref d, k) = (byte)((k & 1) == 0 ? src[i + (k >> 1)] >> 4 : src[i + (k >> 1)] & 15);
                            }
                        }
                    }
                    else if (i + bytes > src.Length) throw new ImageFormatException("bitmap RLE literal runs past the end");
                    x = Math.Min(x + count, width);
                    i += (bytes + 1) & ~1;
                }
                if (row < info.height) FlushRle(indices, from, x, row, ref filled, info, palette, tables, grey, destination, pitch, layout);
                ClearRange(destination, filled, (long)width * info.height, info, pitch, size);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(indices);
            }
        }

        // 32 indices from 16 bytes of index pairs.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void StoreNibbles(Vector128<byte> pairs, Vector128<byte> low, ref byte d)
        {
            Vector128<ushort> l = Vector128.WidenLower(pairs), h = Vector128.WidenUpper(pairs);
            ((l >> 4 | l << 8).AsByte() & low).StoreUnsafe(ref d);
            ((h >> 4 | h << 8).AsByte() & low).StoreUnsafe(ref d, 16);
        }

        // Looks up the indices of stream pixels from up to to of a row, after clearing every pixel the stream skipped before them.
        private static void FlushRle(byte[] indices, int from, int to, int row, ref long filled, in Info info, ReadOnlySpan<uint> palette, ReadOnlySpan<byte> tables, bool grey, Span<byte> destination, int pitch, PixelLayout layout)
        {
            if (from >= to) return;
            int size = ImageCodec.BytesPerPixel(layout), count = to - from;
            Span<byte> dst = Reach(destination, ref filled, from, row, count, info, pitch, size);
            if (info.compression == Rle4) PixelRows.LookupIndices(indices.AsSpan(from), tables, count, dst, layout);
            else Lookup(indices.AsSpan(from), palette, tables, grey, count, dst, size);
        }

        // The destination's count pixels at stream pixel (x, row), after clearing every pixel the stream skipped to get there.
        private static Span<byte> Reach(Span<byte> destination, ref long filled, int x, int row, int count, in Info info, int pitch, int size)
        {
            long at = (long)row * info.width + x;
            if (at > filled) ClearRange(destination, filled, at, info, pitch, size);
            filled = at + count;
            return destination.Slice((info.topDown ? row : info.height - 1 - row) * pitch + x * size, count * size);
        }

        // Zeroes stream pixels from raster position from up to to.
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        private static void ClearRange(Span<byte> destination, long from, long to, in Info info, int pitch, int size)
        {
            while (from < to)
            {
                int row = (int)(from / info.width), x = (int)(from % info.width), count = (int)Math.Min(info.width - x, to - from);
                destination.Slice((info.topDown ? row : info.height - 1 - row) * pitch + x * size, count * size).Clear();
                from += count;
            }
        }

        // Tables for up to 4 bits: palette entries 0-15 as three channel tables in destination byte order. For 8 bits: each
        // entry's first byte XOR the one 16 before it in its half. Returns whether an 8-bit palette is the grey ramp.
        private static bool FillTables(ReadOnlySpan<uint> palette, Span<byte> tables, int bits, PixelLayout layout)
        {
            if (bits < 8)
            {
                for (int i = 0; i < 16; i++)
                {
                    tables[i] = (byte)palette[i];
                    tables[16 + i] = (byte)(palette[i] >> 8);
                    tables[32 + i] = (byte)(palette[i] >> 16);
                }
                return false;
            }
            uint step = layout == PixelLayout.R8 || layout == PixelLayout.RG8 ? 1u : 0x010101u, alpha = palette[0];
            bool grey = alpha == (layout == PixelLayout.R8 ? 0 : layout == PixelLayout.RG8 ? 0xFF00u : 0xFF000000u);
            for (int i = 0; i < 256; i++)
            {
                tables[i] = (byte)((i & 127) < 16 ? palette[i] : palette[i] ^ palette[i - 16]);
                grey &= palette[i] == (uint)i * step + alpha;
            }
            return grey;
        }

        // Writes count palette entries, one per index byte, as pixels of size bytes.
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        private static void Lookup(ReadOnlySpan<byte> indices, ReadOnlySpan<uint> palette, ReadOnlySpan<byte> tables, bool grey, int count, Span<byte> row, int size)
        {
            if (size == 4)
            {
                if (grey) PixelRows.FromGrey(indices, row, count);
                else PixelRows.LookupRow(indices, palette, count, row);
                return;
            }
            if (grey && size == 1) indices.Slice(0, count).CopyTo(row);
            else if (grey) PixelRows.OpaqueGrey(indices, row, count);
            else LookupLuma(indices, palette, tables, count, row, size);
        }

        // Writes count palette entries, one per index byte, as R8 or RG8.
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        private static void LookupLuma(ReadOnlySpan<byte> indices, ReadOnlySpan<uint> palette, ReadOnlySpan<byte> tables, int count, Span<byte> row, int size)
        {
            if (indices.Length < count || palette.Length < 256 || tables.Length < 256 || row.Length < count * size) throw new ArgumentException("indices or row is shorter than count pixels");
            ref byte s = ref MemoryMarshal.GetReference(indices);
            ref uint p = ref MemoryMarshal.GetReference(palette);
            ref byte d = ref MemoryMarshal.GetReference(row);
            nuint x = 0, w = (nuint)count;
            if (Avx2.IsSupported)
            {
                ref byte t = ref MemoryMarshal.GetReference(tables);
                Vector256<byte> sixteen = Vector256.Create((byte)16), top = Vector256.Create((byte)128);
                Vector256<ushort> opaque = Vector256.Create((ushort)0xFF00);
                for (; x + 32 <= w; x += 32)
                {
                    // a shuffle gives zero once 16 * k taken from the index goes negative, so the XORs stop at its own table;
                    // indices from 128 up take the second half
                    Vector256<byte> index = Vector256.LoadUnsafe(ref s, x), l = index, h = index ^ top, lo = Vector256<byte>.Zero, hi = lo;
                    for (nuint k = 0; k < 128; k += 16)
                    {
                        Vector128<byte> t0 = Vector128.LoadUnsafe(ref t, k), t1 = Vector128.LoadUnsafe(ref t, k + 128);
                        lo ^= Avx2.Shuffle(Vector256.Create(t0, t0), l);
                        hi ^= Avx2.Shuffle(Vector256.Create(t1, t1), h);
                        l -= sixteen;
                        h -= sixteen;
                    }
                    Vector256<byte> v = Avx2.BlendVariable(lo, hi, index);
                    if (size == 1)
                    {
                        v.StoreUnsafe(ref d, x);
                        continue;
                    }
                    (Vector256.WidenLower(v) | opaque).AsByte().StoreUnsafe(ref d, x * 2);
                    (Vector256.WidenUpper(v) | opaque).AsByte().StoreUnsafe(ref d, x * 2 + 32);
                }
            }
            if (size == 2)
                for (; x < w; x++) Unsafe.WriteUnaligned(ref Unsafe.Add(ref d, x * 2), (ushort)Unsafe.Add(ref p, Unsafe.Add(ref s, x)));
            else
                for (; x < w; x++) Unsafe.Add(ref d, x) = (byte)Unsafe.Add(ref p, Unsafe.Add(ref s, x));
        }

        // Alpha from one mask row: a set bit is transparent; rows already opaque skip the mask's zero bytes.
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        private static void ApplyMask(ReadOnlySpan<byte> mask, Span<byte> row, int width, PixelLayout layout, bool opaque)
        {
            int at = layout == PixelLayout.RG8 ? 1 : 3, size = layout == PixelLayout.RG8 ? 2 : 4;
            if (layout == PixelLayout.R8) return;
            if (opaque)
            {
                int bytes = (width + 7) >> 3;
                for (int i = 0; i < bytes; i++)
                {
                    int m = mask[i];
                    if (m == 0) continue;
                    for (int x = i * 8, end = Math.Min(x + 8, width); x < end; x++)
                        row[x * size + at] = (byte)(((m >> (7 - (x & 7))) & 1) - 1);
                }
                return;
            }
            for (int x = 0; x < width; x++)
                row[x * size + at] = (mask[x >> 3] & (0x80 >> (x & 7))) != 0 ? (byte)0 : (byte)255;
        }

        private static bool TryReadInfo(ReadOnlySpan<byte> dib, out Info info)
        {
            info = default;
            if (dib.Length < 12) return false;
            int headerSize = BinaryPrimitives.ReadInt32LittleEndian(dib);
            info.headerSize = headerSize;
            if (headerSize == 12)
            {
                info.width = BinaryPrimitives.ReadUInt16LittleEndian(dib.Slice(4));
                info.height = BinaryPrimitives.ReadUInt16LittleEndian(dib.Slice(6));
                info.bitCount = BinaryPrimitives.ReadUInt16LittleEndian(dib.Slice(10));
                if (info.bitCount <= 8) info.paletteCount = 1 << info.bitCount;
            }
            else if (headerSize >= 40 && headerSize <= dib.Length)
            {
                info.width = BinaryPrimitives.ReadInt32LittleEndian(dib.Slice(4));
                int height = BinaryPrimitives.ReadInt32LittleEndian(dib.Slice(8));
                if (height == int.MinValue) return false;
                info.topDown = height < 0;
                info.height = Math.Abs(height);
                info.bitCount = BinaryPrimitives.ReadUInt16LittleEndian(dib.Slice(14));
                info.compression = BinaryPrimitives.ReadUInt32LittleEndian(dib.Slice(16));
                uint used = BinaryPrimitives.ReadUInt32LittleEndian(dib.Slice(32));
                if (info.bitCount <= 8) info.paletteCount = used != 0 ? (int)Math.Min(used, 256u) : 1 << info.bitCount;

                ReadOnlySpan<byte> masks = default;
                if (headerSize >= 52) masks = dib.Slice(40, headerSize >= 56 ? 16 : 12);
                else if (info.compression == BitFields || info.compression == AlphaBitFields)
                {
                    info.masksAfterHeader = info.compression == AlphaBitFields ? 16 : 12;
                    if (dib.Length < 40 + info.masksAfterHeader) return false;
                    masks = dib.Slice(40, info.masksAfterHeader);
                }
                if (info.compression != Rgb && masks.Length >= 12)
                {
                    info.rMask = BinaryPrimitives.ReadUInt32LittleEndian(masks);
                    info.gMask = BinaryPrimitives.ReadUInt32LittleEndian(masks.Slice(4));
                    info.bMask = BinaryPrimitives.ReadUInt32LittleEndian(masks.Slice(8));
                    if (masks.Length >= 16) info.aMask = BinaryPrimitives.ReadUInt32LittleEndian(masks.Slice(12));
                }
            }
            else return false;

            if (info.bitCount != 1 && info.bitCount != 4 && info.bitCount != 8 && info.bitCount != 16 && info.bitCount != 24 && info.bitCount != 32) return false;
            if (info.compression == Rgb && info.bitCount == 16)
            {
                info.rMask = 0x7C00;
                info.gMask = 0x03E0;
                info.bMask = 0x001F;
            }
            else if (info.compression == Rgb && info.bitCount == 32)
            {
                info.rMask = 0x00FF0000;
                info.gMask = 0x0000FF00;
                info.bMask = 0x000000FF;
                info.aMask = 0xFF000000;
            }
            return true;
        }

        // One colour channel of a bit-field pixel, widened to 8 bits by bit replication.
        private readonly struct Field
        {
            public readonly uint mask;
            private readonly int shift;
            private readonly int bits;

            // Extract as lane shifts: ((v >> shift) & low) << up >> down, then OR-ed with itself shifted by s1, s2, s3
            private readonly uint low;
            private readonly int up, down, s1, s2, s3;

            // the byte a whole-byte mask names, or -1; and a run of bits in a 16-bit pixel as a shift to the top of the lane,
            // its mask there and the multiplier whose high half is the widened byte
            public readonly int at;
            public readonly bool isRun16;
            public readonly ushort toTop, top, widen;

            public Field(uint mask)
            {
                this.mask = mask;
                shift = mask == 0 ? 0 : BitOperations.TrailingZeroCount(mask);
                bits = BitOperations.PopCount(mask);
                low = mask >> shift;
                bool narrow = bits > 0 && bits < 8;
                up = narrow ? 8 - bits : 0;
                down = bits > 8 ? bits - 8 : 0;
                s1 = narrow ? bits : 0;
                s2 = narrow && bits * 2 < 8 ? bits * 2 : 0;
                s3 = narrow && bits * 4 < 8 ? bits * 4 : 0;
                at = low == 0xFF && (shift & 7) == 0 ? shift >> 3 : -1;
                toTop = top = widen = 0;
                isRun16 = mask <= 0xFFFF && (low & (low + 1)) == 0;
                if (!isRun16 || mask == 0) return;
                toTop = (ushort)(16 - shift - bits);
                top = (ushort)(mask << toTop);
                for (int s = 8; s >= 0; s -= bits) widen += (ushort)(1 << s);
            }

            public byte Extract(uint v)
            {
                if (mask == 0) return 0;
                uint c = (v & mask) >> shift;
                if (bits >= 8) return (byte)(c >> (bits - 8));
                uint wide = c << (8 - bits);
                for (int filled = bits; filled < 8; filled *= 2) wide |= wide >> filled;
                return (byte)wide;
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public Vector512<uint> Extract(Vector512<uint> v)
            {
                Vector512<uint> w = ((v >> shift) & Vector512.Create(low)) << up >> down;
                w |= w >> s1;
                w |= w >> s2;
                w |= w >> s3;
                return w & Vector512.Create(0xFFu);
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public Vector256<uint> Extract(Vector256<uint> v)
            {
                Vector256<uint> w = ((v >> shift) & Vector256.Create(low)) << up >> down;
                w |= w >> s1;
                w |= w >> s2;
                w |= w >> s3;
                return w & Vector256.Create(0xFFu);
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public Vector128<uint> Extract(Vector128<uint> v)
            {
                Vector128<uint> w = ((v >> shift) & Vector128.Create(low)) << up >> down;
                w |= w >> s1;
                w |= w >> s2;
                w |= w >> s3;
                return w & Vector128.Create(0xFFu);
            }
        }
    }
}
