using System;
using System.Collections.Generic;
using System.Text;

namespace NyaFsMcuFs
{
    /// <summary>
    /// Apache Mynewt NFFS (Newtron Flash File System, on-disk version 1).
    ///
    /// Flash is split into areas; each area starts with a 24-byte header:
    /// magic[4] (B98A31E2 7FB0428C ACE08253 B185FC8E little-endian), u32
    /// length, u8 version (1), u8 GC sequence, u8 reserved, u8 area id
    /// (0xFF = scratch).  Non-scratch areas hold a byte-packed sequence of
    /// 20-byte-header records:
    ///   inode: id, parent_id, lastblock_id, u16 seq, u16 reserved,
    ///          u8 flags, u8 filename_len, u16 crc16, filename
    ///   block: id, inode_id, prev_id, u16 seq, u16 reserved,
    ///          u16 data_len, u16 crc16, data
    /// CRC-16/CCITT-FALSE (poly 0x1021, init 0) covers the first 18 bytes
    /// plus the filename/data.  Inode IDs 0..0x0FFFFFFF are directories,
    /// 0x10000000..0x7FFFFFFF files, 0x80000000..0xFFFFFFFE blocks; 0 is
    /// the root and 1 lost+found.  Higher record seq supersedes lower;
    /// deletion is an inode record with parent = 0xFFFFFFFF / flag 0x80.
    ///
    /// Reference: apache/mynewt-core fs/nffs (Apache-2.0), design.txt and
    /// nffs_restore.c.
    /// </summary>
    public sealed class NffsImage
    {
        public const int AreaHeaderSize = 24;
        public const int InodeHeaderSize = 20;
        public const int BlockHeaderSize = 20;
        public const int MaxNameLength = 256;
        public const int MaxBlockData = 2048;
        public const uint IdNone = 0xFFFFFFFFu;
        public const uint IdRoot = 0;
        public const byte AreaIdScratch = 0xFF;
        public const byte AreaVersion = 1;
        public const byte FlagDeleted = 0x80;
        public const uint DirIdLimit = 0x10000000u;
        public const uint FileIdLimit = 0x80000000u;
        public const long MaxSize = 64L * 1024 * 1024;

        public const uint AreaMagic0 = 0xB98A31E2u;
        public const uint AreaMagic1 = 0x7FB0428Cu;
        public const uint AreaMagic2 = 0xACE08253u;
        public const uint AreaMagic3 = 0xB185FC8Eu;

        public sealed class Area
        {
            public int Index;
            public uint Offset;
            public uint Length;
            public byte Version;
            public byte GcSeq;
            public byte Reserved;
            public byte Id;
            public bool IsScratch => Id == AreaIdScratch;
        }

        public sealed class Entry
        {
            public string Name;
            public string Path;
            public bool IsDirectory;
            public byte[] Content;
            public uint Id;
            public uint ParentId;
            public int Seq;
        }

        private sealed class DiskInode
        {
            public uint Id;
            public uint ParentId;
            public uint LastBlockId;
            public ushort Seq;
            public byte Flags;
            public byte[] NameBytes;
        }

        private sealed class DiskBlock
        {
            public uint Id;
            public uint InodeId;
            public uint PrevId;
            public ushort Seq;
            public byte[] Data;
        }

        private sealed class TreeNode
        {
            public uint Id;
            public uint ParentId;
            public uint LastBlockId;
            public string Name;
            public byte[] NameBytes;
            public bool IsDirectory;
            public List<TreeNode> Children = new List<TreeNode>();
        }

        public readonly byte[] Data;
        public readonly Area[] Areas;
        public readonly Entry[] Entries;
        public readonly bool Complete;

        public long TotalSize => Data.Length;

        private NffsImage(byte[] Data, Area[] Areas, Entry[] Entries, bool Complete)
        {
            this.Data = Data;
            this.Areas = Areas;
            this.Entries = Entries;
            this.Complete = Complete;
        }

        public static bool Detect(byte[] Data) => TryParse(Data) != null;

        public static ushort ReadU16(byte[] Data, int Offset) =>
            (ushort)(Data[Offset] | (Data[Offset + 1] << 8));

        public static uint ReadU32(byte[] Data, int Offset) =>
            (uint)(Data[Offset] | (Data[Offset + 1] << 8) |
                   (Data[Offset + 2] << 16) | (Data[Offset + 3] << 24));

        public static void WriteU16(byte[] Data, int Offset, ushort Value)
        {
            Data[Offset] = (byte)Value;
            Data[Offset + 1] = (byte)(Value >> 8);
        }

