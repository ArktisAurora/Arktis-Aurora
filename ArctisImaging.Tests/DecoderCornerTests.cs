using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Xunit;

namespace Arctis.Imaging.Tests
{
    // Odd sizes, rare variants and damaged files: one checksum per format over every decoded pixel and error message.
    public class DecoderCornerTests
    {
        private const int Files = 1200, MaxPixels = 1 << 16;

        [Theory]
        [InlineData(ImageFormat.Adf, 3420660767u)]
        [InlineData(ImageFormat.Bmp, 2291991053u)]
        [InlineData(ImageFormat.Farbfeld, 1252320848u)]
        [InlineData(ImageFormat.Gif, 4127734868u)]
        [InlineData(ImageFormat.Jpeg, 941514159u)]
        [InlineData(ImageFormat.Pcx, 3904888136u)]
        [InlineData(ImageFormat.Pnm, 2949522886u)]
        [InlineData(ImageFormat.Qoi, 672876569u)]
        [InlineData(ImageFormat.Tga, 2018820069u)]
        [InlineData(ImageFormat.Tiff, 4017085275u)]
        [InlineData(ImageFormat.Xbm, 56273768u)]
        [InlineData(ImageFormat.Xpm, 1702373499u)]
        public void OutputIsUnchanged(ImageFormat format, uint expected)
        {
            Random random = new Random(1);
            uint crc = 0;
            for (int i = 0; i < Files; i++)
            {
                byte[] file = Create(format, random);
                crc = Digest(crc, file, format);
                int change = random.Next(4);
                if (change == 0) crc = Digest(crc, file.AsSpan(0, random.Next(file.Length)), format);
                if (change != 1) continue;
                for (int k = random.Next(1, 4); k > 0; k--) file[random.Next(file.Length)] = (byte)random.Next(256);
                crc = Digest(crc, file, format);
            }
            Assert.Equal(expected, crc);
        }

        // The lossy WebP fixtures, each intact and then in copies cut short or with bytes changed.
        [Fact]
        public void LossyWebpIsUnchanged()
        {
            string[] names =
            {
                "LossyQ75", "LossyQ5", "LossyQ100", "LossyM0", "LossyM6", "LossyOneSegment", "LossySimpleFilter", "LossyNoFilter", "LossySharp", "LossyLarge", "LossyFlat",
                "LossyTiny", "LossySingle", "LossyAlpha", "LossyAlphaRaw", "LossyAlphaHorizontal", "LossyAlphaVertical", "LossyAlphaGradient", "LossyAlphaQ50", "Animated"
            };
            Random random = new Random(1);
            uint crc = 0;
            foreach (string name in names)
            {
                byte[] file = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", name + ".webp"));
                crc = Digest(crc, file, ImageFormat.Webp, 2 * MaxPixels);
                for (int i = 0; i < 60; i++)
                {
                    byte[] copy = file.AsSpan().ToArray();
                    if (i % 3 == 0) copy = file.AsSpan(0, random.Next(file.Length)).ToArray();
                    else
                        for (int k = random.Next(1, 4); k > 0; k--) copy[random.Next(12, copy.Length)] = (byte)random.Next(256);
                    crc = Digest(crc, copy, ImageFormat.Webp, 2 * MaxPixels);
                }
            }
            Assert.Equal(340334541u, crc);
        }

        // Folds the file's pixels in every layout, or its error, into the checksum.
        private static uint Digest(uint crc, ReadOnlySpan<byte> file, ImageFormat format, int maxPixels = MaxPixels)
        {
            if (!ImageCodec.TryIdentify(file, out ImageHeader header, format)) return Crc32.Update(crc, "refused"u8);
            if (header.Width <= 0 || header.Height <= 0 || (long)header.Width * header.Height > maxPixels) return crc;
            for (PixelLayout layout = 0; layout <= PixelLayout.RG8; layout++)
            {
                DecodeOptions options = new DecodeOptions(layout, header.Width * ImageCodec.BytesPerPixel(layout) + 3);
                byte[] pixels = new byte[ImageCodec.RequiredBytes(header, options)];
                try
                {
                    ImageCodec.Decode(file, pixels, options, format);
                    crc = Crc32.Update(crc, pixels);
                }
                catch (Exception e) when (e is ImageFormatException or NotSupportedException)
                {
                    crc = Crc32.Update(crc, Encoding.UTF8.GetBytes(e.Message));
                }
            }
            return crc;
        }

