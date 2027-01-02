using System;
using System.Buffers;
using System.Buffers.Binary;
using System.IO;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Arctis.Imaging
{
    // Quite OK Image format, chunk for chunk what the reference qoi.h encoder writes.
    internal static class QoiEncoder
    {
        private const int OpDiff = 0x40, OpLuma = 0x80, OpRun = 0xC0, OpRgb = 0xFE, OpRgba = 0xFF;
        private const int BufferSize = 1 << 16, LongestRun = 62;
        private const uint Alpha = 0xFF000000;
        private const int BlockSize = 8, BatchSize = 32, LongestBlock = 64;

        // for every set of changed pixels in a block: the length of each run between two changes, at its last pixel
        private static readonly ulong[] innerRuns = InnerRuns();

        internal static void Encode(ReadOnlySpan<byte> pixels, int width, int height, int pitch, PixelLayout layout, Stream output, in QoiSettings settings)
        {
            int channels = settings.ChannelsFor(layout);
            Span<byte> header = stackalloc byte[14];
            header[0] = (byte)'q';
            header[1] = (byte)'o';
            header[2] = (byte)'i';
            header[3] = (byte)'f';
            BinaryPrimitives.WriteUInt32BigEndian(header.Slice(4), (uint)width);
            BinaryPrimitives.WriteUInt32BigEndian(header.Slice(8), (uint)height);
            header[12] = (byte)channels;
            header[13] = (byte)settings.Colorspace;
            output.Write(header);

            uint opaque = channels == 3 ? Alpha : 0;
            Sink sink = new Sink { chunks = ArrayPool<byte>.Shared.Rent(BufferSize), output = output };
            try
            {
                if (Avx2.IsSupported) EncodeBlocks(pixels, width, height, pitch, layout, opaque, ref sink);
                else EncodePixels(pixels, width, height, pitch, layout, opaque, ref sink);
                sink.Finish();
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(sink.chunks);
            }
        }

        // One pixel at a time, for processors without AVX2.
        private static void EncodePixels(ReadOnlySpan<byte> pixels, int width, int height, int pitch, PixelLayout layout, uint opaque, ref Sink sink)
        {
            byte[] rgba = ArrayPool<byte>.Shared.Rent(width * 4), chunks = sink.chunks;
            Span<uint> index = stackalloc uint[64];
            index.Clear();
            try
            {
                uint prev = Alpha;
                int run = 0, at = 0;
                for (int y = 0; y < height; y++)
                {
                    ReadOnlySpan<byte> row = pixels.Slice(y * pitch);
                    if (layout != PixelLayout.RGBA8)
                    {
                        PixelRows.ToRgba(row, rgba, width, layout);
                        row = rgba;
                    }
                    for (int x = 0; x < width; x++)
                    {
                        if (at > BufferSize - 8)
                        {
                            sink.output.Write(chunks, 0, at);
                            at = 0;
                        }
                        uint px = BinaryPrimitives.ReadUInt32LittleEndian(row.Slice(x * 4)) | opaque;
                        if (px == prev)
                        {
                            if (++run == 62)
                            {
                                chunks[at++] = (byte)(OpRun | 61);
                                run = 0;
                            }
                            continue;
                        }
                        if (run > 0)
                        {
                            chunks[at++] = (byte)(OpRun | (run - 1));
                            run = 0;
                        }

                        int r = (byte)px, g = (byte)(px >> 8), b = (byte)(px >> 16), a = (byte)(px >> 24);
                        int slot = (r * 3 + g * 5 + b * 7 + a * 11) & 63;
                        if (index[slot] == px) chunks[at++] = (byte)slot;
                        else
                        {
                            index[slot] = px;
                            if (a == (byte)(prev >> 24))
                            {
                                int dr = (sbyte)(r - (byte)prev), dg = (sbyte)(g - (byte)(prev >> 8)), db = (sbyte)(b - (byte)(prev >> 16));
                                int drg = dr - dg, dbg = db - dg;
                                if (dr >= -2 && dr <= 1 && dg >= -2 && dg <= 1 && db >= -2 && db <= 1)
                                    chunks[at++] = (byte)(OpDiff | (dr + 2) << 4 | (dg + 2) << 2 | (db + 2));
                                else if (drg >= -8 && drg <= 7 && dg >= -32 && dg <= 31 && dbg >= -8 && dbg <= 7)
                                {
                                    chunks[at++] = (byte)(OpLuma | (dg + 32));
                                    chunks[at++] = (byte)((drg + 8) << 4 | (dbg + 8));
                                }
                                else
                                {
                                    chunks[at++] = OpRgb;
                                    chunks[at++] = (byte)r;
                                    chunks[at++] = (byte)g;
                                    chunks[at++] = (byte)b;
                                }
                            }
                            else
                            {
                                chunks[at++] = OpRgba;
                                BinaryPrimitives.WriteUInt32LittleEndian(chunks.AsSpan(at), px);
                                at += 4;
                            }
                        }
                        prev = px;
                    }
                }
                sink.at = at;
                sink.run = run;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(rgba);
            }
        }

        // Eight pixels at a time, in batches.
        [SkipLocalsInit]
        private static unsafe void EncodeBlocks(ReadOnlySpan<byte> pixels, int width, int height, int pitch, PixelLayout layout, uint opaque, ref Sink sink)
        {
            int size = ImageCodec.BytesPerPixel(layout);
            byte* room = stackalloc byte[sizeof(Batch) + 64];
            ref Batch batch = ref *(Batch*)(((nint)room + 64 & -64) - 4);
            batch = default;
            batch.pixels[0] = Alpha;
            batch.opaque = layout == PixelLayout.R8 ? Alpha : opaque;
            batch.order = layout switch
            {
                PixelLayout.RGBA8 => Vector128.Create(0x03020100u, 0x07060504, 0x0B0A0908, 0x0F0E0D0C).AsByte(),
                PixelLayout.BGRA8 => Vector128.Create(0x03000102u, 0x07040506, 0x0B08090A, 0x0F0C0D0E).AsByte(),
                PixelLayout.R8 => Vector128.Create(0x80000000u, 0x80040404, 0x80080808, 0x800C0C0C).AsByte(),
                _ => Vector128.Create(0x01000000u, 0x05040404, 0x09080808, 0x0D0C0C0C).AsByte()
            };
            for (int y = 0; y < height; y++) Load(pixels.Slice(y * pitch, width * size), width, size, ref batch, ref sink);
            Flush(ref batch, ref sink);
            sink.run += batch.skipped;
        }

        // Adds a row to the batch as blocks of RGBA8. Those that only continue a run are counted, not kept.
        [SkipLocalsInit]
        private static unsafe void Load(ReadOnlySpan<byte> row, int width, int size, ref Batch batch, ref Sink sink)
        {
            Span<byte> edge = stackalloc byte[BlockSize * 4];
            scoped ref byte source = ref MemoryMarshal.GetReference(row);
            int blocks = width / BlockSize, rest = width % BlockSize, count = BlockSize;
            Vector256<byte> order = Vector256.Create(batch.order, batch.order);
            Vector256<uint> opaque = Vector256.Create(batch.opaque);
            int filled = batch.filled, skipped = batch.skipped;

            // lane 0 holds the pixel before the block
            Vector256<uint> last = Vector256.Create(batch.pixels[filled * BlockSize]);
            for (; ; blocks--, source = ref Unsafe.Add(ref source, BlockSize * size))
            {
                if (blocks == 0)
                {
                    if (rest == 0) break;

                    // the last pixel fills the block, as a run that goes on
                    row.Slice((width - rest) * size).CopyTo(edge);
                    for (int i = rest * size; i < BlockSize * size; i++) edge[i] = edge[i - size];
                    source = ref MemoryMarshal.GetReference(edge);
                    count = rest;
                    rest = 0;
                    blocks = 1;
                }
                Vector256<byte> raw = size == 4 ? Vector256.LoadUnsafe(ref source)
                    : size == 2 ? Avx2.ConvertToVector256Int32(Vector128.LoadUnsafe(ref source).AsUInt16()).AsByte()
                    : Avx2.ConvertToVector256Int32(Vector128.CreateScalarUnsafe(Unsafe.ReadUnaligned<ulong>(ref source)).AsByte()).AsByte();
                Vector256<uint> pixel = Avx2.Shuffle(raw, order).AsUInt32() | opaque;
                Vector256<uint> turned = Avx2.PermuteVar8x32(pixel, Vector256.Create(7u, 0, 1, 2, 3, 4, 5, 6));
                Vector256<uint> isRun = Vector256.Equals(pixel, Avx2.Blend(turned, last, 1));
                uint changed = isRun.ExtractMostSignificantBits() ^ 0xFF;
                if (changed == 0)
                {
                    skipped += count;
                    if (size < 4 || skipped < 4 * BlockSize) continue;
                    for (; blocks > 4; blocks -= 4)
                    {
                        Vector256<byte> a = Vector256.LoadUnsafe(ref source, 32) ^ raw | Vector256.LoadUnsafe(ref source, 64) ^ raw;
                        Vector256<byte> b = Vector256.LoadUnsafe(ref source, 96) ^ raw | Vector256.LoadUnsafe(ref source, 128) ^ raw;
                        if ((a | b) != Vector256<byte>.Zero) break;
                        source = ref Unsafe.Add(ref source, 4 * BlockSize * 4);
                        skipped += 4 * BlockSize;
                    }
                    continue;
                }
                last = turned;

                nuint at = (nuint)filled * BlockSize;
                Vector256<short> hash = Avx2.MultiplyAddAdjacent(pixel.AsByte(), Vector256.Create(0x0B070503u).AsSByte());
                Vector256<uint> slot = Avx2.MultiplyAddAdjacent(hash, Vector256<short>.One).AsUInt32() & Vector256.Create(63u);
                pixel.StoreUnsafe(ref batch.pixels[1], at);
                (slot | isRun & Vector256.Create(64u)).StoreUnsafe(ref batch.slots[0], at);
                Unsafe.Add(ref batch.skips[0], filled) = skipped;
                Unsafe.Add(ref batch.counts[0], filled) = count;
                Unsafe.Add(ref batch.changes[0], filled) = changed;
                skipped = 0;
                if (++filled < BatchSize) continue;
                batch.filled = filled;
                Flush(ref batch, ref sink);
                filled = 0;
            }
            batch.filled = filled;
            batch.skipped = skipped;
        }

        // Looks up a batch, then works out the chunks of a block at once and writes them in pairs.
        [SkipLocalsInit]
        private static unsafe void Flush(ref Batch batch, ref Sink sink)
        {
            byte* room = stackalloc byte[BatchSize * BlockSize * 4 + 64];
            uint* misses = (uint*)((nint)room + 63 & -64);
            int filled = batch.filled;
            for (nint i = 0; i < filled * BlockSize; i += 4)
            {
                Swap(ref batch, i, misses);
                Swap(ref batch, i + 1, misses);
                Swap(ref batch, i + 2, misses);
                Swap(ref batch, i + 3, misses);
            }

            ref byte buffer = ref MemoryMarshal.GetArrayDataReference(sink.chunks);
            ref ulong inner = ref MemoryMarshal.GetArrayDataReference(innerRuns);
            nint at = sink.at;
            int run = sink.run;
            for (int k = 0; k < filled; k++)
            {
                uint changed = Unsafe.Add(ref batch.changes[0], k);
                run += Unsafe.Add(ref batch.skips[0], k) + BitOperations.TrailingZeroCount(changed);
                if (run > LongestRun || at > BufferSize - LongestBlock)
                {
                    sink.at = (int)at;
                    run = sink.WriteLongRun(run);
                    at = sink.at;
                }
                Unsafe.Add(ref buffer, at) = (byte)(OpRun - 1 + run);
                at += (nint)((uint)-run >> 31);
                run = Unsafe.Add(ref batch.counts[0], k) - 1 - BitOperations.Log2(changed);

                nuint i = (nuint)k * BlockSize;
                Vector256<uint> pixel = Vector256.LoadUnsafe(ref batch.pixels[1], i);
                Vector256<byte> d = pixel.AsByte() - Vector256.LoadUnsafe(ref batch.pixels[0], i).AsByte();
                Vector256<uint> small = (d + Vector256.Create(0x00020202u).AsByte()).AsUInt32();
                Vector256<byte> green = Avx2.Shuffle(d, Vector256.Create(0x80018001u, 0x80058005, 0x80098009, 0x800D800D, 0x80018001, 0x80058005, 0x80098009, 0x800D800D).AsByte());
                Vector256<uint> medium = (d - green + Vector256.Create(0x00082008u).AsByte()).AsUInt32();
                Vector256<uint> isRgb = Vector256.Equals(d.AsUInt32() & Vector256.Create(Alpha), Vector256<uint>.Zero);
                Vector256<uint> isDiff = Vector256.Equals(small & Vector256.Create(0xFFFCFCFCu), Vector256<uint>.Zero);
                Vector256<uint> isLuma = Vector256.Equals(medium & Vector256.Create(0xFFF0C0F0u), Vector256<uint>.Zero);

                Vector256<uint> literal = pixel << 8 | Vector256.Create((uint)OpRgba) + isRgb;
                Vector256<uint> luma = medium >> 8 | medium << 12 | Vector256.Create((uint)OpLuma);
                Vector256<uint> diff = Avx2.MultiplyAddAdjacent(Avx2.MultiplyAddAdjacent(small.AsByte(), Vector256.Create(0x00010410u).AsSByte()), Vector256<short>.One).AsUInt32() | Vector256.Create((uint)OpDiff);
                Vector256<uint> chunk = Avx2.BlendVariable(Avx2.BlendVariable(literal, luma, isLuma), diff, isDiff);
                Vector256<uint> length = Vector256.Create(5u) + isRgb + isLuma + isLuma + isDiff;

                Vector256<uint> isHit = Vector256.Equals(Vector256.Load(misses + i), Vector256<uint>.Zero);
                chunk = Avx2.BlendVariable(chunk, Vector256.LoadUnsafe(ref batch.slots[0], i), isHit);
                length = Avx2.BlendVariable(length, Vector256<uint>.One, isHit);

                // runs between two changes: the last pixel has the length, the others 0
                Vector256<uint> isRun = Vector256.Equals(d.AsUInt32(), Vector256<uint>.Zero);
                Vector256<uint> lengths = Avx2.ConvertToVector256Int32(Vector128.CreateScalarUnsafe(Unsafe.Add(ref inner, changed)).AsByte()).AsUInt32();
                chunk = Avx2.BlendVariable(chunk, Vector256.Create((uint)OpRun - 1) + lengths, isRun);
                length = Avx2.BlendVariable(length, Vector256.Min(lengths, Vector256<uint>.One), isRun);

                Vector256<uint> alpha = pixel >> 24, bits = length << 3;
                Vector256<byte> pairs02 = Join(Avx2.UnpackLow(chunk, alpha), Avx2.UnpackLow(bits, Vector256<uint>.Zero));
                Vector256<byte> pairs13 = Join(Avx2.UnpackHigh(chunk, alpha), Avx2.UnpackHigh(bits, Vector256<uint>.Zero));
                Vector256<ulong> sums = Avx2.HorizontalAdd(length.AsInt32(), length.AsInt32()).AsUInt64();
                ulong first = sums.ToScalar(), second = sums.GetUpper().ToScalar();
                pairs02.GetLower().StoreUnsafe(ref Unsafe.Add(ref buffer, at));
                at += (nint)(uint)first;
                pairs13.GetLower().StoreUnsafe(ref Unsafe.Add(ref buffer, at));
                at += (nint)(first >> 32);
                pairs02.GetUpper().StoreUnsafe(ref Unsafe.Add(ref buffer, at));
                at += (nint)(uint)second;
                pairs13.GetUpper().StoreUnsafe(ref Unsafe.Add(ref buffer, at));
                at += (nint)(second >> 32);
            }
            sink.at = (int)at;
            sink.run = run;
            batch.pixels[0] = batch.pixels[filled * BlockSize];
            batch.filled = 0;
        }

        // Compares a pixel with the colour kept in its slot, then keeps the pixel there.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static unsafe void Swap(ref Batch batch, nint i, uint* misses)
        {
            uint pixel = Unsafe.Add(ref batch.pixels[1], i);
            ref uint kept = ref Unsafe.Add(ref batch.seen[0], Unsafe.Add(ref batch.slots[0], i));
            misses[i] = kept ^ pixel;
            kept = pixel;
        }

        // Closes the gap between the two chunks of each half, given their lengths in bits.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector256<byte> Join(Vector256<uint> chunks, Vector256<uint> lengths)
        {
            Vector256<ulong> bits = lengths.AsUInt64(), pair = Avx2.AndNot(Avx2.ShiftLeftLogicalVariable(Vector256<ulong>.AllBitsSet, bits), chunks.AsUInt64());
            Vector256<ulong> firstBits = Avx2.UnpackLow(bits, bits), zero = Vector256<ulong>.Zero;
            Vector256<ulong> low = Avx2.ShiftLeftLogicalVariable(Avx2.UnpackHigh(pair, zero), firstBits);
            Vector256<ulong> high = Avx2.ShiftRightLogicalVariable(Avx2.UnpackHigh(zero, pair), Vector256.Create(64ul) - firstBits);
            return (Avx2.UnpackLow(pair, zero) | low | high).AsByte();
        }

        private static ulong[] InnerRuns()
        {
            ulong[] table = new ulong[256];
            for (int changed = 0; changed < 256; changed++)
                for (int i = 1, start = 8; i < 7; i++)
                {
                    if ((changed >> i - 1 & 3) == 1) start = i;
                    if ((changed >> i & 3) == 2 && start < 8) table[changed] |= (ulong)(i + 1 - start) << i * 8;
                }
            return table;
        }

        // Blocks of eight pixels, and the colours seen: pixels inside runs use the upper half.
        private unsafe struct Batch
        {
            internal fixed uint pixels[1 + BatchSize * BlockSize];
            internal fixed uint slots[BatchSize * BlockSize];
            internal fixed uint seen[128];
            internal fixed int skips[BatchSize], counts[BatchSize];
            internal fixed uint changes[BatchSize];
            internal int filled, skipped;
            internal uint opaque;
            internal Vector128<byte> order;
        }

        // Chunks not yet written to the stream, and the length of the open run.
        private struct Sink
        {
            internal byte[] chunks;
            internal Stream output;
            internal int at, run;

            // Makes room for a block and writes the full chunks of a run. Returns what is left of it.
            internal int WriteLongRun(int run)
            {
                do
                {
                    if (at > BufferSize - LongestBlock)
                    {
                        output.Write(chunks, 0, at);
                        at = 0;
                    }
                    if (run <= LongestRun) return run;
                    chunks[at++] = (byte)(OpRun + LongestRun - 1);
                    run -= LongestRun;
                }
                while (true);
            }

            // The open run and the end marker.
            internal void Finish()
            {
                run = WriteLongRun(run);
                if (run > 0) chunks[at++] = (byte)(OpRun + run - 1);
                BinaryPrimitives.WriteUInt64BigEndian(chunks.AsSpan(at), 1);
                output.Write(chunks, 0, at + 8);
            }
        }
    }
}
