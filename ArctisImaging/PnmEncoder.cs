using System;
using System.Buffers;
using System.Buffers.Binary;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Unicode;

namespace Arctis.Imaging
{
    // Netpbm: PBM, PGM and PPM, raw or plain, and PAM; samples are scaled from 8 bits to maxval.
    internal static class PnmEncoder
    {
        private const int PlainLine = 70;

        internal static void Encode(ReadOnlySpan<byte> pixels, int width, int height, int pitch, PixelLayout layout, Stream output, in PnmSettings settings)
        {
            PnmKind kind = settings.KindFor(layout);
            PamTupleType tuple = kind == PnmKind.Pam ? settings.TupleTypeFor(layout) : PamTupleType.Auto;
            int maxval = settings.MaxVal;
            bool plain = settings.Plain, wide = maxval > 255;
            // samples per pixel
            int depth = kind switch
            {
                PnmKind.Pbm or PnmKind.Pgm => 1,
                PnmKind.Ppm => 3,
                _ => tuple switch
                {
                    PamTupleType.BlackAndWhite or PamTupleType.Grayscale => 1,
                    PamTupleType.BlackAndWhiteAlpha or PamTupleType.GrayscaleAlpha => 2,
                    PamTupleType.Rgb => 3,
                    _ => 4
                }
            };
            WriteHeader(output, kind, tuple, plain, width, height, depth, maxval);

            bool bits = kind == PnmKind.Pbm, asIs = !plain && maxval == 255;
            int count = width * depth;
            int rowBytes = asIs ? 0 : plain ? count * 6 + count * 6 / (PlainLine - 6) + 2 : bits ? (width + 7) / 8 : wide ? count * 2 : count;
            byte[] buffer = ArrayPool<byte>.Shared.Rent(width * 4 * 2);
            byte[] line = ArrayPool<byte>.Shared.Rent(rowBytes + 8);
            // what each 8-bit value is written as: its token in a plain file, its scaled sample in file order in a raw one
            byte[] entries = ArrayPool<byte>.Shared.Rent(256 * 8);
            Span<ulong> table = MemoryMarshal.Cast<byte, ulong>(entries.AsSpan(0, 256 * 8));
            try
            {
                if (!asIs && !bits) FillTable(table, maxval, plain);
                for (int y = 0; y < height; y++)
                {
                    ReadOnlySpan<byte> samples = Samples(pixels.Slice(y * pitch), buffer, width, layout, depth);
                    if (asIs)
                    {
                        output.Write(samples);
                        continue;
                    }
                    int length = rowBytes;
                    if (plain) length = bits ? WritePlainBits(samples, line) : WriteTokens(samples, table, line);
                    else if (bits) PackBits(samples, line);
                    else WriteScaled(samples, table, line, wide);
                    output.Write(line, 0, length);
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
                ArrayPool<byte>.Shared.Return(line);
                ArrayPool<byte>.Shared.Return(entries);
            }
        }

        // One row as 8-bit samples of the given depth: the source itself where it already holds them, else in buffer.
        private static ReadOnlySpan<byte> Samples(ReadOnlySpan<byte> src, Span<byte> buffer, int width, PixelLayout layout, int depth)
        {
            int channels = layout == PixelLayout.R8 ? 1 : layout == PixelLayout.RG8 ? 2 : 4;
            if (depth == channels && layout != PixelLayout.BGRA8) return src.Slice(0, width * depth);
            if (depth == 4) PixelRows.ToRgba(src, buffer, width, layout);
            else if (depth == 3 && channels == 4) PixelRows.ToRgb(src, buffer, width, layout);
            else if (depth == 2 && channels == 1) PixelRows.OpaqueGrey(src, buffer, width);
            else if (depth == 1 && channels == 2) PixelRows.FromGreyAlpha(src, buffer, width, true);
            else
            {
                if (layout != PixelLayout.RGBA8)
                {
                    Span<byte> rgba = buffer.Slice(width * 4);
                    PixelRows.ToRgba(src, rgba, width, layout);
                    src = rgba;
                    buffer = buffer.Slice(0, width * 4);
                }
                if (depth == 3) PixelRows.ToRgb(src, buffer, width, PixelLayout.RGBA8);
                else PixelRows.FromRgba(src, buffer, width, depth == 1 ? PixelLayout.R8 : PixelLayout.RG8);
            }
            return buffer.Slice(0, width * depth);
        }

        private static void FillTable(Span<ulong> table, int maxval, bool plain)
        {
            for (int v = 0; v < 256; v++)
            {
                int sample = (v * maxval + 127) / 255;
                table[v] = plain ? Token(sample) : maxval > 255 ? BinaryPrimitives.ReverseEndianness((ushort)sample) : (ulong)sample;
            }
        }

        // One row of 8-bit values as raw samples through the table, one or two bytes each.
        private static void WriteScaled(ReadOnlySpan<byte> values, ReadOnlySpan<ulong> table, Span<byte> line, bool wide)
        {
            if (wide)
            {
                Span<ushort> row = MemoryMarshal.Cast<byte, ushort>(line).Slice(0, values.Length);
                for (int i = 0; i < values.Length; i++) row[i] = (ushort)table[values[i]];
                return;
            }
            line = line.Slice(0, values.Length);
            for (int i = 0; i < values.Length; i++) line[i] = (byte)table[values[i]];
        }

        // One row of luminance as bits, dark ones set, first pixel highest.
        private static void PackBits(ReadOnlySpan<byte> luma, Span<byte> line)
        {
            int x = 0;
            for (; x + 8 <= luma.Length; x += 8) line[x >> 3] = (byte)(DarkBytes(BinaryPrimitives.ReadUInt64LittleEndian(luma.Slice(x))) * 0x8040201008040201 >> 56);
            if (x == luma.Length) return;
            int last = 0;
            for (int i = x; i < luma.Length; i++)
                if (luma[i] < 128) last |= 0x80 >> (i & 7);
            line[x >> 3] = (byte)last;
        }

        // 1 in each byte below 128.
        private static ulong DarkBytes(ulong luma) => ~luma >> 7 & 0x0101010101010101;

        private static void WriteHeader(Stream output, PnmKind kind, PamTupleType tuple, bool plain, int width, int height, int depth, int maxval)
        {
            Span<byte> text = stackalloc byte[128];
            int written;
            if (kind == PnmKind.Pam)
            {
                string type = tuple switch
                {
                    PamTupleType.BlackAndWhite => "BLACKANDWHITE",
                    PamTupleType.BlackAndWhiteAlpha => "BLACKANDWHITE_ALPHA",
                    PamTupleType.Grayscale => "GRAYSCALE",
                    PamTupleType.GrayscaleAlpha => "GRAYSCALE_ALPHA",
                    PamTupleType.Rgb => "RGB",
                    _ => "RGB_ALPHA"
                };
                Utf8.TryWrite(text, $"P7\nWIDTH {width}\nHEIGHT {height}\nDEPTH {depth}\nMAXVAL {maxval}\nTUPLTYPE {type}\nENDHDR\n", out written);
            }
            else
            {
                int magic = kind == PnmKind.Pbm ? 1 : kind == PnmKind.Pgm ? 2 : 3;
                if (!plain) magic += 3;
                if (kind == PnmKind.Pbm) Utf8.TryWrite(text, $"P{magic}\n{width} {height}\n", out written);
                else Utf8.TryWrite(text, $"P{magic}\n{width} {height}\n{maxval}\n", out written);
            }
            output.Write(text.Slice(0, written));
        }

        // A sample's ASCII digits and a space in the low bytes, first digit lowest, and the digit count in the top byte.
        private static ulong Token(int sample)
        {
            ulong token = ' ';
            int count = 0;
            do
            {
                token = token << 8 | (byte)('0' + sample % 10);
                sample /= 10;
                count++;
            }
            while (sample > 0);
            return token | (ulong)count << 56;
        }

        // One row of 8-bit values as ASCII through the token table, separated by spaces and wrapped before 70 columns.
        private static int WriteTokens(ReadOnlySpan<byte> values, ReadOnlySpan<ulong> tokens, byte[] line)
        {
            ref byte dst = ref MemoryMarshal.GetArrayDataReference(line);
            int at = 0, start = 0;
            for (int i = 0; i < values.Length; i++)
            {
                ulong token = tokens[values[i]];
                int end = at + (int)(token >> 56);
                if (end - start > PlainLine)
                {
                    Unsafe.Add(ref dst, at - 1) = (byte)'\n';
                    start = at;
                }
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref dst, at), token);
                at = end + 1;
            }
            Unsafe.Add(ref dst, at - 1) = (byte)'\n';
            return at;
        }

        // One row of luminance as ASCII bits, 1 for dark, in lines of 70 without separators.
        private static int WritePlainBits(ReadOnlySpan<byte> luma, Span<byte> line)
        {
            int at = 0;
            for (int x = 0; x < luma.Length; x += PlainLine)
            {
                int end = Math.Min(x + PlainLine, luma.Length), i = x;
                for (; i + 8 <= end; i += 8, at += 8) BinaryPrimitives.WriteUInt64LittleEndian(line.Slice(at), DarkBytes(BinaryPrimitives.ReadUInt64LittleEndian(luma.Slice(i))) | 0x3030303030303030);
                for (; i < end; i++) line[at++] = luma[i] < 128 ? (byte)'1' : (byte)'0';
                line[at++] = (byte)'\n';
            }
            return at;
        }
    }
}
