using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

namespace ArctisAurora.Core.Search
{
    // Where one segment's parts are in the index file, counted in opened bytes from its first page.
    [StructLayout(LayoutKind.Sequential, Pack = 8)]
    internal struct SegmentRow
    {
        public int firstPage;
        public int pageCount;
        public int fileCount;
        public int blockCount;
        public int sequenceCount;
        public int reserved;
        public long pathsAt;
        public long blocksAt;
        public long textAt;
        public long sequencesAt;
        public long postingsAt;
    }

    // A file as it was read; one with a size below zero is gone.
    [StructLayout(LayoutKind.Sequential, Pack = 8)]
    internal struct FileRow
    {
        public long size;
        public long ticks;
        public int firstBlock;
        public int blockCount;
        public int pathStart;
        public int pathLength;
    }

    // One piece of a file's text.
    [StructLayout(LayoutKind.Sequential, Pack = 8)]
    internal struct BlockRow
    {
        public long place;
        public int file;
        public int group;
        public int textStart;
        public int textLength;
        public FindPart part;
        public int reserved;
    }

    // Three folded characters and the list of blocks holding them.
    [StructLayout(LayoutKind.Sequential, Pack = 8)]
    internal struct SequenceRow
    {
        public ulong characters;
        public long at;
        public int count;
        public int length;
    }

    // A part of an index, never changed once written.
    internal sealed class IndexSegment
    {
        internal readonly IndexFile file;
        internal readonly SegmentRow row;

        // by file: whether this is still the newest reading of it
        internal readonly bool[] isLive;
        internal int liveBlocks;

        private readonly long start;

        internal long textBytes => row.sequencesAt - row.textAt;

        internal IndexSegment(IndexFile file, in SegmentRow row)
        {
            this.file = file;
            this.row = row;
            isLive = new bool[row.fileCount];
            start = (long)row.firstPage * IndexFile.pageSize;
        }

        #region ---- rows ----
        internal FileRow File(int index) => file.Read<FileRow>(start + (long)index * Unsafe.SizeOf<FileRow>());

        internal BlockRow Block(int index) => file.Read<BlockRow>(start + row.blocksAt + (long)index * Unsafe.SizeOf<BlockRow>());

        internal string PathOf(in FileRow of) => Text(row.pathsAt + of.pathStart, of.pathLength);

        internal string TextOf(in BlockRow of) => Text(row.textAt + of.textStart, of.textLength);

        private string Text(long at, int length)
        {
            if (length == 0) return "";

            byte[] bytes = System.Buffers.ArrayPool<byte>.Shared.Rent(length);
            try
            {
                file.Read(start + at, bytes.AsSpan(0, length));
                return Encoding.UTF8.GetString(bytes, 0, length);
            }
            finally
            {
                System.Buffers.ArrayPool<byte>.Shared.Return(bytes);
            }
        }
        #endregion

        #region ---- finding ----
        // The blocks holding every sequence, in order, put in blocks; how many there are.
        internal int Holding(ReadOnlySpan<ulong> sequences, ref int[] blocks)
        {
            SequenceRow[] rows = new SequenceRow[sequences.Length];
            for (int i = 0; i < rows.Length; i++)
                if (!Find(sequences[i], out rows[i])) return 0;
            rows.AsSpan().Sort(static (a, b) => a.count.CompareTo(b.count));

            if (blocks.Length < rows[0].count) blocks = new int[rows[0].count];
            int count = rows[0].count;
            byte[] list = Array.Empty<byte>();
            for (int i = 0; i < rows.Length && count > 0; i++)
            {
                if (list.Length < rows[i].length) list = new byte[rows[i].length];
                file.Read(start + row.postingsAt + rows[i].at, list.AsSpan(0, rows[i].length));
                count = i == 0 ? Unpack(list, blocks, count) : Keep(list, rows[i].count, blocks, count);
            }
            return count;
        }

        private bool Find(ulong characters, out SequenceRow found)
        {
            int low = 0;
            int high = row.sequenceCount - 1;
            while (low <= high)
            {
                int mid = (low + high) / 2;
                found = file.Read<SequenceRow>(start + row.sequencesAt + (long)mid * Unsafe.SizeOf<SequenceRow>());
                if (found.characters == characters) return true;

                if (found.characters < characters) low = mid + 1;
                else high = mid - 1;
            }
            found = default;
            return false;
        }

