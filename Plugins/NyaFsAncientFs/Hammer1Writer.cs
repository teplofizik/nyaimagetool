using NyaFs;
using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Items;
using NyaFs.Filesystem.Universal.Types;
using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Elements.Fs;
using NyaFs.ImageFormat.Elements.Fs.Writer;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace NyaFsAncientFs
{
    /// <summary>
    /// Writes a fresh DragonFly BSD HAMMER (HAMMER1) volume.
    /// The minimal supported volume is 64 MiB (reduced 8 MiB UNDO FIFO,
    /// analogous to newfs_hammer -f -u 8m).
    /// </summary>
    public sealed class Hammer1Writer : Writer
    {
        private const ulong Tid = 0x100000001UL;
        private const ulong VolNextTid = 0x100000000UL;

        private sealed class WEntry
        {
            public string Name;
            public byte[] NameBytes;
            public WNode Target;
            public bool StoreInode;
        }

        private sealed class WNode
        {
            public string Name;
            public byte[] NameBytes;
            public long ObjectId;
            public byte ObjType;
            public bool IsDir;
            public uint Uid;
            public uint Gid;
            public uint Mode;
            public uint RMajor;
            public uint RMinor;
            public DateTime Created;
            public DateTime Modified;
            public byte[] Content;
            public string LinkTarget;
            public WNode Parent;
            public List<WEntry> Entries = new List<WEntry>();
            public int RefCount;
        }

        private sealed class HRecord
        {
            public Hammer1BaseElm Base;
            public byte[] Data;
            public bool IsInode;
            public int Zone; // 9 meta, 10 large data, 11 small data
            public ulong DataOffset;
            public uint DataCrc;
            public int DataLen => Data?.Length ?? 0;
        }

        private sealed class BNode
        {
            public bool IsLeaf;
            public bool IsRoot;
            public List<HRecord> Records;
            public List<BNode> Children;
            public BNode Parent;
            public Hammer1BaseElm FirstBase;
            public Hammer1BaseElm UpperBase;
            public ulong ZoneOffset;
            public ulong OffsetZone2;
        }

        private sealed class Plan
        {
            public byte[] Image;
            public long VolumeSize;
            public long BufEnd;
            public int UsableBlocks;
            public int UndoBlocks;
            public int BtreeBb;
            public int MetaBb;
            public int LargeBb = -1;
            public int SmallBb = -1;
            public int NodeCount;
            public long MetaUsed;
            public long LargeUsed;
            public long SmallUsed;
            public int FreeBigBlocks;
            public string Label;
            public Hammer1VolumeHeader Header;
            public List<WNode> Nodes = new List<WNode>();
            public List<WNode> Canonical = new List<WNode>();
            public Dictionary<ulong, WNode> Hardlinks = new Dictionary<ulong, WNode>();
            public List<HRecord> Records = new List<HRecord>();
            public List<BNode> AllNodes = new List<BNode>();
            public BNode Root;
            public byte[] Layer1;
            public byte[] Layer2;
        }

        public override void WriteFs(LinuxFilesystem Fs)
        {
            LastImage = null;
            if (!Build(Fs, true, out Plan P, out string Error))
                throw new InvalidOperationException(Error);
            if (P.Image == null)
                throw new InvalidOperationException("HAMMER1: image was not built");
            LastImage = P.Image;
        }

        public override byte[] RawStream => LastImage;
        private byte[] LastImage;

        public override bool CheckFilesystem(LinuxFilesystem Fs)
        {
            if (Build(Fs, false, out _, out string Error))
                return true;
            Log.Error(0, Error);
            return false;
        }

        private static bool Fail(out string Error, string Message)
        {
            Error = Message;
            return false;
        }

        private static bool TryParseSize(string Text, out long Value)
        {
            Value = 0;
            if (String.IsNullOrWhiteSpace(Text))
                return false;
            string T = Text.Trim();
            long Mul = 1;
            char C = System.Char.ToUpperInvariant(T[T.Length - 1]);
            if (C == 'K' || C == 'M' || C == 'G')
            {
                Mul = C == 'K' ? 1024L : (C == 'M' ? 1024L * 1024 : 1024L * 1024 * 1024);
                T = T.Substring(0, T.Length - 1);
            }
            long N;
            if (!Int64.TryParse(T, out N) || N < 0)
                return false;
            try
            {
                Value = checked(N * Mul);
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static DateTime EffectiveCreated(DateTime Created, DateTime Modified) =>
            Created != DateTime.MinValue ? Created : Modified;

        private static bool ValidateName(string Name, out byte[] Bytes, out string Error)
        {
            Bytes = null;
            Error = null;
            if (String.IsNullOrEmpty(Name))
                return Fail(out Error, "HAMMER1: empty file name");
            if (Name == "." || Name == "..")
                return Fail(out Error, "HAMMER1: invalid file name '" + Name + "'");
            if (Name.IndexOf('/') >= 0 || Name.IndexOf('\0') >= 0)
                return Fail(out Error, "HAMMER1: invalid file name '" + Name + "'");
            Bytes = Encoding.UTF8.GetBytes(Name);
            if (Bytes.Length < 1 || Bytes.Length > 255)
                return Fail(out Error, "HAMMER1: name is too long (max 255 UTF-8 bytes): " + Name);
            return true;
        }

        private static byte MapObj(FilesystemItemType Type)
        {
            switch (Type)
            {
                case FilesystemItemType.Directory: return Hammer1Format.ObjDirectory;
                case FilesystemItemType.File: return Hammer1Format.ObjRegFile;
                case FilesystemItemType.SymLink: return Hammer1Format.ObjSoftLink;
                case FilesystemItemType.Character: return Hammer1Format.ObjCharDev;
                case FilesystemItemType.Block: return Hammer1Format.ObjBlockDev;
                case FilesystemItemType.Fifo: return Hammer1Format.ObjFifo;
                case FilesystemItemType.Socket: return Hammer1Format.ObjSocket;
                default: return 0;
            }
        }

        private static bool Build(LinuxFilesystem Fs, bool Emit, out Plan P, out string Error)
        {
            P = null;
            Error = null;
            if (Fs == null)
                return Fail(out Error, "HAMMER1: no filesystem");

            string Label = Fs.GetFilesystemOption("hammer1", "label", "HAMMER");
            if (Label == null)
                Label = "HAMMER";
            byte[] LabelBytes = Encoding.UTF8.GetBytes(Label);
            if (LabelBytes.Length < 1 || LabelBytes.Length > 63 ||
                Label.IndexOf('\0') >= 0)
                return Fail(out Error, "HAMMER1: invalid volume label");

            long VolumeSize = 0;
            string SizeOpt = Fs.GetFilesystemOption("hammer1", "size", "0");
            if (!String.IsNullOrEmpty(SizeOpt) && SizeOpt != "0")
            {
                if (!TryParseSize(SizeOpt, out VolumeSize))
                    return Fail(out Error, "HAMMER1: invalid volume size option");
            }
            else if (Fs.FsSize > 0)
            {
                VolumeSize = Fs.FsSize;
            }
            else
            {
                VolumeSize = Hammer1Format.MinVolumeSize;
            }

            if (VolumeSize < Hammer1Format.MinVolumeSize || VolumeSize > Hammer1Format.MaxVolumeSize)
                return Fail(out Error, "HAMMER1: volume size must be between 64 MiB and 512 MiB");
            long BufEnd = VolumeSize & ~(long)(Hammer1Format.BufSize - 1);
            if (BufEnd <= Hammer1Format.BufBeg + 4L * Hammer1Format.BigBlockSize)
                return Fail(out Error, "HAMMER1: volume is too small");
            int Usable = (int)((BufEnd - Hammer1Format.BufBeg) / Hammer1Format.BigBlockSize);

            int UndoBlocks = 1;
            string UndoOpt = Fs.GetFilesystemOption("hammer1", "undo", "0");
            if (!String.IsNullOrEmpty(UndoOpt) && UndoOpt != "0")
            {
                long UndoBytes;
                if (!TryParseSize(UndoOpt, out UndoBytes) ||
                    UndoBytes < Hammer1Format.BigBlockSize ||
                    UndoBytes > 128L * Hammer1Format.BigBlockSize ||
                    (UndoBytes % Hammer1Format.BigBlockSize) != 0)
                    return Fail(out Error, "HAMMER1: undo size must be 8..1024 MiB in 8 MiB units");
                UndoBlocks = (int)(UndoBytes / Hammer1Format.BigBlockSize);
            }

            var C = new Plan
            {
                VolumeSize = VolumeSize,
                BufEnd = BufEnd,
                UsableBlocks = Usable,
                UndoBlocks = UndoBlocks,
                Label = Label
            };
            P = C;

            if (Fs.Fs.Root.Xattrs.Count != 0)
                return Fail(out Error, "HAMMER1: xattrs are not supported");

            var Root = new WNode
            {
                Name = "",
                ObjectId = 1,
                ObjType = Hammer1Format.ObjDirectory,
                IsDir = true,
                Uid = Fs.Fs.Root.User,
                Gid = Fs.Fs.Root.Group,
                Mode = Fs.Fs.Root.Mode & 0xFFF,
                Created = Fs.Fs.Root.Created,
                Modified = Fs.Fs.Root.Modified
            };
            C.Nodes.Add(Root);
            C.Canonical.Add(Root);

            long NextId = 2;
            if (!BuildChildren(C, Root, Fs.Fs.Root.Items, 0, ref NextId, out Error))
                return false;

            try
            {
                BuildRecords(C, Root);
                bool NeedLarge = C.Records.Any(R => R.Zone == Hammer1Format.ZoneLargeData);
                bool NeedSmall = C.Records.Any(R => R.Zone == Hammer1Format.ZoneSmallData);
                int NextBb = 2 + UndoBlocks;
                C.BtreeBb = NextBb++;
                C.MetaBb = NextBb++;
                if (NeedLarge) C.LargeBb = NextBb++;
                if (NeedSmall) C.SmallBb = NextBb++;
                if (NextBb > C.UsableBlocks)
                    throw new InvalidOperationException("content does not fit in the volume");
                C.FreeBigBlocks = C.UsableBlocks - NextBb;

                AllocateRecordData(C);
                BuildBTree(C);
                C.Header = BuildVolumeHeader(C);
                if (Emit)
                    EmitImage(C, Fs);
            }
            catch (Exception Ex)
            {
                Error = "HAMMER1: " + Ex.Message;
                return false;
            }
            return true;
        }

        private static bool BuildChildren(Plan C, WNode Parent, IEnumerable<FilesystemItem> Items,
            int Depth, ref long NextId, out string Error)
        {
            Error = null;
            if (Depth > 64)
                return Fail(out Error, "HAMMER1: directory depth exceeds 64");
            var Seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var Item in Items)
            {
                string Name = Item.ShortFilename;
                if (!ValidateName(Name, out byte[] NameBytes, out Error))
                    return false;
                if (!Seen.Add(Name))
                    return Fail(out Error, "HAMMER1: duplicate name '" + Name + "'");
                if (Item.Xattrs.Count != 0)
                    return Fail(out Error, "HAMMER1: xattrs are not supported");
                if (Item.HardlinkId.HasValue && Item.ItemType == FilesystemItemType.Directory)
                    return Fail(out Error, "HAMMER1: hardlinks to directories are not supported");

                if (Item.HardlinkId.HasValue && C.Hardlinks.TryGetValue(Item.HardlinkId.Value, out WNode Existing))
                {
                    if (Existing.ObjType != MapObj(Item.ItemType))
                        return Fail(out Error, "HAMMER1: hardlink type mismatch for '" + Name + "'");
                    Existing.RefCount++;
                    Parent.Entries.Add(new WEntry { Name = Name, NameBytes = NameBytes, Target = Existing, StoreInode = false });
                    continue;
                }

                var Node = new WNode
                {
                    Name = Name,
                    NameBytes = NameBytes,
                    ObjectId = NextId++,
                    ObjType = MapObj(Item.ItemType),
                    Uid = Item.User,
                    Gid = Item.Group,
                    Mode = Item.Mode & 0xFFF,
                    Created = Item.Created,
                    Modified = Item.Modified,
                    Parent = Parent,
                    RefCount = 1
                };
                Node.IsDir = Node.ObjType == Hammer1Format.ObjDirectory;
                switch (Item.ItemType)
                {
                    case FilesystemItemType.File:
                        Node.Content = ((NyaFs.Filesystem.Universal.Items.File)Item).Content ?? Array.Empty<byte>();
                        break;
                    case FilesystemItemType.SymLink:
                        {
                            string Target = ((SymLink)Item).Target;
                            if (String.IsNullOrEmpty(Target) || Target.IndexOf('\0') >= 0)
                                return Fail(out Error, "HAMMER1: invalid symlink target for '" + Name + "'");
                            byte[] TB = Encoding.UTF8.GetBytes(Target);
                            if (TB.Length > 65535)
                                return Fail(out Error, "HAMMER1: symlink target is too long for '" + Name + "'");
                            Node.LinkTarget = Target;
                            break;
                        }
                    case FilesystemItemType.Character:
                        {
                            var D = (NyaFs.Filesystem.Universal.Items.Char)Item;
                            Node.RMajor = D.Major;
                            Node.RMinor = D.Minor;
                            break;
                        }
                    case FilesystemItemType.Block:
                        {
                            var D = (NyaFs.Filesystem.Universal.Items.Block)Item;
                            Node.RMajor = D.Major;
                            Node.RMinor = D.Minor;
                            break;
                        }
                }
                if (Item.HardlinkId.HasValue)
                    C.Hardlinks[Item.HardlinkId.Value] = Node;
                C.Nodes.Add(Node);
                C.Canonical.Add(Node);
                Parent.Entries.Add(new WEntry { Name = Name, NameBytes = NameBytes, Target = Node, StoreInode = true });
                if (Node.IsDir)
                {
                    if (!BuildChildren(C, Node, ((Dir)Item).Items, Depth + 1, ref NextId, out Error))
                        return false;
                }
            }
            return true;
        }

        private static HRecord AddRecord(Plan C, uint Loc, long ObjId, ushort RecType, long Key,
            byte ObjType, byte[] Data, bool IsInode, int Zone)
        {
            var R = new HRecord
            {
                Base = new Hammer1BaseElm
                {
                    Localization = Loc,
                    ObjId = ObjId,
                    RecType = RecType,
                    Key = Key,
                    ObjType = ObjType,
                    BType = Hammer1Format.BtreeTypeRecord,
                    CreateTid = Tid,
                    DeleteTid = 0
                },
                Data = Data,
                IsInode = IsInode,
                Zone = Zone
            };
            C.Records.Add(R);
            return R;
        }

        private static void BuildRecords(Plan C, WNode Root)
        {
            // Inode records (localization 1, rec_type INODE, key 0).
            foreach (WNode N in C.Canonical)
            {
                var I = new Hammer1InodeData
                {
                    Version = 1,
                    Mode = (ushort)(N.Mode & 0xFFF),
                    UFlags = 0,
                    RMajor = N.RMajor,
                    RMinor = N.RMinor,
                    CTime = Hammer1Format.ToMicros(EffectiveCreated(N.Created, N.Modified)),
                    ParentObjId = N.Parent != null ? N.Parent.ObjectId : 0,
                    ObjType = N.ObjType,
                    CapFlags = N.IsDir ? Hammer1Format.CapDirDefault : (byte)0,
                    NLinks = (ulong)Math.Max(1, N.RefCount),
                    Size = N.IsDir ? 0UL : (N.ObjType == Hammer1Format.ObjSoftLink ?
                        (ulong)Encoding.UTF8.GetByteCount(N.LinkTarget ?? "") :
                        (ulong)(N.Content?.Length ?? 0)),
                    MTime = Hammer1Format.ToMicros(N.Modified),
                    ATime = Hammer1Format.ToMicros(N.Modified)
                };
                if (N.ObjType == Hammer1Format.ObjSoftLink && N.LinkTarget != null)
                {
                    byte[] TB = Encoding.UTF8.GetBytes(N.LinkTarget);
                    if (TB.Length <= 24)
                    {
                        Buffer.BlockCopy(TB, 0, I.ExtSymlink, 0, TB.Length);
                    }
                }
                Hammer1Format.SetUuidUid(I.Uid, 0, N.Uid);
                Hammer1Format.SetUuidUid(I.Gid, 0, N.Gid);
                AddRecord(C, Hammer1Format.LocInode, N.ObjectId, Hammer1Format.RectypeInode, 0,
                    N.ObjType, I.Serialize(), true, Hammer1Format.ZoneMeta);

                if (N.ObjType == Hammer1Format.ObjSoftLink && N.LinkTarget != null)
                {
                    byte[] TB = Encoding.UTF8.GetBytes(N.LinkTarget);
                    if (TB.Length > 24)
                    {
                        AddRecord(C, Hammer1Format.LocMisc, N.ObjectId, Hammer1Format.RectypeFix,
                            Hammer1Format.FixKeySymlink, N.ObjType, TB, false, Hammer1Format.ZoneMeta);
                    }
                }
                if (N.IsDir && N == Root)
                {
                    var Pfs = new Hammer1PfsData
                    {
                        SyncLowTid = 1,
                        SyncBegTid = 0,
                        SyncEndTid = 0,
                        Label = C.Label
                    };
                    Buffer.BlockCopy(Hammer1Format.DefaultFsId, 0, Pfs.SharedUuid, 0, 16);
                    Buffer.BlockCopy(Hammer1Format.DefaultFsId, 0, Pfs.UniqueUuid, 0, 16);
                    AddRecord(C, Hammer1Format.LocMisc, 1, Hammer1Format.RectypePfs, 0,
                        Hammer1Format.ObjDirectory, Pfs.Serialize(), false, Hammer1Format.ZoneMeta);
                }
            }

            // Directory entries (localization 1 for v7 dirs with DIR_LOCAL_INO).
            foreach (WNode Dir in C.Canonical.Where(N => N.IsDir))
            {
                var UsedKeys = new HashSet<long>();
                foreach (var E in Dir.Entries)
                {
                    long Key;
                    ulong KeyU = Hammer1Format.NameKey1(E.NameBytes);
                    Key = (long)KeyU;
                    while (!UsedKeys.Add(Key))
                    {
                        Key++;
                        if (Key <= 0)
                            throw new InvalidOperationException("directory namekey collision overflow");
                    }
                    byte[] Data = new byte[16 + E.NameBytes.Length];
                    Hammer1Format.WriteI64(Data, 0, E.Target.ObjectId);
                    Hammer1Format.WriteU32(Data, 8, 0); // child PFS localization 0
                    Hammer1Format.WriteU32(Data, 12, 0);
                    Buffer.BlockCopy(E.NameBytes, 0, Data, 16, E.NameBytes.Length);
                    AddRecord(C, Hammer1Format.LocInode, Dir.ObjectId, Hammer1Format.RectypeDirentry,
                        Key, E.Target.ObjType, Data, false, Hammer1Format.ZoneMeta);
                }
            }

            // File data records, 16 KiB chunks; data key is the end offset.
            foreach (WNode N in C.Canonical.Where(N => N.ObjType == Hammer1Format.ObjRegFile))
            {
                byte[] Content = N.Content ?? Array.Empty<byte>();
                int Pos = 0;
                while (Pos < Content.Length)
                {
                    int Len = Math.Min(Hammer1Format.BufSize, Content.Length - Pos);
                    byte[] Chunk = new byte[Len];
                    Buffer.BlockCopy(Content, Pos, Chunk, 0, Len);
                    int Zone = Len >= Hammer1Format.BufSize ? Hammer1Format.ZoneLargeData : Hammer1Format.ZoneSmallData;
                    AddRecord(C, Hammer1Format.LocMisc, N.ObjectId, Hammer1Format.RectypeData,
                        Pos + Len, N.ObjType, Chunk, false, Zone);
                    Pos += Len;
                }
            }
        }

        private static void AllocateRecordData(Plan C)
        {
            long MetaRel = 0;
            long LargeRel = 0;
            long SmallRel = 0;
            foreach (HRecord R in C.Records)
            {
                int Len = R.Data.Length;
                if (R.Zone == Hammer1Format.ZoneMeta)
                {
                    MetaRel = (MetaRel + 15) & ~15L;
                    if (MetaRel + Len > Hammer1Format.BigBlockSize)
                        throw new InvalidOperationException("metadata does not fit in one 8 MiB zone");
                    R.DataOffset = Hammer1Format.EncodeZone(Hammer1Format.ZoneMeta, 0,
                        (ulong)(C.MetaBb * Hammer1Format.BigBlockSize + MetaRel));
                    MetaRel = (MetaRel + Len + 15) & ~15L;
                    R.DataCrc = R.IsInode
                        ? Hammer1Format.DataCrc(7, R.Data, 0, 112)
                        : Hammer1Format.DataCrc(7, R.Data, 0, Len);
                }
                else if (R.Zone == Hammer1Format.ZoneLargeData)
                {
                    LargeRel = (LargeRel + 15) & ~15L;
                    if (LargeRel + Len > Hammer1Format.BigBlockSize)
                        throw new InvalidOperationException("large data does not fit in one 8 MiB zone");
                    R.DataOffset = Hammer1Format.EncodeZone(Hammer1Format.ZoneLargeData, 0,
                        (ulong)(C.LargeBb * Hammer1Format.BigBlockSize + LargeRel));
                    LargeRel = (LargeRel + Len + 15) & ~15L;
                    R.DataCrc = Hammer1Format.DataCrc(7, R.Data, 0, Len);
                }
                else
                {
                    SmallRel = (SmallRel + 15) & ~15L;
                    if (SmallRel + Len > Hammer1Format.BigBlockSize)
                        throw new InvalidOperationException("small data does not fit in one 8 MiB zone");
                    R.DataOffset = Hammer1Format.EncodeZone(Hammer1Format.ZoneSmallData, 0,
                        (ulong)(C.SmallBb * Hammer1Format.BigBlockSize + SmallRel));
                    SmallRel = (SmallRel + Len + 15) & ~15L;
                    R.DataCrc = Hammer1Format.DataCrc(7, R.Data, 0, Len);
                }
            }
            C.MetaUsed = MetaRel;
            C.LargeUsed = LargeRel;
            C.SmallUsed = SmallRel;
        }

        private static Hammer1BaseElm RootBeg() => new Hammer1BaseElm
        {
            Localization = 0,
            ObjId = long.MinValue,
            Key = long.MinValue,
            CreateTid = 1,
            DeleteTid = 1,
            RecType = 0,
            ObjType = 0,
            BType = 0
        };

        private static Hammer1BaseElm RootEnd() => new Hammer1BaseElm
        {
            Localization = 0xFFFFFFFFU,
            ObjId = long.MaxValue,
            Key = long.MaxValue,
            CreateTid = UInt64.MaxValue,
            DeleteTid = 0,
            RecType = 0xFFFF,
            ObjType = 0,
            BType = 0
        };

        private static void BuildBTree(Plan C)
        {
            var Sorted = C.Records.OrderBy(R => R.Base, Comparer<Hammer1BaseElm>.Create((A, B) => A.CompareTo(B))).ToList();
            for (int I = 1; I < Sorted.Count; I++)
            {
                if (Sorted[I - 1].Base.CompareTo(Sorted[I].Base) >= 0)
                    throw new InvalidOperationException("duplicate or unsorted B-tree record");
            }
            C.Records = Sorted;
            var Current = new List<BNode>();
            for (int I = 0; I < Sorted.Count; I += Hammer1Format.BtreeLeafElms)
            {
                int End = Math.Min(I + Hammer1Format.BtreeLeafElms, Sorted.Count);
                var Leaf = new BNode
                {
                    IsLeaf = true,
                    Records = Sorted.GetRange(I, End - I),
                    FirstBase = Sorted[I].Base.Clone()
                };
                Current.Add(Leaf);
                C.AllNodes.Add(Leaf);
            }
            while (Current.Count > 1)
            {
                var Parents = new List<BNode>();
                for (int I = 0; I < Current.Count; I += Hammer1Format.BtreeIntElms)
                {
                    int End = Math.Min(I + Hammer1Format.BtreeIntElms, Current.Count);
                    var P = new BNode
                    {
                        IsLeaf = false,
                        Children = Current.GetRange(I, End - I),
                        FirstBase = Current[I].FirstBase.Clone()
                    };
                    foreach (var Ch in P.Children)
                        Ch.Parent = P;
                    Parents.Add(P);
                }
                for (int I = 0; I < Parents.Count; I++)
                {
                    Parents[I].UpperBase = (I + 1 < Parents.Count)
                        ? Parents[I + 1].FirstBase.Clone()
                        : RootEnd();
                }
                foreach (var P in Parents)
                    C.AllNodes.Add(P);
                Current = Parents;
            }
            C.Root = Current[0];
            C.Root.IsRoot = true;
            if (C.AllNodes.Count > (Hammer1Format.BigBlockSize / Hammer1Format.BtreeNodeSize))
                throw new InvalidOperationException("B-tree needs more than one 8 MiB big-block");
            for (int I = 0; I < C.AllNodes.Count; I++)
            {
                var N = C.AllNodes[I];
                N.OffsetZone2 = (ulong)(C.BtreeBb * Hammer1Format.BigBlockSize) + (ulong)(I * Hammer1Format.BtreeNodeSize);
                N.ZoneOffset = Hammer1Format.EncodeZone(Hammer1Format.ZoneBtree, 0, N.OffsetZone2);
            }
            C.NodeCount = C.AllNodes.Count;
        }

        private static void WriteNodeHeader(byte[] Node, BNode N)
        {
            Hammer1Format.WriteU32(Node, 0, 0);
            Hammer1Format.WriteU64(Node, 8, N.Parent != null ? N.Parent.ZoneOffset : 0);
            Hammer1Format.WriteI32(Node, 16, N.IsLeaf ? N.Records.Count : N.Children.Count);
            Node[20] = N.IsLeaf ? Hammer1Format.BtreeTypeLeaf : Hammer1Format.BtreeTypeInternal;
            Hammer1Format.WriteU64(Node, 56, Tid);
        }

        private static void SerializeNode(Plan C, BNode N, byte[] Node)
        {
            Array.Clear(Node, 0, Node.Length);
            WriteNodeHeader(Node, N);
            if (N.IsLeaf)
            {
                for (int I = 0; I < N.Records.Count; I++)
                {
                    var R = N.Records[I];
                    var E = new Hammer1LeafElm
                    {
                        Base = R.Base.Clone(),
                        CreateTs = 0,
                        DeleteTs = 0,
                        DataOffset = R.DataOffset,
                        DataLen = R.DataLen,
                        DataCrc = R.DataCrc
                    };
                    E.Base.BType = Hammer1Format.BtreeTypeRecord;
                    E.Base.DeleteTid = 0;
                    E.Write(Node, 64 + I * 64);
                }
            }
            else
            {
                for (int I = 0; I < N.Children.Count; I++)
                {
                    BNode Ch = N.Children[I];
                    Hammer1BaseElm Base;
                    if (I == 0 && N.IsRoot)
                        Base = RootBeg();
                    else if (I == 0)
                        Base = N.FirstBase.Clone();
                    else
                        Base = Ch.FirstBase.Clone();
                    Base.BType = Ch.IsLeaf ? Hammer1Format.BtreeTypeLeaf : Hammer1Format.BtreeTypeInternal;
                    var E = new Hammer1InternalElm
                    {
                        Base = Base,
                        MirrorTid = Tid,
                        SubtreeOffset = Ch.ZoneOffset
                    };
                    E.Write(Node, 64 + I * 64);
                }
                Hammer1BaseElm Bound = N.IsRoot ? RootEnd() : N.UpperBase.Clone();
                Bound.BType = 0;
                Bound.ObjType = 0;
                Bound.DeleteTid = 0;
                var BE = new Hammer1InternalElm { Base = Bound, MirrorTid = 0, SubtreeOffset = 0 };
                BE.Write(Node, 64 + N.Children.Count * 64);
            }
            uint Crc = Hammer1Format.BtreeCrc(7, Node);
            Hammer1Format.WriteU32(Node, 0, Crc);
        }

        private static Hammer1VolumeHeader BuildVolumeHeader(Plan C)
        {
            var V = new Hammer1VolumeHeader
            {
                BotBeg = Hammer1Format.BootBeg,
                MemBeg = Hammer1Format.MemBeg,
                BufBeg = Hammer1Format.BufBeg,
                BufEnd = C.BufEnd,
                Label = C.Label,
                VolNo = 0,
                VolCount = 1,
                Version = 7,
                Flags = 0,
                RootVol = 0,
                StatBigBlocks = C.UsableBlocks - 2 - C.UndoBlocks,
                StatFreeBigBlocks = C.FreeBigBlocks,
                StatInodes = C.Canonical.Count,
                BtreeRoot = C.Root.ZoneOffset,
                NextTid = VolNextTid
            };
            Buffer.BlockCopy(Hammer1Format.DefaultFsId, 0, V.FsId, 0, 16);
            Buffer.BlockCopy(Hammer1Format.FsTypeUuid, 0, V.FsType, 0, 16);

            for (int Z = 0; Z < 16; Z++)
                V.BlockMaps[Z] = new Hammer1BlockMap();

            // undo blockmap
            V.BlockMaps[Hammer1Format.ZoneUndo].PhysOffset = UInt64.MaxValue;
            V.BlockMaps[Hammer1Format.ZoneUndo].FirstOffset = Hammer1Format.EncodeZone(3, 0, 0);
            V.BlockMaps[Hammer1Format.ZoneUndo].NextOffset = Hammer1Format.EncodeZone(3, 0, 0);
            V.BlockMaps[Hammer1Format.ZoneUndo].AllocOffset =
                Hammer1Format.EncodeZone(3, 0, (ulong)(C.UndoBlocks * Hammer1Format.BigBlockSize));

            // freemap blockmap
            V.BlockMaps[Hammer1Format.ZoneFreemap].PhysOffset =
                Hammer1Format.EncodeZone(Hammer1Format.ZoneRawBuffer, 0, 0);
            V.BlockMaps[Hammer1Format.ZoneFreemap].FirstOffset = 0;
            V.BlockMaps[Hammer1Format.ZoneFreemap].NextOffset =
                Hammer1Format.EncodeZone(Hammer1Format.ZoneRawBuffer, 0, 0);
            V.BlockMaps[Hammer1Format.ZoneFreemap].AllocOffset =
                Hammer1Format.EncodeZone(Hammer1Format.ZoneRawBuffer, 255, 0xFFFFFFFFFFFFFUL);

            for (int Z = Hammer1Format.ZoneBtree; Z < 16; Z++)
            {
                var B = V.BlockMaps[Z];
                B.PhysOffset = 0;
                B.FirstOffset = Hammer1Format.EncodeZone(Z, 0, 0);
                B.NextOffset = B.FirstOffset;
                B.AllocOffset = Hammer1Format.ZoneAllocOffset(Z);
            }
            V.BlockMaps[Hammer1Format.ZoneBtree].NextOffset = Hammer1Format.EncodeZone(
                Hammer1Format.ZoneBtree, 0,
                (ulong)(C.BtreeBb * Hammer1Format.BigBlockSize + C.NodeCount * Hammer1Format.BtreeNodeSize));
            V.BlockMaps[Hammer1Format.ZoneMeta].NextOffset = Hammer1Format.EncodeZone(
                Hammer1Format.ZoneMeta, 0,
                (ulong)(C.MetaBb * Hammer1Format.BigBlockSize + C.MetaUsed));
            if (C.LargeBb >= 0)
                V.BlockMaps[Hammer1Format.ZoneLargeData].NextOffset = Hammer1Format.EncodeZone(
                    Hammer1Format.ZoneLargeData, 0,
                    (ulong)(C.LargeBb * Hammer1Format.BigBlockSize + C.LargeUsed));
            if (C.SmallBb >= 0)
                V.BlockMaps[Hammer1Format.ZoneSmallData].NextOffset = Hammer1Format.EncodeZone(
                    Hammer1Format.ZoneSmallData, 0,
                    (ulong)(C.SmallBb * Hammer1Format.BigBlockSize + C.SmallUsed));

            for (int I = 0; I < 128; I++)
            {
                if (I < C.UndoBlocks)
                    V.UndoArray[I] = Hammer1Format.EncodeZone(Hammer1Format.ZoneRawBuffer, 0,
                        (ulong)((2 + I) * Hammer1Format.BigBlockSize));
                else
                    V.UndoArray[I] = UInt64.MaxValue;
            }
            return V;
        }

        private static void EmitImage(Plan C, LinuxFilesystem Fs)
        {
            byte[] Img = new byte[C.VolumeSize];
            long BufBeg = Hammer1Format.BufBeg;
            // Volume header (16 KiB buffer, fields fit in first 1928 bytes).
            byte[] H = C.Header.Serialize();
            Buffer.BlockCopy(H, 0, Img, 0, H.Length);

            // Record data.
            foreach (HRecord R in C.Records)
            {
                long Phys = BufBeg + Hammer1Format.ShortOffset(R.DataOffset);
                Buffer.BlockCopy(R.Data, 0, Img, (int)Phys, R.Data.Length);
            }

            // B-tree nodes.
            var NodeBuf = new byte[Hammer1Format.BtreeNodeSize];
            foreach (BNode N in C.AllNodes)
            {
                SerializeNode(C, N, NodeBuf);
                long Phys = BufBeg + (long)N.OffsetZone2;
                Buffer.BlockCopy(NodeBuf, 0, Img, (int)Phys, NodeBuf.Length);
            }

            // Undo FIFO dummy headers.
            var Dummy = new byte[Hammer1Format.UndoAlign];
            uint Seq = 0;
            for (int B = 0; B < C.UndoBlocks; B++)
            {
                long BlockPhys = BufBeg + (2 + B) * (long)Hammer1Format.BigBlockSize;
                for (int Off = 0; Off < Hammer1Format.BigBlockSize; Off += Hammer1Format.UndoAlign)
                {
                    Array.Clear(Dummy, 0, Dummy.Length);
                    Hammer1Format.WriteU16(Dummy, 0, Hammer1Format.FifoHeadSignature);
                    Hammer1Format.WriteU16(Dummy, 2, Hammer1Format.FifoTypeDummy);
                    Hammer1Format.WriteU32(Dummy, 4, Hammer1Format.UndoAlign);
                    Hammer1Format.WriteU32(Dummy, 8, Seq++);
                    int Tail = Hammer1Format.UndoAlign - 8;
                    Hammer1Format.WriteU16(Dummy, Tail, Hammer1Format.FifoTailSignature);
                    Hammer1Format.WriteU16(Dummy, Tail + 2, Hammer1Format.FifoTypeDummy);
                    Hammer1Format.WriteU32(Dummy, Tail + 4, Hammer1Format.UndoAlign);
                    uint Crc = Hammer1Format.DataCrc(7, Dummy, 0, 12) ^
                               Hammer1Format.DataCrc(7, Dummy, 16, Hammer1Format.UndoAlign - 16);
                    Hammer1Format.WriteU32(Dummy, 12, Crc);
                    Buffer.BlockCopy(Dummy, 0, Img, (int)(BlockPhys + Off), Dummy.Length);
                }
            }

            // Layer1 / Layer2 freemap big-blocks.
            int Layer1Bb = 0, Layer2Bb = 1;
            byte[] L1 = new byte[Hammer1Format.BigBlockSize];
            byte[] L2 = new byte[Hammer1Format.BigBlockSize];

            // Bulk UNAVAIL layer1 entry.
            byte[] L1Unavail = new byte[32];
            Hammer1Format.WriteU64(L1Unavail, 0, 0);
            Hammer1Format.WriteU64(L1Unavail, 8, UInt64.MaxValue);
            Hammer1Format.WriteU64(L1Unavail, 16, 0);
            Hammer1Format.WriteU32(L1Unavail, 24, 0);
            Hammer1Format.WriteU32(L1Unavail, 28, Hammer1Format.Layer1Crc(7, L1Unavail, 0));
            for (int Off = 0; Off < L1.Length; Off += 32)
                Buffer.BlockCopy(L1Unavail, 0, L1, Off, 32);

            // Bulk UNAVAIL layer2 entry.
            byte[] L2Unavail = new byte[16];
            L2Unavail[0] = Hammer1Format.ZoneUnavail;
            Hammer1Format.WriteU32(L2Unavail, 4, Hammer1Format.BigBlockSize);
            Hammer1Format.WriteI32(L2Unavail, 8, 0);
            Hammer1Format.WriteU32(L2Unavail, 12, Hammer1Format.Layer2Crc(7, L2Unavail, 0));
            for (int Off = 0; Off < L2.Length; Off += 16)
                Buffer.BlockCopy(L2Unavail, 0, L2, Off, 16);

            int[] BlockZone = new int[C.UsableBlocks];
            int[] BlockUsed = new int[C.UsableBlocks];
            for (int I = 0; I < C.UsableBlocks; I++)
            {
                BlockZone[I] = 0;
                BlockUsed[I] = 0;
            }
            BlockZone[0] = Hammer1Format.ZoneFreemap; BlockUsed[0] = Hammer1Format.BigBlockSize;
            BlockZone[1] = Hammer1Format.ZoneFreemap; BlockUsed[1] = Hammer1Format.BigBlockSize;
            for (int I = 0; I < C.UndoBlocks; I++)
            {
                BlockZone[2 + I] = Hammer1Format.ZoneUndo;
                BlockUsed[2 + I] = Hammer1Format.BigBlockSize;
            }
            BlockZone[C.BtreeBb] = Hammer1Format.ZoneBtree;
            BlockUsed[C.BtreeBb] = C.NodeCount * Hammer1Format.BtreeNodeSize;
            BlockZone[C.MetaBb] = Hammer1Format.ZoneMeta;
            BlockUsed[C.MetaBb] = (int)C.MetaUsed;
            if (C.LargeBb >= 0)
            {
                BlockZone[C.LargeBb] = Hammer1Format.ZoneLargeData;
                BlockUsed[C.LargeBb] = (int)C.LargeUsed;
            }
            if (C.SmallBb >= 0)
            {
                BlockZone[C.SmallBb] = Hammer1Format.ZoneSmallData;
                BlockUsed[C.SmallBb] = (int)C.SmallUsed;
            }

            for (int I = 0; I < C.UsableBlocks; I++)
            {
                int Off = I * 16;
                L2[Off] = (byte)BlockZone[I];
                L2[Off + 1] = 0;
                L2[Off + 2] = 0;
                L2[Off + 3] = 0;
                Hammer1Format.WriteU32(L2, Off + 4, (uint)BlockUsed[I]);
                Hammer1Format.WriteI32(L2, Off + 8, Hammer1Format.BigBlockSize - BlockUsed[I]);
                Hammer1Format.WriteU32(L2, Off + 12, Hammer1Format.Layer2Crc(7, L2, Off));
            }

            int OffL1 = 0;
            Hammer1Format.WriteU64(L1, OffL1, (ulong)C.FreeBigBlocks);
            Hammer1Format.WriteU64(L1, OffL1 + 8,
                Hammer1Format.EncodeZone(Hammer1Format.ZoneRawBuffer, 0,
                    (ulong)(Layer2Bb * Hammer1Format.BigBlockSize)));
            Hammer1Format.WriteU64(L1, OffL1 + 16, 0);
            Hammer1Format.WriteU32(L1, OffL1 + 24, 0);
            Hammer1Format.WriteU32(L1, OffL1 + 28, Hammer1Format.Layer1Crc(7, L1, OffL1));

            Buffer.BlockCopy(L1, 0, Img, (int)(BufBeg + (long)Layer1Bb * Hammer1Format.BigBlockSize), L1.Length);
            Buffer.BlockCopy(L2, 0, Img, (int)(BufBeg + (long)Layer2Bb * Hammer1Format.BigBlockSize), L2.Length);

            C.Layer1 = L1;
            C.Layer2 = L2;
            C.Image = Img;
        }
    }
}