        private static byte[] Create(ImageFormat format, Random random)
        {
            int width = random.Next(8) == 0 ? random.Next(41, 300) : random.Next(1, 41), height = random.Next(1, 24);
            return format switch
            {
                ImageFormat.Adf => Adf(random, width, height),
                ImageFormat.Bmp => Bmp(random, width, height),
                ImageFormat.Farbfeld => Farbfeld(random, width, height),
                ImageFormat.Gif => Gif(random, width, height),
                ImageFormat.Jpeg => Jpeg(random, width, height),
                ImageFormat.Pcx => Pcx(random, width, height),
                ImageFormat.Pnm => Pnm(random, width, height),
                ImageFormat.Qoi => Qoi(random, width, height),
                ImageFormat.Tga => Tga(random, width, height),
                ImageFormat.Tiff => Tiff(random, width, height),
                ImageFormat.Xpm => Xpm(random, width, height),
                _ => Xbm(random, width, height)
            };
        }

        #region writers
        private static byte[] Adf(Random random, int width, int height)
        {
            byte[] rgba = Picture(random, width, height);
            for (int i = 0; i < rgba.Length; i += 4)
            {
                byte r = rgba[i], g = rgba[i + 1], b = rgba[i + 2];
                rgba[i + 3] = Math.Max(Math.Min(r, g), Math.Min(Math.Max(r, g), b));
            }
            MemoryStream file = new MemoryStream();
            ImageCodec.EncodeAdf(rgba, width, height, width * 4, file);
            return file.ToArray();
        }

        private static byte[] Jpeg(Random random, int width, int height)
        {
            byte[] rgba = Picture(random, width, height);
            MemoryStream file = new MemoryStream();
            PixelLayout layout = random.Next(4) == 0 ? PixelLayout.R8 : PixelLayout.RGBA8;
            int pitch = width * ImageCodec.BytesPerPixel(layout);
            if (random.Next(3) == 0) ImageCodec.EncodeLosslessJpeg(rgba, width, height, pitch, layout, file);
            else ImageCodec.EncodeJpeg(rgba, width, height, pitch, layout, file, new JpegSettings(random.Next(1, 101), (ChromaSubsampling)random.Next(3), random.Next(2) == 0));
            return file.ToArray();
        }

        private static byte[] Bmp(Random random, int width, int height)
        {
            int bits = Pick(random, 1, 4, 8, 16, 24, 32), headerSize = Pick(random, 12, 40, 56, 108, 124), compression = 0;
            if (headerSize > 12 && random.Next(2) == 0) compression = bits == 8 ? 1 : bits == 4 ? 2 : bits is 16 or 32 ? 3 : 0;
            bool topDown = headerSize > 12 && compression is 0 or 3 && random.Next(3) == 0;
            int colours = bits <= 8 ? 1 << bits : 0, stored = headerSize > 12 && colours > 0 && random.Next(3) == 0 ? random.Next(1, colours + 1) : colours;
            int masks = headerSize == 40 && compression == 3 ? 12 : 0, entry = headerSize == 12 ? 3 : 4;

            List<byte> file = new List<byte>(4096) { (byte)'B', (byte)'M' };
            Put(file, 0, 4);
            Put(file, 0, 4);
            Put(file, 14 + headerSize + masks + stored * entry, 4);
            Put(file, headerSize, 4);
            Put(file, width, headerSize == 12 ? 2 : 4);
            Put(file, topDown ? -height : height, headerSize == 12 ? 2 : 4);
            Put(file, 1, 2);
            Put(file, bits, 2);
            if (headerSize > 12)
            {
                Put(file, compression, 4);
                Put(file, 0, 12);
                Put(file, stored == colours ? 0 : stored, 4);
                Put(file, 0, 4);
                for (int c = 0; c < (headerSize > 40 ? 4 : masks / 4); c++)
                {
                    int shift = random.Next(bits), length = random.Next(1, Math.Min(bits - shift, 10) + 1);
                    Put(file, (int)(((1L << length) - 1) << shift), 4);
                }
                Put(file, 0, 14 + headerSize + masks - file.Count);
            }
            Noise(random, file, stored * entry);
            if (compression is 1 or 2) BmpRuns(random, file, height, compression == 1);
            else Noise(random, file, (width * bits + 31) / 32 * 4 * height);
            return file.ToArray();
        }