        private static int Unpack(byte[] list, int[] blocks, int count)
        {
            int at = 0;
            int block = -1;
            for (int i = 0; i < count; i++) blocks[i] = block += Next(list, ref at);
            return count;
        }

        // Keeps the blocks that are in the list too.
        private static int Keep(byte[] list, int listed, int[] blocks, int count)
        {
            int kept = 0;
            int at = 0;
            int block = -1;
            int read = 0;
            for (int i = 0; i < count; i++)
            {
                while (block < blocks[i] && read < listed)
                {
                    block += Next(list, ref at);
                    read++;
                }
                if (block == blocks[i]) blocks[kept++] = block;
                else if (block < blocks[i]) break;
            }
            return kept;
        }

        private static int Next(byte[] list, ref int at)
        {
            int value = 0;
            int shift = 0;
            byte b;
            do
            {
                b = list[at++];
                value |= (b & 0x7F) << shift;
                shift += 7;
            }
            while (b >= 0x80);
            return value;
        }
        #endregion

        internal static ulong Pack(char a, char b, char c) => (ulong)a << 32 | (ulong)b << 16 | c;
    }

    // Gathers files into one segment, then writes it.
    internal sealed class IndexBuilder
    {
        // a run of a posting list: where the next one is, then bytes
        private const int runSize = 32;
        private const int runBytes = runSize - 4;

        private struct Posting
        {
            public ulong characters;
            public int count;
            public int length;
            public int last;
            public int firstRun;
            public int run;
        }

        private readonly List<FileRow> files = new List<FileRow>(256);
        private readonly List<BlockRow> blocks = new List<BlockRow>(1024);
        private byte[] paths = new byte[16 * 1024];
        private int pathBytes;
        private byte[] text = new byte[256 * 1024];
        internal int textBytes { get; private set; }

        private readonly Dictionary<ulong, int> postingOf = new Dictionary<ulong, int>(16 * 1024);
        private Posting[] postings = new Posting[16 * 1024];
        private int postingCount;
        private byte[] runs = new byte[1024 * 1024];
        private int runCount;

        internal int fileCount => files.Count;

        #region ---- gathering ----
        internal void Add(string path, long size, long ticks, ReadOnlySpan<FindPiece> pieces)
        {
            int firstBlock = blocks.Count;
            for (int i = 0; i < pieces.Length; i++)
                if (pieces[i].text.Length > 0) Add(in pieces[i]);

            int pathStart = pathBytes;
            files.Add(new FileRow
            {
                size = size, ticks = ticks, firstBlock = firstBlock, blockCount = blocks.Count - firstBlock,
                pathStart = pathStart, pathLength = Put(path, ref paths, ref pathBytes)
            });
        }

        // A file that is no longer there.
        internal void AddGone(string path) => Add(path, -1, 0, default);

        private void Add(in FindPiece piece)
        {
            int block = blocks.Count;
            int textStart = textBytes;
            int end = textBytes;
            int length = Put(piece.text, ref text, ref end);
            textBytes = end;
            blocks.Add(new BlockRow { place = piece.place, file = files.Count, group = piece.group, textStart = textStart, textLength = length, part = piece.part });

            string folded = TextFolder.Fold(piece.text);
            for (int i = 2; i < folded.Length; i++) Post(IndexSegment.Pack(folded[i - 2], folded[i - 1], folded[i]), block);
        }

        private static int Put(string value, ref byte[] bytes, ref int count)
        {
            int most = Encoding.UTF8.GetMaxByteCount(value.Length);
            if (bytes.Length - count < most) Array.Resize(ref bytes, Math.Max(bytes.Length * 2, count + most));
            int length = Encoding.UTF8.GetBytes(value, bytes.AsSpan(count));
            count += length;
            return length;
        }

        private void Post(ulong characters, int block)
        {
            ref int index = ref CollectionsMarshal.GetValueRefOrAddDefault(postingOf, characters, out bool isKnown);
            if (!isKnown)
            {
                if (postingCount == postings.Length) Array.Resize(ref postings, postings.Length * 2);
                index = postingCount++;
                int first = NewRun();
                postings[index] = new Posting { characters = characters, last = -1, firstRun = first, run = first };
            }

            ref Posting posting = ref postings[index];
            if (posting.last == block) return;

            uint step = (uint)(block - posting.last);
            posting.last = block;
            posting.count++;
            for (; step >= 0x80; step >>= 7) Put(ref posting, (byte)(step | 0x80));
            Put(ref posting, (byte)step);
        }

