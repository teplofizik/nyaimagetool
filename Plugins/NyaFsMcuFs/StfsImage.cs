using System;
using System.Collections.Generic;
using System.Text;

namespace NyaFsMcuFs
{
    /// <summary>
    /// STfs — the small linear/flash filesystem from the BACKPMAN v2.0 project
    /// (Azure RTOS, STM32H7 internal flash). Data is written upwards from the
    /// start of every sector, 64-byte descriptors downwards from the end, and a
    /// 64-byte sector descriptor occupies the last 64 bytes:
    ///
    ///   sector: [ data chunks ... ][ file descriptors ][ sector descriptor ]
    ///
    /// A file descriptor is two 32-byte halves: an erase tag (all 0xFF for a
    /// live chunk, 0x25896541 when deleted) and the normal descriptor
    /// (file id, absolute start address, chunk size, chunk number, real data
    /// size, version). Chunk 0 stores a 32-byte NUL-terminated file name;
    /// chunk 1..N store the data. Chunk numbers are global per file, so a file
    /// may span several sectors. There is no global magic and no timestamps.
    ///
    /// Reference: https://github.com/Indemsys/Backup-controller_BACKPMAN-v2.0
    /// (Software/Azure_RTOS_Example2/App/STfs).
    /// </summary>
    public sealed class StfsImage
    {
        public const int FlashWord = 32;
        public const int DescriptorSize = 64;
        public const uint EmptyPattern = 0xFFFFFFFF;
        public const uint UsedSectorTag = 0x12369874;
        public const uint ReservedSectorTag = 0x14789632;
        public const uint DeletedChunkTag = 0x25896541;

        public const int MinSectorSize = 4096;
        public const int MaxSectorSize = 1024 * 1024;
        public const long MaxImageSize = 16L * 1024 * 1024;

        public sealed class FileEntry
        {
            public string Name;
            public byte[] Content;
            public uint FileId;
            public uint Version;
            public int Sector;
        }

        private sealed class Chunk
        {
            public int Sector;
            public long DescriptorOffset;
            public uint FileId;
            public uint Start;
            public int Size;
            public uint Number;
            public int DataSize;
            public uint Version;
            public bool Deleted;
        }

        public readonly byte[] Data;
        public readonly int SectorSize;
        public readonly int SectorCount;
        public readonly uint BaseAddress;
        public readonly int UsedSectors;
        public readonly int ReservedSectors;
        public readonly int DeletedChunks;
        public readonly bool Complete;
        public readonly FileEntry[] Files;

        private StfsImage(byte[] Data, int SectorSize, uint BaseAddress, int UsedSectors,
            int ReservedSectors, int DeletedChunks, bool Complete, FileEntry[] Files)
        {
            this.Data = Data;
            this.SectorSize = SectorSize;
            this.SectorCount = Data.Length / SectorSize;
            this.BaseAddress = BaseAddress;
            this.UsedSectors = UsedSectors;
            this.ReservedSectors = ReservedSectors;
            this.DeletedChunks = DeletedChunks;
            this.Complete = Complete;
            this.Files = Files;
        }

        public long TotalSize => Data.Length;

        public static StfsImage TryParse(byte[] Data)
        {
            if ((Data == null) || (Data.Length < MinSectorSize) || (Data.Length > MaxImageSize))
                return null;

            // Sector size is not stored in the image. STM32H7 uses 128 KiB; try the
            // common sizes, largest first, and keep the first one that is consistent.
            for (var Shift = 20; Shift >= 12; Shift--)
            {
                var Size = 1 << Shift;
                if ((Data.Length % Size) != 0)
                    continue;

                var Count = Data.Length / Size;
                if ((Count < 1) || (Count > 4096))
                    continue;

                var Image = ParseGeometry(Data, Size);
                if (Image != null)
                    return Image;
            }

            return null;
        }