        public static void WriteU32(byte[] Data, int Offset, uint Value)
        {
            Data[Offset] = (byte)Value;
            Data[Offset + 1] = (byte)(Value >> 8);
            Data[Offset + 2] = (byte)(Value >> 16);
            Data[Offset + 3] = (byte)(Value >> 24);
        }

        public static ushort Crc16(byte[] Data, int Offset, int Length, ushort Initial = 0)
        {
            ushort Crc = Initial;
            for (int I = 0; I < Length; I++)
            {
                byte X = (byte)((Crc >> 8) ^ Data[Offset + I]);
                X ^= (byte)(X >> 4);
                Crc = (ushort)((Crc << 8) ^ (X << 12) ^ (X << 5) ^ X);
            }
            return Crc;
        }

        private static bool AreaMagicMatches(byte[] Data, int Offset)
        {
            return ReadU32(Data, Offset) == AreaMagic0 &&
                   ReadU32(Data, Offset + 4) == AreaMagic1 &&
                   ReadU32(Data, Offset + 8) == AreaMagic2 &&
                   ReadU32(Data, Offset + 12) == AreaMagic3;
        }

        private static bool CrcInode(byte[] Data, int Offset, int NameLength)
        {
            ushort Crc = Crc16(Data, Offset, 18);
            Crc = Crc16(Data, Offset + InodeHeaderSize, NameLength, Crc);
            return Crc == ReadU16(Data, Offset + 18);
        }

        private static bool CrcBlock(byte[] Data, int Offset, int DataLength)
        {
            ushort Crc = Crc16(Data, Offset, 18);
            Crc = Crc16(Data, Offset + BlockHeaderSize, DataLength, Crc);
            return Crc == ReadU16(Data, Offset + 18);
        }

        private static string DecodeName(byte[] Bytes, out bool Valid)
        {
            Valid = false;
            if (Bytes.Length == 0 || Bytes.Length > MaxNameLength)
                return null;
            foreach (byte B in Bytes)
                if (B == 0)
                    return null;
            try
            {
                string Name = new UTF8Encoding(false, true).GetString(Bytes);
                if ((Name == ".") || (Name == "..") || Name.Contains("/"))
                    return null;
                Valid = true;
                return Name;
            }
            catch
            {
                return null;
            }
        }

        private static string NormalizePath(string Path)
        {
            if (string.IsNullOrEmpty(Path))
                return "";
            Path = Path.Replace('\\', '/');
            while (Path.StartsWith("./"))
                Path = Path.Substring(2);
            while (Path.StartsWith("/"))
                Path = Path.Substring(1);
            while (Path.Contains("//"))
                Path = Path.Replace("//", "/");
            return Path.TrimEnd('/');
        }

        private static byte[] BuildFileContent(DiskInode Inode, Dictionary<uint, DiskBlock> Blocks,
            ref bool Complete)
        {
            if (Inode.LastBlockId == IdNone)
                return Array.Empty<byte>();

            var Chunks = new List<byte[]>();
            var Seen = new HashSet<uint>();
            uint Cur = Inode.LastBlockId;
            while (Cur != IdNone)
            {
                if (!Seen.Add(Cur))
                {
                    Complete = false;
                    return null;
                }
                if (!Blocks.TryGetValue(Cur, out DiskBlock Block))
                {
                    Complete = false;
                    return null;
                }
                if (Block.InodeId != Inode.Id)
                {
                    Complete = false;
                    return null;
                }
                Chunks.Add(Block.Data);
                Cur = Block.PrevId;
            }

            long Total = 0;
            foreach (var Chunk in Chunks)
            {
                Total += Chunk.Length;
                if (Total > Int32.MaxValue)
                {
                    Complete = false;
                    return null;
                }
            }
            byte[] Data = new byte[(int)Total];
            int Pos = 0;
            for (int I = Chunks.Count - 1; I >= 0; I--)
            {
                Buffer.BlockCopy(Chunks[I], 0, Data, Pos, Chunks[I].Length);
                Pos += Chunks[I].Length;
            }
            return Data;
        }

