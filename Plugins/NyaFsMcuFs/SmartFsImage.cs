using System;
using System.Collections.Generic;
using System.Text;

namespace NyaFsMcuFs
{
    /// <summary>
    /// NuttX SMARTFS (Sector Mapped Allocation for Really Tiny flash).
    ///
    /// Every logical sector starts with a 5-byte meta header (logical sector,
    /// sequence, status) followed by a 5-byte chain header (type, next sector,
    /// used). Directory sectors hold fixed-size entries (8 + max filename
    /// bytes); file sectors hold data after the two headers. Logical sectors are
    /// mapped to physical sectors by scanning the meta headers.
    ///
    /// Reference: NuttX fs/smartfs and shizacat/smartfs-tools (Apache-2.0).
    /// </summary>
    public sealed class SmartFsImage
    {
        public const string FormatSignature = "SMRT";
        public const int MetaHeaderSize = 5;
        public const int ChainHeaderSize = 5;
        public const int DataOffset = MetaHeaderSize + ChainHeaderSize;
        public const int RootLogicalSector = 3;
        public const long MaxSize = 64L * 1024 * 1024;

        public const byte TypeDirectory = 1;
        public const byte TypeFile = 2;

        public sealed class Entry
        {
            public string Name;
            public string Path;
            public byte[] Content;
            public bool IsDirectory;
            public uint Timestamp;
            public int FirstSector;
        }

        public readonly byte[] Data;
        public readonly int SectorSize;
        public readonly int SectorCount;
        public readonly int MaxNameLength;
        public readonly int RootCount;
        public readonly Entry[] Entries;
        public readonly bool Complete;

        private SmartFsImage(byte[] Data, int SectorSize, int MaxNameLength, int RootCount,
            Entry[] Entries, bool Complete)
        {
            this.Data = Data;
            this.SectorSize = SectorSize;
            this.SectorCount = Data.Length / SectorSize;
            this.MaxNameLength = MaxNameLength;
            this.RootCount = RootCount;
            this.Entries = Entries;
            this.Complete = Complete;
        }

        public long TotalSize => Data.Length;

        public static bool Detect(byte[] Data) => TryParse(Data) != null;

        public static SmartFsImage TryParse(byte[] Data)
        {
            if ((Data == null) || (Data.Length < 1024) || (Data.Length > MaxSize))
                return null;

            if (Data.Length < 12)
                return null;
            if (Encoding.ASCII.GetString(Data, MetaHeaderSize, 4) != FormatSignature)
                return null;

            var Status = Data[4];
            var SizeCode = (Status >> 2) & 0x07;
            var SectorSize = 1 << (8 + SizeCode);
            if ((SectorSize < 256) || (SectorSize > 32768))
                return null;
            if ((Data.Length % SectorSize) != 0)
                return null;

            if ((Status & 0x03) != 1)
                return null;

            var MaxNameLength = Data[10];
            var RootCount = Data[11];
            if ((MaxNameLength < 1) || (MaxNameLength > 255))
                return null;

            var SectorCount = Data.Length / SectorSize;
            if (SectorCount < 4)
                return null;

            var Map = BuildSectorMap(Data, SectorSize, SectorCount, out var MapComplete);
            if (!Map.ContainsKey(RootLogicalSector))
                return null;

            var Entries = new List<Entry>();
            var Complete = MapComplete;
            var Visited = new HashSet<int>();
            ReadDirectory(Data, SectorSize, MaxNameLength, Map, RootLogicalSector, "",
                Entries, Visited, ref Complete);

            if (Entries.Count == 0)
                return null;

            return new SmartFsImage(Data, SectorSize, MaxNameLength, RootCount, Entries.ToArray(), Complete);
        }

        private static Dictionary<int, int> BuildSectorMap(byte[] Data, int SectorSize, int SectorCount,
            out bool Complete)
        {
            var Map = new Dictionary<int, int>();
            var Sequences = new Dictionary<int, int>();
            Complete = true;

            for (var Physical = 0; Physical < SectorCount; Physical++)
            {
                var Offset = Physical * SectorSize;
                var Status = Data[Offset + 4];
                if (Status == 0xFF)
                    continue;

                var Committed = ((Status >> 7) & 0x01) == 0;
                var NotReleased = ((Status >> 6) & 0x01) == 1;
                var Version = Status & 0x03;
                var SizeCode = (Status >> 2) & 0x07;
                var Size = 1 << (8 + SizeCode);

                if ((Version != 1) || !Committed || !NotReleased || (Size != SectorSize))
                {
                    Complete = false;
                    continue;
                }

                var Logical = Data[Offset] | (Data[Offset + 1] << 8);
                var Sequence = Data[Offset + 2] | (Data[Offset + 3] << 8);

                if (!Map.ContainsKey(Logical) ||
                    (Sequences.TryGetValue(Logical, out var Previous) && Sequence > Previous))
                {
                    Map[Logical] = Physical;
                    Sequences[Logical] = Sequence;
                }
            }

            return Map;
        }

