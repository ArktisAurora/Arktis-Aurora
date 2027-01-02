using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace Arctis.Imaging
{
    // GIF 87a / 89a: the first frame, placed on a transparent canvas the size of the logical screen.
    internal static class GifDecoder
    {
        private const int MaxCodes = 4096;

        // room around the indices: the 256 literals in front, one longest string and a vector behind
        private const int Front = 256;
        private const int Slack = MaxCodes + 64;
        private const uint MissingColour = 0xFF000000u;

        internal static bool TryReadHeader(ReadOnlySpan<byte> data, out ImageHeader header)
        {
            header = default;
            if (data.Length < 13 || data[0] != (byte)'G' || data[1] != (byte)'I' || data[2] != (byte)'F' || data[3] != (byte)'8'
                || (data[4] != (byte)'7' && data[4] != (byte)'9') || data[5] != (byte)'a')
                return false;
            int width = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(6));
            int height = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(8));
            header = new ImageHeader(ImageFormat.Gif, width, height, 4, 8, true);
            return true;
        }

        // Decodes the first image block; pixels outside it, and transparent ones, are transparent black.
        internal static void Decode(ReadOnlySpan<byte> data, Span<byte> destination, int pitch, PixelLayout layout)
        {
            int width = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(6));
            int height = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(8));
            uint[] palette = ArrayPool<uint>.Shared.Rent(256);
            byte[] indices = Array.Empty<byte>();
            try
            {
                int pos = 13;
                byte screen = data[10];
                int globalCount = 0;
                if ((screen & 0x80) != 0)
                {
                    globalCount = 2 << (screen & 7);
                    if (pos + globalCount * 3 > data.Length) throw new ImageFormatException("GIF global colour table runs past the end");
                    pos += globalCount * 3;
                }

                // blocks up to the first image descriptor; a graphic control extension carries its transparency
                int transparent = -1;
                while (true)
                {
                    if (pos >= data.Length) throw new ImageFormatException("GIF has no image");
                    byte introducer = data[pos++];
                    if (introducer == 0x2C) break;
                    if (introducer != 0x21) throw new ImageFormatException($"GIF block 0x{introducer:X2} is not an image or an extension");
                    if (pos >= data.Length) throw new ImageFormatException("GIF extension ends early");
                    byte label = data[pos++];
                    if (label == 0xF9 && pos + 5 <= data.Length && data[pos] >= 4)
                        transparent = (data[pos + 1] & 1) != 0 ? data[pos + 4] : -1;
                    pos = SkipSubBlocks(data, pos);
                }

                if (pos + 9 > data.Length) throw new ImageFormatException("GIF image descriptor ends early");
                int left = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(pos));
                int top = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(pos + 2));
                int frameWidth = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(pos + 4));
                int frameHeight = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(pos + 6));
                byte frame = data[pos + 8];
                pos += 9;
                if ((frame & 0x80) != 0)
                {
                    int localCount = 2 << (frame & 7);
                    if (pos + localCount * 3 > data.Length) throw new ImageFormatException("GIF local colour table runs past the end");
                    ReadPalette(data.Slice(pos, localCount * 3), palette);
                    pos += localCount * 3;
                }
                else ReadPalette(data.Slice(13, globalCount * 3), palette);
                if (transparent >= 0) palette[transparent] = 0;
                ToLayout(palette, layout);

                int count = frameWidth * frameHeight;
                int produced = 0;
                if (count < 0 || count > int.MaxValue - Front - Slack) throw new ArgumentOutOfRangeException();
                if (count != 0)
                {
                    indices = ArrayPool<byte>.Shared.Rent(Front + count + Slack);
                    produced = Decompress(data, pos, indices, count);
                }

                // canvas rows; an interlaced frame stores its rows in four passes
                bool interlaced = (frame & 0x40) != 0;
                int pass1 = (frameHeight + 7) / 8, pass2 = (frameHeight + 3) / 8, pass3 = (frameHeight + 1) / 4;
                int x0 = Math.Min(left, width), x1 = Math.Min(left + frameWidth, width);
                int size = layout == PixelLayout.R8 ? 1 : layout == PixelLayout.RG8 ? 2 : 4;
                for (int y = 0; y < height; y++)
                {
                    Span<byte> row = destination.Slice(y * pitch, width * size);
                    int fy = y - top;
                    if (fy < 0 || fy >= frameHeight)
                    {
                        row.Clear();
                        continue;
                    }
                    int stored = !interlaced ? fy : (fy & 7) == 0 ? fy >> 3 : (fy & 7) == 4 ? pass1 + (fy >> 3)
                        : (fy & 3) == 2 ? pass1 + pass2 + (fy >> 2) : pass1 + pass2 + pass3 + (fy >> 1);
                    int start = stored * frameWidth - left;
                    int end = Math.Max(Math.Min(x1, produced - start), x0);
                    row.Slice(0, x0 * size).Clear();
                    if (end > x0) Lookup(indices.AsSpan(Front + start + x0, end - x0), palette, row.Slice(x0 * size), size);
                    row.Slice(end * size).Clear();
                }
            }
            finally
            {
                ArrayPool<uint>.Shared.Return(palette);
                if (indices.Length > 0) ArrayPool<byte>.Shared.Return(indices);
            }
        }

        // Fills all 256 entries; an index past the table's end reads opaque black.
        private static void ReadPalette(ReadOnlySpan<byte> table, uint[] palette)
        {
            int entries = table.Length / 3;
            for (int i = 0; i < entries; i++) palette[i] = table[i * 3] | (uint)table[i * 3 + 1] << 8 | (uint)table[i * 3 + 2] << 16 | 0xFF000000u;
            palette.AsSpan(entries, 256 - entries).Fill(MissingColour);
        }

        // Turns RGBA entries into pixels of the output layout.
        private static void ToLayout(uint[] palette, PixelLayout layout)
        {
            if (layout == PixelLayout.RGBA8) return;
            for (int i = 0; i < 256; i++)
            {
                uint c = palette[i];
                if (layout == PixelLayout.BGRA8) palette[i] = c & 0xFF00FF00u | (c & 0xFF) << 16 | c >> 16 & 0xFF;
                else palette[i] = PixelRows.Luma((byte)c, (byte)(c >> 8), (byte)(c >> 16)) | c >> 24 << 8;
            }
        }

        // Writes one palette entry per index as pixels of size bytes; sixteen equal indices are filled at once.
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        private static void Lookup(ReadOnlySpan<byte> indices, uint[] palette, Span<byte> row, int size)
        {
            if (palette.Length < 256 || row.Length < indices.Length * size) throw new ArgumentException("palette or row is too short");
            ref byte s = ref MemoryMarshal.GetReference(indices);
            ref uint p = ref MemoryMarshal.GetArrayDataReference(palette);
            ref byte d = ref MemoryMarshal.GetReference(row);
            nuint x = 0, count = (nuint)indices.Length;
            for (; x + 16 <= count; x += 16)
            {
                byte index = Unsafe.Add(ref s, x);
                ref byte o = ref Unsafe.Add(ref d, x * (nuint)size);
                if (Vector128.LoadUnsafe(ref s, x) == Vector128.Create(index))
                {
                    uint c = Unsafe.Add(ref p, index);
                    if (size == 1)
                    {
                        Vector128.Create((byte)c).StoreUnsafe(ref o);
                        continue;
                    }
                    Vector256<byte> v = size == 4 ? Vector256.Create(c).AsByte() : Vector256.Create((ushort)c).AsByte();
                    v.StoreUnsafe(ref o);
                    if (size == 4) v.StoreUnsafe(ref o, 32);
                    continue;
                }
                for (nuint i = 0; i < 16; i += 8)
                {
                    ulong eight = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref s, x + i));
                    if (size == 4)
                    {
                        Unsafe.WriteUnaligned(ref Unsafe.Add(ref o, i * 4), Unsafe.Add(ref p, (nuint)(byte)eight) | (ulong)Unsafe.Add(ref p, (nuint)(byte)(eight >> 8)) << 32);
                        Unsafe.WriteUnaligned(ref Unsafe.Add(ref o, i * 4 + 8), Unsafe.Add(ref p, (nuint)(byte)(eight >> 16)) | (ulong)Unsafe.Add(ref p, (nuint)(byte)(eight >> 24)) << 32);
                        Unsafe.WriteUnaligned(ref Unsafe.Add(ref o, i * 4 + 16), Unsafe.Add(ref p, (nuint)(byte)(eight >> 32)) | (ulong)Unsafe.Add(ref p, (nuint)(byte)(eight >> 40)) << 32);
                        Unsafe.WriteUnaligned(ref Unsafe.Add(ref o, i * 4 + 24), Unsafe.Add(ref p, (nuint)(byte)(eight >> 48)) | (ulong)Unsafe.Add(ref p, (nuint)(eight >> 56)) << 32);
                    }
                    else
                        for (nuint k = 0; k < 8; k++, eight >>= 8) WritePixel(ref Unsafe.Add(ref o, (i + k) * (nuint)size), Unsafe.Add(ref p, (nuint)(byte)eight), size);
                }
            }
            for (; x < count; x++) WritePixel(ref Unsafe.Add(ref d, x * (nuint)size), Unsafe.Add(ref p, Unsafe.Add(ref s, x)), size);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void WritePixel(ref byte d, uint c, int size)
        {
            if (size == 4) Unsafe.WriteUnaligned(ref d, c);
            else if (size == 2) Unsafe.WriteUnaligned(ref d, (ushort)c);
            else d = (byte)c;
        }

        private static int SkipSubBlocks(ReadOnlySpan<byte> data, int pos)
        {
            while (pos < data.Length)
            {
                int size = data[pos++];
                if (size == 0) return pos;
                pos += size;
            }
            throw new ImageFormatException("GIF sub-blocks run past the end");
        }

        // Variable-width LZW over the image's sub-blocks; returns how many indices it wrote, fewer if the data ends early.
        // The indices start at Front; output holds Slack bytes past them, which may be written.
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        private static int Decompress(ReadOnlySpan<byte> data, int pos, byte[] output, int count)
        {
            if (pos >= data.Length) throw new ImageFormatException("GIF image data ends early");
            int minimum = data[pos++];
            if (minimum < 1 || minimum > 11) throw new ImageFormatException($"GIF LZW minimum code size {minimum} is out of range");

            // the sub-blocks joined into one run, with room for a whole read at its last byte
            int total = 0;
            for (int p = pos; p < data.Length && data[p] != 0; p += data[p] + 1) total += data[p];
            byte[] stream = ArrayPool<byte>.Shared.Rent(total + 4);
            ulong[] table = ArrayPool<ulong>.Shared.Rent(MaxCodes);
            try
            {
                int length = 0;
                for (int p = pos; p < data.Length && data[p] != 0; p += data[p] + 1)
                {
                    int size = Math.Min(data[p], data.Length - p - 1);
                    data.Slice(p + 1, size).CopyTo(stream.AsSpan(length));
                    length += size;
                }

                for (int c = 0; c < Front; c++) output[c] = (byte)c;
                if (minimum >= 10) return UnpackWide(stream, length, table, minimum, output, count);
                for (uint c = 0; c < 1u << minimum; c++) table[c] = (ulong)(byte)c << 32 | 1;
                return Unpack(stream, length, table, minimum, output, count);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(stream);
                ArrayPool<ulong>.Shared.Return(table);
            }
        }

        // The code loop. A code's string is a place in the output and a length: each entry is the previous string and the
        // byte that followed it. Literals stand in front of the output.
        [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
        private static int Unpack(byte[] stream, int length, ulong[] table, int minimum, byte[] output, int count)
        {
            ref byte s = ref MemoryMarshal.GetArrayDataReference(stream);
            ref byte d = ref MemoryMarshal.GetArrayDataReference(output);
            ref ulong t = ref MemoryMarshal.GetArrayDataReference(table);
            long bit = 0, bits = length * 8L;
            nint at = Front, end = Front + (nint)count;
            uint clear = 1u << minimum;
            while (at < end)
            {
                // the first code after a clear is a literal
                int codeSize = minimum + 1;
                uint next = clear + 2;
                if (bit + codeSize > bits) break;
                uint code = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref s, (nint)(bit >> 3))) >> (int)(bit & 7) & ~(uint.MaxValue << codeSize);
                bit += codeSize;
                if (code == clear) continue;
                if (code > clear) break;
                Unsafe.Add(ref d, at) = (byte)code;
                ulong added = (ulong)at << 32 | 2;
                at++;

                while (at < end)
                {
                    if (bit + codeSize > bits) goto Done;
                    code = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref s, (nint)(bit >> 3))) >> (int)(bit & 7) & ~(uint.MaxValue << codeSize);
                    bit += codeSize;
                    if (code - clear <= 1)
                    {
                        if (code == clear) break;
                        goto Done;
                    }
                    if (code >= next)
                    {
                        // the entry this code adds ends in its own first byte
                        if (code > next) goto Done;
                        Unsafe.Add(ref d, at) = Unsafe.Add(ref d, (nint)(added >> 32));
                    }
                    if (next < MaxCodes)
                    {
                        Unsafe.Add(ref t, next) = added;
                        next++;
                        if (next == 1u << codeSize && codeSize < 12) codeSize++;
                    }

                    ulong entry = Unsafe.Add(ref t, code);
                    nint size = (nint)(uint)entry;
                    ref byte from = ref Unsafe.Add(ref d, (nint)(entry >> 32));
                    ref byte o = ref Unsafe.Add(ref d, at);
                    Vector128.LoadUnsafe(ref from).StoreUnsafe(ref o);
                    if (size > 16)
                        for (nint i = 16; i < size; i += 16) Vector128.LoadUnsafe(ref Unsafe.Add(ref from, i)).StoreUnsafe(ref Unsafe.Add(ref o, i));
                    added = ((ulong)at << 32) + (ulong)size + 1;
                    at += size;
                }
            }
        Done:
            return (int)Math.Min(at - Front, count);
        }

        // Minimum code sizes of 10 and 11, which no encoder writes: a literal from 512 up is code >> 8 | 1 bytes long, all
        // zero but the last. An entry: previous code, last byte << 16, first byte << 24, length << 32.
        private static int UnpackWide(byte[] stream, int length, ulong[] table, int minimum, byte[] output, int count)
        {
            int clear = 1 << minimum, codeSize = minimum + 1, next = clear + 2, previous = -1, at = Front, end = Front + count;
            for (int c = 0; c < clear; c++) table[c] = (ulong)(byte)c * 0x1010000 | (ulong)(c >> 8 | 1) << 32;
            for (long bit = 0, bits = length * 8L; at < end && bit + codeSize <= bits;)
            {
                int code = (int)(BinaryPrimitives.ReadUInt32LittleEndian(stream.AsSpan((int)(bit >> 3))) >> (int)(bit & 7)) & ((1 << codeSize) - 1);
                bit += codeSize;
                if (code == clear)
                {
                    codeSize = minimum + 1;
                    next = clear + 2;
                    previous = -1;
                    continue;
                }
                if (code == clear + 1 || code > (previous < 0 ? clear : next)) break;
                if (previous >= 0 && next < MaxCodes)
                {
                    ulong first = table[code < next ? code : previous] >> 24 & 0xFF, longer = (table[previous] >> 24) + 0x100;
                    table[next++] = longer << 24 | first << 16 | (uint)previous;
                    if (next == 1 << codeSize && codeSize < 12) codeSize++;
                }
                int stop = at + (int)(table[code] >> 32);
                for (int i = stop - 1, walk = code; i >= at; i--)
                {
                    output[i] = (byte)(table[walk] >> 16);
                    walk = (int)(table[walk] & 0xFFFF);
                }
                at = stop;
                previous = code;
            }
            return Math.Min(at - Front, count);
        }
    }
}