        public static NffsImage TryParse(byte[] Data)
        {
            if ((Data == null) || (Data.Length < 2 * 32) || (Data.Length > MaxSize))
                return null;

            // Parse contiguous area headers from offset 0.
            var Areas = new List<Area>();
            long Pos = 0;
            while (Pos < Data.Length)
            {
                if ((Pos + AreaHeaderSize > Data.Length) || !AreaMagicMatches(Data, (int)Pos))
                    return null;
                int At = (int)Pos;
                uint Length = ReadU32(Data, At + 16);
                byte Version = Data[At + 20];
                if ((Length < AreaHeaderSize) || (Pos + Length > Data.Length) ||
                    (Version != AreaVersion) || (Areas.Count >= 256))
                    return null;
                Areas.Add(new Area
                {
                    Index = Areas.Count,
                    Offset = (uint)Pos,
                    Length = Length,
                    Version = Version,
                    GcSeq = Data[At + 21],
                    Reserved = Data[At + 22],
                    Id = Data[At + 23]
                });
                Pos += Length;
            }
            if ((Pos != Data.Length) || (Areas.Count < 2))
                return null;

            // Exactly one scratch area, at least as large as every data area,
            // unique non-scratch IDs.
            Area Scratch = null;
            var Ids = new HashSet<byte>();
            var Complete = true;
            foreach (var A in Areas)
            {
                if (A.IsScratch)
                {
                    if (Scratch != null)
                        return null;
                    Scratch = A;
                }
                else if (!Ids.Add(A.Id))
                {
                    Complete = false;
                }
            }
            if (Scratch == null)
                return null;
            foreach (var A in Areas)
                if (A.Length > Scratch.Length)
                    return null;

            var Inodes = new Dictionary<uint, DiskInode>();
            var Blocks = new Dictionary<uint, DiskBlock>();

            foreach (var Area in Areas)
            {
                if (Area.IsScratch)
                    continue;

                int AreaEnd = checked((int)(Area.Offset + Area.Length));
                int P = checked((int)Area.Offset + AreaHeaderSize);
                while (P + 20 <= AreaEnd)
                {
                    uint Id = ReadU32(Data, P);
                    if (Id == IdNone)
                        break;

                    if (Id < FileIdLimit)
                    {
                        byte NameLength = Data[P + 17];
                        if ((NameLength > MaxNameLength) || (P + 20 + NameLength > AreaEnd))
                        {
                            Complete = false;
                            P++;
                            continue;
                        }
                        if (!CrcInode(Data, P, NameLength))
                        {
                            Complete = false;
                            P++;
                            continue;
                        }
                        var RawName = new byte[NameLength];
                        if (NameLength > 0)
                            Buffer.BlockCopy(Data, P + 20, RawName, 0, NameLength);
                        var Record = new DiskInode
                        {
                            Id = Id,
                            ParentId = ReadU32(Data, P + 4),
                            LastBlockId = ReadU32(Data, P + 8),
                            Seq = ReadU16(Data, P + 12),
                            Flags = Data[P + 16],
                            NameBytes = RawName
                        };
                        if (Inodes.TryGetValue(Id, out DiskInode Existing))
                        {
                            if (Record.Seq > Existing.Seq)
                                Inodes[Id] = Record;
                            else if (Record.Seq == Existing.Seq)
                                Complete = false;
                        }
                        else
                        {
                            Inodes[Id] = Record;
                        }
                        P += 20 + NameLength;
                    }
                    else
                    {
                        ushort DataLength = ReadU16(Data, P + 16);
                        if ((DataLength > MaxBlockData) || (P + 20 + DataLength > AreaEnd))
                        {
                            Complete = false;
                            P++;
                            continue;
                        }
                        if (!CrcBlock(Data, P, DataLength))
                        {
                            Complete = false;
                            P++;
                            continue;
                        }
                        var Raw = new byte[DataLength];
                        if (DataLength > 0)
                            Buffer.BlockCopy(Data, P + 20, Raw, 0, DataLength);
                        var Record = new DiskBlock
                        {
                            Id = Id,
                            InodeId = ReadU32(Data, P + 4),
                            PrevId = ReadU32(Data, P + 8),
                            Seq = ReadU16(Data, P + 12),
                            Data = Raw
                        };
                        if (Blocks.TryGetValue(Id, out DiskBlock Existing))
                        {
                            if (Record.Seq > Existing.Seq)
                                Blocks[Id] = Record;
                            else if (Record.Seq == Existing.Seq)
                                Complete = false;
                        }
                        else
                        {
                            Blocks[Id] = Record;
                        }
                        P += 20 + DataLength;
                    }
                }
            }

            if (!Inodes.TryGetValue(IdRoot, out DiskInode RootRecord) ||
                ((RootRecord.Flags & FlagDeleted) != 0) ||
                (RootRecord.ParentId != IdNone) || (RootRecord.NameBytes.Length != 0))
                return null;

            // Build candidate node records (latest inode per id).
            var Nodes = new Dictionary<uint, TreeNode>();
            var DeletedIds = new HashSet<uint>();
            var Root = new TreeNode
            {
                Id = IdRoot,
                ParentId = IdNone,
                LastBlockId = IdNone,
                Name = "",
                NameBytes = Array.Empty<byte>(),
                IsDirectory = true
            };
            Nodes[IdRoot] = Root;

            foreach (var Inode in Inodes.Values)
            {
                if (Inode.Id == IdRoot)
                    continue;

                if (((Inode.Flags & FlagDeleted) != 0) || (Inode.ParentId == IdNone))
                {
                    DeletedIds.Add(Inode.Id);
                    continue;
                }

                bool IsDir = Inode.Id < DirIdLimit;
                if ((!IsDir) && (Inode.Id >= FileIdLimit))
                    continue;

                string Name = DecodeName(Inode.NameBytes, out bool ValidName);
                if (!ValidName)
                {
                    Complete = false;
                    continue;
                }

                Nodes[Inode.Id] = new TreeNode
                {
                    Id = Inode.Id,
                    ParentId = Inode.ParentId,
                    LastBlockId = Inode.LastBlockId,
                    Name = Name,
                    NameBytes = Inode.NameBytes,
                    IsDirectory = IsDir
                };
            }

            // Attach nodes to existing directory parents.
            var Children = new Dictionary<uint, List<TreeNode>>();
            foreach (var Node in Nodes.Values)
            {
                if (Node.Id == IdRoot)
                    continue;
                if (!Children.TryGetValue(Node.ParentId, out List<TreeNode> List))
                {
                    List = new List<TreeNode>();
                    Children[Node.ParentId] = List;
                }
                List.Add(Node);
            }

            var Entries = new List<Entry>();
            var Visited = new HashSet<uint>();
            var Reached = new HashSet<uint>();

            void Walk(TreeNode Dir, string DirPath, int Depth)
            {
                if (!Visited.Add(Dir.Id) || (Depth > 64))
                {
                    Complete = false;
                    return;
                }
                if (!Children.TryGetValue(Dir.Id, out List<TreeNode> List))
                    return;

                List.Sort((A, B) => CompareBytes(A.NameBytes, B.NameBytes));
                var Names = new HashSet<string>(StringComparer.Ordinal);
                foreach (var Child in List)
                {
                    if (!Names.Add(Child.Name))
                    {
                        Complete = false;
                        continue;
                    }
                    Reached.Add(Child.Id);
                    string Path = (DirPath.Length == 0) ? Child.Name : DirPath + "/" + Child.Name;

                    if (Child.IsDirectory)
                    {
                        if (Child.LastBlockId != IdNone)
                        {
                            // Directory inodes do not have data blocks; ignore the field.
                        }
                        Entries.Add(new Entry
                        {
                            Name = Child.Name,
                            Path = Path,
                            IsDirectory = true,
                            Content = Array.Empty<byte>(),
                            Id = Child.Id,
                            ParentId = Child.ParentId,
                            Seq = Inodes.TryGetValue(Child.Id, out DiskInode DI) ? DI.Seq : 0
                        });
                        Walk(Child, Path, Depth + 1);
                    }
                    else
                    {
                        if (!Inodes.TryGetValue(Child.Id, out DiskInode Inode))
                        {
                            Complete = false;
                            continue;
                        }
                        byte[] Content = BuildFileContent(Inode, Blocks, ref Complete);
                        if (Content == null)
                            continue;
                        Entries.Add(new Entry
                        {
                            Name = Child.Name,
                            Path = Path,
                            IsDirectory = false,
                            Content = Content,
                            Id = Child.Id,
                            ParentId = Child.ParentId,
                            Seq = Inode.Seq
                        });
                    }
                }
            }

            Walk(Root, "", 0);

            // Inodes unreachable from the root: ignore children of deleted
            // directories, flag genuinely orphaned/dangling records.
            foreach (var Node in Nodes.Values)
            {
                if ((Node.Id == IdRoot) || Reached.Contains(Node.Id))
                    continue;
                uint Parent = Node.ParentId;
                bool UnderDeleted = false;
                var SeenParents = new HashSet<uint>();
                while ((Parent != IdRoot) && SeenParents.Add(Parent))
                {
                    if (DeletedIds.Contains(Parent))
                    {
                        UnderDeleted = true;
                        break;
                    }
                    if (!Inodes.TryGetValue(Parent, out DiskInode ParentInode) ||
                        ((ParentInode.Flags & FlagDeleted) != 0) ||
                        (ParentInode.ParentId == IdNone))
                    {
                        UnderDeleted = true;
                        break;
                    }
                    Parent = ParentInode.ParentId;
                }
                if (!UnderDeleted)
                    Complete = false;
            }

            return new NffsImage(Data, Areas.ToArray(), Entries.ToArray(), Complete);
        }

        private static int CompareBytes(byte[] A, byte[] B)
        {
            int Len = Math.Min(A.Length, B.Length);
            for (int I = 0; I < Len; I++)
            {
                if (A[I] != B[I])
                    return A[I] < B[I] ? -1 : 1;
            }
            return A.Length.CompareTo(B.Length);
        }

        public static string Normalize(string Path) => NormalizePath(Path);
    }
}
