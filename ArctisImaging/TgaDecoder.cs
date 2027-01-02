using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Arctis.Imaging
{
    // Truevision TGA: colour-mapped, true-colour and grey, plain or run-length encoded, either origin.
    internal static class TgaDecoder
    {
        private const int HeaderSize = 18;
        private const int Mapped = 1, TrueColour = 2, Grey = 3, RunLength = 8;
        // bytes a packet may be read and written past its own, and the furthest a packet reads from its start
        private const int RowSlack = 32, PacketReach = 1 + 128 * 4 + RowSlack;

        private struct Info
        {
            public int idLength, mapType, imageType, mapFirst, mapLength, mapEntryBits, width, height, depth, alphaBits, pixelStart;
            public bool rightToLeft, topDown;
        }

        internal static bool TryReadHeader(ReadOnlySpan<byte> data, out ImageHeader header)
        {
            header = default;
            if (!TryReadInfo(data, out Info info)) return false;
            int kind = info.imageType & 7;
            int channels = kind == Grey ? (info.depth == 16 ? 2 : 1) : (info.alphaBits > 0 ? 4 : 3);
            header = new ImageHeader(ImageFormat.Tga, info.width, info.height, channels, 8, info.alphaBits > 0);
            return true;
        }

        // Decodes every row, flipping to top-down and left-to-right.
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        internal static void Decode(ReadOnlySpan<byte> data, Span<byte> destination, int pitch, PixelLayout layout)
        {
            if (!TryReadInfo(data, out Info info)) throw new ImageFormatException("TGA header is invalid");
            int bpp = (info.depth + 7) / 8;
            int rowBytes = info.width * bpp;
            bool runLength = (info.imageType & RunLength) != 0;
            if (!runLength && info.pixelStart + (long)rowBytes * info.height > data.Length) throw new ImageFormatException("TGA pixel data runs past the end");

            bool alpha = info.alphaBits > 0;
            int kind = info.imageType & 7, size = ImageCodec.BytesPerPixel(layout);
            // luma is taken from RGBA8 pixels, 256 at a time; stored greys need none
            bool viaRgba = size < 4 && kind != Grey;
            PixelLayout made = viaRgba ? PixelLayout.RGBA8 : layout;
            int step = viaRgba ? 256 : info.width;
            uint[] palette = kind == Mapped ? ReadPalette(data, info, alpha, made == PixelLayout.BGRA8) : Array.Empty<uint>();
            byte[] raw = runLength ? ArrayPool<byte>.Shared.Rent(rowBytes + RowSlack) : Array.Empty<byte>();
            Span<byte> rgba = stackalloc byte[1024];
            bool anyAlpha = !alpha || layout == PixelLayout.R8;
            try
            {
                int pos = info.pixelStart, left = 0, runAt = 0;
                bool run = false;
                for (int row = 0; row < info.height; row++)
                {
                    ReadOnlySpan<byte> src;
                    if (runLength)
                    {
                        ReadRunLengthRow(data, raw, rowBytes, bpp, ref pos, ref left, ref run, ref runAt);
                        src = raw;
                    }
                    else src = data.Slice(info.pixelStart + row * rowBytes, rowBytes);
                    int y = info.topDown ? row : info.height - 1 - row;
                    Span<byte> dst = destination.Slice(y * pitch);
                    for (int x = 0; x < info.width; x += step)
                    {
                        int count = Math.Min(step, info.width - x);
                        DecodeRow(src.Slice(x * bpp), viaRgba ? rgba : dst, count, info, made, alpha, palette);
                        if (viaRgba) PixelRows.FromRgba(rgba, dst.Slice(x * size), count, layout);
                    }
                    if (!anyAlpha) anyAlpha = HasAlpha(dst, info.width, layout);
                    if (info.rightToLeft) Reverse(dst, info.width, layout);
                }
            }
            finally
            {
                if (raw.Length > 0) ArrayPool<byte>.Shared.Return(raw);
                if (palette.Length > 0) ArrayPool<uint>.Shared.Return(palette);
            }

            // an alpha channel that is zero everywhere carries no alpha, not a transparent picture
            if (!anyAlpha)
                for (int y = 0; y < info.height; y++) ForceOpaque(destination.Slice(y * pitch), info.width, layout);
        }

        // Stored pixels in stored order into a layout; colours only into the 32-bit ones.
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        private static void DecodeRow(ReadOnlySpan<byte> src, Span<byte> dst, int width, in Info info, PixelLayout layout, bool alpha, uint[] palette)
        {
            switch (info.imageType & 7)
            {
                case Mapped:
                    if (info.depth == 8) PixelRows.LookupRow(src, palette, width, dst);
                    else LookupRow16(src, palette, info, alpha, width, dst);
                    break;
                case Grey:
                    GreyRow(src, dst, width, info.depth == 16, layout, alpha);
                    break;
                default:
                    if (info.depth == 32) PixelRows.Row32(src, dst, width, layout, !alpha);
                    else if (info.depth == 24) PixelRows.Row24(src, dst, width, layout);
                    else PixelRows.Row16(src, dst, width, layout, false);
                    if (info.depth == 16 && alpha) ClearKeyed(src, dst, width);
                    break;
            }
        }

        // Greys, or grey and alpha pairs, opaque when the file declares no alpha bits.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void GreyRow(ReadOnlySpan<byte> src, Span<byte> dst, int width, bool pairs, PixelLayout layout, bool alpha)
        {
            if (!pairs)
            {
                if (layout == PixelLayout.R8) src.Slice(0, width).CopyTo(dst);
                else if (layout == PixelLayout.RG8) PixelRows.OpaqueGrey(src, dst, width);
                else PixelRows.FromGrey(src, dst, width);
                return;
            }
            if (layout == PixelLayout.RG8) src.Slice(0, width * 2).CopyTo(dst);
            else PixelRows.FromGreyAlpha(src, dst, width, layout == PixelLayout.R8);
            if (!alpha) ForceOpaque(dst, width, layout);
        }

        // Zeroes the alpha of every 1555 pixel whose top bit is clear.
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        private static void ClearKeyed(ReadOnlySpan<byte> src, Span<byte> dst, int width)
        {
            if (src.Length < width * 2 || dst.Length < width * 4) throw new ArgumentException("src or dst is shorter than width pixels");
            ref short s = ref Unsafe.As<byte, short>(ref MemoryMarshal.GetReference(src));
            ref int d = ref Unsafe.As<byte, int>(ref MemoryMarshal.GetReference(dst));
            nuint w = (nuint)width, x = 0;
            if (Vector128.IsHardwareAccelerated)
            {
                Vector128<int> colour = Vector128.Create(0x00FFFFFF);
                for (; x + 8 <= w; x += 8)
                {
                    (Vector128<int> lo, Vector128<int> hi) = Vector128.Widen(Vector128.LoadUnsafe(ref s, x));
                    (Vector128.LoadUnsafe(ref d, x) & (lo >> 15 | colour)).StoreUnsafe(ref d, x);
                    (Vector128.LoadUnsafe(ref d, x + 4) & (hi >> 15 | colour)).StoreUnsafe(ref d, x + 4);
                }
            }
            for (; x < w; x++) Unsafe.Add(ref d, x) &= Unsafe.Add(ref s, x) >> 15 | 0x00FFFFFF;
        }

        // Writes width colour-map entries, one per 16-bit index, as 32-bit pixels.
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        private static void LookupRow16(ReadOnlySpan<byte> src, uint[] palette, in Info info, bool alpha, int width, Span<byte> dst)
        {
            Span<uint> pixels = MemoryMarshal.Cast<byte, uint>(dst).Slice(0, width);
            uint missing = alpha ? 0 : 0xFF000000u;
            for (int x = 0; x < pixels.Length; x++)
            {
                int index = BinaryPrimitives.ReadUInt16LittleEndian(src.Slice(x * 2)) - info.mapFirst;
                pixels[x] = (uint)index < (uint)info.mapLength ? palette[index] : missing;
            }
        }

        // True when a decoded RG8 or 32-bit row carries any alpha.
        private static bool HasAlpha(ReadOnlySpan<byte> row, int width, PixelLayout layout)
        {
            if (layout != PixelLayout.RG8) return PixelRows.HasAnyAlpha(row.Slice(0, width * 4), 0xFF000000u);
            return PixelRows.HasAnyAlpha(row.Slice(0, width * 2), 0xFF00FF00u) || (width & 1) != 0 && row[width * 2 - 1] != 0;
        }

        // Sets alpha to 255 on every pixel of a decoded row.
        private static void ForceOpaque(Span<byte> row, int width, PixelLayout layout)
        {
            if (layout == PixelLayout.RGBA8 || layout == PixelLayout.BGRA8) PixelRows.ForceOpaque(row, width);
            else PixelRows.MakeOpaque(row, width, layout);
        }

        // Mirrors a decoded row of a right-to-left file.
        private static void Reverse(Span<byte> row, int width, PixelLayout layout)
        {
            if (layout == PixelLayout.R8) row.Slice(0, width).Reverse();
            else if (layout == PixelLayout.RG8) MemoryMarshal.Cast<byte, ushort>(row.Slice(0, width * 2)).Reverse();
            else MemoryMarshal.Cast<byte, uint>(row.Slice(0, width * 4)).Reverse();
        }

        // Fills one row of stored pixels from packets, which may run on across rows.
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        private static void ReadRunLengthRow(ReadOnlySpan<byte> data, Span<byte> raw, int rowBytes, int bpp, ref int pos, ref int left, ref bool run, ref int runAt)
        {
            for (int at = 0; at < rowBytes;)
            {
                if (left == 0)
                {
                    if (Vector128.IsHardwareAccelerated)
                    {
                        ReadWholePackets(data, raw, rowBytes, bpp, ref pos, ref at);
                        if (at == rowBytes) return;
                    }
                    if (pos >= data.Length) throw new ImageFormatException("TGA run-length data ends early");
                    byte packet = data[pos++];
                    left = (packet & 0x7F) + 1;
                    run = (packet & 0x80) != 0;
                    if (run)
                    {
                        runAt = pos;
                        pos += bpp;
                    }
                }
                int count = Math.Min(left, (rowBytes - at) / bpp), bytes = count * bpp;
                if (run)
                {
                    if (runAt + bpp > data.Length) throw new ImageFormatException("TGA run-length data ends early");
                    Repeat(data.Slice(runAt, bpp), raw.Slice(at, bytes));
                }
                else
                {
                    if (pos + bytes > data.Length) throw new ImageFormatException("TGA run-length data ends early");
                    data.Slice(pos, bytes).CopyTo(raw.Slice(at));
                    pos += bytes;
                }
                at += bytes;
                left -= count;
            }
        }

        // Expands packets while the next one ends inside the row and lies clear of the end of the data.
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        private static void ReadWholePackets(ReadOnlySpan<byte> data, Span<byte> raw, int rowBytes, int bpp, ref int pos, ref int at)
        {
            if (data.Length < PacketReach || raw.Length < rowBytes + RowSlack) return;
            ref byte s = ref MemoryMarshal.GetReference(data);
            ref byte d = ref MemoryMarshal.GetReference(raw);
            nuint p = (nuint)pos, o = (nuint)at, end = (nuint)rowBytes, last = (nuint)(data.Length - PacketReach), size = (nuint)bpp;

            // a vector holds whole pixels: the stored bytes of a raw packet, or the one pixel of a run repeated
            nuint step = bpp == 3 ? 15u : 16u;
            Span<Vector128<byte>> orders = stackalloc Vector128<byte>[2];
            orders[0] = Vector128.Create((byte)0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15);
            orders[1] = bpp switch
            {
                1 => Vector128<byte>.Zero,
                2 => Vector128.Create((byte)0, 1, 0, 1, 0, 1, 0, 1, 0, 1, 0, 1, 0, 1, 0, 1),
                3 => Vector128.Create((byte)0, 1, 2, 0, 1, 2, 0, 1, 2, 0, 1, 2, 0, 1, 2, 0),
                _ => Vector128.Create((byte)0, 1, 2, 3, 0, 1, 2, 3, 0, 1, 2, 3, 0, 1, 2, 3)
            };
            ref Vector128<byte> order = ref MemoryMarshal.GetReference(orders);

            while (o < end && p <= last)
            {
                nuint packet = Unsafe.Add(ref s, p), isRun = packet >> 7, bytes = ((packet & 127) + 1) * size;
                if (bytes > end - o) break;
                p++;
                Vector128<byte> pick = Unsafe.Add(ref order, isRun);
                Vector128<byte> v = Shuffle(Vector128.LoadUnsafe(ref s, p), pick);
                v.StoreUnsafe(ref d, o);
                Shuffle(Vector128.LoadUnsafe(ref s, p + (step & (isRun - 1))), pick).StoreUnsafe(ref d, o + step);
                nuint from = p;
                p += isRun != 0 ? size : bytes;
                if (bytes > step * 2)
                {
                    if (isRun != 0)
                    {
                        for (nuint i = step * 2; i < bytes; i += step * 2)
                        {
                            v.StoreUnsafe(ref d, o + i);
                            v.StoreUnsafe(ref d, o + i + step);
                        }
                    }
                    else
                    {
                        for (nuint i = step * 2; i < bytes; i += step * 2)
                        {
                            Vector128.LoadUnsafe(ref s, from + i).StoreUnsafe(ref d, o + i);
                            Vector128.LoadUnsafe(ref s, from + i + step).StoreUnsafe(ref d, o + i + step);
                        }
                    }
                }
                o += bytes;
            }
            pos = (int)p;
            at = (int)o;
        }

        // Vector128.Shuffle for an order the JIT cannot see as a constant, which .NET 8 would not turn into one instruction.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector128<byte> Shuffle(Vector128<byte> v, Vector128<byte> order) => Ssse3.IsSupported ? Ssse3.Shuffle(v, order) : Vector128.Shuffle(v, order);

        // Fills span with copies of one stored pixel.
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        private static void Repeat(ReadOnlySpan<byte> pixel, Span<byte> span)
        {
            if (pixel.Length == 4) MemoryMarshal.Cast<byte, uint>(span).Fill(MemoryMarshal.Read<uint>(pixel));
            else if (pixel.Length == 1) span.Fill(pixel[0]);
            else
            {
                pixel.CopyTo(span);
                for (int filled = pixel.Length; filled < span.Length; filled *= 2) span.Slice(0, Math.Min(filled, span.Length - filled)).CopyTo(span.Slice(filled));
            }
        }

        // The colour map as 32-bit pixels; for 8-bit indices all 256 of them, the first-entry offset folded in.
        private static uint[] ReadPalette(ReadOnlySpan<byte> data, in Info info, bool alpha, bool bgra)
        {
            int entryBytes = (info.mapEntryBits + 7) / 8, start = HeaderSize + info.idLength;
            int count = info.depth == 8 ? 256 : info.mapLength, first = info.depth == 8 ? info.mapFirst : 0;
            uint[] palette = ArrayPool<uint>.Shared.Rent(count);
            for (int i = 0; i < count; i++)
            {
                int entry = i - first;
                uint c = (uint)entry < (uint)info.mapLength ? Colour(data.Slice(start + entry * entryBytes), info.mapEntryBits, alpha) : alpha ? 0 : 0xFF000000u;
                palette[i] = bgra ? (c & 0xFF00FF00u) | (c >> 16 & 0xFF) | (c & 0xFF) << 16 : c;
            }
            return palette;
        }

        // A stored 15, 16, 24 or 32-bit colour as little-endian RGBA8.
        private static uint Colour(ReadOnlySpan<byte> p, int bits, bool alpha)
        {
            if (bits == 24) return p[2] | (uint)p[1] << 8 | (uint)p[0] << 16 | 0xFF000000u;
            if (bits == 32) return p[2] | (uint)p[1] << 8 | (uint)p[0] << 16 | (alpha ? (uint)p[3] << 24 : 0xFF000000u);
            int v = BinaryPrimitives.ReadUInt16LittleEndian(p);
            uint r = Widen5((v >> 10) & 31), g = Widen5((v >> 5) & 31), b = Widen5(v & 31);
            uint a = bits == 16 && alpha && (v & 0x8000) == 0 ? 0u : 255u;
            return r | g << 8 | b << 16 | a << 24;
        }

        private static uint Widen5(int c) => (uint)(c << 3 | c >> 2);

        private static bool TryReadInfo(ReadOnlySpan<byte> data, out Info info)
        {
            info = default;
            if (data.Length < HeaderSize) return false;
            info.idLength = data[0];
            info.mapType = data[1];
            info.imageType = data[2];
            info.mapFirst = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(3));
            info.mapLength = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(5));
            info.mapEntryBits = data[7];
            info.width = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(12));
            info.height = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(14));
            info.depth = data[16];
            byte descriptor = data[17];
            info.alphaBits = descriptor & 15;
            info.rightToLeft = (descriptor & 0x10) != 0;
            info.topDown = (descriptor & 0x20) != 0;

            if (info.mapType > 1 || (descriptor & 0xC0) != 0 || info.width == 0 || info.height == 0 || info.alphaBits > 8) return false;
            int kind = info.imageType & 7;
            if ((info.imageType & ~(7 | RunLength)) != 0) return false;
            bool validEntry = info.mapEntryBits == 15 || info.mapEntryBits == 16 || info.mapEntryBits == 24 || info.mapEntryBits == 32;
            if (kind == Mapped)
            {
                if (info.mapType != 1 || info.mapLength == 0 || !validEntry || (info.depth != 8 && info.depth != 16)) return false;
            }
            else if (kind == TrueColour)
            {
                if (info.depth != 15 && info.depth != 16 && info.depth != 24 && info.depth != 32) return false;
            }
            else if (kind == Grey)
            {
                if (info.depth != 8 && info.depth != 16) return false;
            }
            else return false;
            if (info.mapType == 1 && info.mapLength > 0 && !validEntry) return false;

            int mapBytes = info.mapType == 1 ? info.mapLength * ((info.mapEntryBits + 7) / 8) : 0;
            info.pixelStart = HeaderSize + info.idLength + mapBytes;
            return info.pixelStart <= data.Length;
        }
    }
}
