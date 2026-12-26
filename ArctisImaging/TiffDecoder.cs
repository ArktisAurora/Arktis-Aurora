using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace Arctis.Imaging
{
    // TIFF, first image only: 1-16-bit grey, palette, RGB and CMYK with optional alpha, chunky or planar, in strips or
    // tiles; uncompressed, PackBits, LZW, Deflate or JPEG, with or without the horizontal predictor.
    internal static unsafe class TiffDecoder
    {
        private const int NoCompression = 1, Lzw = 5, Jpeg = 7, Deflate = 8, OldDeflate = 32946, PackBits = 32773;
        private const int WhiteIsZero = 0, BlackIsZero = 1, Rgb = 2, Palette = 3, Cmyk = 5, YCbCr = 6;
        private const int LzwClear = 256, LzwEnd = 257, LzwFirst = 258, LzwMaxCodes = 4096, LzwTable = LzwMaxCodes * 2;

        // where a tag's values sit: type 1, 3 or 4, and the position of the first value; type 0 when the tag is absent
        private struct Field
        {
            public int type, at;
            public uint count;
        }

        private struct Info
        {
            public bool bigEndian;
            public int width, height, samples, compression, photometric, planar, predictor, sampleFormat, fillOrder, inkSet;
            public int rowsPerStrip, tileWidth, tileHeight;
            public Field bits, offsets, counts, colorMap, extra, jpegTables;
        }

        // what turning a row of stored samples into pixels needs to know
        private struct RowPlan
        {
            public int samples, planes, bits, photometric, alphaSample, width;
            public bool bigEndian, predictor, premultiplied;
            public PixelLayout layout;
            public uint[]? palette;
            public byte[]? tables;
            public byte[] scratch;
        }

        // scratch lines of a row plan, each with spare bytes for the index helpers' whole vectors
        private const int ScratchLines = 4, Slack = 256;

        internal static bool TryReadHeader(ReadOnlySpan<byte> data, out ImageHeader header)
        {
            header = default;
            if (!TryReadInfo(data, out Info info) || info.bits.type != 0 && info.bits.count == 0) return false;
            bool alpha = info.samples > BaseSamples(info.photometric);
            int bits = info.bits.type == 0 ? 1 : (int)Value(data, info, info.bits, 0);
            header = new ImageHeader(ImageFormat.Tiff, info.width, info.height, info.photometric == Palette ? (alpha ? 4 : 3) : info.samples, bits, alpha);
            return true;
        }

        internal static void Decode(ReadOnlySpan<byte> data, Span<byte> destination, int pitch, PixelLayout layout)
        {
            if (!TryReadInfo(data, out Info info)) throw new ImageFormatException("TIFF header is invalid");
            int bits = CheckSupported(data, info);
            int baseSamples = BaseSamples(info.photometric);
            if (info.samples < baseSamples) throw new ImageFormatException($"TIFF has {info.samples} samples per pixel; photometric {info.photometric} needs {baseSamples}");
            int alphaSample = -1;
            bool premultiplied = false;
            if (info.samples > baseSamples && info.extra.type != 0)
            {
                uint kind = Value(data, info, info.extra, 0);
                if (kind == 1 || kind == 2) alphaSample = baseSamples;
                premultiplied = kind == 1;
            }
            uint[]? palette = info.photometric == Palette ? ReadPalette(data, info, bits) : null;

            bool tiled = info.tileWidth > 0;
            int chunkWidth = tiled ? info.tileWidth : info.width;
            int chunkHeight = tiled ? info.tileHeight : Math.Min(info.rowsPerStrip, info.height);
            int across = tiled ? (info.width + chunkWidth - 1) / chunkWidth : 1;
            int down = (info.height + chunkHeight - 1) / chunkHeight;
            int chunks = across * down;
            int planes = info.planar == 2 ? info.samples : 1;
            int stored = chunks * planes;
            if (info.offsets.count < stored) throw new ImageFormatException($"TIFF lists {info.offsets.count} data offsets for {stored} {(tiled ? "tiles" : "strips")}");
            if (info.counts.type != 0 && info.counts.count < stored) throw new ImageFormatException($"TIFF lists {info.counts.count} data sizes for {stored} {(tiled ? "tiles" : "strips")}");
            if (info.counts.type == 0 && info.compression != NoCompression) throw new ImageFormatException("compressed TIFF has no data sizes");

            int unitSamples = info.samples / planes;
            int unitRowBytes = checked((chunkWidth * unitSamples * bits + 7) / 8);
            int planeBytes = checked(unitRowBytes * chunkHeight);
            int outBytes = ImageCodec.BytesPerPixel(layout);
            bool jpeg = info.compression == Jpeg;
            ReadOnlySpan<byte> jpegTables = info.jpegTables.type != 0 ? data.Slice(info.jpegTables.at, (int)info.jpegTables.count) : default;
            int largest = planeBytes;
            if (info.fillOrder == 2 && info.counts.type != 0)
                for (int i = 0; i < stored; i++) largest = (int)Math.Max(largest, Math.Min(Value(data, info, info.counts, i), (uint)data.Length));

            int chunkBytes = jpeg ? checked(chunkWidth * 4 * chunkHeight) : checked(planeBytes * planes);
            bool direct = info.compression == NoCompression && info.fillOrder != 2;
            RowPlan plan = new RowPlan
            {
                samples = info.samples, planes = planes, bits = bits, photometric = info.photometric, alphaSample = alphaSample, bigEndian = info.bigEndian,
                predictor = info.predictor == 2, premultiplied = premultiplied, layout = layout, palette = palette
            };
            bool vector = !jpeg && HasVectorRows(plan);
            if (vector && (palette != null || bits < 8))
            {
                plan.palette = LayoutPalette(palette ?? GreyPalette(bits, info.photometric == WhiteIsZero), layout);
                if (bits < 8) plan.tables = ChannelTables(plan.palette);
            }

            byte[] chunk = direct && vector ? Array.Empty<byte>() : ArrayPool<byte>.Shared.Rent(chunkBytes);
            byte[] widened = ArrayPool<byte>.Shared.Rent(vector ? checked(ScratchLines * (chunkWidth * 8 + Slack)) : chunkWidth * info.samples);
            byte[] rgba = vector ? Array.Empty<byte>() : ArrayPool<byte>.Shared.Rent(chunkWidth * 4);
            int[] planeAt = vector ? new int[planes] : Array.Empty<int>();
            plan.scratch = widened;
            byte[] reversed = info.fillOrder == 2 ? ArrayPool<byte>.Shared.Rent(largest) : Array.Empty<byte>();
            ulong[] lzw = info.compression == Lzw ? ArrayPool<ulong>.Shared.Rent(LzwTable) : Array.Empty<ulong>();
            try
            {
                for (int c = 0; c < chunks; c++)
                {
                    int x0 = c % across * chunkWidth, y0 = c / across * chunkHeight;
                    int rows = tiled ? chunkHeight : Math.Min(chunkHeight, info.height - y0);
                    int visibleWidth = Math.Min(chunkWidth, info.width - x0);
                    int visibleRows = Math.Min(rows, info.height - y0);
                    int expected = rows * unitRowBytes;

                    if (jpeg)
                    {
                        ReadOnlySpan<byte> src = Stored(data, info, c, expected, tiled, reversed);
                        if (!JpegDecoder.TryReadHeader(src, out ImageHeader frame) || frame.Width < visibleWidth || frame.Height < visibleRows || frame.Width > chunkWidth || frame.Height > chunkHeight)
                            throw new ImageFormatException($"TIFF JPEG {(tiled ? "tile" : "strip")} {c} does not match its {chunkWidth}x{rows} size");
                        JpegDecoder.DecodeAbbreviated(src, jpegTables, chunk, chunkWidth * 4, PixelLayout.RGBA8, info.photometric == YCbCr);
                        for (int r = 0; r < visibleRows; r++)
                            PixelRows.FromRgba(chunk.AsSpan(r * chunkWidth * 4), destination.Slice((y0 + r) * pitch + x0 * outBytes), visibleWidth, layout);
                        continue;
                    }

                    for (int p = 0; p < planes; p++)
                    {
                        ReadOnlySpan<byte> src = Stored(data, info, p * chunks + c, expected, tiled, reversed);
                        if (direct && vector)
                        {
                            if (src.Length < expected) throw new ImageFormatException($"TIFF {(tiled ? "tile" : "strip")} {p * chunks + c} holds {src.Length} of {expected} bytes");
                            planeAt[p] = (int)Value(data, info, info.offsets, p * chunks + c);
                            continue;
                        }
                        Span<byte> dst = chunk.AsSpan(p * planeBytes, expected);
                        int written = info.compression switch
                        {
                            NoCompression => CopyStored(src, dst),
                            PackBits => UnpackBits(src, dst),
                            Lzw => UnpackLzw(src, dst, lzw.AsSpan(0, LzwTable)),
                            _ => Inflate(src, dst)
                        };
                        if (written < expected) throw new ImageFormatException($"TIFF {(tiled ? "tile" : "strip")} {p * chunks + c} holds {written} of {expected} bytes");
                        if (vector) planeAt[p] = p * planeBytes;
                    }

                    if (vector)
                    {
                        plan.width = visibleWidth;
                        ReadOnlySpan<byte> pixels = direct ? data : chunk;
                        for (int r = 0; r < visibleRows; r++)
                            WriteRow(plan, pixels, planeAt, r * unitRowBytes, destination.Slice((y0 + r) * pitch + x0 * outBytes));
                        continue;
                    }

                    for (int r = 0; r < visibleRows; r++)
                    {
                        for (int p = 0; p < planes; p++)
                            if (info.predictor == 2) UndoPredictor(chunk.AsSpan(p * planeBytes + r * unitRowBytes, unitRowBytes), unitSamples, bits, info.bigEndian);
                        ReadOnlySpan<byte> row = chunk.AsSpan(r * unitRowBytes, unitRowBytes);
                        if (bits != 8 || planes > 1)
                        {
                            Widen(chunk, r * unitRowBytes, planeBytes, planes, info.samples, visibleWidth, bits, info.bigEndian, info.photometric != Palette, widened);
                            row = widened;
                        }
                        ConvertRow(row, rgba.AsSpan(0, visibleWidth * 4), info.samples, info.photometric, palette, alphaSample, premultiplied);
                        PixelRows.FromRgba(rgba, destination.Slice((y0 + r) * pitch + x0 * outBytes), visibleWidth, layout);
                    }
                }
            }
            finally
            {
                if (chunk.Length > 0) ArrayPool<byte>.Shared.Return(chunk);
                ArrayPool<byte>.Shared.Return(widened);
                if (rgba.Length > 0) ArrayPool<byte>.Shared.Return(rgba);
                if (reversed.Length > 0) ArrayPool<byte>.Shared.Return(reversed);
                if (lzw.Length > 0) ArrayPool<ulong>.Shared.Return(lzw);
            }
        }

        private static int BaseSamples(int photometric) => photometric == Rgb || photometric == YCbCr ? 3 : photometric == Cmyk ? 4 : 1;

        // Checks every field the decode relies on and returns the bits per sample.
        private static int CheckSupported(ReadOnlySpan<byte> data, in Info info)
        {
            int c = info.compression, p = info.photometric;
            if (c != NoCompression && c != Lzw && c != Deflate && c != OldDeflate && c != PackBits && c != Jpeg) throw new NotSupportedException($"TIFF compression {c} is not supported");
            if (p != WhiteIsZero && p != BlackIsZero && p != Rgb && p != Palette && p != Cmyk && !(p == YCbCr && c == Jpeg))
                throw new NotSupportedException($"TIFF photometric interpretation {p} is not supported{(p == YCbCr ? " without JPEG compression" : "")}");
            if (p == Cmyk && info.inkSet != 1) throw new NotSupportedException($"TIFF ink set {info.inkSet} is not supported");
            if (info.planar != 1 && info.planar != 2) throw new NotSupportedException($"TIFF planar configuration {info.planar} is not supported");
            if (info.sampleFormat != 1) throw new NotSupportedException($"TIFF sample format {info.sampleFormat} is not supported");
            if (info.fillOrder != 1 && info.fillOrder != 2) throw new NotSupportedException($"TIFF fill order {info.fillOrder} is not supported");
            if (info.predictor != 1 && info.predictor != 2) throw new NotSupportedException($"TIFF predictor {info.predictor} is not supported");
            int bits = info.bits.type == 0 ? 1 : (int)Value(data, info, info.bits, 0);
            for (int s = 1; s < info.samples && info.bits.type != 0; s++)
                if (Value(data, info, info.bits, info.bits.count == 1 ? 0 : s) != bits) throw new NotSupportedException("TIFF with mixed sample depths is not supported");
            if (bits != 1 && bits != 2 && bits != 4 && bits != 8 && bits != 16) throw new NotSupportedException($"{bits}-bit TIFF samples are not supported");
            if (bits == 16 && p == Palette) throw new NotSupportedException("16-bit palette TIFF is not supported");
            if (bits < 8 && p != Palette && p != WhiteIsZero && p != BlackIsZero) throw new NotSupportedException($"{bits}-bit samples with photometric {p} are not supported");
            if (bits < 8 && info.predictor == 2) throw new NotSupportedException($"TIFF predictor on {bits}-bit samples is not supported");
            if (c == Jpeg && (bits != 8 || info.planar != 1 || info.samples != BaseSamples(p) || p == Palette || p == Cmyk))
                throw new NotSupportedException("JPEG TIFF other than 8-bit chunky grey, RGB or YCbCr is not supported");
            if (info.offsets.type == 0) throw new ImageFormatException("TIFF has no image data offsets");
            if (info.tileWidth > 0 != info.tileHeight > 0) throw new ImageFormatException("TIFF tile size is incomplete");
            if (info.tileWidth > Math.Max(info.width, 4096) || info.tileHeight > Math.Max(info.height, 4096))
                throw new ImageFormatException($"TIFF tile {info.tileWidth}x{info.tileHeight} is far larger than the {info.width}x{info.height} image");
            return bits;
        }

        // The colour map: 2^bits reds, then greens, then blues, each 16 bits.
        private static uint[] ReadPalette(ReadOnlySpan<byte> data, in Info info, int bits)
        {
            int entries = 1 << bits;
            if (info.colorMap.type != 3 || info.colorMap.count < 3 * entries) throw new ImageFormatException($"palette TIFF has no {entries}-entry colour map");
            uint[] palette = new uint[256];
            for (int i = 0; i < entries; i++)
            {
                uint r = Value(data, info, info.colorMap, i) >> 8, g = Value(data, info, info.colorMap, entries + i) >> 8, b = Value(data, info, info.colorMap, 2 * entries + i) >> 8;
                palette[i] = r | g << 8 | b << 16 | 0xFF000000u;
            }
            return palette;
        }

        // The stored bytes of one strip or tile, bit-reversed into scratch under fill order 2.
        private static ReadOnlySpan<byte> Stored(ReadOnlySpan<byte> data, in Info info, int index, int expected, bool tiled, byte[] reversed)
        {
            long offset = Value(data, info, info.offsets, index);
            long size = info.counts.type == 0 ? expected : Value(data, info, info.counts, index);
            if (offset + size > data.Length) throw new ImageFormatException($"TIFF {(tiled ? "tile" : "strip")} {index} runs past the end");
            ReadOnlySpan<byte> src = data.Slice((int)offset, (int)size);
            if (info.fillOrder != 2) return src;
            Span<byte> flipped = reversed.AsSpan(0, src.Length);
            for (int i = 0; i < src.Length; i++) flipped[i] = (byte)((src[i] * 0x0202020202UL & 0x010884422010UL) % 1023);
            return flipped;
        }

        #region vector rows
        // RGB and CMYK of up to four samples, grey of up to two, palette and sub-byte grey of one.
        private static bool HasVectorRows(in RowPlan plan)
        {
            if (!TiffRows.IsSupported) return false;
            if (plan.bits < 8 || plan.photometric == Palette) return plan.samples == 1;
            return plan.samples <= (plan.photometric == Rgb || plan.photometric == Cmyk ? 4 : 2);
        }

        // Turns RGBA8 entries into pixels of the layout; luma sits in the low byte.
        private static uint[] LayoutPalette(uint[] palette, PixelLayout layout)
        {
            if (layout == PixelLayout.RGBA8) return palette;
            for (int i = 0; i < palette.Length; i++)
            {
                uint c = palette[i], r = c & 0xFF, g = c >> 8 & 0xFF, b = c >> 16 & 0xFF;
                palette[i] = layout == PixelLayout.BGRA8 ? 0xFF000000u | r << 16 | g << 8 | b : 0xFF00u | PixelRows.Luma((int)r, (int)g, (int)b);
            }
            return palette;
        }

        private static uint[] GreyPalette(int bits, bool whiteIsZero)
        {
            uint[] palette = new uint[256];
            uint max = (1u << bits) - 1;
            for (uint i = 0; i <= max; i++)
            {
                uint grey = i * 255 / max;
                palette[i] = 0xFF000000u | (whiteIsZero ? 255 - grey : grey) * 0x010101u;
            }
            return palette;
        }

        // The first 16 entries by channel, as PixelRows.LookupIndices takes them.
        private static byte[] ChannelTables(uint[] palette)
        {
            byte[] tables = new byte[48];
            for (int i = 0; i < tables.Length; i++) tables[i] = (byte)(palette[i & 15] >> (i / 16 * 8));
            return tables;
        }

        // One row of stored samples straight to the layout; plane p's row starts at planeAt[p] + rowAt of stored.
        private static void WriteRow(in RowPlan plan, ReadOnlySpan<byte> stored, int[] planeAt, int rowAt, Span<byte> row)
        {
            int width = plan.width, step = plan.samples, line = plan.scratch.Length / ScratchLines;
            Span<byte> pixels = plan.scratch.AsSpan(0, line), second = plan.scratch.AsSpan(line, line), third = plan.scratch.AsSpan(line * 2, line);
            PixelLayout layout = plan.layout;
            bool bgra = layout == PixelLayout.BGRA8, colours = bgra || layout == PixelLayout.RGBA8;
            if (plan.bits < 8)
            {
                int bytes = (width * plan.bits + 7) / 8;
                stored.Slice(planeAt[0] + rowAt, bytes).CopyTo(second);
                if (plan.bits == 1) PixelRows.BitIndices(second, bytes, 1, third, width);
                else PixelRows.PackedIndices(second, plan.bits, third, width);
                PixelRows.LookupIndices(third, plan.tables, width, row, layout);
                return;
            }

            bool rgb = plan.photometric == Rgb, cmyk = plan.photometric == Cmyk, opaque = plan.alphaSample < 0 && !cmyk;
            ReadOnlySpan<byte> samples;
            if (plan.planes == 1) samples = Samples8(plan, stored.Slice(planeAt[0] + rowAt, width * step * plan.bits / 8), step, second, third);
            else
            {
                // grey repeats its plane, an opaque one stands in for a missing alpha
                for (int p = 0; p < plan.planes; p++)
                    Samples8(plan, stored.Slice(planeAt[p] + rowAt, width * plan.bits / 8), 1, second, third.Slice(p * width)).CopyTo(third.Slice(p * width));
                if (opaque) third.Slice(plan.planes * width, width).Fill(255);
                int last = cmyk ? 3 : opaque ? plan.planes : plan.alphaSample, colour = rgb || cmyk ? width : 0;
                Span<byte> joined = plan.scratch.AsSpan(line * 3, line);
                TiffRows.Interleave(third, colour, colour * 2, last * width, joined, width);
                samples = joined;
                step = 4;
            }

            if (plan.palette != null)
            {
                if (colours) PixelRows.LookupRow(samples, plan.palette, width, row);
                else LookupLuma(samples, plan.palette, row.Slice(0, layout == PixelLayout.R8 ? width : width * 2), layout == PixelLayout.RG8);
                return;
            }
            if (cmyk)
            {
                TiffRows.FromCmyk(samples, colours ? row : pixels, width, bgra);
                if (!colours) PixelRows.FromRgba(pixels, row, width, layout);
                return;
            }

            // white-is-zero grey complemented and unused extra samples made opaque
            uint flip = plan.photometric != WhiteIsZero ? 0u : step == 1 ? 0xFFFFFFFFu : step == 2 ? 0x00FF00FFu : 0x00FFFFFFu;
            uint set = !opaque || step == 1 || step == 3 ? 0u : step == 2 ? 0xFF00FF00u : 0xFF000000u;
            if ((flip | set) != 0)
            {
                TiffRows.FlipAndSet(samples, third, width * step, flip, set);
                samples = third;
            }

            if (step == 1)
            {
                if (layout == PixelLayout.R8) samples.Slice(0, width).CopyTo(row);
                else if (layout == PixelLayout.RG8) PixelRows.OpaqueGrey(samples, row, width);
                else PixelRows.FromGrey(samples, row, width);
                return;
            }
            if (step == 2)
            {
                if (!plan.premultiplied)
                {
                    if (layout == PixelLayout.RG8) samples.Slice(0, width * 2).CopyTo(row);
                    else PixelRows.FromGreyAlpha(samples, row, width, layout == PixelLayout.R8);
                    return;
                }
                PixelRows.FromGreyAlpha(samples, pixels, width, false);
                samples = pixels;
            }
            else if (step == 3)
            {
                if (colours)
                {
                    PixelRows.FromRgb(samples, row, width, bgra);
                    return;
                }
                PixelRows.FromRgb(samples, pixels, width, false);
                samples = pixels;
            }
            if (plan.premultiplied)
            {
                TiffRows.Unpremultiply(samples, pixels, width);
                samples = pixels;
            }
            PixelRows.FromRgba(samples, row, width, layout);
        }

        // A row of one plane as 8-bit samples with the predictor undone; the stored row itself when it is that already.
        private static ReadOnlySpan<byte> Samples8(scoped in RowPlan plan, ReadOnlySpan<byte> line, int unitSamples, Span<byte> undone, Span<byte> narrowed)
        {
            bool wide = plan.bits == 16, bigEndian = plan.bigEndian;
            if (plan.predictor)
            {
                TiffRows.Accumulate(line, undone, unitSamples * plan.bits / 8, wide, wide && bigEndian);
                line = undone.Slice(0, line.Length);
                bigEndian = false;
            }
            if (!wide) return line;
            TiffRows.Narrow(line, narrowed, line.Length / 2, bigEndian);
            return narrowed.Slice(0, line.Length / 2);
        }

        // Writes the low byte of each sample's palette entry, or the low two with alpha.
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        private static void LookupLuma(ReadOnlySpan<byte> samples, uint[] palette, Span<byte> row, bool alpha)
        {
            if (alpha)
                for (int x = 0; x * 2 + 1 < row.Length; x++) BinaryPrimitives.WriteUInt16LittleEndian(row.Slice(x * 2), (ushort)palette[samples[x]]);
            else
                for (int x = 0; x < row.Length; x++) row[x] = (byte)palette[samples[x]];
        }
        #endregion

        // Undoes horizontal differencing: each sample adds the same sample of the pixel to its left, in its own width.
        private static void UndoPredictor(Span<byte> row, int samples, int bits, bool bigEndian)
        {
            if (bits == 8)
            {
                for (int i = samples; i < row.Length; i++) row[i] += row[i - samples];
                return;
            }
            for (int i = samples * 2; i + 1 < row.Length; i += 2)
            {
                ushort v = (ushort)(U16(row, i, bigEndian) + U16(row, i - samples * 2, bigEndian));
                if (bigEndian) BinaryPrimitives.WriteUInt16BigEndian(row.Slice(i), v);
                else BinaryPrimitives.WriteUInt16LittleEndian(row.Slice(i), v);
            }
        }

        // One row as 8-bit chunky samples: planes interleaved, 16-bit samples cut to their high byte,
        // smaller ones unpacked most significant first and scaled to 0-255 unless they are palette indices.
        private static void Widen(byte[] chunk, int rowAt, int planeBytes, int planes, int samples, int width, int bits, bool bigEndian, bool scale, Span<byte> output)
        {
            int unitSamples = samples / planes, count = width * unitSamples, max = (1 << bits) - 1, high = bigEndian ? 0 : 1;
            for (int p = 0; p < planes; p++)
            {
                ReadOnlySpan<byte> src = chunk.AsSpan(p * planeBytes + rowAt);
                for (int i = 0; i < count; i++)
                {
                    int v;
                    if (bits == 8) v = src[i];
                    else if (bits == 16) v = src[i * 2 + high];
                    else
                    {
                        int bit = i * bits;
                        v = (src[bit >> 3] >> (8 - bits - (bit & 7))) & max;
                        if (scale) v = v * 255 / max;
                    }
                    output[planes == 1 ? i : i * samples + p] = (byte)v;
                }
            }
        }

        // One row of stored samples as RGBA8 with straight alpha.
        private static void ConvertRow(ReadOnlySpan<byte> row, Span<byte> rgba, int samples, int photometric, uint[]? palette, int alphaSample, bool premultiplied)
        {
            for (int o = 0, at = 0; o < rgba.Length; o += 4, at += samples)
            {
                ReadOnlySpan<byte> s = row.Slice(at, samples);
                uint c;
                if (photometric == Rgb) c = s[0] | (uint)s[1] << 8 | (uint)s[2] << 16;
                else if (photometric == Palette) c = palette![s[0]] & 0xFFFFFFu;
                else if (photometric == Cmyk)
                {
                    int k = 255 - s[3];
                    c = Times(255 - s[0], k) | Times(255 - s[1], k) << 8 | Times(255 - s[2], k) << 16;
                }
                else
                {
                    uint g = photometric == WhiteIsZero ? 255u - s[0] : s[0];
                    c = g * 0x010101u;
                }
                uint a = alphaSample < 0 ? 255u : s[alphaSample];
                if (premultiplied && a != 255) c = Unpremultiply(c, a);
                BinaryPrimitives.WriteUInt32LittleEndian(rgba.Slice(o), c | a << 24);
            }
        }

        // a * b / 255, rounded
        private static uint Times(int a, int b)
        {
            int t = a * b + 128;
            return (uint)((t + (t >> 8)) >> 8);
        }

        private static uint Unpremultiply(uint c, uint a)
        {
            if (a == 0) return 0;
            uint r = Math.Min(255u, ((c & 0xFF) * 255 + a / 2) / a);
            uint g = Math.Min(255u, (((c >> 8) & 0xFF) * 255 + a / 2) / a);
            uint b = Math.Min(255u, (((c >> 16) & 0xFF) * 255 + a / 2) / a);
            return r | g << 8 | b << 16;
        }

        #region decompression
        private static int CopyStored(ReadOnlySpan<byte> src, Span<byte> dst)
        {
            int n = Math.Min(src.Length, dst.Length);
            src.Slice(0, n).CopyTo(dst);
            return n;
        }

        private static int Inflate(ReadOnlySpan<byte> src, Span<byte> dst)
        {
            Inflater.InflateZlib(src, dst);
            return dst.Length;
        }

        // Apple PackBits: a signed count byte, then that many literals plus one, or one byte repeated one minus it times.
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        private static int UnpackBits(ReadOnlySpan<byte> src, Span<byte> dst)
        {
            fixed (byte* s = src)
            fixed (byte* d = dst)
            {
                int i = 0, o = 0, end = dst.Length, length = src.Length;
                while (o < end && i < length)
                {
                    int n = (sbyte)s[i++];
                    if (n >= 0)
                    {
                        int count = Math.Min(n + 1, end - o);
                        if (i + count > length) throw new ImageFormatException("PackBits literal runs past the end");
                        if (end - o >= 128 + 16 && length - i >= 128 + 16)
                        {
                            for (int k = 0; k < count; k += 16) Vector128.Load(s + i + k).Store(d + o + k);
                        }
                        else new ReadOnlySpan<byte>(s + i, count).CopyTo(new Span<byte>(d + o, count));
                        i += n + 1;
                        o += count;
                    }
                    else if (n != -128)
                    {
                        if (i >= length) throw new ImageFormatException("PackBits run runs past the end");
                        int count = Math.Min(1 - n, end - o);
                        if (end - o >= 128 + 16)
                        {
                            Vector128<byte> v = Vector128.Create(s[i]);
                            for (int k = 0; k < count; k += 16) v.Store(d + o + k);
                        }
                        else new Span<byte>(d + o, count).Fill(s[i]);
                        i++;
                        o += count;
                    }
                }
                return o;
            }
        }

        // TIFF LZW: codes most significant bit first, 9 to 12 bits, widening one code early.
        // A code's string is table[code * 2], its first eight bytes, and table[code * 2 + 1], where it was last written
        // (low 32 bits) and its length (high 32).
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        private static int UnpackLzw(ReadOnlySpan<byte> src, Span<byte> dst, Span<ulong> table)
        {
            if (table.Length < LzwTable) throw new ArgumentException("LZW table is too short");
            fixed (byte* s = src)
            fixed (byte* d = dst)
            fixed (ulong* t = table)
            {
                for (int k = 0; k < 256; k++)
                {
                    t[k * 2] = (ulong)k;
                    t[k * 2 + 1] = 1UL << 32;
                }
                t[LzwClear * 2 + 1] = t[LzwEnd * 2 + 1] = (ulong)int.MaxValue << 32;
                long bit = 0, bits = src.Length * 8L, lastLoad = bits - 64;
                int o = 0, end = dst.Length, lastStore = end - 16;
                int width = 9, next = LzwFirst, widen = 511;
                int previousAt = 0, previousLength = 0;
                ulong previousHead = 0;
                while (o < end)
                {
                    // whole loads and stores stay inside both buffers here; anything unusual drops out with its code unread
                    ulong* added = t + next * 2, full = t + Math.Min(widen, LzwMaxCodes) * 2;
                    int down = 64 - width;
                    if (previousLength > 0)
                        while (added < full && bit <= lastLoad)
                        {
                            ulong window = BinaryPrimitives.ReverseEndianness(*(ulong*)(s + (bit >> 3))) << (int)(bit & 7);
                            ulong* entry = t + (window >> down) * 2;
                            if (entry > added) break;

                            // the new string is the previous one and the first byte of this one, which may be the same string
                            added[0] = previousHead | (previousLength < 8 ? (previousHead & 0xFF) << (previousLength * 8) : 0);
                            added[1] = (uint)previousAt | (ulong)(uint)(previousLength + 1) << 32;
                            ulong head = entry[0], place = entry[1];
                            int length = (int)(place >> 32);
                            if (length > lastStore - o) break;
                            if (previousLength < 8) added[0] = previousHead | (head & 0xFF) << (previousLength * 8);

                            bit += width;
                            added += 2;
                            *(ulong*)(d + o) = head;
                            if (length > 8) CopyString(d + (int)place, d + o, length);
                            previousAt = o;
                            previousLength = length;
                            previousHead = head;
                            o += length;
                        }
                    next = (int)((added - t) / 2);
                    if (next == widen)
                    {
                        width++;
                        widen = width == 12 ? int.MaxValue : (1 << width) - 1;
                        continue;
                    }
                    if (bit + width > bits) return o;

                    // one code, byte by byte
                    int at = (int)(bit >> 3), three = s[at] << 16 | (at + 1 < src.Length ? s[at + 1] << 8 : 0) | (at + 2 < src.Length ? s[at + 2] : 0);
                    int symbol = three >> (24 - width - (int)(bit & 7)) & ((1 << width) - 1);
                    bit += width;
                    if (symbol == LzwEnd) break;
                    if (symbol == LzwClear)
                    {
                        width = 9;
                        next = LzwFirst;
                        widen = 511;
                        previousLength = 0;
                        continue;
                    }
                    if (previousLength == 0)
                    {
                        if (symbol >= 256) throw new ImageFormatException($"LZW code {symbol} follows a clear");
                    }
                    else
                    {
                        if (symbol > next || (symbol == next && next >= LzwMaxCodes)) throw new ImageFormatException($"LZW code {symbol} is past the table ({next})");
                        if (next < LzwMaxCodes)
                        {
                            ulong first = (symbol == next ? previousHead : t[symbol * 2]) & 0xFF;
                            t[next * 2] = previousLength < 8 ? previousHead | first << (previousLength * 8) : previousHead;
                            t[next * 2 + 1] = (uint)previousAt | (ulong)(uint)(previousLength + 1) << 32;
                            next++;
                        }
                    }
                    previousHead = t[symbol * 2];
                    ulong range = t[symbol * 2 + 1];
                    previousAt = o;
                    previousLength = (int)(range >> 32);
                    if (symbol < 256) d[o++] = (byte)symbol;
                    else
                        for (int from = (int)range, stop = (int)Math.Min((long)o + previousLength, end); o < stop; o++, from++) d[o] = d[from];
                }
                return o;
            }
        }

        // Copies a string of more than 8 bytes that ends at most one byte into its copy, rounding up to 16 bytes past it.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void CopyString(byte* from, byte* to, int length)
        {
            if (length <= 16)
            {
                *(ulong*)(to + 8) = *(ulong*)(from + 8);
                return;
            }
            for (int k = 0; k < length; k += 16) Vector128.Load(from + k).Store(to + k);
        }
        #endregion

        #region directory
        private static bool TryReadInfo(ReadOnlySpan<byte> data, out Info info)
        {
            info = default;
            if (data.Length < 8) return false;
            if (data[0] == (byte)'I' && data[1] == (byte)'I') info.bigEndian = false;
            else if (data[0] == (byte)'M' && data[1] == (byte)'M') info.bigEndian = true;
            else return false;
            if (U16(data, 2, info.bigEndian) != 42) return false;
            uint ifd = U32(data, 4, info.bigEndian);
            if (ifd < 8 || ifd + 2L > data.Length) return false;
            int entries = U16(data, (int)ifd, info.bigEndian);
            if (ifd + 2L + entries * 12L > data.Length) return false;

            info.samples = 1;
            info.compression = NoCompression;
            info.photometric = -1;
            info.planar = 1;
            info.predictor = 1;
            info.sampleFormat = 1;
            info.fillOrder = 1;
            info.inkSet = 1;
            info.rowsPerStrip = int.MaxValue;
            for (int e = 0; e < entries; e++)
            {
                int at = (int)ifd + 2 + e * 12;
                int tag = U16(data, at, info.bigEndian);
                if (!TryReadField(data, at, info.bigEndian, out Field field)) continue;
                uint value = field.count == 0 ? 0 : Value(data, info, field, 0);
                switch (tag)
                {
                    case 256: info.width = (int)Math.Min(value, int.MaxValue); break;
                    case 257: info.height = (int)Math.Min(value, int.MaxValue); break;
                    case 258: info.bits = field; break;
                    case 259: info.compression = (int)value; break;
                    case 262: info.photometric = (int)value; break;
                    case 266: info.fillOrder = (int)value; break;
                    case 273: info.offsets = field; break;
                    case 277: info.samples = (int)value; break;
                    case 278: info.rowsPerStrip = (int)Math.Min(value, int.MaxValue); break;
                    case 279: info.counts = field; break;
                    case 284: info.planar = (int)value; break;
                    case 317: info.predictor = (int)value; break;
                    case 320: info.colorMap = field; break;
                    case 322: info.tileWidth = (int)Math.Min(value, int.MaxValue); break;
                    case 323: info.tileHeight = (int)Math.Min(value, int.MaxValue); break;
                    case 324: info.offsets = field; break;
                    case 325: info.counts = field; break;
                    case 332: info.inkSet = (int)value; break;
                    case 338: info.extra = field; break;
                    case 339: info.sampleFormat = (int)value; break;
                    case 347: info.jpegTables = field; break;
                }
            }
            if (info.photometric < 0) info.photometric = info.samples >= 3 ? Rgb : BlackIsZero;
            return info.width > 0 && info.height > 0 && info.samples > 0 && info.rowsPerStrip > 0;
        }

        // Reads an entry of type BYTE, UNDEFINED, SHORT or LONG; false for any other type or values that run past the end.
        private static bool TryReadField(ReadOnlySpan<byte> data, int entry, bool bigEndian, out Field field)
        {
            field = default;
            int type = U16(data, entry + 2, bigEndian);
            int size = type == 1 || type == 7 ? 1 : type == 3 ? 2 : type == 4 ? 4 : 0;
            if (size == 0) return false;
            uint count = U32(data, entry + 4, bigEndian);
            long bytes = (long)count * size;
            long at = bytes <= 4 ? entry + 8 : U32(data, entry + 8, bigEndian);
            if (at + bytes > data.Length) return false;
            field = new Field { type = type, at = (int)at, count = count };
            return true;
        }

        private static uint Value(ReadOnlySpan<byte> data, in Info info, in Field field, int index)
        {
            if ((uint)index >= field.count) throw new ImageFormatException($"TIFF field holds {field.count} values, not {index + 1}");
            return field.type switch
            {
                1 or 7 => data[field.at + index],
                3 => U16(data, field.at + index * 2, info.bigEndian),
                _ => U32(data, field.at + index * 4, info.bigEndian)
            };
        }

        private static ushort U16(ReadOnlySpan<byte> data, int at, bool bigEndian) =>
            bigEndian ? BinaryPrimitives.ReadUInt16BigEndian(data.Slice(at)) : BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(at));

        private static uint U32(ReadOnlySpan<byte> data, int at, bool bigEndian) =>
            bigEndian ? BinaryPrimitives.ReadUInt32BigEndian(data.Slice(at)) : BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(at));
        #endregion
    }
}