        // Runs, literals, skips and line ends in any order, some past the row's end.
        private static void BmpRuns(Random random, List<byte> file, int height, bool bytes)
        {
            for (int y = 0; y < height;)
            {
                int kind = random.Next(12);
                if (kind < 5)
                {
                    file.Add((byte)random.Next(1, 40));
                    file.Add((byte)random.Next(256));
                    continue;
                }
                file.Add(0);
                if (kind < 9)
                {
                    int count = random.Next(3, 40), size = bytes ? count : (count + 1) / 2;
                    file.Add((byte)count);
                    Noise(random, file, (size + 1) & ~1);
                }
                else if (kind == 9)
                {
                    file.Add(2);
                    file.Add((byte)random.Next(20));
                    file.Add(0);
                }
                else
                {
                    file.Add(0);
                    y++;
                }
            }
            Put(file, 0x0100, 2);
        }

        private static byte[] Farbfeld(Random random, int width, int height)
        {
            List<byte> file = new List<byte>(4096);
            file.AddRange("farbfeld"u8.ToArray());
            file.AddRange(new byte[] { 0, 0, (byte)(width >> 8), (byte)width, 0, 0, 0, (byte)height });
            Noise(random, file, width * height * 8);
            return file.ToArray();
        }

        private static byte[] Gif(Random random, int width, int height)
        {
            int left = random.Next(3) == 0 ? random.Next(5) : 0, top = random.Next(3) == 0 ? random.Next(5) : 0;
            int colourBits = random.Next(1, 9), codeBits = random.Next(4) == 0 ? random.Next(1, 12) : Math.Max(2, colourBits);
            List<byte> file = new List<byte>(4096);
            file.AddRange("GIF89a"u8);
            Put(file, width + random.Next(4), 2);
            Put(file, height + random.Next(4), 2);
            file.Add((byte)(0x80 | colourBits - 1));
            Put(file, 0, 2);
            Noise(random, file, 3 << colourBits);
            if (random.Next(2) == 0) file.AddRange(new byte[] { 0x21, 0xF9, 4, 1, 0, 0, (byte)random.Next(1 << colourBits), 0 });
            file.Add(0x2C);
            Put(file, left, 2);
            Put(file, top, 2);
            Put(file, width, 2);
            Put(file, height, 2);
            file.Add((byte)(random.Next(3) == 0 ? 0x40 : 0));
            file.Add((byte)codeBits);

            byte[] indices = new byte[width * height];
            int limit = Math.Min(256, 1 << Math.Min(codeBits, 8)), run = 0;
            for (int i = 0; i < indices.Length; i++)
            {
                if (run-- <= 0) run = random.Next(3) == 0 ? random.Next(60) : 0;
                indices[i] = i > 0 && run > 0 ? indices[i - 1] : (byte)random.Next(limit);
            }
            byte[] codes = GifCodes(indices, codeBits);
            for (int i = 0, size; i < codes.Length; i += size)
            {
                size = Math.Min(codes.Length - i, random.Next(1, 256));
                file.Add((byte)size);
                file.AddRange(codes.AsSpan(i, size));
            }
            Put(file, 0x3B00, 2);
            return file.ToArray();
        }

        private static byte[] GifCodes(byte[] indices, int codeBits)
        {
            Dictionary<int, int> table = new Dictionary<int, int>(4096);
            List<byte> output = new List<byte>(indices.Length + 16);
            int clear = 1 << codeBits, next = clear + 2, width = codeBits + 1, buffered = 0;
            ulong buffer = 0;
            void Emit(int code)
            {
                buffer |= (ulong)code << buffered;
                for (buffered += width; buffered >= 8; buffered -= 8, buffer >>= 8) output.Add((byte)buffer);
            }

            Emit(clear);
            int current = indices[0];
            for (int i = 1; i < indices.Length; i++)
            {
                int key = current << 8 | indices[i];
                if (table.TryGetValue(key, out int code))
                {
                    current = code;
                    continue;
                }
                Emit(current);
                current = indices[i];
                if (next == 4096) continue;
                if (next == 1 << width && width < 12) width++;
                table[key] = next++;
            }
            Emit(current);
            Emit(clear + 1);
            output.Add((byte)buffer);
            return output.ToArray();
        }

