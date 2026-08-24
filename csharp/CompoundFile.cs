using System;
using System.IO;

namespace HistoryGone
{
    /// <summary>
    /// Minimal reader for the OLE compound files Windows uses for jump lists.
    ///
    /// We only ever need one small named stream ("DestList") out of a small
    /// file, so the whole file is read into memory and walked there. That also
    /// sidesteps the sharing mode StgOpenStorage would demand, which fails
    /// while Explorer holds the jump list open.
    /// </summary>
    internal sealed class CompoundFile : IDisposable
    {
        private const uint EndOfChain = 0xFFFFFFFE;
        private const int DirEntrySize = 128;
        private const int MaxChainSectors = 1 << 20; // guards against corrupt loops

        private static readonly byte[] Signature =
            { 0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1 };

        private readonly byte[] _data;
        private readonly int _sectorSize;
        private readonly int _miniSectorSize;
        private readonly uint _miniCutoff;
        private readonly uint[] _fat;
        private readonly uint[] _miniFat;
        private readonly byte[] _miniStream;
        private readonly System.Collections.Generic.Dictionary<string, DirEntry> _entries;

        private struct DirEntry
        {
            public byte ObjectType;
            public uint StartSector;
            public long Size;
        }

        private CompoundFile(byte[] data)
        {
            _data = data;

            for (int i = 0; i < Signature.Length; i++)
            {
                if (_data[i] != Signature[i])
                    throw new InvalidDataException("not a compound file");
            }

            _sectorSize = 1 << BitConverter.ToUInt16(_data, 0x1E);
            _miniSectorSize = 1 << BitConverter.ToUInt16(_data, 0x20);
            _miniCutoff = BitConverter.ToUInt32(_data, 0x38);
            if (_sectorSize < 128 || _miniSectorSize < 8)
                throw new InvalidDataException("implausible sector size");

            _fat = ReadFat();
            _entries = new System.Collections.Generic.Dictionary<string, DirEntry>(
                StringComparer.OrdinalIgnoreCase);
            DirEntry root = ReadDirectory();

            uint firstMiniFat = BitConverter.ToUInt32(_data, 0x3C);
            _miniFat = ToSectorArray(ReadFatChain(firstMiniFat, -1));
            _miniStream = root.Size > 0
                ? ReadFatChain(root.StartSector, root.Size)
                : new byte[0];
        }

