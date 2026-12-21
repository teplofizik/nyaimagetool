using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Types;
using System;
using System.Collections.Generic;
using System.Text;

namespace NyaFsAncientFs
{
    /// <summary>
    /// Read-only Acorn ADFS (FileCore) old-map ("Hugo") reader for BBC
    /// Master 128 / Archimedes / RISC OS disc images:
    ///   .adf — single-sided ADFS-S/M (640 or 1280 logical sectors),
    ///   .adl — double-sided ADFS-L (2560 sectors, track-interleaved).
    /// A sector is 256 bytes. Sectors 0-1 hold the free space map, sector 2
    /// is the root directory ($), followed by entries of 47 x 26 bytes.
    /// </summary>
    public sealed class AcornAdfsReader : IFilesystemReader, IRootFsInfo,
        IDirectoryIdentity, IReadCompleteness
    {
        public const int SectorSize = 256;
        public const int SectorsPerTrack = 16;
        public const int DirectorySectors = 5;
        public const int DirectorySize = DirectorySectors * SectorSize;
        public const int RootSector = 2;
        public const int MaxEntries = 47;
        public const int EntrySize = 26;

        private const int DirBit = 0x08;
        private const int LockBit = 0x04;

        private sealed class Node
        {
            public string Name;
            public string Path;
            public bool Directory;
            public uint Load;
            public uint Exec;
            public uint Length;
            public int StartSector;
            public byte Access;
            public uint Mode;
            public Dictionary<string, byte[]> Xattrs;
            public readonly List<Node> Children = new List<Node>();
        }

        private readonly byte[] Data;
        private readonly bool IsAdl;
        private readonly int TotalSectors;
        private readonly Node Root;
        private readonly Dictionary<string, Node> Nodes = new Dictionary<string, Node>(StringComparer.Ordinal);

        public long VolumeBytes => Data.Length;
        public string Title { get; private set; } = "";
        public int BootOption { get; private set; }
        public int DiscId { get; private set; }
        public int FreeSectors { get; private set; }
        public int TotalSectorsCount => TotalSectors;
        public bool IsComplete { get; private set; } = true;

        public AcornAdfsReader(byte[] Data, string SourceName = null)
        {
            this.Data = Data ?? throw new ArgumentNullException(nameof(Data));
            if (!TryOpen(this.Data, SourceName, out bool Adl, out int Sectors, out string RootTitle,
                out int Boot, out int Id, out int Free))
                throw new InvalidOperationException("Not an Acorn ADFS (FileCore old-map) image");

            IsAdl = Adl;
            TotalSectors = Sectors;
            Title = RootTitle;
            BootOption = Boot;
            DiscId = Id;
            FreeSectors = Free;

            Root = new Node
            {
                Name = "$",
                Path = "",
                Directory = true,
                Mode = 0x1ED
            };
            Nodes[""] = Root;

            try
            {
                ReadDirectoryTree(Root, RootSector, RootSector, 0, new HashSet<int> { RootSector });
            }
            catch
            {
                IsComplete = false;
                throw new InvalidOperationException("Acorn ADFS directory tree is malformed");
            }
        }

        public static bool IsAcornAdfs(byte[] Data, string SourceName = null) =>
            TryOpen(Data, SourceName, out _, out _, out _, out _, out _, out _);

        private static bool TryOpen(byte[] Data, string SourceName, out bool IsAdl, out int TotalSectors,
            out string Title, out int BootOption, out int DiscId, out int FreeSectors)
        {
            IsAdl = false;
            TotalSectors = 0;
            Title = "";
            BootOption = 0;
            DiscId = 0;
            FreeSectors = 0;

            if ((Data == null) || (Data.Length < 7 * SectorSize) || ((Data.Length % SectorSize) != 0))
                return false;

            int PhysicalSectors = Data.Length / SectorSize;
            bool PreferAdl = (PhysicalSectors > 1280) ||
                ((SourceName != null) && SourceName.EndsWith(".adl", StringComparison.OrdinalIgnoreCase));
            bool PreferAdf = (SourceName != null) && SourceName.EndsWith(".adf", StringComparison.OrdinalIgnoreCase);
            if (PreferAdf)
                PreferAdl = false;

            if (TryOpenLayout(Data, PreferAdl, out IsAdl, out TotalSectors, out Title,
                out BootOption, out DiscId, out FreeSectors))
                return true;

            if (TryOpenLayout(Data, !PreferAdl, out IsAdl, out TotalSectors, out Title,
                out BootOption, out DiscId, out FreeSectors))
                return true;

            return false;
        }

        private static int SectorOffset(int LogicalSector, bool IsAdl, int TotalSectors)
        {
            if (!IsAdl)
                return LogicalSector * SectorSize;
            int Half = TotalSectors / 2;
            int FileSector;
            if (LogicalSector < Half)
            {
                int Track = LogicalSector / SectorsPerTrack;
                int Sec = LogicalSector % SectorsPerTrack;
                FileSector = Track * 2 * SectorsPerTrack + Sec;
            }
            else
            {
                int Logical = LogicalSector - Half;
                int Track = Logical / SectorsPerTrack;
                int Sec = Logical % SectorsPerTrack;
                FileSector = Track * 2 * SectorsPerTrack + SectorsPerTrack + Sec;
            }
            return FileSector * SectorSize;
        }

        private static bool TryOpenLayout(byte[] Data, bool IsAdl, out bool OutIsAdl, out int TotalSectors,
            out string Title, out int BootOption, out int DiscId, out int FreeSectors)
        {
            OutIsAdl = IsAdl;
            TotalSectors = 0;
            Title = "";
            BootOption = 0;
            DiscId = 0;
            FreeSectors = 0;

            int PhysicalSectors = Data.Length / SectorSize;
            if (IsAdl && (PhysicalSectors <= 1280))
                return false;

            byte[] S0 = ReadSector(Data, 0, IsAdl, PhysicalSectors);
            byte[] S1 = ReadSector(Data, 1, IsAdl, PhysicalSectors);
            if ((S0 == null) || (S1 == null))
                return false;
            if (Checksum(S0) != S0[0xFF] || Checksum(S1) != S1[0xFF])
                return false;

            int Sectors = Read24Le(S0, 0xFC);
            if ((Sectors < 7) || (Sectors != PhysicalSectors))
                return false;
            if (IsAdl && ((Sectors % 2) != 0))
                return false;

            int ListEnd = S1[0xFE];
            if ((ListEnd % 3) != 0)
                return false;
            int BlockCount = ListEnd / 3;
            if (BlockCount > 84)
                return false;
            long Free = 0;
            for (int I = 0; I < BlockCount; I++)
            {
                int Start = Read24Le(S0, I * 3);
                int Length = Read24Le(S1, I * 3);
                if ((Start > Sectors) || (Length > Sectors) || (Start + Length > Sectors))
                    return false;
                Free += Length;
            }

            byte[] RootBlock = ReadSectors(Data, RootSector, DirectorySectors, IsAdl, Sectors);
            if (!IsValidDirectoryBlock(RootBlock))
                return false;
            string RootName = DecodeString(RootBlock, 0x4CC, 10);
            if (RootName != "$")
                return false;
            string RootTitle = DecodeString(RootBlock, 0x4D9, 19);
            int Parent = Read24Le(RootBlock, 0x4D6);
            if (Parent != RootSector)
                return false;

            OutIsAdl = IsAdl;
            TotalSectors = Sectors;
            Title = RootTitle;
            DiscId = S1[0xFB] | (S1[0xFC] << 8);
            BootOption = S1[0xFD] & 0x03;
            FreeSectors = (int)Free;
            return true;
        }

        private static byte Checksum(byte[] Sector)
        {
            int Total = 255;
            for (int I = 254; I >= 0; I--)
            {
                if (Total > 255)
                    Total = (Total + 1) & 0xFF;
                Total += Sector[I];
            }
            return (byte)(Total & 0xFF);
        }

        private static int Read24Le(byte[] Buffer, int Offset) =>
            Buffer[Offset] | (Buffer[Offset + 1] << 8) | (Buffer[Offset + 2] << 16);

        private static uint Read32Le(byte[] Buffer, int Offset) =>
            (uint)(Buffer[Offset] | (Buffer[Offset + 1] << 8) |
                   (Buffer[Offset + 2] << 16) | (Buffer[Offset + 3] << 24));

        private static byte[] ReadSector(byte[] Data, int LogicalSector, bool IsAdl, int TotalSectors)
        {
            if ((LogicalSector < 0) || (LogicalSector >= TotalSectors))
                return null;
            int Offset = SectorOffset(LogicalSector, IsAdl, TotalSectors);
            if ((Offset < 0) || (Offset + SectorSize > Data.Length))
                return null;
            var Result = new byte[SectorSize];
            Buffer.BlockCopy(Data, Offset, Result, 0, SectorSize);
            return Result;
        }

        private static byte[] ReadSectors(byte[] Data, int StartSector, int Count, bool IsAdl, int TotalSectors)
        {
            if ((StartSector < 0) || (Count < 0) || (StartSector + Count > TotalSectors))
                return null;
            var Result = new byte[Count * SectorSize];
            for (int I = 0; I < Count; I++)
            {
                int Offset = SectorOffset(StartSector + I, IsAdl, TotalSectors);
                if ((Offset < 0) || (Offset + SectorSize > Data.Length))
                    return null;
                Buffer.BlockCopy(Data, Offset, Result, I * SectorSize, SectorSize);
            }
            return Result;
        }

        private static bool IsValidDirectoryBlock(byte[] Block)
        {
            if ((Block == null) || (Block.Length < DirectorySize))
                return false;
            if (Block[1] != (byte)'H' || Block[2] != (byte)'u' || Block[3] != (byte)'g' || Block[4] != (byte)'o')
                return false;
            if (Block[0x4FB] != (byte)'H' || Block[0x4FC] != (byte)'u' ||
                Block[0x4FD] != (byte)'g' || Block[0x4FE] != (byte)'o')
                return false;
            return Block[0] == Block[0x4FA];
        }

        private static string DecodeString(byte[] Buffer, int Offset, int Length)
        {
            var Builder = new StringBuilder();
            for (int I = 0; I < Length; I++)
            {
                byte B = (byte)(Buffer[Offset + I] & 0x7F);
                if ((B == 0x0D) || (B == 0x00))
                    break;
                Builder.Append((char)B);
            }
            return Builder.ToString();
        }

        private sealed class DirEntry
        {
            public string Name;
            public byte Access;
            public uint Load;
            public uint Exec;
            public uint Length;
            public int StartSector;
            public bool IsDirectory => (Access & DirBit) != 0;
        }

        private List<DirEntry> ParseDirectory(byte[] Block, out int ParentSector)
        {
            ParentSector = Read24Le(Block, 0x4D6);
            var Entries = new List<DirEntry>();
            int Offset = 5;
            for (int I = 0; I < MaxEntries; I++)
            {
                if ((Block[Offset] & 0x7F) == 0)
                    break;
                byte Access = 0;
                for (int B = 0; B < 10; B++)
                    if ((Block[Offset + B] & 0x80) != 0)
                        Access |= (byte)(1 << B);
                string Name = DecodeString(Block, Offset, 10);
                if (Name.Length == 0)
                    return null;
                foreach (char Ch in Name)
                    if ((Ch < 0x21) || (Ch > 0x7E))
                        return null;

                uint Load = Read32Le(Block, Offset + 0x0A);
                uint Exec = Read32Le(Block, Offset + 0x0E);
                uint Length = Read32Le(Block, Offset + 0x12);
                int Start = Read24Le(Block, Offset + 0x16);
                if ((Start < 0) || (Start > TotalSectors))
                    return null;
                if ((Access & DirBit) != 0)
                {
                    if ((Start + DirectorySectors > TotalSectors))
                        return null;
                }
                else
                {
                    long Needed = (Length + SectorSize - 1) / SectorSize;
                    if ((Length > 0) && (Start + Needed > TotalSectors))
                        return null;
                }
                Entries.Add(new DirEntry
                {
                    Name = Name,
                    Access = Access,
                    Load = Load,
                    Exec = Exec,
                    Length = Length,
                    StartSector = Start
                });
                Offset += EntrySize;
            }
            return Entries;
        }

        private void ReadDirectoryTree(Node Parent, int DirSector, int ExpectedParentSector, int Depth,
            HashSet<int> Visited)
        {
            if (Depth > 32)
                throw new InvalidOperationException("ADFS directory recursion too deep");
            byte[] Block = ReadSectors(Data, DirSector, DirectorySectors, IsAdl, TotalSectors);
            if (!IsValidDirectoryBlock(Block))
                throw new InvalidOperationException("ADFS invalid directory block");
            var Entries = ParseDirectory(Block, out int ParentSector);
            if (Entries == null)
                throw new InvalidOperationException("ADFS invalid directory entries");
            if ((Depth > 0) && (ParentSector != ExpectedParentSector))
                throw new InvalidOperationException("ADFS wrong parent sector");

            foreach (var Entry in Entries)
            {
                if (Entry.Name == "." || Entry.Name == "..")
                    continue;
                string ChildPath = (Parent.Path.Length == 0) ? Entry.Name : Parent.Path + "/" + Entry.Name;
                if (Nodes.ContainsKey(ChildPath))
                    throw new InvalidOperationException("ADFS duplicate entry");
                var Child = new Node
                {
                    Name = Entry.Name,
                    Path = ChildPath,
                    Directory = Entry.IsDirectory,
                    Load = Entry.Load,
                    Exec = Entry.Exec,
                    Length = Entry.Length,
                    StartSector = Entry.StartSector,
                    Access = Entry.Access,
                    Mode = Entry.IsDirectory ? 0x1EDu : FileMode(Entry.Access),
                    Xattrs = BuildXattrs(Entry)
                };
                Nodes[ChildPath] = Child;
                Parent.Children.Add(Child);

                if (Entry.IsDirectory)
                {
                    if (!Visited.Add(Entry.StartSector))
                        throw new InvalidOperationException("ADFS directory cycle");
                    ReadDirectoryTree(Child, Entry.StartSector, DirSector, Depth + 1, Visited);
                }
            }
        }

        private static uint FileMode(byte Access)
        {
            bool Locked = (Access & LockBit) != 0;
            uint Mode = 0;
            if ((Access & 0x01) != 0) Mode |= 0x100; // octal 0400
            if (((Access & 0x02) != 0) && !Locked) Mode |= 0x80; // octal 0200
            if ((Access & 0x10) != 0) Mode |= 0x40; // octal 0100
            if ((Access & 0x20) != 0) Mode |= 0x24; // octal 0044 (public read -> group+other)
            if (((Access & 0x40) != 0) && !Locked) Mode |= 0x12; // octal 0022
            if ((Access & 0x80) != 0) Mode |= 0x09; // octal 0011
            return Mode;
        }

        private static Dictionary<string, byte[]> BuildXattrs(DirEntry Entry)
        {
            var Result = new Dictionary<string, byte[]>(StringComparer.Ordinal)
            {
                ["adfs.load"] = BitConverterLE(Entry.Load),
                ["adfs.exec"] = BitConverterLE(Entry.Exec),
                ["adfs.access"] = new[] { Entry.Access }
            };
            return Result;
        }

        private static byte[] BitConverterLE(uint Value) => new[]
        {
            (byte)Value, (byte)(Value >> 8), (byte)(Value >> 16), (byte)(Value >> 24)
        };

        private static string NormalizePath(string Path)
        {
            if (String.IsNullOrEmpty(Path) || (Path == "/"))
                return "";
            var Parts = new List<string>();
            foreach (var Part in Path.Split('/'))
            {
                if ((Part.Length == 0) || (Part == "."))
                    continue;
                if (Part == "..")
                    return null;
                Parts.Add(Part);
            }
            return String.Join("/", Parts);
        }

        private Node Resolve(string Path)
        {
            string Normalized = NormalizePath(Path);
            if (Normalized == null)
                return null;
            Nodes.TryGetValue(Normalized, out Node Node);
            return Node;
        }

        private byte[] ReadFile(Node Node)
        {
            if (Node.Length == 0)
                return Array.Empty<byte>();
            int Sectors = (int)((Node.Length + SectorSize - 1) / SectorSize);
            byte[] Raw = ReadSectors(Data, Node.StartSector, Sectors, IsAdl, TotalSectors);
            if (Raw == null)
            {
                IsComplete = false;
                return null;
            }
            if (Raw.Length < Node.Length)
            {
                IsComplete = false;
                return null;
            }
            var Result = new byte[Node.Length];
            Buffer.BlockCopy(Raw, 0, Result, 0, Result.Length);
            return Result;
        }

        public FilesystemEntry[] ReadDir(string Path)
        {
            Node Dir = Resolve(Path);
            if ((Dir == null) || !Dir.Directory)
                return Array.Empty<FilesystemEntry>();
            var Result = new List<FilesystemEntry>(Dir.Children.Count);
            foreach (var Child in Dir.Children)
            {
                var Entry = new FilesystemEntry(
                    Child.Directory ? FilesystemItemType.Directory : FilesystemItemType.File,
                    Child.Path, 0, 0, Child.Mode,
                    Child.Directory ? 0u : Child.Length)
                {
                    Xattrs = Child.Xattrs
                };
                Result.Add(Entry);
            }
            return Result.ToArray();
        }

        public byte[] Read(string Path)
        {
            Node Node = Resolve(Path);
            if ((Node == null) || Node.Directory)
                return null;
            return ReadFile(Node);
        }

        public string ReadLink(string Path) => null;

        public DeviceInfo ReadDevice(string Path) => null;

        public bool TryGetRootFsItem(out uint User, out uint Group, out uint Mode)
        {
            User = 0;
            Group = 0;
            Mode = 0x1ED;
            return true;
        }

        public string GetDirectoryIdentity(string Path)
        {
            Node Node = Resolve(Path);
            if ((Node == null) || !Node.Directory)
                return null;
            return "adfs:" + Node.Path;
        }
    }
}