        private static StfsImage ParseGeometry(byte[] Data, int SectorSize)
        {
            var Count = Data.Length / SectorSize;
            var HasUsed = false;

            for (var Sector = 0; Sector < Count; Sector++)
            {
                var End = (Sector + 1) * SectorSize;
                if (ReadU32(Data, End - DescriptorSize) == UsedSectorTag)
                {
                    HasUsed = true;
                    break;
                }
            }

            if (!HasUsed)
                return null;

            var Chunks = new List<Chunk>();
            var MinStart = new Dictionary<int, uint>();
            var Used = 0;
            var Reserved = 0;
            var Deleted = 0;
            var Complete = true;

            for (var Sector = 0; Sector < Count; Sector++)
            {
                var Start = Sector * SectorSize;
                var End = Start + SectorSize;
                var UsedTag = ReadU32(Data, End - DescriptorSize);
                var ReservedTag = ReadU32(Data, End - DescriptorSize + FlashWord);
                var IsUsed = UsedTag == UsedSectorTag;
                var IsReserved = (UsedTag == EmptyPattern) && (ReservedTag == ReservedSectorTag);

                if (!IsUsed && !IsReserved)
                {
                    if ((UsedTag != EmptyPattern) || (ReservedTag != EmptyPattern))
                        return null;

                    // An erased sector must be all 0xFF; otherwise the descriptor
                    // points at a sector which still has data (dirty/corrupt image).
                    for (var I = Start; I < End; I++)
                        if (Data[I] != 0xFF)
                            return null;

                    continue;
                }

                if (IsReserved)
                {
                    Reserved++;
                    continue;
                }

                Used++;

                var Descriptor = End - (2 * DescriptorSize);
                var Lowest = uint.MaxValue;
                var Terminated = false;

                while (Descriptor >= Start)
                {
                    var EraseTag = ReadU32(Data, Descriptor);
                    var FileId = ReadU32(Data, Descriptor + FlashWord);
                    if (FileId == EmptyPattern)
                    {
                        Terminated = true;
                        break;
                    }

                    var StartAddress = ReadU32(Data, Descriptor + FlashWord + 4);
                    var ChunkSize = ReadI32(Data, Descriptor + FlashWord + 8);
                    var Number = ReadU32(Data, Descriptor + FlashWord + 12);
                    var DataSize = ReadI32(Data, Descriptor + FlashWord + 16);
                    var Version = ReadU32(Data, Descriptor + FlashWord + 20);

                    if ((EraseTag != EmptyPattern) && (EraseTag != DeletedChunkTag))
                        return null;
                    if ((FileId == 0) || (FileId == EmptyPattern))
                        return null;
                    if (Number > 0x100000)
                        return null;
                    if ((ChunkSize <= 0) || ((ChunkSize % FlashWord) != 0))
                        return null;
                    if ((DataSize < 0) || (DataSize > ChunkSize))
                        return null;
                    if ((ChunkSize - DataSize) >= FlashWord)
                        return null;
                    if ((Number == 0) && (ChunkSize != FlashWord))
                        return null;

                    var IsDeleted = EraseTag == DeletedChunkTag;
                    if (IsDeleted)
                        Deleted++;

                    Chunks.Add(new Chunk
                    {
                        Sector = Sector,
                        DescriptorOffset = Descriptor,
                        FileId = FileId,
                        Start = StartAddress,
                        Size = ChunkSize,
                        Number = Number,
                        DataSize = DataSize,
                        Version = Version,
                        Deleted = IsDeleted
                    });

                    if (StartAddress < Lowest)
                        Lowest = StartAddress;

                    Descriptor -= DescriptorSize;
                }

                if (!Terminated)
                    return null;

                if (Lowest != uint.MaxValue)
                    MinStart[Sector] = Lowest;
            }

            if ((Used == 0) || (MinStart.Count == 0))
                return null;

            // Every used sector starts its data area with chunk offset 0, so
            // min(start_addr) - sector * sector_size must yield the same image base.
            uint BaseAddress = 0;
            var First = true;
            foreach (var Pair in MinStart)
            {
                var Candidate = (long)Pair.Value - ((long)Pair.Key * SectorSize);
                if ((Candidate < 0) || (Candidate > UInt32.MaxValue))
                    return null;

                if (First)
                {
                    BaseAddress = (uint)Candidate;
                    First = false;
                }
                else if (BaseAddress != (uint)Candidate)
                {
                    return null;
                }
            }

            foreach (var C in Chunks)
            {
                var SectorAddress = (long)BaseAddress + ((long)C.Sector * SectorSize);
                var Offset = (long)C.Start - SectorAddress;
                var DescriptorOffset = (long)C.DescriptorOffset - ((long)C.Sector * SectorSize);

                if ((Offset < 0) || (DescriptorOffset < 0))
                    return null;
                if ((Offset + C.Size) > DescriptorOffset)
                    return null;
                if ((Offset + C.DataSize) > SectorSize)
                    return null;
                if ((C.Sector * (long)SectorSize + Offset + C.DataSize) > Data.Length)
                    return null;
            }

            var Files = BuildFiles(Data, BaseAddress, SectorSize, Chunks, ref Complete);

            return new StfsImage(Data, SectorSize, BaseAddress, Used, Reserved, Deleted, Complete, Files);
        }

