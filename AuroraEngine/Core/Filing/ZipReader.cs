using Arctis.Imaging;
using System.Buffers.Binary;
using System.Text;

namespace ArctisAurora.Core.Filing
{
    // A ZIP archive held in memory, its entries found through the central directory.
    public sealed class ZipReader
    {
        private const uint EndSignature = 0x06054B50;
        private const uint DirectorySignature = 0x02014B50;
        private const uint LocalSignature = 0x04034B50;
        private const int EndLength = 22;
        private const int DirectoryLength = 46;
        private const int LocalLength = 30;
        private const int MostComment = 65535;

        // no deflate stream grows past this many times its length
        private const int MostGrowth = 1032;

        // the most one entry may unpack to
        private const int MostUnpacked = 512 << 20;

        private readonly record struct Entry(int header, int packed, int length, uint crc, ushort method, bool isEncrypted);

        private readonly byte[] file;
        private readonly Dictionary<string, Entry> entries;

        public ZipReader(byte[] file)
        {
            this.file = file;
            int end = WhereEnds(file);
            int count = Short(end + 10);
            int at = Offset(Long(end + 16));
            entries = new Dictionary<string, Entry>(count, StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < count; i++)
            {
                if (at > file.Length - DirectoryLength || Long(at) != DirectorySignature) throw Damaged();

                int nameLength = Short(at + 28);
                int next = at + DirectoryLength + nameLength + Short(at + 30) + Short(at + 32);
                if (next > file.Length) throw Damaged();

                string name = Encoding.UTF8.GetString(file, at + DirectoryLength, nameLength).Replace('\\', '/');
                entries[name] = new Entry(Offset(Long(at + 42)), Offset(Long(at + 20)), Offset(Long(at + 24)), Long(at + 16),
                    Short(at + 10), (Short(at + 8) & 1) != 0);
                at = next;
            }
        }

        public bool Has(string name) => entries.ContainsKey(name);

        // An entry's bytes, unpacked and checked; false when the archive has none of that name.
        public bool TryRead(string name, out byte[] data)
        {
            data = Array.Empty<byte>();
            if (!entries.TryGetValue(name, out Entry entry)) return false;
            if (entry.isEncrypted) throw new InvalidDataException("The archive is encrypted.");
            if (entry.header > file.Length - LocalLength || Long(entry.header) != LocalSignature) throw Damaged();

            int start = entry.header + LocalLength + Short(entry.header + 26) + Short(entry.header + 28);
            if (start > file.Length || entry.packed > file.Length - start) throw Damaged();

            ReadOnlySpan<byte> packed = file.AsSpan(start, entry.packed);
            if (entry.method == 0) data = packed.ToArray();
            else if (entry.method == 8)
            {
                if (entry.length > (long)entry.packed * MostGrowth) throw Damaged();
                if (entry.length > MostUnpacked) throw TooLarge();
                data = new byte[entry.length];
                try
                {
                    if (data.Length > 0) Inflater.InflateRaw(packed, data);
                }
                catch (ImageFormatException)
                {
                    throw Damaged();
                }
            }
            else throw new InvalidDataException("The archive is packed in a way that cannot be read.");

            if (data.Length != entry.length || Crc32.Update(0, data) != entry.crc) throw Damaged();
            return true;
        }

        // The end record, before a comment of any length.
        private static int WhereEnds(byte[] file)
        {
            int last = Math.Max(0, file.Length - EndLength - MostComment);
            for (int at = file.Length - EndLength; at >= last; at--)
                if (BinaryPrimitives.ReadUInt32LittleEndian(file.AsSpan(at)) == EndSignature) return at;
            throw Damaged();
        }

        // ZIP64's marker and anything past 2 GB does not fit in memory as one array.
        private static int Offset(uint value) => value <= int.MaxValue ? (int)value : throw TooLarge();

        private ushort Short(int at) => BinaryPrimitives.ReadUInt16LittleEndian(file.AsSpan(at));

        private uint Long(int at) => BinaryPrimitives.ReadUInt32LittleEndian(file.AsSpan(at));

        private static InvalidDataException TooLarge() => new InvalidDataException("The file is too large.");

        private static InvalidDataException Damaged() => new InvalidDataException("The file is damaged.");
    }
}