        /// <summary>Opens a compound file, or returns null if it isn't one / can't be read.</summary>
        public static CompoundFile TryOpen(string path)
        {
            try
            {
                byte[] data;
                // Share everything: Explorer usually has these files open.
                using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                                                   FileShare.ReadWrite | FileShare.Delete))
                {
                    if (stream.Length < 512 || stream.Length > int.MaxValue)
                        return null;
                    data = new byte[stream.Length];
                    int read = 0;
                    while (read < data.Length)
                    {
                        int n = stream.Read(data, read, data.Length - read);
                        if (n <= 0) return null;
                        read += n;
                    }
                }
                return new CompoundFile(data);
            }
            catch (Exception)
            {
                return null;
            }
        }

        /// <summary>Number of streams and storages in the file, root aside.</summary>
        public int EntryCount { get { return _entries.Count; } }

        public bool HasStream(string name)
        {
            DirEntry entry;
            return _entries.TryGetValue(name, out entry) && entry.ObjectType == 2;
        }

        /// <summary>Contents of a named stream, or null if it isn't there.</summary>
        public byte[] ReadStream(string name)
        {
            DirEntry entry;
            if (!_entries.TryGetValue(name, out entry) || entry.ObjectType != 2)
                return null;
            if (entry.Size == 0)
                return new byte[0];
            return entry.Size < _miniCutoff
                ? ReadMiniChain(entry.StartSector, entry.Size)
                : ReadFatChain(entry.StartSector, entry.Size);
        }

        // -- internals -------------------------------------------------------

        /// <summary>
        /// Where a sector starts, and how many of its bytes the file holds.
        ///
        /// Sectors are meant to be whole, but Windows writes jump lists that
        /// stop where the last stream stops instead of padding out to the
        /// sector boundary: a 15362-byte DestList leaves 2 bytes of a 512-byte
        /// sector and the file ends right there. So a short *final* sector is
        /// normal. A sector starting past the end is not, and still throws.
        /// </summary>
        private int SectorSpan(uint sector, out int offset)
        {
            // The 512-byte header is padded out to a full sector, so sector N
            // always begins at (N + 1) * sectorSize.
            long at = ((long)sector + 1) * _sectorSize;
            if (at < 0 || at >= _data.Length)
                throw new InvalidDataException("sector past end of file");
            offset = (int)at;
            long available = _data.Length - at;
            return available < _sectorSize ? (int)available : _sectorSize;
        }

        /// <summary>Start of a sector that has to be complete - the FAT's own.</summary>
        private int SectorOffset(uint sector)
        {
            int offset;
            if (SectorSpan(sector, out offset) < _sectorSize)
                throw new InvalidDataException("truncated sector");
            return offset;
        }

        private uint[] ReadFat()
        {
            uint numFatSectors = BitConverter.ToUInt32(_data, 0x2C);
            uint numDifatSectors = BitConverter.ToUInt32(_data, 0x48);
            uint nextDifat = BitConverter.ToUInt32(_data, 0x44);

            var fatSectors = new System.Collections.Generic.List<uint>();
            for (int i = 0; i < 109 && fatSectors.Count < numFatSectors; i++)
            {
                uint sector = BitConverter.ToUInt32(_data, 0x4C + i * 4);
                if (sector >= EndOfChain) break;
                fatSectors.Add(sector);
            }

            int perDifat = _sectorSize / 4 - 1;
            for (uint i = 0; i < numDifatSectors && nextDifat < EndOfChain; i++)
            {
                int at = SectorOffset(nextDifat);
                for (int j = 0; j < perDifat && fatSectors.Count < numFatSectors; j++)
                {
                    uint sector = BitConverter.ToUInt32(_data, at + j * 4);
                    if (sector >= EndOfChain) break;
                    fatSectors.Add(sector);
                }
                nextDifat = BitConverter.ToUInt32(_data, at + perDifat * 4);
            }

            var fat = new uint[fatSectors.Count * (_sectorSize / 4)];
            int index = 0;
            foreach (uint sector in fatSectors)
            {
                int at = SectorOffset(sector);
                for (int j = 0; j < _sectorSize / 4; j++)
                    fat[index++] = BitConverter.ToUInt32(_data, at + j * 4);
            }
            return fat;
        }

        private static uint[] ToSectorArray(byte[] bytes)
        {
            var result = new uint[bytes.Length / 4];
            for (int i = 0; i < result.Length; i++)
                result[i] = BitConverter.ToUInt32(bytes, i * 4);
            return result;
        }

        private byte[] ReadFatChain(uint start, long size)
        {
            using (var output = new MemoryStream())
            {
                uint sector = start;
                int guard = 0;
                while (sector < EndOfChain && guard++ < MaxChainSectors)
                {
                    int offset;
                    int length = SectorSpan(sector, out offset);
                    output.Write(_data, offset, length);
                    if (size >= 0 && output.Length >= size) break;
                    if (length < _sectorSize) break;   // the file stopped here
                    if (sector >= _fat.Length) break;
                    sector = _fat[sector];
                }
                return Trim(output.ToArray(), size);
            }
        }

        private byte[] ReadMiniChain(uint start, long size)
        {
            using (var output = new MemoryStream())
            {
                uint sector = start;
                int guard = 0;
                while (sector < EndOfChain && guard++ < MaxChainSectors)
                {
                    long at = (long)sector * _miniSectorSize;
                    if (at + _miniSectorSize > _miniStream.Length) break;
                    output.Write(_miniStream, (int)at, _miniSectorSize);
                    if (size >= 0 && output.Length >= size) break;
                    if (sector >= _miniFat.Length) break;
                    sector = _miniFat[sector];
                }
                return Trim(output.ToArray(), size);
            }
        }

        private static byte[] Trim(byte[] bytes, long size)
        {
            if (size < 0 || bytes.Length <= size) return bytes;
            var trimmed = new byte[size];
            Array.Copy(bytes, trimmed, size);
            return trimmed;
        }

        private DirEntry ReadDirectory()
        {
            uint firstDirSector = BitConverter.ToUInt32(_data, 0x30);
            byte[] directory = ReadFatChain(firstDirSector, -1);
            var root = new DirEntry();

            for (int offset = 0; offset + DirEntrySize <= directory.Length;
                 offset += DirEntrySize)
            {
                byte objectType = directory[offset + 0x42];
                if (objectType == 0) continue; // unallocated

                int nameBytes = BitConverter.ToUInt16(directory, offset + 0x40);
                if (nameBytes < 2 || nameBytes > 64) continue;
                string name = System.Text.Encoding.Unicode
                    .GetString(directory, offset, nameBytes - 2);

                var entry = new DirEntry
                {
                    ObjectType = objectType,
                    StartSector = BitConverter.ToUInt32(directory, offset + 0x74),
                    Size = (long)BitConverter.ToUInt64(directory, offset + 0x78)
                };

                if (objectType == 5) root = entry;   // root storage
                else _entries[name] = entry;
            }
            return root;
        }

        public void Dispose()
        {
            // Nothing unmanaged is held; present so callers can use `using`.
        }
    }
}