        // Every chunk kind in any order, the last run often past the last pixel, some files a few bytes short.
        private static byte[] Qoi(Random random, int width, int height)
        {
            List<byte> file = new List<byte>(4096);
            file.AddRange("qoif"u8);
            file.AddRange(new byte[] { 0, 0, (byte)(width >> 8), (byte)width, 0, 0, (byte)(height >> 8), (byte)height, (byte)random.Next(3, 5), (byte)random.Next(2) });
            int kinds = Pick(random, 6, 6, 5, 4, 3), longest = Pick(random, 2, 8, 62);
            for (int left = width * height; left > 0; left--)
            {
                switch (random.Next(kinds))
                {
                    case 0: file.Add((byte)random.Next(64)); break;
                    case 1: file.Add((byte)(0x40 | random.Next(64))); break;
                    case 2:
                        file.Add((byte)(0x80 | random.Next(64)));
                        Noise(random, file, 1);
                        break;
                    case 3:
                        int run = random.Next(longest);
                        file.Add((byte)(0xC0 | run));
                        left -= run;
                        break;
                    case 4:
                        file.Add(0xFE);
                        Noise(random, file, 3);
                        break;
                    default:
                        file.Add(0xFF);
                        Noise(random, file, 4);
                        break;
                }
            }
            if (random.Next(6) == 0) file.RemoveRange(file.Count - 1, 1);
            Put(file, 0, 7);
            file.Add(1);
            return file.ToArray();
        }

        private static byte[] Tga(Random random, int width, int height)
        {
            int kind = random.Next(1, 4), depth = kind == 1 ? 8 : kind == 3 ? Pick(random, 8, 16) : Pick(random, 15, 16, 24, 32), size = (depth + 7) / 8;
            int mapBits = Pick(random, 15, 16, 24, 32), mapFirst = random.Next(3) == 0 ? random.Next(20) : 0, mapLength = kind == 1 ? random.Next(1, 257) : 0;
            bool runs = random.Next(2) == 0;
            List<byte> file = new List<byte>(4096) { 0, (byte)(kind == 1 ? 1 : 0), (byte)(runs ? kind + 8 : kind) };
            Put(file, mapFirst, 2);
            Put(file, mapLength, 2);
            file.Add((byte)(kind == 1 ? mapBits : 0));
            Put(file, 0, 4);
            Put(file, width, 2);
            Put(file, height, 2);
            file.Add((byte)depth);
            file.Add((byte)(random.Next(4) << 4 | Pick(random, 0, 1, 8)));
            Noise(random, file, mapLength * ((mapBits + 7) / 8));
            for (int left = width * height; left > 0;)
            {
                int count = Math.Min(left, runs ? random.Next(1, 129) : left);
                bool run = runs && random.Next(2) == 0;
                if (runs) file.Add((byte)(count - 1 | (run ? 128 : 0)));
                Noise(random, file, run ? size : count * size);
                left -= count;
            }
            return file.ToArray();
        }

        private static byte[] Pcx(Random random, int width, int height)
        {
            int kind = random.Next(8), bits = Pick(random, 1, 2, 4, 8), planes = 1;
            if (kind < 5) (bits, planes) = kind switch { 0 => (1, 4), 1 => (1, 3), 2 => (8, 4), _ => (8, 3) };
            int lineBytes = ((width * bits + 7) / 8 + 1 & ~1) + (random.Next(4) == 0 ? 2 : 0);
            List<byte> file = new List<byte>(4096) { 10, 5, 1, (byte)bits };
            Put(file, 0, 4);
            Put(file, width - 1, 2);
            Put(file, height - 1, 2);
            Put(file, 0, 4);
            Noise(random, file, 48);
            file.Add(0);
            file.Add((byte)planes);
            Put(file, lineBytes, 2);
            Put(file, Pick(random, 1, 1, 2), 2);
            Put(file, 0, 128 - file.Count);
            for (int left = lineBytes * planes * height; left > 0;)
            {
                int value = random.Next(256), count = value >= 0xC0 || random.Next(3) == 0 ? random.Next(1, 64) : 0;
                if (count > 0) file.Add((byte)(0xC0 | count));
                file.Add((byte)value);
                left -= Math.Max(1, count);
            }
            if (random.Next(4) > 0) file.Add(12);
            Noise(random, file, 768);
            return file.ToArray();
        }

