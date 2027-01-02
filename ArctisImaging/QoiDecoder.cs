using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace Arctis.Imaging
{
    // Quite OK Image format: run, index, diff, luma and literal chunks into RGBA8.
    internal static class QoiDecoder
    {
        private const int HeaderSize = 14, EndSize = 8;
        private const int OpDiff = 0x40, OpLuma = 0x80, OpRun = 0xC0, OpRgb = 0xFE, OpRgba = 0xFF;

        // A pixel while decoding: red, blue, green and alpha at bits 0, 16, 40 and 56, with room above each to add.
        private const ulong Lanes = 0xFF00FF0000FF00FF, Alpha = 0xFFUL << 56;

        internal static bool TryReadHeader(ReadOnlySpan<byte> data, out ImageHeader header)
        {
            header = default;
            if (data.Length < HeaderSize + EndSize || data[0] != (byte)'q' || data[1] != (byte)'o' || data[2] != (byte)'i' || data[3] != (byte)'f') return false;
            uint width = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(4)), height = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(8));
            int channels = data[12];
            if (width == 0 || height == 0 || width > int.MaxValue || height > int.MaxValue || (channels != 3 && channels != 4) || data[13] > 1) return false;
            header = new ImageHeader(ImageFormat.Qoi, (int)width, (int)height, channels, 8, channels == 4);
            return true;
        }

        internal static void Decode(ReadOnlySpan<byte> data, Span<byte> destination, int pitch, PixelLayout layout)
        {
            if (!TryReadHeader(data, out ImageHeader header)) throw new ImageFormatException("QOI header is invalid");
            Rows rows = new Rows(header, destination, pitch, layout);
            if (layout == PixelLayout.RGBA8) DecodeRows<Rgba>(data, ref rows);
            else if (layout == PixelLayout.BGRA8) DecodeRows<Bgra>(data, ref rows);
            else
            {
                byte[] rgba = ArrayPool<byte>.Shared.Rent(checked(header.Width * 4));
                rows.scratch = rgba;
                try
                {
                    DecodeRows<Rgba>(data, ref rows);
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(rgba);
                }
            }
        }

        // The end marker keeps every read inside the file: a chunk that starts before it ends at most four bytes in.
        private static void DecodeRows<TOrder>(ReadOnlySpan<byte> data, ref Rows rows) where TOrder : struct
        {
            ref byte at = ref Unsafe.Add(ref MemoryMarshal.GetReference(data), HeaderSize);
            ref byte end = ref Unsafe.Add(ref MemoryMarshal.GetReference(data), data.Length - EndSize);

            // what diff and luma chunks add to each lane
            Span<ulong> stepTable = stackalloc ulong[128];
            for (uint i = 0; i < 64; i++)
            {
                stepTable[(int)i] = (i >> 4) + 254 | (i & 3) + 254 << 16 | (ulong)((i >> 2 & 3) + 254) << 40;
                stepTable[(int)i + 64] = i + 216 | i + 216 << 16 | (ulong)(i + 224) << 40;
            }
            ref ulong steps = ref MemoryMarshal.GetReference(stepTable);

            Span<ulong> seenTable = stackalloc ulong[64];
            seenTable.Clear();
            ref ulong seen = ref MemoryMarshal.GetReference(seenTable);
            ulong pixel = Alpha;
            if (at >= OpRun && at < OpRgb) Unsafe.Add(ref seen, Hash(pixel)) = pixel;

            nint width = rows.width, x = 0;
            while (rows.y < rows.height)
            {
                // x is past the row's end by what is left of a run
                ref byte row = ref rows.Start();
                Fill(ref row, 0, Math.Min(x, width), width, Pack<TOrder>(pixel));
                while (x < width)
                {
                    if (!Unsafe.IsAddressLessThan(ref at, ref end)) ThrowPastEnd();
                    uint op = at;
                    if (op < OpDiff)
                    {
                        pixel = Unsafe.Add(ref seen, op);
                        at = ref Unsafe.Add(ref at, 1);
                        if (pixel == 0) seen = 0;
                        Unsafe.WriteUnaligned(ref Unsafe.Add(ref row, x * 4), Pack<TOrder>(pixel));
                        x++;
                        continue;
                    }
                    if (op >= OpRun && op < OpRgb)
                    {
                        nint start = x;
                        x += (nint)op - OpRun + 1;
                        at = ref Unsafe.Add(ref at, 1);
                        Fill(ref row, start, Math.Min(x, width), width, Pack<TOrder>(pixel));
                        continue;
                    }
                    if (op < OpRun)
                    {
                        uint isLuma = op >> 7, redBlue = Unsafe.Add(ref at, 1) & (0 - isLuma);
                        pixel = pixel + Unsafe.Add(ref steps, (nint)op - OpDiff) + (redBlue >> 4 | (redBlue & 15) << 16) & Lanes;
                        at = ref Unsafe.Add(ref at, isLuma + 1);
                    }
                    else
                    {
                        uint rgba = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref at, 1));
                        ulong literal = (rgba | (ulong)rgba << 32) & Lanes;
                        pixel = op == OpRgba ? literal : literal & ~Alpha | pixel & Alpha;
                        at = ref Unsafe.Add(ref at, op - OpRgb + 4);
                    }
                    Unsafe.Add(ref seen, Hash(pixel)) = pixel;
                    Unsafe.WriteUnaligned(ref Unsafe.Add(ref row, x * 4), Pack<TOrder>(pixel));
                    x++;
                }
                x -= width;
                rows.Finish();
            }
            if (Unsafe.IsAddressGreaterThan(ref at, ref end)) ThrowPastEnd();
        }

        // Writes one colour from x to stop; may write further, but never past the row.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void Fill(ref byte row, nint x, nint stop, nint width, uint colour)
        {
            if (stop + 8 <= width)
            {
                Vector128<byte> four = Vector128.Create(colour).AsByte();
                for (; x < stop; x += 8)
                {
                    four.StoreUnsafe(ref row, (nuint)x * 4);
                    four.StoreUnsafe(ref row, (nuint)x * 4 + 16);
                }
            }
            else for (; x < stop; x++) Unsafe.WriteUnaligned(ref Unsafe.Add(ref row, x * 4), colour);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static uint Pack<TOrder>(ulong pixel) => (typeof(TOrder) == typeof(Bgra) ? BitOperations.RotateLeft((uint)pixel, 16) : (uint)pixel) | (uint)(pixel >> 32);

        // (r * 3 + g * 5 + b * 7 + a * 11) & 63
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static nint Hash(ulong pixel) => (nint)(pixel * 0x030007000005000B >> 56 & 63);

        [DoesNotReturn]
        private static void ThrowPastEnd() => throw new ImageFormatException("QOI chunks run past the end");

        // Byte order of the pixels written.
        private struct Rgba { }
        private struct Bgra { }

        // Rows in the destination, or in scratch as RGBA8 when the layout needs a conversion.
        private ref struct Rows
        {
            internal readonly int width, height;
            internal Span<byte> scratch;
            internal int y;
            private readonly Span<byte> destination;
            private readonly int pitch;
            private readonly PixelLayout layout;

            internal Rows(in ImageHeader header, Span<byte> destination, int pitch, PixelLayout layout)
            {
                width = header.Width;
                height = header.Height;
                this.destination = destination;
                this.pitch = pitch;
                this.layout = layout;
            }

            [MethodImpl(MethodImplOptions.NoInlining)]
            internal readonly ref byte Start() => ref MemoryMarshal.GetReference((scratch.IsEmpty ? destination.Slice(y * pitch) : scratch).Slice(0, checked(width * 4)));

            [MethodImpl(MethodImplOptions.NoInlining)]
            internal void Finish()
            {
                if (!scratch.IsEmpty) PixelRows.FromRgba(scratch, destination.Slice(y * pitch), width, layout);
                y++;
            }
        }
    }
}