        private static void ReadDirectory(byte[] Data, int SectorSize, int MaxNameLength,
            Dictionary<int, int> Map, int LogicalSector, string Prefix,
            List<Entry> Entries, HashSet<int> Visited, ref bool Complete)
        {
            var EntrySize = 8 + MaxNameLength;
            var Chain = LogicalSector;

            while ((Chain != 0xFFFF) && Visited.Add(Chain))
            {
                if (!Map.TryGetValue(Chain, out var Physical))
                {
                    Complete = false;
                    return;
                }

                var Base = Physical * SectorSize;
                var Type = Data[Base + MetaHeaderSize];
                var Next = Data[Base + MetaHeaderSize + 1] | (Data[Base + MetaHeaderSize + 2] << 8);
                if (Type != TypeDirectory)
                {
                    Complete = false;
                    return;
                }

                for (var Offset = Base + DataOffset; Offset + EntrySize <= Base + SectorSize; Offset += EntrySize)
                {
                    var Flags = Data[Offset] | (Data[Offset + 1] << 8);
                    if ((Flags == 0xFFFF) || (Data[Offset + 2] == 0xFF && Data[Offset + 3] == 0xFF))
                        break;

                    var FirstSector = Data[Offset + 2] | (Data[Offset + 3] << 8);
                    var Timestamp = ReadU32(Data, Offset + 4);
                    var NameEnd = Offset + 8 + MaxNameLength;
                    var Name = ReadName(Data, Offset + 8, NameEnd);
                    if (Name == null)
                    {
                        Complete = false;
                        continue;
                    }

                    var IsDirectory = (Flags & 0x2000) != 0;
                    var Path = Prefix + Name;
                    if (IsDirectory)
                    {
                        Entries.Add(new Entry
                        {
                            Name = Name,
                            Path = Path,
                            IsDirectory = true,
                            Timestamp = Timestamp,
                            FirstSector = FirstSector
                        });
                        ReadDirectory(Data, SectorSize, MaxNameLength, Map, FirstSector, Path + "/",
                            Entries, Visited, ref Complete);
                    }
                    else
                    {
                        var Content = ReadFile(Data, SectorSize, Map, FirstSector, ref Complete);
                        Entries.Add(new Entry
                        {
                            Name = Name,
                            Path = Path,
                            Content = Content,
                            IsDirectory = false,
                            Timestamp = Timestamp,
                            FirstSector = FirstSector
                        });
                    }
                }

                Chain = Next;
            }

            if (Chain != 0xFFFF)
                Complete = false;
        }

        private static byte[] ReadFile(byte[] Data, int SectorSize, Dictionary<int, int> Map,
            int LogicalSector, ref bool Complete)
        {
            var Result = new List<byte>();
            var Visited = new HashSet<int>();
            var Chain = LogicalSector;

            while ((Chain != 0xFFFF) && Visited.Add(Chain))
            {
                if (!Map.TryGetValue(Chain, out var Physical))
                {
                    Complete = false;
                    break;
                }

                var Base = Physical * SectorSize;
                var Type = Data[Base + MetaHeaderSize];
                var Next = Data[Base + MetaHeaderSize + 1] | (Data[Base + MetaHeaderSize + 2] << 8);
                var Used = Data[Base + MetaHeaderSize + 3] | (Data[Base + MetaHeaderSize + 4] << 8);
                if (Type != TypeFile)
                {
                    Complete = false;
                    break;
                }

                if (Used == 0xFFFF)
                    Used = 0;
                if (Used > SectorSize - DataOffset)
                {
                    Complete = false;
                    Used = SectorSize - DataOffset;
                }

                for (var I = 0; I < Used; I++)
                    Result.Add(Data[Base + DataOffset + I]);

                Chain = Next;
            }

            if (Chain != 0xFFFF)
                Complete = false;

            return Result.ToArray();
        }

        private static string ReadName(byte[] Data, int Offset, int End)
        {
            var Pos = Offset;
            while ((Pos < End) && (Data[Pos] != 0))
            {
                if ((Data[Pos] < 0x20) || (Data[Pos] == 0x7F))
                    return null;
                Pos++;
            }

            if (Pos == Offset)
                return null;

            return Encoding.UTF8.GetString(Data, Offset, Pos - Offset);
        }

        private static uint ReadU32(byte[] Data, int Offset) =>
            (uint)(Data[Offset] | (Data[Offset + 1] << 8) |
                (Data[Offset + 2] << 16) | (Data[Offset + 3] << 24));
    }
}