        private static FileEntry[] BuildFiles(byte[] Data, uint BaseAddress, int SectorSize,
            List<Chunk> Chunks, ref bool Complete)
        {
            var ByFile = new Dictionary<uint, Dictionary<uint, Chunk>>();

            foreach (var C in Chunks)
            {
                if (C.Deleted)
                    continue;

                if (!ByFile.TryGetValue(C.FileId, out var Parts))
                {
                    Parts = new Dictionary<uint, Chunk>();
                    ByFile[C.FileId] = Parts;
                }

                if (Parts.TryGetValue(C.Number, out var Existing))
                {
                    // The newest version (higher version number) wins.
                    if (C.Version > Existing.Version)
                        Parts[C.Number] = C;
                    else
                        Complete = false;
                }
                else
                {
                    Parts[C.Number] = C;
                }
            }

            var Result = new List<FileEntry>();
            var Names = new HashSet<string>(StringComparer.Ordinal);

            foreach (var Pair in ByFile)
            {
                var Parts = Pair.Value;
                if (!Parts.TryGetValue(0, out var NameChunk))
                {
                    Complete = false;
                    continue;
                }

                var Name = ReadName(Data, BaseAddress, SectorSize, NameChunk);
                if (Name == null)
                {
                    Complete = false;
                    continue;
                }

                // STfs is flat; keep the name as a single path component.
                Name = Name.Replace('/', '_').Replace('\\', '_');

                var Max = 0u;
                foreach (var Number in Parts.Keys)
                    if (Number > Max)
                        Max = Number;

                var Content = new List<byte>();
                for (var Number = 1u; Number <= Max; Number++)
                {
                    if (!Parts.TryGetValue(Number, out var Chunk))
                    {
                        Complete = false;
                        break;
                    }

                    var SectorStart = (long)Chunk.Sector * SectorSize;
                    var Offset = (long)Chunk.Start - ((long)BaseAddress + SectorStart);
                    var Absolute = SectorStart + Offset;
                    if ((Offset < 0) || (Absolute < 0) || (Absolute + Chunk.DataSize > Data.Length))
                    {
                        Complete = false;
                        break;
                    }

                    for (var I = 0; I < Chunk.DataSize; I++)
                        Content.Add(Data[Absolute + I]);
                }

                var Unique = Name;
                var Suffix = 2;
                while (!Names.Add(Unique))
                    Unique = Name + "~" + (Suffix++);

                Result.Add(new FileEntry
                {
                    Name = Unique,
                    Content = Content.ToArray(),
                    FileId = Pair.Key,
                    Version = NameChunk.Version,
                    Sector = NameChunk.Sector
                });
            }

            Result.Sort((A, B) => StringComparer.Ordinal.Compare(A.Name, B.Name));
            return Result.ToArray();
        }

        private static string ReadName(byte[] Data, uint BaseAddress, int SectorSize, Chunk NameChunk)
        {
            var SectorStart = (long)NameChunk.Sector * SectorSize;
            var Offset = (long)NameChunk.Start - ((long)BaseAddress + SectorStart);
            var Absolute = SectorStart + Offset;
            if ((Offset < 0) || (Absolute < 0) || (Absolute + FlashWord > Data.Length))
                return null;

            var Start = (int)Absolute;
            var End = -1;
            for (var I = 0; I < FlashWord; I++)
            {
                var Value = Data[Start + I];
                if (Value == 0)
                {
                    End = I;
                    break;
                }

                if ((Value < 0x20) || (Value == 0x7F))
                    return null;
            }

            if (End <= 0)
                return null;

            return Encoding.UTF8.GetString(Data, Start, End);
        }

        private static uint ReadU32(byte[] Data, int Offset) =>
            (uint)(Data[Offset] | (Data[Offset + 1] << 8) | (Data[Offset + 2] << 16) | (Data[Offset + 3] << 24));

        private static int ReadI32(byte[] Data, int Offset) => (int)ReadU32(Data, Offset);
    }
}
