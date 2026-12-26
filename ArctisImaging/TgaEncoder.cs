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
    // Truevision TGA: grey, colour-mapped and true-colour, plain or run-length encoded, from any corner.
    internal static class TgaEncoder
    {
        private const int Mapped = 1, TrueColour = 2, Grey = 3, RunLength = 8;
        private const int BlockBytes = 1 << 18;
        // bytes past the end that a 64-byte copy or an 8-byte load may touch
        internal const int Slack = 64;

        internal static void Encode(ReadOnlySpan<byte> pixels, int width, int height, int pitch, PixelLayout layout, Stream output, in TgaSettings settings)
        {
            TgaPixelFormat format = settings.FormatFor(layout);
            bool indexed = format == TgaPixelFormat.Indexed8 || format == TgaPixelFormat.IndexedAlpha8;
            int kind = indexed ? Mapped : format == TgaPixelFormat.Grey8 || format == TgaPixelFormat.GreyAlpha16 ? Grey : TrueColour;
            int depth = format switch
            {
                TgaPixelFormat.Grey8 or TgaPixelFormat.Indexed8 or TgaPixelFormat.IndexedAlpha8 => 8,
                TgaPixelFormat.Rgb24 => 24,
                TgaPixelFormat.Argb32 => 32,
                _ => 16
            };
            int alphaBits = format switch
            {
                TgaPixelFormat.GreyAlpha16 or TgaPixelFormat.IndexedAlpha8 or TgaPixelFormat.Argb32 => 8,
                TgaPixelFormat.Argb1555 => 1,
                _ => 0
            };
            int bpp = depth / 8;
            bool rightToLeft = settings.Origin == TgaOrigin.BottomRight || settings.Origin == TgaOrigin.TopRight;
            bool topDown = settings.Origin == TgaOrigin.TopLeft || settings.Origin == TgaOrigin.TopRight;

            // a direct row converts straight from the source, any other goes through RGBA8
            bool colour = layout == PixelLayout.RGBA8 || layout == PixelLayout.BGRA8;
            bool direct = !indexed && !rightToLeft && (format switch
            {
                TgaPixelFormat.Grey8 => layout == PixelLayout.R8 || layout == PixelLayout.RGBA8,
                TgaPixelFormat.GreyAlpha16 => layout == PixelLayout.RG8 || layout == PixelLayout.RGBA8,
                _ => colour
            });

            Span<uint> palette = stackalloc uint[256];
            int colours = 0, rowBytes = width * bpp;
            int blockRows = settings.Rle || topDown ? 1 : Math.Min(height, Math.Max(1, BlockBytes / rowBytes));
            byte[]? indices = indexed ? ArrayPool<byte>.Shared.Rent(checked(width * height)) : null;
            byte[]? rgba = direct || indexed ? null : ArrayPool<byte>.Shared.Rent(width * 4);
            byte[] block = ArrayPool<byte>.Shared.Rent(blockRows * rowBytes + Slack);
            byte[]? packets = settings.Rle ? ArrayPool<byte>.Shared.Rent(rowBytes + width + Slack) : null;
            byte[]? repeats = settings.Rle ? ArrayPool<byte>.Shared.Rent(width / 8 + Slack) : null;
            try
            {
                if (indexed) colours = BuildPalette(pixels, width, height, pitch, layout, format == TgaPixelFormat.IndexedAlpha8, palette, indices);
                int entryBytes = format == TgaPixelFormat.IndexedAlpha8 ? 4 : 3;

                Span<byte> header = stackalloc byte[18];
                header.Clear();
                header[1] = indexed ? (byte)1 : (byte)0;
                header[2] = (byte)(kind | (settings.Rle ? RunLength : 0));
                BinaryPrimitives.WriteUInt16LittleEndian(header.Slice(5), (ushort)colours);
                header[7] = indexed ? (byte)(entryBytes * 8) : (byte)0;
                BinaryPrimitives.WriteUInt16LittleEndian(header.Slice(12), (ushort)width);
                BinaryPrimitives.WriteUInt16LittleEndian(header.Slice(14), (ushort)height);
                header[16] = (byte)depth;
                header[17] = (byte)(alphaBits | (rightToLeft ? 0x10 : 0) | (topDown ? 0x20 : 0));
                output.Write(header);
                if (indexed)
                {
                    Span<byte> map = stackalloc byte[1024];
                    for (int i = 0; i < colours; i++)
                    {
                        uint c = palette[i];
                        map[i * entryBytes] = (byte)(c >> 16);
                        map[i * entryBytes + 1] = (byte)(c >> 8);
                        map[i * entryBytes + 2] = (byte)c;
                        if (entryBytes == 4) map[i * entryBytes + 3] = (byte)(c >> 24);
                    }
                    output.Write(map.Slice(0, colours * entryBytes));
                }

                // each block of source rows is read top to bottom; bottom-up files mirror the rows inside it
                for (int stored = 0; stored < height; stored += blockRows)
                {
                    int rows = Math.Min(blockRows, height - stored), top = topDown ? stored : height - stored - rows;
                    for (int j = 0; j < rows; j++)
                    {
                        int y = top + j;
                        Span<byte> row = block.AsSpan((rows - 1 - j) * rowBytes);
                        if (direct) Convert(pixels.Slice(y * pitch), row.Slice(0, rowBytes), width, layout, format);
                        else if (indices != null)
                        {
                            indices.AsSpan(y * width, width).CopyTo(row);
                            if (rightToLeft) row.Slice(0, width).Reverse();
                        }
                        else
                        {
                            PixelRows.ToRgba(pixels.Slice(y * pitch), rgba, width, layout);
                            if (rightToLeft) MemoryMarshal.Cast<byte, uint>(rgba.AsSpan(0, width * 4)).Reverse();
                            Convert(rgba, row.Slice(0, rowBytes), width, PixelLayout.RGBA8, format);
                        }
                        if (packets == null) continue;
                        if (bpp == 1) FindRepeats<byte>(row, width, byte.MaxValue, repeats);
                        else if (bpp == 2) FindRepeats<ushort>(row, width, ushort.MaxValue, repeats);
                        else if (bpp == 4) FindRepeats<uint>(row, width, uint.MaxValue, repeats);
                        else FindRepeats<uint>(direct ? pixels.Slice(y * pitch) : rgba, width, 0xFFFFFF, repeats);
                        output.Write(packets, 0, WritePackets(row, repeats, width, bpp, packets));
                    }
                    if (packets == null) output.Write(block, 0, rows * rowBytes);
                }

                if (!settings.OmitFooter)
                {
                    Span<byte> footer = stackalloc byte[26];
                    footer.Clear();
                    "TRUEVISION-XFILE."u8.CopyTo(footer.Slice(8));
                    output.Write(footer);
                }
            }
            finally
            {
                if (indices != null) ArrayPool<byte>.Shared.Return(indices);
                if (rgba != null) ArrayPool<byte>.Shared.Return(rgba);
                ArrayPool<byte>.Shared.Return(block);
                if (packets != null) ArrayPool<byte>.Shared.Return(packets);
                if (repeats != null) ArrayPool<byte>.Shared.Return(repeats);
            }
        }

        // One left-to-right row in the file's pixel format, from a layout Encode reads directly.
        private static void Convert(ReadOnlySpan<byte> src, Span<byte> row, int width, PixelLayout layout, TgaPixelFormat format)
        {
            switch (format)
            {
                case TgaPixelFormat.Argb32:
                    if (layout == PixelLayout.BGRA8) src.Slice(0, width * 4).CopyTo(row);
                    else ImageOps.CopySwizzled(src.Slice(0, width * 4), row);
                    break;
                case TgaPixelFormat.Rgb24:
                    PixelRows.ToBgr(src, row, width, layout);
                    break;
                case TgaPixelFormat.Grey8:
                case TgaPixelFormat.GreyAlpha16:
                    if (layout != PixelLayout.RGBA8) src.Slice(0, row.Length).CopyTo(row);
                    else PixelRows.FromRgba(src, row, width, format == TgaPixelFormat.Grey8 ? PixelLayout.R8 : PixelLayout.RG8);
                    break;
                default:
                    PixelRows.ToBitFields(src, row, width, layout, 0x7C00, 0x03E0, 0x001F, format == TgaPixelFormat.Argb1555 ? 0x8000u : 0);
                    break;
            }
        }

        // The shared palette pass, compiled apart from Encode.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int BuildPalette(ReadOnlySpan<byte> pixels, int width, int height, int pitch, PixelLayout layout, bool keepAlpha, Span<uint> palette, Span<byte> indices) =>
            BmpEncoder.BuildPalette(pixels, width, height, pitch, layout, keepAlpha, palette, indices);

        // One bit a pixel, set where a pixel equals the next in the masked bits, and a set bit after the last pixel.
        internal static void FindRepeats<T>(ReadOnlySpan<byte> row, int width, T mask, Span<byte> repeats) where T : unmanaged, IBinaryInteger<T>
        {
            if (row.Length < width * Unsafe.SizeOf<T>() || repeats.Length < width / 8 + Slack) throw new ArgumentException("row or repeats is too short");
            ref T p = ref Unsafe.As<byte, T>(ref MemoryMarshal.GetReference(row));
            ref byte d = ref MemoryMarshal.GetReference(repeats);
            int x = 0;
            uint bits = 0;
            if (Vector256.IsHardwareAccelerated)
            {
                Vector256<T> m = Vector256.Create(mask);
                while (x + Vector256<T>.Count < width)
                {
                    Vector256<T> differ = (Vector256.LoadUnsafe(ref p, (nuint)x) ^ Vector256.LoadUnsafe(ref p, (nuint)x + 1)) & m;
                    bits |= Vector256.Equals(differ, Vector256<T>.Zero).ExtractMostSignificantBits() << x;
                    x += Vector256<T>.Count;
                    if ((x & 31) != 0) continue;
                    Unsafe.WriteUnaligned(ref Unsafe.Add(ref d, x / 8 - 4), bits);
                    bits = 0;
                }
            }
            if (Vector128.IsHardwareAccelerated)
            {
                Vector128<T> m = Vector128.Create(mask);
                while (x + Vector128<T>.Count < width)
                {
                    Vector128<T> differ = (Vector128.LoadUnsafe(ref p, (nuint)x) ^ Vector128.LoadUnsafe(ref p, (nuint)x + 1)) & m;
                    bits |= Vector128.Equals(differ, Vector128<T>.Zero).ExtractMostSignificantBits() << x;
                    x += Vector128<T>.Count;
                    if ((x & 31) != 0) continue;
                    Unsafe.WriteUnaligned(ref Unsafe.Add(ref d, x / 8 - 4), bits);
                    bits = 0;
                }
            }
            while (x <= width)
            {
                if (x == width || x + 1 < width && ((Unsafe.Add(ref p, x) ^ Unsafe.Add(ref p, x + 1)) & mask) == T.Zero) bits |= 1u << x;
                if ((++x & 31) != 0) continue;
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref d, x / 8 - 4), bits);
                bits = 0;
            }
            Unsafe.WriteUnaligned(ref Unsafe.Add(ref d, x / 32 * 4), bits);
        }

        // Run packets for 2 or more equal pixels, raw packets up to the next equal pair; at most 128 pixels a packet.
        private static int WritePackets(ReadOnlySpan<byte> row, ReadOnlySpan<byte> repeats, int width, int bpp, Span<byte> line)
        {
            if (row.Length < width * bpp + Slack || line.Length < width * (bpp + 1) + Slack) throw new ArgumentException("row or line is shorter than the worst case");
            ref byte p = ref MemoryMarshal.GetReference(row);
            ref byte m = ref MemoryMarshal.GetReference(repeats);
            ref byte d = ref MemoryMarshal.GetReference(line);
            int at = 0, x = 0;
            while (x < width)
            {
                // a load at bit x holds at least 57 bits; a string of equal bits longer than that is counted load by load
                ulong bits = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref m, x >> 3)) >> (x & 7);
                int run = (int)bits & 1, n = BitOperations.TrailingZeroCount(bits ^ (ulong)-run);
                if (n >= 57)
                {
                    int more = n = 57;
                    while (more == 57 && n < 128)
                    {
                        bits = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref m, x + n >> 3)) >> (x + n & 7);
                        more = Math.Min(BitOperations.TrailingZeroCount(bits ^ (ulong)-run), 57);
                        n += more;
                    }
                    n = Math.Min(n, 128 - run);
                }
                Unsafe.Add(ref d, at++) = (byte)(run << 7 | n + run - 1);
                int bytes = (1 + (n - 1 & run - 1)) * bpp;
                for (int i = 0; i < bytes; i += 64) Unsafe.CopyBlockUnaligned(ref Unsafe.Add(ref d, at + i), ref Unsafe.Add(ref p, x * bpp + i), 64);
                at += bytes;
                x += n + run;
            }
            return at;
        }
    }
}
