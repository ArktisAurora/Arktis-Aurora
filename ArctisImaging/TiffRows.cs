using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Arctis.Imaging
{
    // Vector kernels for rows of 8 and 16-bit TIFF samples. Each takes spans, checks them once and never touches a byte
    // outside them.
    internal static unsafe class TiffRows
    {
        internal static bool IsSupported => Ssse3.IsSupported;

        // Undoes horizontal differencing over samples of one pixel's bytes (lag, up to 8); 16-bit samples come out little-endian.
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        internal static void Accumulate(ReadOnlySpan<byte> source, Span<byte> target, int lag, bool wide, bool swap)
        {
            if (target.Length < source.Length || lag > 8) throw new ArgumentException("target is shorter than source");
            int block = 16 / lag * lag, i = 0, n = source.Length;
            Vector128<byte> ramp = Vector128.Create((byte)0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15);
            Vector128<byte> order = swap ? ramp ^ Vector128.Create((byte)1) : ramp;
            Vector128<byte> by1 = ramp - Vector128.Create((byte)lag), by2 = by1 - Vector128.Create((byte)lag);
            Vector128<byte> by4 = by2 - Vector128.Create((byte)(lag * 2)), by8 = by4 - Vector128.Create((byte)(lag * 4));
            byte* pick = stackalloc byte[16];
            for (int k = 0; k < 16; k++) pick[k] = (byte)(block - lag + k % lag);
            Vector128<byte> last = Vector128.Load(pick), left = Vector128<byte>.Zero;

            // each step doubles how many pixels are summed; the last pixel of a block starts the next one
            fixed (byte* s = source)
            fixed (byte* t = target)
            {
                if (wide)
                {
                    for (; i + 16 <= n; i += block)
                    {
                        Vector128<ushort> v = Ssse3.Shuffle(Sse2.LoadVector128(s + i), order).AsUInt16();
                        v += Ssse3.Shuffle(v.AsByte(), by1).AsUInt16();
                        if (lag <= 4) v += Ssse3.Shuffle(v.AsByte(), by2).AsUInt16();
                        if (lag <= 2) v += Ssse3.Shuffle(v.AsByte(), by4).AsUInt16();
                        v += left.AsUInt16();
                        Sse2.Store(t + i, v.AsByte());
                        left = Ssse3.Shuffle(v.AsByte(), last);
                    }
                    for (; i + 2 <= n; i += 2)
                    {
                        int v = swap ? s[i] << 8 | s[i + 1] : s[i + 1] << 8 | s[i];
                        if (i >= lag) v += *(ushort*)(t + i - lag);
                        *(ushort*)(t + i) = (ushort)v;
                    }
                    return;
                }
                for (; i + 16 <= n; i += block)
                {
                    Vector128<byte> v = Sse2.LoadVector128(s + i);
                    v += Ssse3.Shuffle(v, by1);
                    v += Ssse3.Shuffle(v, by2);
                    if (lag <= 3) v += Ssse3.Shuffle(v, by4);
                    if (lag == 1) v += Ssse3.Shuffle(v, by8);
                    v += left;
                    Sse2.Store(t + i, v);
                    left = Ssse3.Shuffle(v, last);
                }
                for (; i < n; i++) t[i] = i < lag ? s[i] : (byte)(s[i] + t[i - lag]);
            }
        }

        // The high byte of count 16-bit samples.
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        internal static void Narrow(ReadOnlySpan<byte> source, Span<byte> target, int count, bool bigEndian)
        {
            if (source.Length < count * 2 || target.Length < count) throw new ArgumentException("source or target is shorter than count samples");
            Vector128<ushort> low = Vector128.Create((ushort)0xFF);
            fixed (byte* s = source)
            fixed (byte* t = target)
            {
                int i = 0;
                for (; i + 16 <= count; i += 16)
                {
                    Vector128<ushort> a = Sse2.LoadVector128((ushort*)(s + i * 2)), b = Sse2.LoadVector128((ushort*)(s + i * 2 + 16));
                    if (bigEndian) (a, b) = (a & low, b & low);
                    else (a, b) = (Sse2.ShiftRightLogical(a, 8), Sse2.ShiftRightLogical(b, 8));
                    Sse2.Store(t + i, Sse2.PackUnsignedSaturate(a.AsInt16(), b.AsInt16()));
                }
                for (int high = bigEndian ? 0 : 1; i < count; i++) t[i] = s[i * 2 + high];
            }
        }

        // Interleaves four planes, given by where each starts, into four bytes per pixel.
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        internal static void Interleave(ReadOnlySpan<byte> planes, int at1, int at2, int at3, Span<byte> target, int width)
        {
            if (planes.Length < Math.Max(at1, Math.Max(at2, at3)) + width || target.Length < width * 4) throw new ArgumentException("planes or target is shorter than width pixels");
            fixed (byte* s = planes)
            fixed (byte* t = target)
            {
                int x = 0;
                for (; x + 16 <= width; x += 16)
                {
                    Vector128<byte> a = Sse2.LoadVector128(s + x), b = Sse2.LoadVector128(s + at1 + x);
                    Vector128<byte> c = Sse2.LoadVector128(s + at2 + x), d = Sse2.LoadVector128(s + at3 + x);
                    Vector128<ushort> ab0 = Sse2.UnpackLow(a, b).AsUInt16(), ab1 = Sse2.UnpackHigh(a, b).AsUInt16();
                    Vector128<ushort> cd0 = Sse2.UnpackLow(c, d).AsUInt16(), cd1 = Sse2.UnpackHigh(c, d).AsUInt16();
                    Sse2.Store(t + x * 4, Sse2.UnpackLow(ab0, cd0).AsByte());
                    Sse2.Store(t + x * 4 + 16, Sse2.UnpackHigh(ab0, cd0).AsByte());
                    Sse2.Store(t + x * 4 + 32, Sse2.UnpackLow(ab1, cd1).AsByte());
                    Sse2.Store(t + x * 4 + 48, Sse2.UnpackHigh(ab1, cd1).AsByte());
                }
                for (; x < width; x++) *(uint*)(t + x * 4) = s[x] | (uint)s[at1 + x] << 8 | (uint)s[at2 + x] << 16 | (uint)s[at3 + x] << 24;
            }
        }

        // The first count bytes of source, each four of them through an xor and an or; target may be source.
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        internal static void FlipAndSet(ReadOnlySpan<byte> source, Span<byte> target, int count, uint flip, uint set)
        {
            if (source.Length < count || target.Length < count) throw new ArgumentException("source or target is shorter than count bytes");
            Vector128<byte> flips = Vector128.Create(flip).AsByte(), sets = Vector128.Create(set).AsByte();
            fixed (byte* s = source)
            fixed (byte* t = target)
            {
                int i = 0;
                for (; i + 16 <= count; i += 16) Sse2.Store(t + i, Sse2.LoadVector128(s + i) ^ flips | sets);
                for (; i < count; i++) t[i] = (byte)(s[i] ^ flip >> (i & 3) * 8 | set >> (i & 3) * 8);
            }
        }

        // CMYK to opaque RGBA8 or BGRA8: each ink's complement times black's, over 255, rounded.
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        internal static void FromCmyk(ReadOnlySpan<byte> source, Span<byte> target, int width, bool bgra)
        {
            if (source.Length < width * 4 || target.Length < width * 4) throw new ArgumentException("source or target is shorter than width pixels");
            Vector128<byte> black = Vector128.Create((byte)3, 3, 3, 3, 7, 7, 7, 7, 11, 11, 11, 11, 15, 15, 15, 15);
            Vector128<byte> order = (Vector128.Create(bgra ? 0x80000102u : 0x80020100u) + Vector128.Create(0u, 0x00040404u, 0x00080808u, 0x000C0C0Cu)).AsByte(), opaque = Vector128.Create(0xFF000000u).AsByte();
            int x = 0;
            fixed (byte* s = source)
            fixed (byte* t = target)
            {
                for (; x + 4 <= width; x += 4) Sse2.Store(t + x * 4, CmykPixels(Sse2.LoadVector128(s + x * 4), black, order) | opaque);
            }
            if (x == width) return;
            Span<byte> rest = stackalloc byte[16];
            rest.Clear();
            source.Slice(x * 4, (width - x) * 4).CopyTo(rest);
            (CmykPixels(Vector128.LoadUnsafe(ref MemoryMarshal.GetReference(rest)), black, order) | opaque).CopyTo(rest);
            rest.Slice(0, (width - x) * 4).CopyTo(target.Slice(x * 4));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector128<byte> CmykPixels(Vector128<byte> inks, Vector128<byte> black, Vector128<byte> order)
        {
            Vector128<byte> light = ~inks, k = Ssse3.Shuffle(light, black), zero = Vector128<byte>.Zero;
            Vector128<ushort> half = Vector128.Create((ushort)128);
            Vector128<ushort> a = Sse2.MultiplyLow(Sse2.UnpackLow(light, zero).AsUInt16(), Sse2.UnpackLow(k, zero).AsUInt16()) + half;
            Vector128<ushort> b = Sse2.MultiplyLow(Sse2.UnpackHigh(light, zero).AsUInt16(), Sse2.UnpackHigh(k, zero).AsUInt16()) + half;
            a = Sse2.ShiftRightLogical(a + Sse2.ShiftRightLogical(a, 8), 8);
            b = Sse2.ShiftRightLogical(b + Sse2.ShiftRightLogical(b, 8), 8);
            return Ssse3.Shuffle(Sse2.PackUnsignedSaturate(a.AsInt16(), b.AsInt16()), order);
        }

        // Divides width 32-bit pixels by their alpha, rounded; transparent ones become zero. Target may be source.
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        internal static void Unpremultiply(ReadOnlySpan<byte> source, Span<byte> target, int width)
        {
            if (source.Length < width * 4 || target.Length < width * 4) throw new ArgumentException("source or target is shorter than width pixels");
            int x = 0;
            fixed (byte* s = source)
            fixed (byte* t = target)
            {
                for (; x + 4 <= width; x += 4)
                {
                    Vector128<uint> v = Sse2.LoadVector128((uint*)(s + x * 4));
                    if (Sse2.MoveMask(Sse2.CompareEqual(v | Vector128.Create(0x00FFFFFFu), Vector128<uint>.AllBitsSet).AsByte()) != 0xFFFF) v = Divided(v);
                    Sse2.Store((uint*)(t + x * 4), v);
                }
            }
            if (x == width) return;
            Span<byte> rest = stackalloc byte[16];
            rest.Clear();
            source.Slice(x * 4, (width - x) * 4).CopyTo(rest);
            Divided(Vector128.LoadUnsafe(ref MemoryMarshal.GetReference(rest)).AsUInt32()).AsByte().CopyTo(rest);
            rest.Slice(0, (width - x) * 4).CopyTo(target.Slice(x * 4));
        }

        // (c * 255 + a / 2) / a for three channels; the added quarter outweighs the rounding of the reciprocal.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector128<uint> Divided(Vector128<uint> v)
        {
            Vector128<uint> a = v >> 24;
            Vector128<float> per = Sse.Divide(Vector128.Create(1f), Sse2.ConvertToVector128Single(a.AsInt32()));
            Vector128<float> bias = Sse2.ConvertToVector128Single((a >> 1).AsInt32()) + Vector128.Create(0.25f);
            Vector128<uint> r = Channel(v, per, bias), g = Channel(v >> 8, per, bias), b = Channel(v >> 16, per, bias);
            return Sse2.AndNot(Sse2.CompareEqual(a, Vector128<uint>.Zero), r | g << 8 | b << 16 | a << 24);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector128<uint> Channel(Vector128<uint> v, Vector128<float> per, Vector128<float> bias)
        {
            Vector128<float> c = Sse2.ConvertToVector128Single((v & Vector128.Create(0xFFu)).AsInt32()) * Vector128.Create(255f);
            return Sse2.ConvertToVector128Int32WithTruncation(Sse.Min((c + bias) * per, Vector128.Create(255f))).AsUInt32();
        }
    }
}