        private static byte[] Pnm(Random random, int width, int height)
        {
            int kind = random.Next(1, 7), samples = kind is 3 or 6 ? 3 : 1, max = kind is 1 or 4 ? 1 : Pick(random, 1, 7, 100, 255, 255, 1023, 65535);
            StringBuilder text = new StringBuilder(4096);
            text.Append('P').Append(kind).Append(random.Next(4) == 0 ? "\n# note\n" : "\n").Append(width).Append(' ').Append(height).Append('\n');
            if (kind is not (1 or 4)) text.Append(max).Append('\n');
            if (kind <= 3)
                for (int i = 0; i < width * height * samples; i++)
                {
                    text.Append(random.Next(max + 1));
                    if (kind > 1 || random.Next(3) == 0) text.Append(Pick(random, ' ', ' ', '\t', '\n'));
                }
            List<byte> file = new List<byte>(4096);
            file.AddRange(Encoding.ASCII.GetBytes(text.ToString()));
            if (kind == 4) Noise(random, file, (width + 7) / 8 * height);
            else if (kind > 4)
                for (int i = 0; i < width * height * samples; i++)
                {
                    int value = random.Next(max + 1);
                    if (max > 255) file.Add((byte)(value >> 8));
                    file.Add((byte)value);
                }
            return file.ToArray();
        }

        private static byte[] Xbm(Random random, int width, int height)
        {
            bool words = random.Next(3) == 0;
            string end = random.Next(4) == 0 ? "\r\n" : "\n";
            StringBuilder text = new StringBuilder(4096);
            text.Append("#define a_width ").Append(width).Append(end).Append("#define a_height ").Append(height).Append(end);
            text.Append(words ? "static short a_bits[] = {" : "static unsigned char a_bits[] = {").Append(end);
            int count = (width + (words ? 15 : 7)) / (words ? 16 : 8) * height;
            for (int i = 0; i < count; i++)
            {
                int value = random.Next(words ? 65536 : 256);
                if (random.Next(5) == 0) text.Append(value);
                else text.Append("0x").Append(value.ToString(random.Next(2) == 0 ? "x2" : "X"));
                text.Append(i == count - 1 ? "};" : i % 12 == 11 ? "," + end : ", ");
            }
            return Encoding.ASCII.GetBytes(text.ToString());
        }

        private static byte[] Xpm(Random random, int width, int height)
        {
            const string Symbols = " .XoO+@#$%&*=-;:>,<1234567890qwertyuipasdfghjklzxcvbnm";
            int size = random.Next(1, 9), colours = random.Next(3) == 0 ? random.Next(100, 900) : random.Next(1, 40);
            StringBuilder text = new StringBuilder(4096);
            text.Append("/* XPM */\nstatic char *a[] = {\n/* \"size\" */\n\"").Append(width).Append(' ').Append(height).Append('\t').Append(colours).Append("  ").Append(size);
            text.Append(random.Next(4) == 0 ? " 1 2\",\n" : "\",\n");

            string[] keys = new string[colours];
            for (int i = 0; i < colours; i++)
            {
                char[] key = new char[size];
                for (int k = 0; k < size; k++) key[k] = Symbols[random.Next(Symbols.Length)];
                keys[i] = i > 0 && random.Next(20) == 0 ? keys[random.Next(i)] : new string(key);
                text.Append('"').Append(keys[i]);
                for (int left = random.Next(3) == 0 ? random.Next(2, 5) : 1; left > 0; left--)
                {
                    string kind = left == 1 ? "c" : Pick(random, "c", "g", "g4", "m", "s");
                    text.Append(Pick(random, " ", " ", "\t", "  ")).Append(kind).Append(random.Next(3000) == 0 ? '\t' : ' ');
                    if (kind == "s" || random.Next(3000) == 0) text.Append("dark red");
                    else if (random.Next(20) == 0) text.Append(Pick(random, "None", "none"));
                    else
                    {
                        text.Append('#');
                        int digits = random.Next(3000) == 0 ? 7 : random.Next(2) == 0 ? 6 : random.Next(1, 5) * 3;
                        for (int d = 0; d < digits; d++) text.Append("0123456789abcdefABCDEF"[random.Next(22)]);
                    }
                }
                text.Append(random.Next(20) == 0 ? " \",\n" : "\",\n");
            }

            for (int y = 0; y < height; y++)
            {
                if (random.Next(10) == 0) text.Append("/* row \" */");
                text.Append('"');
                string key = keys[0];
                for (int x = random.Next(400) == 0 ? 1 : 0; x < width; x++)
                {
                    if (random.Next(3) != 0) key = random.Next(50) == 0 ? new string('~', size) : keys[random.Next(colours)];
                    text.Append(key);
                }
                text.Append(random.Next(10) == 0 ? "ab\",\n" : "\",\n");
            }
            return Encoding.ASCII.GetBytes(text.Append("};\n").ToString());
        }

