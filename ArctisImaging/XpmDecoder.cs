using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Buffers.Text;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Arctis.Imaging
{
    // X PixMap 3: quoted C strings holding the values line, the colour table and the pixel rows.
    // Colours are hex or None; a named colour is not supported.
    internal static class XpmDecoder
    {
        private const int MaxCharsPerPixel = 8;
        private const ulong HashFactor = 0x9E3779B97F4A7C15;

        private struct Info
        {
            public int width, height, colours, cpp, tableStart;
        }

        private struct Slot
        {
            public ulong key;
            public uint pixel;
            public bool used;
        }

        internal static bool TryReadHeader(ReadOnlySpan<byte> data, out ImageHeader header)
        {
            header = default;
            if (!TryReadInfo(data, out Info info)) return false;
            header = new ImageHeader(ImageFormat.Xpm, info.width, info.height, 4, 8, true);
            return true;
        }

        internal static void Decode(ReadOnlySpan<byte> data, Span<byte> destination, int pitch, PixelLayout layout)
        {
            if (!TryReadInfo(data, out Info info)) throw new ImageFormatException("XPM header is invalid");
            switch (layout)
            {
                case PixelLayout.R8: DecodeAs<byte>(data, info, destination, pitch, layout); break;
                case PixelLayout.RG8: DecodeAs<ushort>(data, info, destination, pitch, layout); break;
                default: DecodeAs<uint>(data, info, destination, pitch, layout); break;
            }
        }

        // T is one pixel of the layout; the tables hold colours already converted to it.
        private static void DecodeAs<T>(ReadOnlySpan<byte> data, in Info info, Span<byte> destination, int pitch, PixelLayout layout) where T : unmanaged
        {
            int width = info.width, cpp = info.cpp;
            bool direct = cpp <= 2;
            // a valid colour entry fills at least cpp + 8 bytes of the file, so the hash table is never over half full
            int bits = direct ? 8 * cpp : BitOperations.Log2((uint)Math.Min(info.colours, data.Length / (cpp + 8)) | 1) + 2;
            int size = 1 << bits, shift = 64 - bits;
            uint[] table = direct ? ArrayPool<uint>.Shared.Rent(size) : Array.Empty<uint>();
            Slot[] hashed = direct ? Array.Empty<Slot>() : ArrayPool<Slot>.Shared.Rent(size);
            try
            {
                if (direct) table.AsSpan(0, size).Clear();
                else hashed.AsSpan(0, size).Clear();
                int pos = info.tableStart;
                for (int i = 0; i < info.colours; i++)
                {
                    ReadOnlySpan<byte> entry = NextString(data, ref pos);
                    if (entry.Length < cpp) throw new ImageFormatException("XPM colour entry is shorter than its key");
                    uint pixel = ToLayout(ParseColour(entry.Slice(cpp)), layout);
                    ulong key = KeyEndingAt(ref Unsafe.Add(ref MemoryMarshal.GetReference(entry), cpp), 64 - 8 * cpp);
                    if (direct)
                    {
                        table[(int)key] = pixel;
                        continue;
                    }
                    int at = (int)(key * HashFactor >> shift);
                    while (hashed[at].used && hashed[at].key != key) at = at + 1 & size - 1;
                    hashed[at] = new Slot { key = key, pixel = pixel, used = true };
                }

                ref uint pixels = ref MemoryMarshal.GetArrayDataReference(table);
                ref Slot slots = ref MemoryMarshal.GetArrayDataReference(hashed);
                for (int y = 0; y < info.height; y++)
                {
                    ReadOnlySpan<byte> row = NextString(data, ref pos);
                    if (row.Length < (long)width * cpp) throw new ImageFormatException("XPM pixel row is short");
                    Span<byte> line = destination.Slice(y * pitch, width * Unsafe.SizeOf<T>());
                    ref byte s = ref MemoryMarshal.GetReference(row);
                    ref T d = ref Unsafe.As<byte, T>(ref MemoryMarshal.GetReference(line));
                    int x = 0;
                    if (cpp == 1 && Unsafe.SizeOf<T>() == 4) PixelRows.LookupRow(row, table, width, line);
                    else if (cpp == 1)
                    {
                        for (; x + 4 <= width; x += 4)
                        {
                            uint keys = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref s, x));
                            Unsafe.Add(ref d, x) = Unsafe.As<uint, T>(ref Unsafe.Add(ref pixels, (nuint)(byte)keys));
                            Unsafe.Add(ref d, x + 1) = Unsafe.As<uint, T>(ref Unsafe.Add(ref pixels, (nuint)(byte)(keys >> 8)));
                            Unsafe.Add(ref d, x + 2) = Unsafe.As<uint, T>(ref Unsafe.Add(ref pixels, (nuint)(byte)(keys >> 16)));
                            Unsafe.Add(ref d, x + 3) = Unsafe.As<uint, T>(ref Unsafe.Add(ref pixels, (nuint)(keys >> 24)));
                        }
                        for (; x < width; x++) Unsafe.Add(ref d, x) = Unsafe.As<uint, T>(ref Unsafe.Add(ref pixels, Unsafe.Add(ref s, x)));
                    }
                    else if (direct)
                    {
                        for (; x + 4 <= width; x += 4)
                        {
                            ulong keys = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref s, x * 2));
                            Unsafe.Add(ref d, x) = Unsafe.As<uint, T>(ref Unsafe.Add(ref pixels, (nuint)(ushort)keys));
                            Unsafe.Add(ref d, x + 1) = Unsafe.As<uint, T>(ref Unsafe.Add(ref pixels, (nuint)(ushort)(keys >> 16)));
                            Unsafe.Add(ref d, x + 2) = Unsafe.As<uint, T>(ref Unsafe.Add(ref pixels, (nuint)(ushort)(keys >> 32)));
                            Unsafe.Add(ref d, x + 3) = Unsafe.As<uint, T>(ref Unsafe.Add(ref pixels, (nuint)(keys >> 48)));
                        }
                        for (; x < width; x++) Unsafe.Add(ref d, x) = Unsafe.As<uint, T>(ref Unsafe.Add(ref pixels, Unsafe.ReadUnaligned<ushort>(ref Unsafe.Add(ref s, x * 2))));
                    }
                    else
                    {
                        int drop = 64 - 8 * cpp;
                        for (; x < width; x++)
                        {
                            s = ref Unsafe.Add(ref s, cpp);
                            ulong key = KeyEndingAt(ref s, drop);
                            nuint at = (nuint)(key * HashFactor >> shift);
                            // an unused slot holds pixel 0, the colour of a key that is not in the table
                            while (Unsafe.Add(ref slots, at).key != key && Unsafe.Add(ref slots, at).used) at = at + 1 & (nuint)size - 1;
                            Unsafe.Add(ref d, x) = Unsafe.As<uint, T>(ref Unsafe.Add(ref slots, at).pixel);
                        }
                    }
                }
            }
            finally
            {
                if (direct) ArrayPool<uint>.Shared.Return(table);
                else ArrayPool<Slot>.Shared.Return(hashed);
            }
        }

        // The key before end, cut from eight bytes; the file's first line keeps them inside the file.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static ulong KeyEndingAt(ref byte end, int drop) => Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref end, -8)) >> drop;

        private static uint ToLayout(uint rgba, PixelLayout layout)
        {
            if (layout == PixelLayout.RGBA8) return rgba;
            byte r = (byte)rgba, g = (byte)(rgba >> 8), b = (byte)(rgba >> 16);
            if (layout == PixelLayout.BGRA8) return rgba & 0xFF00FF00 | (uint)r << 16 | b;
            return PixelRows.Luma(r, g, b) | rgba >> 24 << 8;
        }

        private static bool TryReadInfo(ReadOnlySpan<byte> data, out Info info)
        {
            info = default;
            int start = 0;
            while (start < data.Length && (data[start] == (byte)' ' || data[start] == (byte)'\t' || data[start] == (byte)'\r' || data[start] == (byte)'\n')) start++;
            if (!data.Slice(start).StartsWith("/* XPM */"u8)) return false;
            int pos = start + 9;
            ReadOnlySpan<byte> values;
            try
            {
                values = NextString(data, ref pos);
            }
            catch (ImageFormatException)
            {
                return false;
            }
            int p = 0;
            info.width = Number(values, ref p);
            info.height = Number(values, ref p);
            info.colours = Number(values, ref p);
            info.cpp = Number(values, ref p);
            info.tableStart = pos;
            return info.width > 0 && info.height > 0 && info.colours > 0 && info.cpp > 0 && info.cpp <= MaxCharsPerPixel;
        }

        // The contents of the next double-quoted string, skipping C comments between strings.
        private static ReadOnlySpan<byte> NextString(ReadOnlySpan<byte> data, scoped ref int pos)
        {
            while (pos < data.Length)
            {
                byte b = data[pos];
                if (b == (byte)'"')
                {
                    int end = data.Slice(pos + 1).IndexOf((byte)'"');
                    if (end < 0) break;
                    ReadOnlySpan<byte> s = data.Slice(pos + 1, end);
                    pos += end + 2;
                    return s;
                }
                if (b == (byte)'/' && pos + 1 < data.Length && data[pos + 1] == (byte)'*')
                {
                    int close = data.Slice(pos + 2).IndexOf("*/"u8);
                    if (close < 0) break;
                    pos += close + 4;
                    continue;
                }
                pos++;
            }
            throw new ImageFormatException("XPM string is missing or unterminated");
        }

        // The colour for the first of the c, g, g4, m keys present, in that order of preference.
        private static uint ParseColour(ReadOnlySpan<byte> spec)
        {
            // the common " c #RRGGBB"
            if (spec.Length == 10 && spec.StartsWith(" c #"u8) && Utf8Parser.TryParse(spec.Slice(4), out uint rgb, out int read, 'x') && read == 6)
                return 0xFF000000u | BinaryPrimitives.ReverseEndianness(rgb << 8);

            ReadOnlySpan<byte> best = default;
            int bestRank = int.MaxValue;
            int p = 0;
            while (true)
            {
                ReadOnlySpan<byte> key = Token(spec, ref p);
                if (key.Length == 0) break;
                // a value runs to the next key, so a named colour may hold spaces
                int valueStart = p, valueEnd = p;
                while (true)
                {
                    int before = p;
                    ReadOnlySpan<byte> word = Token(spec, ref p);
                    if (word.Length == 0 || IsKey(word))
                    {
                        p = before;
                        break;
                    }
                    valueEnd = p;
                }
                int rank = key.SequenceEqual("c"u8) ? 0 : key.SequenceEqual("g"u8) ? 1 : key.SequenceEqual("g4"u8) ? 2 : key.SequenceEqual("m"u8) ? 3 : int.MaxValue;
                if (rank < bestRank)
                {
                    bestRank = rank;
                    best = spec.Slice(valueStart, valueEnd - valueStart).Trim((byte)' ');
                }
            }
            if (best.Length == 0) throw new ImageFormatException("XPM colour entry has no colour");
            if (best.Length == 4 && (best[0] | 0x20) == 'n' && (best[1] | 0x20) == 'o' && (best[2] | 0x20) == 'n' && (best[3] | 0x20) == 'e') return 0;
            if (best[0] != (byte)'#') throw new NotSupportedException($"XPM named colour \"{System.Text.Encoding.ASCII.GetString(best)}\" is not supported");
            int digits = best.Length - 1;
            if (digits % 3 != 0 || digits < 3 || digits > 12) throw new ImageFormatException("XPM hex colour has the wrong length");
            int per = digits / 3;
            uint rgba = 0xFF000000u;
            for (int ch = 0; ch < 3; ch++)
            {
                int v = 0;
                for (int d = 0; d < per; d++)
                {
                    int c = best[1 + ch * per + d] | 0x20, h = c >= '0' && c <= '9' ? c - '0' : c >= 'a' && c <= 'f' ? c - 'a' + 10 : -1;
                    if (h < 0) throw new ImageFormatException("XPM hex colour holds a non-hex digit");
                    v = v << 4 | h;
                }
                int eight = per == 1 ? v * 17 : v >> (4 * per - 8);
                rgba |= (uint)eight << (8 * ch);
            }
            return rgba;
        }

        private static bool IsKey(ReadOnlySpan<byte> w) => w.SequenceEqual("c"u8) || w.SequenceEqual("g"u8) || w.SequenceEqual("g4"u8) || w.SequenceEqual("m"u8) || w.SequenceEqual("s"u8);

        private static ReadOnlySpan<byte> Token(ReadOnlySpan<byte> s, ref int p)
        {
            while (p < s.Length && (s[p] == (byte)' ' || s[p] == (byte)'\t')) p++;
            int start = p;
            while (p < s.Length && s[p] != (byte)' ' && s[p] != (byte)'\t') p++;
            return s.Slice(start, p - start);
        }

        private static int Number(ReadOnlySpan<byte> s, ref int p)
        {
            ReadOnlySpan<byte> t = Token(s, ref p);
            if (t.Length == 0 || t.Length > 9) return -1;
            int n = 0;
            for (int i = 0; i < t.Length; i++)
            {
                if (t[i] < (byte)'0' || t[i] > (byte)'9') return -1;
                n = n * 10 + t[i] - '0';
            }
            return n;
        }
    }
}
