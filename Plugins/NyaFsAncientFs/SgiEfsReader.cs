using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Types;
using System;
using System.Collections.Generic;
using System.Text;

namespace NyaFsAncientFs
{
    /// <summary>
    /// Read-only SGI IRIX EFS (Extent File System) reader.
    /// Supports raw EFS partitions and complete SGI disk/CD images with a
    /// volume header (volume directory partition types 5 and 7), direct and
    /// indirect extent trees, directories, symlinks (inline and extent-backed),
    /// character/block devices, FIFOs and sockets.
    /// </summary>
    public sealed class SgiEfsReader : IFilesystemReader, IRootFsInfo,
        IDirectoryIdentity, IReadCompleteness
    {
        private sealed class InodeData
        {
            public uint Number;
            public ushort Mode;
            public int Links;
            public uint User;
            public uint Group;
            public uint Size;
            public uint AT;
            public uint MT;
            public uint CT;
            public uint Gen;
            public int NumExtents;
            public byte Version;
            public byte[] Union;
            public List<SgiEfsExtent> Extents;
        }

        private sealed class Node
        {
            public string Name;
            public string Path;
            public Node Parent;
            public FilesystemItemType Type;
            public uint Ino;
            public uint Perm;
            public uint User;
            public uint Group;
            public uint LinkCount = 1;
            public uint Size;
            public uint Major;
            public uint Minor;
            public DateTime Modified = DateTime.MinValue;
            public byte[] Content;
            public string Target;
            public readonly List<Node> Children = new List<Node>();
        }

        private readonly byte[] Data;
        private readonly SgiEfsSuperblock Sb;
        private readonly long BaseOffset;
        private readonly Node Root;
        private readonly Dictionary<string, Node> Nodes = new Dictionary<string, Node>(StringComparer.Ordinal);

        public long VolumeBytes => (long)Sb.Size * SgiEfsFormat.BlockSize;
        public string VolumeName => Sb.FsName;
        public string PackName => Sb.FsPack;
        public uint Magic => Sb.Magic;
        public bool IsNewMagic => Sb.Magic == SgiEfsFormat.NewMagic;
        public uint TotalBlocks => Sb.Size;
        public uint FreeBlocks => Sb.FreeBlocks;
        public uint FreeInodes => Sb.FreeInodes;
        public uint FirstCg => Sb.FirstCg;
        public uint CgSize => Sb.CgFsize;
        public ushort CgInodeBlocks => Sb.CgIsize;
        public ushort CgCount => Sb.CgCount;
        public ushort Sectors => Sb.Sectors;
        public ushort Heads => Sb.Heads;
        public ushort Dirty => Sb.Dirty;
        public long BaseOffsetBytes => BaseOffset;
        public int SectorSize => SgiEfsFormat.BlockSize;
        public bool IsComplete { get; private set; } = true;

        private uint InodesPerCg => (uint)Sb.CgIsize * SgiEfsFormat.InodesPerBlock;
        private uint TotalInodes => InodesPerCg * Sb.CgCount;

        public SgiEfsReader(byte[] Data)
        {
            this.Data = Data ?? throw new ArgumentNullException(nameof(Data));
            if (!SgiEfsFormat.TryFindVolume(this.Data, out BaseOffset, out Sb))
                throw new InvalidOperationException("Not an SGI IRIX EFS filesystem");
            if (Sb.Dirty != 0)
                IsComplete = false;

            if (!ReadInode(SgiEfsFormat.RootInode, out InodeData RootInode) ||
                ((RootInode.Mode & SgiEfsFormat.ModeMask) != SgiEfsFormat.ModeDir))
                throw new InvalidOperationException("SGI EFS root inode is invalid");

            Root = CreateNode("", "", null, SgiEfsFormat.RootInode, RootInode);
            Nodes[""] = Root;
            BuildDirectory(Root, SgiEfsFormat.RootInode, RootInode, new HashSet<uint>(), 0);
        }

        public static bool IsSgiEfs(byte[] Data) => SgiEfsFormat.IsSgiEfs(Data);

        private bool ReadBlock(uint Block, byte[] Destination)
        {
            if ((Block >= Sb.Size) || (Destination == null) || (Destination.Length < SgiEfsFormat.BlockSize))
                return false;
            long Offset = BaseOffset + (long)Block * SgiEfsFormat.BlockSize;
            if ((Offset < 0) || (Offset + SgiEfsFormat.BlockSize > Data.Length))
            {
                IsComplete = false;
                return false;
            }
            Buffer.BlockCopy(Data, checked((int)Offset), Destination, 0,
                SgiEfsFormat.BlockSize);
            return true;
        }

        private bool ReadInode(uint Ino, out InodeData Inode)
        {
            Inode = null;
            uint PerCg = InodesPerCg;
            if ((PerCg == 0) || (Ino >= TotalInodes))
                return false;
            uint Cg = Ino / PerCg;
            uint Rem = Ino % PerCg;
            uint Block = Sb.FirstCg + Cg * Sb.CgFsize + Rem / SgiEfsFormat.InodesPerBlock;
            int Slot = (int)(Rem % SgiEfsFormat.InodesPerBlock);
            if (Block >= Sb.Size)
                return false;
            long BlockOffset = BaseOffset + (long)Block * SgiEfsFormat.BlockSize;
            long OffLong = BlockOffset + Slot * SgiEfsFormat.InodeSize;
            if ((OffLong < 0) || (OffLong + SgiEfsFormat.InodeSize > Data.Length))
            {
                IsComplete = false;
                return false;
            }
            int Off = checked((int)OffLong);
            var Parsed = new InodeData
            {
                Number = Ino,
                Mode = SgiEfsFormat.ReadBe16(Data, Off + 0),
                Links = (short)SgiEfsFormat.ReadBe16(Data, Off + 2),
                User = SgiEfsFormat.ReadBe16(Data, Off + 4),
                Group = SgiEfsFormat.ReadBe16(Data, Off + 6),
                Size = SgiEfsFormat.ReadBe32(Data, Off + 8),
                AT = SgiEfsFormat.ReadBe32(Data, Off + 12),
                MT = SgiEfsFormat.ReadBe32(Data, Off + 16),
                CT = SgiEfsFormat.ReadBe32(Data, Off + 20),
                Gen = SgiEfsFormat.ReadBe32(Data, Off + 24),
                NumExtents = (short)SgiEfsFormat.ReadBe16(Data, Off + 28),
                Version = Data[Off + 30],
                Union = new byte[96]
            };
            Buffer.BlockCopy(Data, Off + 32, Parsed.Union, 0, 96);
            if (Parsed.NumExtents < 0)
                return false;
            if ((Parsed.Mode == 0) || (Parsed.Links == 0))
                return false;
            if ((long)Parsed.Size > (long)Sb.Size * SgiEfsFormat.BlockSize)
            {
                IsComplete = false;
                return false;
            }

            ushort Type = (ushort)(Parsed.Mode & SgiEfsFormat.ModeMask);
            if ((Parsed.NumExtents > 0) &&
                ((Type == SgiEfsFormat.ModeFile) || (Type == SgiEfsFormat.ModeDir) ||
                 (Type == SgiEfsFormat.ModeSymLink)))
            {
                Parsed.Extents = ReadExtents(Parsed);
                if (Parsed.Extents == null)
                {
                    IsComplete = false;
                    return false;
                }
            }
            else
                Parsed.Extents = new List<SgiEfsExtent>();

            Inode = Parsed;
            return true;
        }

        private static SgiEfsExtent ReadDescriptor(byte[] Buffer, int Offset) =>
            SgiEfsExtent.Parse(Buffer, Offset);

        private List<SgiEfsExtent> ReadExtents(InodeData Inode)
        {
            var Direct = new SgiEfsExtent[SgiEfsFormat.DirectExtents];
            for (int I = 0; I < Direct.Length; I++)
                Direct[I] = ReadDescriptor(Inode.Union, I * 8);
            var Result = new List<SgiEfsExtent>();

            if (Inode.NumExtents <= SgiEfsFormat.DirectExtents)
            {
                for (int I = 0; I < Inode.NumExtents; I++)
                {
                    if (!ValidateLeafExtent(Direct[I]))
                        return null;
                    Result.Add(Direct[I]);
                }
                return Result;
            }

            int IndirectCount = checked((int)Direct[0].Offset);
            if ((IndirectCount < 1) || (IndirectCount > SgiEfsFormat.DirectExtents))
                return null;
            for (int I = 0; I < IndirectCount; I++)
            {
                SgiEfsExtent Indirect = Direct[I];
                if ((Indirect.Magic != 0) || (Indirect.Length == 0) ||
                    !SgiEfsFormat.IsValidGeometryBlock(Indirect.Block, Indirect.Length, Sb.Size))
                    return null;
                for (int B = 0; B < Indirect.Length; B++)
                {
                    byte[] Block = new byte[SgiEfsFormat.BlockSize];
                    if (!ReadBlock(Indirect.Block + (uint)B, Block))
                        return null;
                    for (int J = 0; J < SgiEfsFormat.ExtentsPerBlock; J++)
                    {
                        if (Result.Count >= Inode.NumExtents)
                            break;
                        SgiEfsExtent Leaf = ReadDescriptor(Block, J * 8);
                        if (!ValidateLeafExtent(Leaf))
                            return null;
                        Result.Add(Leaf);
                    }
                    if (Result.Count >= Inode.NumExtents)
                        break;
                }
                if (Result.Count >= Inode.NumExtents)
                    break;
            }
            if (Result.Count < Inode.NumExtents)
                return null;
            return Result;
        }

        private bool ValidateLeafExtent(SgiEfsExtent Extent)
        {
            if (Extent.Magic != 0)
                return false;
            if (Extent.Length == 0)
                return false;
            return SgiEfsFormat.IsValidGeometryBlock(Extent.Block, Extent.Length, Sb.Size);
        }

        private byte[] ReadContent(InodeData Inode)
        {
            if (Inode.Size == 0)
                return Array.Empty<byte>();
            if (Inode.Size > Int32.MaxValue)
            {
                IsComplete = false;
                return null;
            }
            var Result = new byte[Inode.Size];
            if (Inode.Extents == null)
            {
                IsComplete = false;
                return Result;
            }
            var Sorted = new List<SgiEfsExtent>(Inode.Extents);
            Sorted.Sort((A, B) => A.Offset.CompareTo(B.Offset));
            byte[] Sector = new byte[SgiEfsFormat.BlockSize];
            long Size = Inode.Size;
            foreach (SgiEfsExtent Extent in Sorted)
            {
                for (int I = 0; I < Extent.Length; I++)
                {
                    long Logical = ((long)Extent.Offset + I) * SgiEfsFormat.BlockSize;
                    if (Logical >= Size)
                        break;
                    if (!ReadBlock(Extent.Block + (uint)I, Sector))
                        return Result;
                    int Take = (int)Math.Min(SgiEfsFormat.BlockSize, Size - Logical);
                    Buffer.BlockCopy(Sector, 0, Result, checked((int)Logical), Take);
                }
            }
            return Result;
        }

        private Node CreateNode(string Name, string Path, Node Parent, uint Ino, InodeData Inode)
        {
            FilesystemItemType Type;
            switch ((ushort)(Inode.Mode & SgiEfsFormat.ModeMask))
            {
                case SgiEfsFormat.ModeDir: Type = FilesystemItemType.Directory; break;
                case SgiEfsFormat.ModeFile: Type = FilesystemItemType.File; break;
                case SgiEfsFormat.ModeSymLink: Type = FilesystemItemType.SymLink; break;
                case SgiEfsFormat.ModeChar: Type = FilesystemItemType.Character; break;
                case SgiEfsFormat.ModeBlock: Type = FilesystemItemType.Block; break;
                case SgiEfsFormat.ModeFifo: Type = FilesystemItemType.Fifo; break;
                case SgiEfsFormat.ModeSocket: Type = FilesystemItemType.Socket; break;
                default: Type = FilesystemItemType.Unknown; break;
            }
            var Result = new Node
            {
                Name = Name,
                Path = Path,
                Parent = Parent,
                Type = Type,
                Ino = Ino,
                Perm = Inode.Mode & 0xFFFu,
                User = Inode.User,
                Group = Inode.Group,
                LinkCount = (uint)Math.Max(1, Inode.Links),
                Size = Inode.Size,
                Modified = SgiEfsFormat.UnixToTime(Inode.MT)
            };

            if (Type == FilesystemItemType.SymLink)
            {
                byte[] Target;
                if (Inode.NumExtents == 0)
                {
                    if (Inode.Size > 96u)
                        IsComplete = false;
                    int Len = (int)Math.Min(Inode.Size, 96u);
                    Target = new byte[Len];
                    Buffer.BlockCopy(Inode.Union, 0, Target, 0, Len);
                }
                else
                    Target = ReadContent(Inode) ?? Array.Empty<byte>();
                Result.Target = SgiEfsFormat.DecodeBytes(Target, 0, Target.Length);
                Result.Size = (uint)Target.Length;
            }
            else if ((Type == FilesystemItemType.Character) || (Type == FilesystemItemType.Block))
            {
                ushort OldDev = (ushort)((Inode.Union[0] << 8) | Inode.Union[1]);
                uint NewDev = ((uint)Inode.Union[2] << 24) | ((uint)Inode.Union[3] << 16) |
                    ((uint)Inode.Union[4] << 8) | Inode.Union[5];
                if (OldDev != 0xFFFF)
                {
                    Result.Major = ((uint)OldDev >> 8) & 0x7Fu;
                    Result.Minor = OldDev & 0xFFu;
                }
                else
                {
                    Result.Major = (NewDev >> 18) & 0x1FFu;
                    Result.Minor = NewDev & 0x3FFFFu;
                }
                Result.Size = 0;
            }
            else if (Type == FilesystemItemType.File)
                Result.Content = ReadContent(Inode) ?? Array.Empty<byte>();
            else if (Type == FilesystemItemType.Directory)
                Result.Size = 0;

            return Result;
        }

        private void BuildDirectory(Node Dir, uint DirIno, InodeData DirInode,
            HashSet<uint> Visiting, int Depth)
        {
            if (Depth > 64)
            {
                IsComplete = false;
                return;
            }
            if (!Visiting.Add(DirIno))
            {
                IsComplete = false;
                return;
            }
            try
            {
                byte[] Content = ReadContent(DirInode);
                if (Content == null)
                {
                    IsComplete = false;
                    return;
                }
                if ((DirInode.Size % SgiEfsFormat.BlockSize) != 0)
                    IsComplete = false;

                for (int BlockOff = 0; BlockOff + SgiEfsFormat.BlockSize <= Content.Length;
                    BlockOff += SgiEfsFormat.BlockSize)
                {
                    if (SgiEfsFormat.ReadBe16(Content, BlockOff) != SgiEfsFormat.DirMagic)
                    {
                        IsComplete = false;
                        continue;
                    }
                    int Slots = Content[BlockOff + 3];
                    if (Slots > SgiEfsFormat.BlockSize - SgiEfsFormat.DirectoryHeaderSize)
                    {
                        IsComplete = false;
                        continue;
                    }
                    for (int Slot = 0; Slot < Slots; Slot++)
                    {
                        int RawOffset = Content[BlockOff + 4 + Slot];
                        if (RawOffset == 0)
                            continue;
                        int EntryOffset = BlockOff + (RawOffset << 1);
                        if ((EntryOffset < BlockOff + 4) ||
                            (EntryOffset + 5 > BlockOff + SgiEfsFormat.BlockSize))
                        {
                            IsComplete = false;
                            continue;
                        }
                        uint ChildIno = SgiEfsFormat.ReadBe32(Content, EntryOffset);
                        int NameLen = Content[EntryOffset + 4];
                        if (NameLen == 0)
                            continue;
                        if (EntryOffset + 5 + NameLen > BlockOff + SgiEfsFormat.BlockSize)
                        {
                            IsComplete = false;
                            continue;
                        }
                        string Name = SgiEfsFormat.DecodeBytes(Content, EntryOffset + 5, NameLen);
                        if ((Name == ".") || (Name == ".."))
                            continue;
                        if ((ChildIno == 0) || (ChildIno >= TotalInodes))
                        {
                            IsComplete = false;
                            continue;
                        }
                        if (!ReadInode(ChildIno, out InodeData ChildInode))
                            continue;

                        string Path = Dir.Path.Length == 0 ? Name : Dir.Path + "/" + Name;
                        if (Nodes.ContainsKey(Path))
                        {
                            IsComplete = false;
                            continue;
                        }
                        Node Child = CreateNode(Name, Path, Dir, ChildIno, ChildInode);
                        if (Child.Type == FilesystemItemType.Unknown)
                        {
                            IsComplete = false;
                            continue;
                        }
                        Dir.Children.Add(Child);
                        Nodes[Path] = Child;
                        if (Child.Type == FilesystemItemType.Directory)
                            BuildDirectory(Child, ChildIno, ChildInode, Visiting, Depth + 1);
                    }
                }
            }
            finally
            {
                Visiting.Remove(DirIno);
            }
        }

        private static string Normalize(string Path)
        {
            if (String.IsNullOrEmpty(Path) || (Path == "/"))
                return "";
            var Parts = new List<string>();
            foreach (string Part in Path.Replace('\\', '/').Split('/'))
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
            string Norm = Normalize(Path);
            if (Norm == null)
                return null;
            Nodes.TryGetValue(Norm, out Node Result);
            return Result;
        }

        public FilesystemEntry[] ReadDir(string Path)
        {
            Node Dir = Resolve(Path);
            if ((Dir == null) || (Dir.Type != FilesystemItemType.Directory))
                return Array.Empty<FilesystemEntry>();
            var Result = new List<FilesystemEntry>(Dir.Children.Count);
            foreach (Node Child in Dir.Children)
            {
                uint Size = (Child.Type == FilesystemItemType.Directory) ? 0u : Child.Size;
                var Entry = new FilesystemEntry(Child.Type, Child.Path, Child.User, Child.Group,
                    Child.Perm, Size)
                {
                    Modified = Child.Modified,
                    InodeId = Child.Ino,
                    LinkCount = Child.LinkCount
                };
                Result.Add(Entry);
            }
            return Result.ToArray();
        }

        public byte[] Read(string Path)
        {
            Node Node = Resolve(Path);
            if ((Node == null) || (Node.Type != FilesystemItemType.File))
                return null;
            return Node.Content ?? Array.Empty<byte>();
        }

        public string ReadLink(string Path)
        {
            Node Node = Resolve(Path);
            return ((Node != null) && (Node.Type == FilesystemItemType.SymLink)) ? Node.Target : null;
        }

        public DeviceInfo ReadDevice(string Path)
        {
            Node Node = Resolve(Path);
            if ((Node == null) || ((Node.Type != FilesystemItemType.Character) &&
                (Node.Type != FilesystemItemType.Block)))
                return null;
            return new DeviceInfo(Node.Major, Node.Minor);
        }

        public bool TryGetRootFsItem(out uint User, out uint Group, out uint Mode)
        {
            User = Root.User;
            Group = Root.Group;
            Mode = Root.Perm;
            return true;
        }

        public string GetDirectoryIdentity(string Path)
        {
            Node Node = Resolve(Path);
            if ((Node == null) || (Node.Type != FilesystemItemType.Directory))
                return null;
            return "efs:" + Node.Ino;
        }
    }
}