        private static byte[] Tiff(Random random, int width, int height)
        {
            int photometric = random.Next(4), samples = photometric == 2 ? random.Next(3, 5) : 1, bits = photometric == 2 ? Pick(random, 8, 16) : Pick(random, 1, 2, 4, 8, photometric == 3 ? 8 : 16);
            int rowBytes = (width * samples * bits + 7) / 8, colours = photometric == 3 ? 3 << bits : 0;
            bool packed = random.Next(2) == 0, predict = !packed && bits >= 8 && photometric != 3 && random.Next(2) == 0;
            List<byte> pixels = new List<byte>(4096);
            for (int left = rowBytes * height; left > 0;)
            {
                int count = Math.Min(left, packed ? random.Next(1, 129) : left);
                bool run = packed && count > 1 && random.Next(2) == 0;
                if (packed) pixels.Add((byte)(run ? 257 - count : count - 1));
                Noise(random, pixels, run ? 1 : count);
                left -= count;
            }

            const int Entries = 11;
            int bitsAt = 8 + 2 + Entries * 12 + 4, mapAt = bitsAt + 8, pixelsAt = mapAt + colours * 2;
            List<byte> file = new List<byte>(4096) { (byte)'I', (byte)'I', 42, 0, 8, 0, 0, 0 };
            Put(file, Entries, 2);
            void Entry(int tag, int type, int count, int value)
            {
                Put(file, tag, 2);
                Put(file, type, 2);
                Put(file, count, 4);
                Put(file, value, 4);
            }
            Entry(256, 4, 1, width);
            Entry(257, 4, 1, height);
            Entry(258, 3, samples, samples == 1 ? bits : bitsAt);
            Entry(259, 3, 1, packed ? 32773 : 1);
            Entry(262, 3, 1, photometric);
            Entry(273, 4, 1, pixelsAt);
            Entry(277, 3, 1, samples);
            Entry(279, 4, 1, pixels.Count);
            Entry(317, 3, 1, predict ? 2 : 1);
            Entry(photometric == 3 ? 320 : 65000, 3, Math.Max(1, colours), photometric == 3 ? mapAt : 0);
            Entry(65001, 3, 1, 0);
            Put(file, 0, 4);
            for (int s = 0; s < 4; s++) Put(file, bits, 2);
            Noise(random, file, colours * 2);
            file.AddRange(pixels);
            return file.ToArray();
        }
        #endregion

        #region bytes
        // Little-endian value, padded with zeros past four bytes.
        private static void Put(List<byte> file, int value, int bytes)
        {
            for (int i = 0; i < bytes; i++) file.Add(i < 4 ? (byte)(value >> 8 * i) : (byte)0);
        }

        private static void Noise(Random random, List<byte> file, int count)
        {
            for (int i = 0; i < count; i++) file.Add((byte)random.Next(256));
        }

        private static T Pick<T>(Random random, params T[] values) => values[random.Next(values.Length)];

        // Opaque RGBA: noise, one colour, or a slope.
        private static byte[] Picture(Random random, int width, int height)
        {
            byte[] rgba = new byte[width * height * 4];
            int kind = random.Next(3), flat = random.Next(256);
            for (int i = 0; i < rgba.Length; i++)
            {
                int pixel = i / 4, slope = pixel % width * 3 + pixel / width * 5 + i % 4 * 20;
                rgba[i] = i % 4 == 3 ? (byte)255 : (byte)(kind == 0 ? random.Next(256) : kind == 1 ? flat : slope);
            }
            return rgba;
        }
        #endregion
    }
}