        private void Put(ref Posting posting, byte value)
        {
            int at = posting.length % runBytes;
            if (at == 0 && posting.length > 0)
            {
                int next = NewRun();
                BitConverter.TryWriteBytes(runs.AsSpan(posting.run * runSize, 4), next);
                posting.run = next;
            }
            runs[posting.run * runSize + 4 + at] = value;
            posting.length++;
        }

        private int NewRun()
        {
            if ((runCount + 1) * runSize > runs.Length) Array.Resize(ref runs, runs.Length * 2);
            return runCount++;
        }
        #endregion

        #region ---- writing ----
        // Writes what was gathered as new pages of the file, and starts over.
        internal SegmentRow Write(IndexFile file)
        {
            Posting[] sorted = postings;
            sorted.AsSpan(0, postingCount).Sort(static (a, b) => a.characters.CompareTo(b.characters));

            PageWriter writer = new PageWriter(file);
            SegmentRow row = new SegmentRow { fileCount = files.Count, blockCount = blocks.Count, sequenceCount = postingCount };
            writer.Write(MemoryMarshal.AsBytes(CollectionsMarshal.AsSpan(files)));
            row.pathsAt = writer.length;
            writer.Write(paths.AsSpan(0, pathBytes));
            writer.Align();
            row.blocksAt = writer.length;
            writer.Write(MemoryMarshal.AsBytes(CollectionsMarshal.AsSpan(blocks)));
            row.textAt = writer.length;
            writer.Write(text.AsSpan(0, textBytes));
            writer.Align();
            row.sequencesAt = writer.length;
            long at = 0;
            for (int i = 0; i < postingCount; i++)
            {
                SequenceRow sequence = new SequenceRow { characters = sorted[i].characters, at = at, count = sorted[i].count, length = sorted[i].length };
                writer.Write(MemoryMarshal.AsBytes(new ReadOnlySpan<SequenceRow>(in sequence)));
                at += sorted[i].length;
            }
            row.postingsAt = writer.length;
            for (int i = 0; i < postingCount; i++)
            {
                int run = sorted[i].firstRun;
                for (int left = sorted[i].length; left > 0; left -= runBytes)
                {
                    writer.Write(runs.AsSpan(run * runSize + 4, Math.Min(left, runBytes)));
                    run = BitConverter.ToInt32(runs, run * runSize);
                }
            }
            (row.firstPage, row.pageCount) = writer.Finish();
            Clear();
            return row;
        }

        internal void Clear()
        {
            files.Clear();
            blocks.Clear();
            postingOf.Clear();
            pathBytes = 0;
            textBytes = 0;
            postingCount = 0;
            runCount = 0;
        }

        // Fills pages one after another.
        private sealed class PageWriter
        {
            private readonly IndexFile file;
            private readonly byte[] page = new byte[IndexFile.pageSize];
            private int used;
            private int first = -1;
            private int count;

            internal long length => (long)count * IndexFile.pageSize + used;

            internal PageWriter(IndexFile file) => this.file = file;

            internal void Write(ReadOnlySpan<byte> bytes)
            {
                while (bytes.Length > 0)
                {
                    int taken = Math.Min(bytes.Length, page.Length - used);
                    bytes[..taken].CopyTo(page.AsSpan(used));
                    used += taken;
                    bytes = bytes[taken..];
                    if (used == page.Length) Next();
                }
            }

            // Rows start where eight divides.
            internal void Align()
            {
                Span<byte> zeros = stackalloc byte[8];
                zeros.Clear();
                Write(zeros[..(int)((8 - length % 8) % 8)]);
            }

            private void Next()
            {
                int at = file.Append(page);
                if (first < 0) first = at;
                count++;
                used = 0;
                Array.Clear(page);
            }

            internal (int first, int count) Finish()
            {
                if (used > 0 || count == 0) Next();
                return (first, count);
            }
        }
        #endregion
    }
}
