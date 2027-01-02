using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace Arctis.Imaging
{
    // farbfeld: magic, big-endian width and height, then RGBA16 big-endian rows; each sample keeps its high byte.
    internal static class FarbfeldDecoder
    {
        private const int HeaderSize = 16;

        internal static bool TryReadHeader(ReadOnlySpan<byte> data, out ImageHeader header)
        {
            header = default;
            if (data.Length < HeaderSize || !data.Slice(0, 8).SequenceEqual("farbfeld"u8)) return false;
            uint width = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(8)), height = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(12));
            if (width == 0 || height == 0 || width > int.MaxValue || height > int.MaxValue) return false;
            header = new ImageHeader(ImageFormat.Farbfeld, (int)width, (int)height, 4, 16, true);
            return true;
        }

        internal static void Decode(ReadOnlySpan<byte> data, Span<byte> destination, int pitch, PixelLayout layout)
        {
            if (!TryReadHeader(data, out ImageHeader header)) throw new ImageFormatException("farbfeld header is invalid");
            int width = header.Width, samples = width * 4;
            if (HeaderSize + (long)width * 8 * header.Height > data.Length) throw new ImageFormatException("farbfeld pixels run past the end");
            bool swap = layout == PixelLayout.BGRA8, direct = swap || layout == PixelLayout.RGBA8;
            byte[] rgba = direct ? Array.Empty<byte>() : ArrayPool<byte>.Shared.Rent(samples);
            try
            {
                for (int y = 0; y < header.Height; y++)
                {
                    ReadOnlySpan<byte> row = data.Slice((int)(HeaderSize + (long)y * width * 8), width * 8);
                    Span<byte> target = direct ? destination.Slice(y * pitch, samples) : rgba;
                    ref byte s = ref MemoryMarshal.GetReference(row);
                    ref byte d = ref MemoryMarshal.GetReference(target);
                    nuint n = (nuint)samples, i = 0;
                    if (Vector256.IsHardwareAccelerated)
                    {
                        for (; i + 32 <= n; i += 32)
                        {
                            Vector256<byte> v = Vector256.Narrow(Vector256.LoadUnsafe(ref s, i * 2).AsUInt16(), Vector256.LoadUnsafe(ref s, i * 2 + 32).AsUInt16());
                            // .NET 8 has a fast shuffle only for an index written in the call
                            if (swap) v = Vector256.Shuffle(v, Vector256.Create((byte)2, 1, 0, 3, 6, 5, 4, 7, 10, 9, 8, 11, 14, 13, 12, 15, 18, 17, 16, 19, 22, 21, 20, 23, 26, 25, 24, 27, 30, 29, 28, 31));
                            v.StoreUnsafe(ref d, i);
                        }
                    }
                    if (Vector128.IsHardwareAccelerated)
                    {
                        for (; i + 16 <= n; i += 16)
                        {
                            Vector128<byte> v = Vector128.Narrow(Vector128.LoadUnsafe(ref s, i * 2).AsUInt16(), Vector128.LoadUnsafe(ref s, i * 2 + 16).AsUInt16());
                            if (swap) v = Vector128.Shuffle(v, Vector128.Create((byte)2, 1, 0, 3, 6, 5, 4, 7, 10, 9, 8, 11, 14, 13, 12, 15));
                            v.StoreUnsafe(ref d, i);
                        }
                    }
                    for (int k = (int)i; k < samples; k++) target[swap && (k & 1) == 0 ? k ^ 2 : k] = row[k * 2];
                    if (!direct) PixelRows.FromRgba(rgba, destination.Slice(y * pitch), width, layout);
                }
            }
            finally
            {
                if (!direct) ArrayPool<byte>.Shared.Return(rgba);
            }
        }
    }
}
