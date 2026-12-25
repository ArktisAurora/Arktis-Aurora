using System.Buffers.Binary;
using System.IO.MemoryMappedFiles;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace ArctisAurora.Core.Search
{
    // Pages only ever added, each sealed on its own; mapped into memory and opened one by one as they are read.
    // On disk: magic | version | id, then per page nonce | sealed bytes | tag. With no path the pages are held as they are.
    internal sealed unsafe class IndexFile : IDisposable
    {
        internal const int pageSize = 64 * 1024;

        // sizes on disk
        private const int nonceSize = 12;
        private const int tagSize = 16;
        private const int sealedSize = nonceSize + pageSize + tagSize;
        private const int headerSize = 64;
        private const int idSize = 16;

        private const ulong magic = 0x5844_4E49_4B52_4100;
        private const int version = 1;

        // opened pages kept, 16 MB
        private const int slotCount = 256;

        internal readonly string? path;
        internal readonly Guid id;

        // pages a reader may ask for, and those written after them
        internal int pageCount { get; private set; }
        private int written;

        private readonly FileStream? file;
        private readonly AesGcm? reading;
        private readonly AesGcm? writing;
        private readonly byte[] outgoing = Array.Empty<byte>();
        private readonly List<byte[]>? held;
        private MemoryMappedFile? map;
        private MemoryMappedViewAccessor? view;
        private byte* start;
        private bool isDisposed;

        // opened pages by slot, the slot of each page, and the hand that looks for one to give up
        private readonly object gate = new object();
        private readonly byte[]?[] slots = new byte[]?[slotCount];
        private readonly int[] pageInSlot = new int[slotCount];
        private readonly bool[] isRecent = new bool[slotCount];
        private readonly Dictionary<int, int> slotOf = new Dictionary<int, int>(slotCount);
        private int hand;

        // Pages in memory only.
        internal IndexFile() => held = new List<byte[]>();

        private IndexFile(string path, FileStream file, Guid id, byte[] key)
        {
            this.path = path;
            this.file = file;
            this.id = id;
            reading = new AesGcm(key, tagSize);
            writing = new AesGcm(key, tagSize);
            outgoing = new byte[sealedSize];
            written = pageCount = (int)((file.Length - headerSize) / sealedSize);
            Map();
        }

        #region ---- opening ----
        internal static IndexFile Create(string path, Guid id, byte[] key)
        {
            FileStream file = new FileStream(path, FileMode.Create, FileAccess.ReadWrite, FileShare.Read | FileShare.Delete, 1);
            Span<byte> header = stackalloc byte[headerSize];
            header.Clear();
            BinaryPrimitives.WriteUInt64LittleEndian(header, magic);
            BinaryPrimitives.WriteInt32LittleEndian(header[8..], version);
            id.TryWriteBytes(header.Slice(12, idSize));
            file.Write(header);
            return new IndexFile(path, file, id, key);
        }

        // The id an index file goes by; null when the file is no index this version reads.
        internal static Guid? IdOf(string path)
        {
            using FileStream file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            Span<byte> header = stackalloc byte[headerSize];
            if (file.ReadAtLeast(header, headerSize, false) < headerSize) return null;
            if (BinaryPrimitives.ReadUInt64LittleEndian(header) != magic || BinaryPrimitives.ReadInt32LittleEndian(header[8..]) != version) return null;
            return new Guid(header.Slice(12, idSize));
        }

        internal static IndexFile Open(string path, Guid id, byte[] key) =>
            new IndexFile(path, new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read | FileShare.Delete, 1), id, key);

        private void Map()
        {
            Unmap();
            if (pageCount == 0) return;

            map = MemoryMappedFile.CreateFromFile(file!, null, 0, MemoryMappedFileAccess.Read, HandleInheritability.None, true);
            view = map.CreateViewAccessor(0, headerSize + (long)pageCount * sealedSize, MemoryMappedFileAccess.Read);
            view.SafeMemoryMappedViewHandle.AcquirePointer(ref start);
        }

        private void Unmap()
        {
            if (view != null)
            {
                view.SafeMemoryMappedViewHandle.ReleasePointer();
                view.Dispose();
            }
            map?.Dispose();
            view = null;
            map = null;
            start = null;
        }

        public void Dispose()
        {
            lock (gate)
            {
                if (isDisposed) return;

                isDisposed = true;
                Unmap();
                file?.Dispose();
                reading?.Dispose();
                writing?.Dispose();
            }
        }
        #endregion

        #region ---- writing ----
        // Adds a page no reader sees until the next Commit, and says which it is.
        internal int Append(ReadOnlySpan<byte> page)
        {
            if (held != null)
            {
                lock (gate) held.Add(page.ToArray());
                return written++;
            }

            Span<byte> nonce = outgoing.AsSpan(0, nonceSize);
            RandomNumberGenerator.Fill(nonce);
            Span<byte> name = stackalloc byte[idSize + 4];
            NameOf(written, name);
            writing!.Encrypt(nonce, page, outgoing.AsSpan(nonceSize, pageSize), outgoing.AsSpan(nonceSize + pageSize, tagSize), name);
            file!.Position = headerSize + (long)written * sealedSize;
            file.Write(outgoing);
            return written++;
        }

        // Has the pages written so far reach the disk.
        internal void Flush() => file?.Flush(true);

        // Shows readers the pages written so far.
        internal void Commit()
        {
            Flush();
            lock (gate)
            {
                pageCount = written;
                if (held == null) Map();
            }
        }

        // Drops the pages after the first few; what is written next takes their place.
        internal void CutTo(int pages)
        {
            lock (gate)
            {
                Unmap();
                file?.SetLength(headerSize + (long)pages * sealedSize);
                written = pageCount = pages;
                if (held == null) Map();
                slotOf.Clear();
                Array.Clear(slots);
            }
        }

        // What a page's seal also covers, so no page can stand in for another.
        private void NameOf(int page, Span<byte> name)
        {
            id.TryWriteBytes(name);
            BinaryPrimitives.WriteInt32LittleEndian(name[idSize..], page);
        }
        #endregion

        #region ---- reading ----
        internal T Read<T>(long at) where T : unmanaged
        {
            Unsafe.SkipInit(out T value);
            Read(at, MemoryMarshal.AsBytes(new Span<T>(ref value)));
            return value;
        }

        // Copies opened bytes out, from any thread. Throws once the file is closed or when a page fails its seal.
        internal void Read(long at, Span<byte> into)
        {
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(isDisposed, this);
                while (into.Length > 0)
                {
                    int from = (int)(at % pageSize);
                    int count = Math.Min(into.Length, pageSize - from);
                    Opened((int)(at / pageSize)).AsSpan(from, count).CopyTo(into);
                    into = into[count..];
                    at += count;
                }
            }
        }

        private byte[] Opened(int page)
        {
            if (page < 0 || page >= pageCount) throw new InvalidDataException($"The index has no page {page}.");
            if (held != null) return held[page];

            if (slotOf.TryGetValue(page, out int known))
            {
                isRecent[known] = true;
                return slots[known]!;
            }

            while (isRecent[hand])
            {
                isRecent[hand] = false;
                hand = (hand + 1) % slotCount;
            }
            int slot = hand;
            hand = (hand + 1) % slotCount;
            if (slots[slot] == null) slots[slot] = new byte[pageSize];
            else slotOf.Remove(pageInSlot[slot]);

            byte* at = start + headerSize + (long)page * sealedSize;
            Span<byte> name = stackalloc byte[idSize + 4];
            NameOf(page, name);
            try
            {
                reading!.Decrypt(new ReadOnlySpan<byte>(at, nonceSize), new ReadOnlySpan<byte>(at + nonceSize, pageSize),
                    new ReadOnlySpan<byte>(at + nonceSize + pageSize, tagSize), slots[slot], name);
            }
            catch (CryptographicException)
            {
                slots[slot] = null;
                throw new InvalidDataException($"Page {page} of the index fails its seal.");
            }
            pageInSlot[slot] = page;
            slotOf[page] = slot;
            isRecent[slot] = true;
            return slots[slot]!;
        }
        #endregion
    }
}
