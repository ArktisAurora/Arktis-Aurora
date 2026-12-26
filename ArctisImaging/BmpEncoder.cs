using System;
using System.Buffers;
using System.Buffers.Binary;
using System.IO;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace Arctis.Imaging
{
    // Windows bitmaps from resolved settings: every header, palette, bit-field and RLE form BmpDecoder reads.
    internal static class BmpEncoder
    {
        private const uint Rgb = 0, Rle8 = 1, Rle4 = 2, BitFields = 3, AlphaBitFields = 6;
        private const int PaletteSlots = 2048, PaletteShift = 21;
        private const int PixelsPerMetre = 3780, BlockBytes = 1 << 18;
        private const uint SrgbSpace = 0x73524742, ImagesIntent = 4;

        internal static void Encode(ReadOnlySpan<byte> pixels, int width, int height, int pitch, PixelLayout layout, Stream output, in BmpSettings settings, bool fileHeader) =>
            Write(pixels, width, height, pitch, layout, output, settings, fileHeader, false);

        // An icon entry: Info header with twice the height, then the colour rows and a 1-bit AND mask, both bottom-up.
        internal static void EncodeIconEntry(Image image, BmpPixelFormat format, Stream output) =>
            Write(image.Pixels, image.Width, image.Height, image.RowPitch, image.Layout, output, new BmpSettings(format, BmpHeader.Info, BmpCompression.None), false, true);

        private static void Write(ReadOnlySpan<byte> pixels, int width, int height, int pitch, PixelLayout layout, Stream output, in BmpSettings settings, bool fileHeader, bool icon)
        {
            if (settings.Header == BmpHeader.Core && (width > 65535 || height > 65535)) throw new ArgumentException($"a core header holds at most 65535 pixels a side, not {width}x{height}");
            int bits = settings.Format switch
            {
                BmpPixelFormat.Indexed1 => 1,
                BmpPixelFormat.Indexed4 => 4,
                BmpPixelFormat.Indexed8 => 8,
                BmpPixelFormat.Rgb24 => 24,
                BmpPixelFormat.Xrgb32 or BmpPixelFormat.Argb32 => 32,
                _ => 16
            };
            long stride = ((long)width * bits + 31) / 32 * 4, maskStride = icon ? ((long)width + 31) / 32 * 4 : 0;
            long dataLength = (stride + maskStride) * height;
            int storedHeight = icon ? height * 2 : settings.TopDown ? -height : height, blockRows = settings.TopDown ? 1 : (int)Math.Min(height, Math.Max(1, BlockBytes / stride));
            if (settings.IsIndexed) WriteIndexed(pixels, width, height, pitch, layout, output, settings, fileHeader, bits, storedHeight, dataLength, (int)stride, blockRows);
            else WriteDirect(pixels, width, height, pitch, layout, output, settings, fileHeader, bits, storedHeight, dataLength, (int)stride, blockRows);
            if (icon) WriteMask(pixels, width, height, pitch, layout, output, (int)maskStride);
        }

        // Header, colour table and index rows, packed or as RLE.
        private static void WriteIndexed(ReadOnlySpan<byte> pixels, int width, int height, int pitch, PixelLayout layout, Stream output, in BmpSettings settings, bool fileHeader, int bits, int storedHeight, long dataLength, int stride, int blockRows)
        {
            Span<uint> palette = stackalloc uint[256];
            int colours;
            bool rle = settings.Compression == BmpCompression.Rle;
            byte[] indices = ArrayPool<byte>.Shared.Rent(checked(width * height));
            byte[]? data = null, repeats = null;
            try
            {
                if (layout == PixelLayout.R8 && bits == 8)
                {
                    for (int i = 0; i < 256; i++) palette[i] = (uint)i * 0x010101u | 0xFF000000u;
                    colours = 256;
                    for (int y = 0; y < height; y++) pixels.Slice(y * pitch, width).CopyTo(indices.AsSpan(y * width));
                }
                else colours = BuildPalette(pixels, width, height, pitch, layout, false, palette.Slice(0, 1 << bits), indices);
                if (settings.Header == BmpHeader.Core)
                {
                    palette.Slice(colours, (1 << bits) - colours).Clear();
                    colours = 1 << bits;
                }

                if (rle)
                {
                    data = ArrayPool<byte>.Shared.Rent(checked(height * (2 * width + 2) + 2));
                    repeats = ArrayPool<byte>.Shared.Rent(width / 8 + TgaEncoder.Slack);
                    dataLength = EncodeRle(indices, width, height, bits == 4, repeats, data);
                }
                WriteHeader(output, settings, width, storedHeight, bits, fileHeader, dataLength, colours);
                WritePalette(output, palette.Slice(0, colours), settings.Header == BmpHeader.Core ? 3 : 4);
                if (rle)
                {
                    output.Write(data!, 0, (int)dataLength);
                    return;
                }

                // bottom-up files mirror the rows inside each block
                data = ArrayPool<byte>.Shared.Rent(blockRows * stride);
                for (int stored = 0; stored < height; stored += blockRows)
                {
                    int rows = Math.Min(blockRows, height - stored), top = settings.TopDown ? stored : height - stored - rows;
                    for (int j = 0; j < rows; j++)
                    {
                        ReadOnlySpan<byte> index = indices.AsSpan((top + j) * width, width);
                        Span<byte> dst = data.AsSpan((rows - 1 - j) * stride, stride);
                        dst.Slice(stride - 4).Clear();
                        if (bits == 8) index.CopyTo(dst);
                        else if (bits == 4) PackNibbles(index, dst);
                        else PackBits(index, dst);
                    }
                    output.Write(data, 0, rows * stride);
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(indices);
                if (data != null) ArrayPool<byte>.Shared.Return(data);
                if (repeats != null) ArrayPool<byte>.Shared.Return(repeats);
            }
        }

        // Header and 16, 24 or 32-bit rows; each block of source rows is read top to bottom, and bottom-up files mirror
        // the rows inside it.
        private static void WriteDirect(ReadOnlySpan<byte> pixels, int width, int height, int pitch, PixelLayout layout, Stream output, in BmpSettings settings, bool fileHeader, int bits, int storedHeight, long dataLength, int stride, int blockRows)
        {
            Masks(settings.Format, out uint r, out uint g, out uint b, out uint a);
            byte[]? rgba = layout == PixelLayout.RGBA8 || layout == PixelLayout.BGRA8 ? null : ArrayPool<byte>.Shared.Rent(width * 4);
            byte[] block = ArrayPool<byte>.Shared.Rent(blockRows * stride);
            try
            {
                WriteHeader(output, settings, width, storedHeight, bits, fileHeader, dataLength, 0);
                for (int stored = 0; stored < height; stored += blockRows)
                {
                    int rows = Math.Min(blockRows, height - stored), top = settings.TopDown ? stored : height - stored - rows;
                    for (int j = 0; j < rows; j++)
                    {
                        ReadOnlySpan<byte> src = pixels.Slice((top + j) * pitch);
                        Span<byte> dst = block.AsSpan((rows - 1 - j) * stride, stride);
                        PixelLayout from = layout;
                        if (rgba != null)
                        {
                            PixelRows.ToRgba(src, rgba, width, layout);
                            src = rgba;
                            from = PixelLayout.RGBA8;
                        }
                        if (bits == 32)
                        {
                            if (from == PixelLayout.BGRA8) src.Slice(0, width * 4).CopyTo(dst);
                            else ImageOps.CopySwizzled(src.Slice(0, width * 4), dst);
                            if (a == 0) PixelRows.ClearAlpha(dst, width);
                            continue;
                        }
                        dst.Slice(stride - 4).Clear();
                        if (bits == 24) PixelRows.ToBgr(src, dst, width, from);
                        else PixelRows.ToBitFields(src, dst, width, from, r, g, b, a);
                    }
                    output.Write(block, 0, rows * stride);
                }
            }
            finally
            {
                if (rgba != null) ArrayPool<byte>.Shared.Return(rgba);
                ArrayPool<byte>.Shared.Return(block);
            }
        }

        // An icon's AND mask, bottom-up: a set bit for every pixel of alpha 0.
        private static void WriteMask(ReadOnlySpan<byte> pixels, int width, int height, int pitch, PixelLayout layout, Stream output, int stride)
        {
            int bpp = layout == PixelLayout.R8 ? 1 : layout == PixelLayout.RG8 ? 2 : 4;
            byte[] clear = ArrayPool<byte>.Shared.Rent(width);
            byte[] mask = ArrayPool<byte>.Shared.Rent(stride * height);
            try
            {
                Array.Clear(mask, 0, stride * height);
                for (int y = 0; y < height && bpp > 1; y++)
                {
                    ReadOnlySpan<byte> alpha = pixels.Slice(y * pitch + bpp - 1);
                    for (int x = 0; x < width; x++) clear[x] = alpha[x * bpp] == 0 ? (byte)1 : (byte)0;
                    PackBits(clear.AsSpan(0, width), mask.AsSpan((height - 1 - y) * stride, stride));
                }
                output.Write(mask, 0, stride * height);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(clear);
                ArrayPool<byte>.Shared.Return(mask);
            }
        }

        // Every header the settings ask for; height is negative for top-down rows, doubled for an icon.
        private static void WriteHeader(Stream output, in BmpSettings settings, int width, int height, int bits, bool fileHeader, long dataLength, int colours)
        {
            uint compression = settings.Compression switch
            {
                BmpCompression.Rle => bits == 8 ? Rle8 : Rle4,
                BmpCompression.BitFields => BitFields,
                BmpCompression.AlphaBitFields => AlphaBitFields,
                _ => Rgb
            };
            int headerSize = settings.Header switch
            {
                BmpHeader.Core => 12,
                BmpHeader.V4 => 108,
                BmpHeader.V5 => 124,
                _ => 40
            };
            int masksAfter = settings.Header != BmpHeader.Info ? 0 : compression == BitFields ? 12 : compression == AlphaBitFields ? 16 : 0;
            long offset = headerSize + masksAfter + colours * (settings.Header == BmpHeader.Core ? 3 : 4);
            if ((fileHeader ? 14 : 0) + offset + dataLength > uint.MaxValue) throw new ArgumentException($"a {width}x{Math.Abs(height)} bitmap is larger than 4 GB");
            Masks(settings.Format, out uint rMask, out uint gMask, out uint bMask, out uint aMask);

            Span<byte> head = stackalloc byte[14 + 124 + 16];
            head.Clear();
            int at = 0;
            if (fileHeader)
            {
                head[0] = (byte)'B';
                head[1] = (byte)'M';
                BinaryPrimitives.WriteUInt32LittleEndian(head.Slice(2), (uint)(14 + offset + dataLength));
                BinaryPrimitives.WriteUInt32LittleEndian(head.Slice(10), (uint)(14 + offset));
                at = 14;
            }
            Span<byte> h = head.Slice(at);
            BinaryPrimitives.WriteInt32LittleEndian(h, headerSize);
            if (settings.Header == BmpHeader.Core)
            {
                BinaryPrimitives.WriteUInt16LittleEndian(h.Slice(4), (ushort)width);
                BinaryPrimitives.WriteUInt16LittleEndian(h.Slice(6), (ushort)height);
                BinaryPrimitives.WriteUInt16LittleEndian(h.Slice(8), 1);
                BinaryPrimitives.WriteUInt16LittleEndian(h.Slice(10), (ushort)bits);
            }
            else
            {
                BinaryPrimitives.WriteInt32LittleEndian(h.Slice(4), width);
                BinaryPrimitives.WriteInt32LittleEndian(h.Slice(8), height);
                BinaryPrimitives.WriteUInt16LittleEndian(h.Slice(12), 1);
                BinaryPrimitives.WriteUInt16LittleEndian(h.Slice(14), (ushort)bits);
                BinaryPrimitives.WriteUInt32LittleEndian(h.Slice(16), compression);
                BinaryPrimitives.WriteUInt32LittleEndian(h.Slice(20), (uint)dataLength);
                BinaryPrimitives.WriteInt32LittleEndian(h.Slice(24), PixelsPerMetre);
                BinaryPrimitives.WriteInt32LittleEndian(h.Slice(28), PixelsPerMetre);
                BinaryPrimitives.WriteUInt32LittleEndian(h.Slice(32), (uint)colours);
                BinaryPrimitives.WriteUInt32LittleEndian(h.Slice(36), (uint)colours);
                if (settings.Header != BmpHeader.Info || masksAfter > 0)
                {
                    BinaryPrimitives.WriteUInt32LittleEndian(h.Slice(40), rMask);
                    BinaryPrimitives.WriteUInt32LittleEndian(h.Slice(44), gMask);
                    BinaryPrimitives.WriteUInt32LittleEndian(h.Slice(48), bMask);
                    BinaryPrimitives.WriteUInt32LittleEndian(h.Slice(52), aMask);
                }
                if (settings.Header != BmpHeader.Info) BinaryPrimitives.WriteUInt32LittleEndian(h.Slice(56), SrgbSpace);
                if (settings.Header == BmpHeader.V5) BinaryPrimitives.WriteUInt32LittleEndian(h.Slice(108), ImagesIntent);
            }
            output.Write(head.Slice(0, at + headerSize + masksAfter));
        }

        // The colour table: B,G,R and a zero byte, or B,G,R alone after a core header.
        private static void WritePalette(Stream output, ReadOnlySpan<uint> palette, int entryBytes)
        {
            Span<byte> entries = stackalloc byte[1024];
            for (int i = 0; i < palette.Length; i++)
            {
                uint c = palette[i];
                entries[i * entryBytes] = (byte)(c >> 16);
                entries[i * entryBytes + 1] = (byte)(c >> 8);
                entries[i * entryBytes + 2] = (byte)c;
                if (entryBytes == 4) entries[i * entryBytes + 3] = 0;
            }
            output.Write(entries.Slice(0, palette.Length * entryBytes));
        }

        // Two 4-bit indices a byte, the first in the high half; an odd last one is followed by 0.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void PackNibbles(ReadOnlySpan<byte> index, Span<byte> dst)
        {
            int x = 0;
            for (; x + 8 <= index.Length; x += 8)
            {
                ulong v = BinaryPrimitives.ReadUInt64LittleEndian(index.Slice(x));
                v = (v << 4 | v >> 8) & 0x00FF00FF00FF00FF;
                v = (v | v >> 8) & 0x0000FFFF0000FFFF;
                BinaryPrimitives.WriteUInt32LittleEndian(dst.Slice(x >> 1), (uint)(v | v >> 16));
            }
            for (; x < index.Length; x += 2) dst[x >> 1] = (byte)(index[x] << 4 | (x + 1 < index.Length ? index[x + 1] : 0));
        }

        // Eight 1-bit indices a byte, the first in the top bit.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void PackBits(ReadOnlySpan<byte> index, Span<byte> dst)
        {
            int x = 0;
            for (; x + 8 <= index.Length; x += 8) dst[x >> 3] = (byte)(BinaryPrimitives.ReadUInt64LittleEndian(index.Slice(x)) * 0x8040201008040201 >> 56);
            if (x == index.Length) return;
            uint last = 0;
            for (int i = x; i < index.Length; i++) last |= (uint)index[i] << 7 - (i & 7);
            dst[x >> 3] = (byte)last;
        }

        // An exact palette of the image's colours in first-seen order, and each pixel's index; alpha is forced opaque
        // unless kept. Throws when the image has more colours than the palette holds.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static int BuildPalette(ReadOnlySpan<byte> pixels, int width, int height, int pitch, PixelLayout layout, bool keepAlpha, Span<uint> palette, Span<byte> indices)
        {
            uint opaque = keepAlpha ? 0u : 0xFF000000u;
            byte[] rgba = ArrayPool<byte>.Shared.Rent(width * 4);
            byte[] table = ArrayPool<byte>.Shared.Rent(PaletteSlots * 8);
            table.AsSpan(0, PaletteSlots * 8).Clear();
            try
            {
                // a slot holds a colour in its high half and its index + 256 in the low, or 0
                ref ulong t = ref Unsafe.As<byte, ulong>(ref MemoryMarshal.GetArrayDataReference(table));
                int count = 0;
                uint c = 0;
                ulong index = 256;
                for (int y = 0; y < height; y++)
                {
                    ReadOnlySpan<byte> row = pixels.Slice(y * pitch);
                    if (layout != PixelLayout.RGBA8)
                    {
                        PixelRows.ToRgba(row, rgba, width, layout);
                        row = rgba;
                    }
                    ref uint s = ref Unsafe.As<byte, uint>(ref MemoryMarshal.GetReference(row.Slice(0, width * 4)));
                    ref byte d = ref MemoryMarshal.GetReference(indices.Slice(y * width, width));
                    int x = 0;
                    while (x < width)
                    {
                        int end = Math.Min(x + 8, width);
                        if (Vector128.IsHardwareAccelerated && end - x == 8 && index < 256)
                        {
                            Vector128<uint> alpha = Vector128.Create(opaque), last = Vector128.Create(c);
                            if (((Vector128.LoadUnsafe(ref s, (nuint)x) | alpha) ^ last | (Vector128.LoadUnsafe(ref s, (nuint)x + 4) | alpha) ^ last) == Vector128<uint>.Zero)
                            {
                                Unsafe.WriteUnaligned(ref Unsafe.Add(ref d, x), index * 0x0101010101010101);
                                x = end;
                                continue;
                            }
                        }
                        for (; x < end; x++)
                        {
                            c = Unsafe.Add(ref s, x) | opaque;
                            ulong key = (ulong)c << 32 | 256;
                            uint slot = c * 0x9E3779B1u >> PaletteShift;
                            while ((index = Unsafe.Add(ref t, slot) - key) > 255)
                            {
                                if (Unsafe.Add(ref t, slot) != 0)
                                {
                                    slot = slot + 1 & PaletteSlots - 1;
                                    continue;
                                }
                                if (count == palette.Length) throw new ArgumentException($"the image has more than {palette.Length} colours, the most an exact palette of this format holds");
                                Unsafe.Add(ref t, slot) = key | (uint)count;
                                palette[count++] = c;
                            }
                            Unsafe.Add(ref d, x) = (byte)index;
                        }
                    }
                }
                return count;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(table);
                ArrayPool<byte>.Shared.Return(rgba);
            }
        }

        // RLE8 or RLE4 rows bottom-up: runs of 2 or more, literals of 3 or more, single pixels as runs of 1; an end of
        // line after every row and an end of bitmap.
        private static int EncodeRle(ReadOnlySpan<byte> indices, int width, int height, bool four, Span<byte> repeats, Span<byte> dst)
        {
            ref byte m = ref MemoryMarshal.GetReference(repeats);
            int at = 0;
            for (int row = 0; row < height; row++)
            {
                ReadOnlySpan<byte> index = indices.Slice((height - 1 - row) * width, width);
                TgaEncoder.FindRepeats<byte>(index, width, byte.MaxValue, repeats);
                int x = 0;
                while (x < width)
                {
                    // a load at bit x holds at least 57 bits; a string of equal bits longer than that is counted load by load
                    ulong bits = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref m, x >> 3)) >> (x & 7);
                    uint v = index[x];
                    if ((bits & 1) != 0)
                    {
                        int run = BitOperations.TrailingZeroCount(~bits | 1UL << 57);
                        for (int more = run; more == 57 && run < 254; run += more)
                            more = BitOperations.TrailingZeroCount(~(Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref m, x + run >> 3)) >> (x + run & 7)) | 1UL << 57);
                        run = Math.Min(run, 254) + 1;
                        BinaryPrimitives.WriteUInt16LittleEndian(dst.Slice(at), (ushort)((uint)run | (four ? v * 17 : v) << 8));
                        at += 2;
                        x += run;
                        continue;
                    }

                    // literals end where two equal pairs in a row start a run of 3
                    int n = BitOperations.TrailingZeroCount(bits & bits >> 1 | 1UL << 56);
                    for (int more = n; more == 56 && n < 255; n += more)
                    {
                        bits = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref m, x + n >> 3)) >> (x + n & 7);
                        more = BitOperations.TrailingZeroCount(bits & bits >> 1 | 1UL << 56);
                    }
                    n = Math.Min(n, Math.Min(255, width - x));
                    if (n < 3)
                    {
                        for (int i = 0; i < n; i++, at += 2)
                            BinaryPrimitives.WriteUInt16LittleEndian(dst.Slice(at), (ushort)(1 | (uint)index[x + i] << (four ? 12 : 8)));
                        x += n;
                        continue;
                    }
                    BinaryPrimitives.WriteUInt16LittleEndian(dst.Slice(at), (ushort)(n << 8));
                    at += 2;
                    int bytes = four ? (n + 1) / 2 : n;
                    if (four) PackNibbles(index.Slice(x, n), dst.Slice(at));
                    else index.Slice(x, n).CopyTo(dst.Slice(at));
                    at += bytes;
                    if ((bytes & 1) != 0) dst[at++] = 0;
                    x += n;
                }
                dst[at++] = 0;
                dst[at++] = 0;
            }
            dst[at++] = 0;
            dst[at++] = 1;
            return at;
        }

        private static void Masks(BmpPixelFormat format, out uint r, out uint g, out uint b, out uint a)
        {
            a = 0;
            switch (format)
            {
                case BmpPixelFormat.Rgb555: r = 0x7C00; g = 0x03E0; b = 0x001F; break;
                case BmpPixelFormat.Rgb565: r = 0xF800; g = 0x07E0; b = 0x001F; break;
                case BmpPixelFormat.Argb1555: r = 0x7C00; g = 0x03E0; b = 0x001F; a = 0x8000; break;
                case BmpPixelFormat.Argb4444: r = 0x0F00; g = 0x00F0; b = 0x000F; a = 0xF000; break;
                case BmpPixelFormat.Xrgb32: r = 0x00FF0000; g = 0x0000FF00; b = 0x000000FF; break;
                case BmpPixelFormat.Argb32: r = 0x00FF0000; g = 0x0000FF00; b = 0x000000FF; a = 0xFF000000; break;
                default: r = g = b = 0; break;
            }
        }
    }
}
