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
    /// Writes a fresh HAMMER2 volume (DragonFly BSD). HAMMER2 volumes are at least
    /// 8 GiB (four 2 GiB zones with volume header copies), so the writer emits a
    /// seekable sparse stream rather than a byte[].
    /// </summary>
    public sealed class Hammer2Writer : Writer
    {
        private const ulong MirrorTid = 0x10;
        private const long AllocLimit = 1024L * 1024 * 1024;

        private static readonly byte[] VolumeFsId =
        {
            0x31, 0x41, 0x59, 0x26, 0x53, 0x58, 0x97, 0x93,
            0x23, 0x84, 0x62, 0x64, 0x33, 0x83, 0x27, 0x95
        };

        private sealed class WEntry
        {
            public string Name;
            public byte[] NameBytes;
            public WNode Target;
            public bool StoreInodeRef;
            public ulong DirKey;
        }

        private sealed class WNode
        {
            public string Name;
            public byte[] NameBytes;
            public ulong Inum;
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
            public WNode Parent;
            public List<WEntry> Entries = new List<WEntry>();
            public int RefCount;
            public bool Built;
            public long InodeOffset;
            public byte[] InodeBytes;
            public ulong InodeHash;
        }

        private sealed class PlanContext
        {
            public long VolumeSize;
            public string Label;
            public ulong NextInum = 0x400;
            public ulong ModifySeq = 1;
            public WNode Root;
            public List<WNode> Nodes = new List<WNode>();
            public Dictionary<ulong, WNode> Hardlinks = new Dictionary<ulong, WNode>();
            public List<(long Offset, byte[] Data)> Writes = new List<(long Offset, byte[] Data)>();
            public List<(long Start, long End)> Allocations = new List<(long Start, long End)>();
            public long NextAlloc = Hammer2Format.AllocatorStart;
            public long LastVolumeSize;
        }

        private sealed class AllocResult
        {
            public long Offset;
            public int Radix;
            public int PhysicalSize;
        }

        public override bool SupportsStreaming => true;

        public override void WriteFs(LinuxFilesystem Fs)
        {
            throw new InvalidOperationException(
                "HAMMER2 volumes are at least 8 GiB; use streaming output (WriteFsTo or store ... hammer2).");
        }

        public override bool WriteFsTo(Stream Output, LinuxFilesystem Fs)
        {
            if ((Output == null) || !Output.CanSeek || !Output.CanWrite)
                return false;

            if (!BuildPlan(Fs, out PlanContext Ctx, out string Error))
            {
                Log.Error(0, Error);
                return false;
            }

            foreach (var W in Ctx.Writes)
            {
                Output.Seek(W.Offset, SeekOrigin.Begin);
                Output.Write(W.Data, 0, W.Data.Length);
            }
            Output.SetLength(Ctx.VolumeSize);
            Output.Flush();
            return true;
        }

        public override bool CheckFilesystem(LinuxFilesystem Fs)
        {
            if (BuildPlan(Fs, out _, out string Error))
                return true;
            Log.Error(0, Error);
            return false;
        }

        private static bool Fail(out string Error, string Message)
        {
            Error = Message;
            return false;
        }

        private static bool BuildPlan(LinuxFilesystem Fs, out PlanContext Ctx, out string Error)
        {
            Ctx = null;
            Error = null;
            if (Fs == null)
                return Fail(out Error, "HAMMER2: no filesystem");

            string Label = Fs.GetFilesystemOption("hammer2", "label", "DATA");
            if (Label == null)
                Label = "DATA";
            byte[] LabelBytes = Encoding.UTF8.GetBytes(Label);
            if ((LabelBytes.Length < 1) || (LabelBytes.Length > 255) ||
                (Label.IndexOf('\0') >= 0) || (Label.IndexOf('/') >= 0))
                return Fail(out Error, "HAMMER2: invalid volume/PFS label");

            long VolumeSize = 0;
            string SizeOpt = Fs.GetFilesystemOption("hammer2", "size", "0");
            if (!String.IsNullOrEmpty(SizeOpt) && (SizeOpt != "0"))
            {
                if (!Int64.TryParse(SizeOpt, out VolumeSize))
                    return Fail(out Error, "HAMMER2: invalid volume size option");
            }
            else if (Fs.FsSize > 0)
            {
                VolumeSize = Fs.FsSize;
            }
            else
            {
                VolumeSize = Hammer2Format.MinVolumeSize;
            }

            if ((VolumeSize < Hammer2Format.MinVolumeSize) ||
                ((VolumeSize % Hammer2Format.VolumeAlign) != 0) ||
                (VolumeSize > (1L << 40)))
                return Fail(out Error,
                    "HAMMER2: volume size must be at least 8 GiB and a multiple of 8 MiB");

            var C = new PlanContext
            {
                VolumeSize = VolumeSize,
                Label = Label,
                LastVolumeSize = VolumeSize
            };
            Ctx = C;

            if (Fs.Fs.Root.Xattrs.Count != 0)
                return Fail(out Error, "HAMMER2: xattrs are not supported");

            var Root = new WNode
            {
                Name = "",
                Inum = 1,
                ObjType = Hammer2Format.ObjDirectory,
                IsDir = true,
                Uid = Fs.Fs.Root.User,
                Gid = Fs.Fs.Root.Group,
                Mode = Fs.Fs.Root.Mode & 0xFFF,
                Created = Fs.Fs.Root.Created,
                Modified = Fs.Fs.Root.Modified
            };
            C.Root = Root;
            C.Nodes.Add(Root);

            if (!BuildChildren(C, Root, Fs.Fs.Root.Items, 0, out Error))
                return false;

            try
            {
                BuildNode(C, Root, true);
                BuildFinalStructures(C);
            }
            catch (Exception Ex)
            {
                Error = "HAMMER2: " + Ex.Message;
                return false;
            }
            return true;
        }

        private static DateTime EffectiveCreated(DateTime Created, DateTime Modified)
        {
            if (Created != DateTime.MinValue)
                return Created;
            return Modified;
        }

        private static bool ValidateName(string Name, out byte[] Bytes, out string Error)
        {
            Bytes = null;
            Error = null;
            if (String.IsNullOrEmpty(Name))
                return Fail(out Error, "HAMMER2: empty file name");
            if (Name == "." || Name == "..")
                return Fail(out Error, "HAMMER2: invalid file name '" + Name + "'");
            if (Name.IndexOf('/') >= 0)
                return Fail(out Error, "HAMMER2: name contains '/': " + Name);
            if (Name.IndexOf('\0') >= 0)
                return Fail(out Error, "HAMMER2: name contains NUL");
            Bytes = Encoding.UTF8.GetBytes(Name);
            if ((Bytes.Length < 1) || (Bytes.Length > 255))
                return Fail(out Error, "HAMMER2: name is too long (max 255 UTF-8 bytes): " + Name);
            return true;
        }

        private static bool BuildChildren(PlanContext Ctx, WNode Parent, IEnumerable<FilesystemItem> Items,
            int Depth, out string Error)
        {
            Error = null;
            if (Depth > 64)
                return Fail(out Error, "HAMMER2: directory depth exceeds 64");

            var SeenNames = new HashSet<string>(StringComparer.Ordinal);
            foreach (var Item in Items)
            {
                string Name = Item.ShortFilename;
                if (!ValidateName(Name, out byte[] NameBytes, out Error))
                    return false;
                if (!SeenNames.Add(Name))
                    return Fail(out Error, "HAMMER2: duplicate name '" + Name + "'");
                if (Item.Xattrs.Count != 0)
                    return Fail(out Error, "HAMMER2: xattrs are not supported");

                FilesystemItemType Type = Item.ItemType;
                if ((Item.HardlinkId.HasValue) && (Type == FilesystemItemType.Directory))
                    return Fail(out Error, "HAMMER2: hardlinks to directories are not supported");

                if (Item.HardlinkId.HasValue && Ctx.Hardlinks.TryGetValue(Item.HardlinkId.Value, out WNode Existing))
                {
                    if (Existing.ObjType != MapObjType(Type))
                        return Fail(out Error, "HAMMER2: hardlink type mismatch for '" + Name + "'");
                    Existing.RefCount++;
                    Parent.Entries.Add(new WEntry
                    {
                        Name = Name,
                        NameBytes = NameBytes,
                        Target = Existing,
                        StoreInodeRef = false
                    });
                    continue;
                }

                var Node = new WNode
                {
                    Name = Name,
                    NameBytes = NameBytes,
                    Inum = Ctx.NextInum++,
                    ObjType = MapObjType(Type),
                    Uid = Item.User,
                    Gid = Item.Group,
                    Mode = Item.Mode & 0xFFF,
                    Created = Item.Created,
                    Modified = Item.Modified,
                    Parent = Parent,
                    RefCount = 1
                };
                Node.IsDir = Node.ObjType == Hammer2Format.ObjDirectory;

                switch (Type)
                {
                    case FilesystemItemType.File:
                        Node.Content = ((NyaFs.Filesystem.Universal.Items.File)Item).Content ?? Array.Empty<byte>();
                        break;
                    case FilesystemItemType.SymLink:
                        {
                            string Target = ((SymLink)Item).Target;
                            if (String.IsNullOrEmpty(Target) || (Target.IndexOf('\0') >= 0))
                                return Fail(out Error, "HAMMER2: invalid symlink target for '" + Name + "'");
                            Node.Content = Encoding.UTF8.GetBytes(Target);
                            if (Node.Content.Length == 0 || Node.Content.Length > 65535)
                                return Fail(out Error, "HAMMER2: symlink target is too long for '" + Name + "'");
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
                            var D = (Block)Item;
                            Node.RMajor = D.Major;
                            Node.RMinor = D.Minor;
                            break;
                        }
                }

                if (Item.HardlinkId.HasValue)
                    Ctx.Hardlinks[Item.HardlinkId.Value] = Node;
                Ctx.Nodes.Add(Node);
                Parent.Entries.Add(new WEntry
                {
                    Name = Name,
                    NameBytes = NameBytes,
                    Target = Node,
                    StoreInodeRef = true
                });

                if (Node.IsDir)
                {
                    var Dir = (Dir)Item;
                    if (!BuildChildren(Ctx, Node, Dir.Items, Depth + 1, out Error))
                        return false;
                }
            }
            return true;
        }

        private static byte MapObjType(FilesystemItemType Type)
        {
            switch (Type)
            {
                case FilesystemItemType.Directory: return Hammer2Format.ObjDirectory;
                case FilesystemItemType.File: return Hammer2Format.ObjRegFile;
                case FilesystemItemType.SymLink: return Hammer2Format.ObjSoftLink;
                case FilesystemItemType.Character: return Hammer2Format.ObjCharDev;
                case FilesystemItemType.Block: return Hammer2Format.ObjBlockDev;
                case FilesystemItemType.Fifo: return Hammer2Format.ObjFifo;
                case FilesystemItemType.Socket: return Hammer2Format.ObjSocket;
                default: return Hammer2Format.ObjUnknown;
            }
        }

        private static byte[] InodeSyntheticName(ulong Inum) =>
            Encoding.ASCII.GetBytes("0x" + Inum.ToString("x16"));

        private static Hammer2Ref CloneRef(Hammer2Ref R)
        {
            var C = new Hammer2Ref
            {
                Type = R.Type,
                Methods = R.Methods,
                CopyId = R.CopyId,
                KeyBits = R.KeyBits,
                VRadix = R.VRadix,
                Flags = R.Flags,
                LeafCount = R.LeafCount,
                Key = R.Key,
                MirrorTid = R.MirrorTid,
                ModifyTid = R.ModifyTid,
                DataOff = R.DataOff,
                UpdateTid = R.UpdateTid
            };
            Buffer.BlockCopy(R.Embed, 0, C.Embed, 0, 16);
            Buffer.BlockCopy(R.Check, 0, C.Check, 0, 64);
            return C;
        }

        private static AllocResult Allocate(PlanContext Ctx, int Size)
        {
            int Radix = Hammer2Format.RadixForSize(Size);
            int Phys = 1 << Radix;
            if (Phys < Size)
                throw new InvalidOperationException("allocation is too large");
            long Off = (Ctx.NextAlloc + Phys - 1) & ~((long)Phys - 1);
            if ((Off + Phys) > AllocLimit)
                throw new InvalidOperationException(
                    "content does not fit in the first 1 GiB zone supported by the writer");
            if ((Off + Phys) > Ctx.VolumeSize)
                throw new InvalidOperationException("content does not fit in the volume");
            Ctx.NextAlloc = Off + Phys;
            Ctx.Allocations.Add((Off, Off + Phys));
            return new AllocResult { Offset = Off, Radix = Radix, PhysicalSize = Phys };
        }

        private static void WriteChunk(PlanContext Ctx, long Offset, byte[] Data)
        {
            if (Data == null || Data.Length == 0)
                return;
            if ((Offset < 0) || (Offset + Data.Length > Ctx.VolumeSize))
                throw new InvalidOperationException("write is outside the volume");
            Ctx.Writes.Add((Offset, Data));
        }

        private static Hammer2Ref BuildSubtree(PlanContext Ctx, List<Hammer2Ref> Leaves,
            ulong StartKey, int Bits)
        {
            if (Leaves.Count == 0)
                return null;
            if (Leaves.Count <= 32)
            {
                var Block = new byte[4096];
                for (int I = 0; I < Leaves.Count; I++)
                    Leaves[I].Write(Block, I * Hammer2Format.BlockRefBytes);
                var A = Allocate(Ctx, Block.Length);
                WriteChunk(Ctx, A.Offset, Block);
                var R = new Hammer2Ref
                {
                    Type = Hammer2Format.BrefTypeIndirect,
                    Methods = Hammer2Format.EncMethods(Hammer2Format.CheckXxhash64, Hammer2Format.CompNone),
                    CopyId = 0,
                    KeyBits = (byte)Bits,
                    VRadix = 0,
                    Flags = 0,
                    LeafCount = (ushort)Math.Min(65535, Leaves.Count),
                    Key = StartKey,
                    MirrorTid = MirrorTid,
                    ModifyTid = Ctx.ModifySeq++,
                    DataOff = Hammer2Format.MakeDataOff(A.Offset, A.Radix),
                    UpdateTid = 0
                };
                Hammer2Format.SetCheck(R, Block, 0, Block.Length);
                return R;
            }
            if (Bits <= 1)
                throw new InvalidOperationException("keyspace cannot be split");

            int ChildBits = Bits - 1;
            ulong SplitMask = 1UL << ChildBits;
            var Lower = new List<Hammer2Ref>();
            var Upper = new List<Hammer2Ref>();
            foreach (var L in Leaves)
            {
                if ((L.Key & SplitMask) == 0)
                    Lower.Add(L);
                else
                    Upper.Add(L);
            }
            if ((Lower.Count == 0) || (Upper.Count == 0))
            {
                // All keys lie in one half: retry with the narrower range.
                return BuildSubtree(Ctx, Leaves, StartKey, ChildBits);
            }

            var ChildRefs = new List<Hammer2Ref>();
            if (Lower.Count > 0)
                ChildRefs.Add(BuildSubtree(Ctx, Lower, StartKey, ChildBits));
            if (Upper.Count > 0)
                ChildRefs.Add(BuildSubtree(Ctx, Upper, StartKey + SplitMask, ChildBits));

            var Buf = new byte[4096];
            for (int I = 0; I < ChildRefs.Count; I++)
                ChildRefs[I].Write(Buf, I * Hammer2Format.BlockRefBytes);
            var Alloc = Allocate(Ctx, Buf.Length);
            WriteChunk(Ctx, Alloc.Offset, Buf);
            int LeafCount = 0;
            foreach (var C in ChildRefs)
                LeafCount += C.LeafCount;
            var R2 = new Hammer2Ref
            {
                Type = Hammer2Format.BrefTypeIndirect,
                Methods = Hammer2Format.EncMethods(Hammer2Format.CheckXxhash64, Hammer2Format.CompNone),
                CopyId = 0,
                KeyBits = (byte)Bits,
                VRadix = 0,
                Flags = 0,
                LeafCount = (ushort)Math.Min(65535, LeafCount),
                Key = StartKey,
                MirrorTid = MirrorTid,
                ModifyTid = Ctx.ModifySeq++,
                DataOff = Hammer2Format.MakeDataOff(Alloc.Offset, Alloc.Radix),
                UpdateTid = 0
            };
            Hammer2Format.SetCheck(R2, Buf, 0, Buf.Length);
            return R2;
        }

        private static List<Hammer2Ref> BuildRootBlockset(PlanContext Ctx, List<Hammer2Ref> Leaves)
        {
            var Result = new List<Hammer2Ref>();
            if (Leaves.Count == 0)
                return Result;
            if (Leaves.Count <= 4)
            {
                foreach (var L in Leaves)
                    Result.Add(CloneRef(L));
                return Result;
            }

            var Lower = new List<Hammer2Ref>();
            var Upper = new List<Hammer2Ref>();
            foreach (var L in Leaves)
            {
                if ((L.Key & Hammer2Format.DirHashVisible64) == 0)
                    Lower.Add(L);
                else
                    Upper.Add(L);
            }
            if (Lower.Count > 0)
                Result.Add(BuildSubtree(Ctx, Lower, 0, 63));
            if (Upper.Count > 0)
                Result.Add(BuildSubtree(Ctx, Upper, Hammer2Format.DirHashVisible64, 63));
            return Result;
        }

        private static void WriteRefsToInodeData(byte[] Data, List<Hammer2Ref> Refs)
        {
            for (int I = 0; I < Refs.Count && I < 4; I++)
                Refs[I].Write(Data, I * Hammer2Format.BlockRefBytes);
        }

        private static void BuildNode(PlanContext Ctx, WNode Node, bool IsPfsRoot)
        {
            if (Node.Built)
                return;

            if (Node.IsDir)
            {
                var Leaves = new List<Hammer2Ref>();
                var UsedKeys = new HashSet<ulong>();
                foreach (var E in Node.Entries)
                {
                    BuildNode(Ctx, E.Target, false);
                    if (E.StoreInodeRef)
                        Leaves.Add(MakeInodeRef(Ctx, E.Target, 0, E.Target.RefCount));

                    ulong Base = Hammer2Format.DirHash(E.NameBytes) + 1;
                    ulong Key = Base;
                    while (!UsedKeys.Add(Key))
                    {
                        Key++;
                        if (((Key ^ Base) & ~Hammer2Format.DirHashLoMask) != 0)
                            throw new InvalidOperationException("directory hash collision space exhausted");
                    }
                    E.DirKey = Key;
                    Leaves.Add(MakeDirentRef(Ctx, E, Key));
                }
                Leaves.Sort((A, B) => A.Key.CompareTo(B.Key));

                var Refs = BuildRootBlockset(Ctx, Leaves);
                var Inode = NewCommonInode(Node, IsPfsRoot);
                WriteRefsToInodeData(Inode.Data, Refs);

                if (IsPfsRoot)
                {
                    byte[] LabelBytes = Encoding.UTF8.GetBytes(Ctx.Label);
                    Inode.OpFlags = Hammer2Format.OpFlagPfsRoot;
                    Inode.PfsType = Hammer2Format.PfsTypeMaster;
                    Inode.PfsInum = Ctx.NextInum;
                    Buffer.BlockCopy(Hammer2Format.DataPfsClid, 0, Inode.PfsClid, 0, 16);
                    Buffer.BlockCopy(Hammer2Format.DataPfsFsid, 0, Inode.PfsFsid, 0, 16);
                    Inode.NameKey = Hammer2Format.DirHash(LabelBytes);
                    Inode.NameLen = (ushort)LabelBytes.Length;
                    Buffer.BlockCopy(LabelBytes, 0, Inode.Filename, 0, LabelBytes.Length);
                }
                FinishInode(Ctx, Node, Inode);
            }
            else
            {
                var Inode = NewCommonInode(Node, false);
                int Len = Node.Content?.Length ?? 0;
                Inode.Size = (ulong)Len;
                if (Len == 0)
                {
                    Inode.OpFlags = Hammer2Format.OpFlagDirectData;
                }
                else if (Len <= 512)
                {
                    Inode.OpFlags = Hammer2Format.OpFlagDirectData;
                    Buffer.BlockCopy(Node.Content, 0, Inode.Data, 0, Len);
                }
                else
                {
                    var Leaves = new List<Hammer2Ref>();
                    int Pos = 0;
                    while (Pos < Len)
                    {
                        int ChunkLen = Math.Min(Hammer2Format.PBlockSize, Len - Pos);
                        var A = Allocate(Ctx, ChunkLen);
                        var Buf = new byte[A.PhysicalSize];
                        Buffer.BlockCopy(Node.Content, Pos, Buf, 0, ChunkLen);
                        WriteChunk(Ctx, A.Offset, Buf);
                        var R = new Hammer2Ref
                        {
                            Type = Hammer2Format.BrefTypeData,
                            Methods = Hammer2Format.EncMethods(Hammer2Format.CheckXxhash64, Hammer2Format.CompNone),
                            CopyId = 0,
                            KeyBits = 16,
                            VRadix = 0,
                            Flags = 0,
                            LeafCount = 0,
                            Key = (ulong)Pos,
                            MirrorTid = MirrorTid,
                            ModifyTid = Ctx.ModifySeq++,
                            DataOff = Hammer2Format.MakeDataOff(A.Offset, A.Radix),
                            UpdateTid = 0
                        };
                        Hammer2Format.SetCheck(R, Buf, 0, Buf.Length);
                        Leaves.Add(R);
                        Pos += ChunkLen;
                    }
                    var Refs = BuildRootBlockset(Ctx, Leaves);
                    WriteRefsToInodeData(Inode.Data, Refs);
                }
                FinishInode(Ctx, Node, Inode);
            }
        }

        private static Hammer2Inode NewCommonInode(WNode Node, bool IsPfsRoot)
        {
            var I = new Hammer2Inode
            {
                Version = 1,
                Type = Node.ObjType,
                Mode = Node.Mode,
                Inum = Node.Inum,
                NLinks = Node.IsDir ? 1UL : (ulong)Math.Max(1, Node.RefCount),
                IParent = Node.Parent != null ? Node.Parent.Inum : 0,
                NameKey = Node.IsDir ? Node.Inum : Node.Inum,
                NameLen = 18,
                CompAlgo = 0,
                CheckAlgo = Hammer2Format.CheckXxhash64,
                PfsSubtype = Hammer2Format.PfsSubtypeNone,
                RMajor = Node.RMajor,
                RMinor = Node.RMinor
            };
            byte[] Synthetic = InodeSyntheticName(Node.Inum);
            Buffer.BlockCopy(Synthetic, 0, I.Filename, 0, Synthetic.Length);
            I.NameLen = (ushort)Synthetic.Length;

            DateTime CTime = EffectiveCreated(Node.Created, Node.Modified);
            I.CTime = Hammer2Format.ToHammerTime(CTime);
            I.BTime = I.CTime;
            I.MTime = Hammer2Format.ToHammerTime(Node.Modified);
            I.ATime = I.MTime;
            Hammer2Format.SetUuidUid(I.UidUuid, 0, Node.Uid);
            Hammer2Format.SetUuidUid(I.GidUuid, 0, Node.Gid);
            return I;
        }

        private static void FinishInode(PlanContext Ctx, WNode Node, Hammer2Inode Inode)
        {
            Node.InodeBytes = Inode.ToBytes();
            Node.InodeHash = Hammer2Format.XxHash64(Node.InodeBytes);
            var A = Allocate(Ctx, Hammer2Format.InodeBytes);
            Node.InodeOffset = A.Offset;
            WriteChunk(Ctx, A.Offset, Node.InodeBytes);
            Node.Built = true;
        }

        private static Hammer2Ref MakeInodeRef(PlanContext Ctx, WNode Node, byte Flags, int LeafCount)
        {
            var R = new Hammer2Ref
            {
                Type = Hammer2Format.BrefTypeInode,
                Methods = Hammer2Format.EncMethods(Hammer2Format.CheckXxhash64, Hammer2Format.CompNone),
                CopyId = 0,
                KeyBits = 0,
                VRadix = 10,
                Flags = Flags,
                LeafCount = (ushort)Math.Min(65535, Math.Max(0, LeafCount)),
                Key = Node.Inum,
                MirrorTid = MirrorTid,
                ModifyTid = Ctx.ModifySeq++,
                DataOff = Hammer2Format.MakeDataOff(Node.InodeOffset, 10),
                UpdateTid = 0
            };
            R.SetCheckU64(0, Node.InodeHash);
            return R;
        }

        private static Hammer2Ref MakeDirentRef(PlanContext Ctx, WEntry Entry, ulong Key)
        {
            int NameLen = Entry.NameBytes.Length;
            var R = new Hammer2Ref
            {
                Type = Hammer2Format.BrefTypeDirent,
                Methods = Hammer2Format.EncMethods(Hammer2Format.CheckXxhash64, Hammer2Format.CompNone),
                CopyId = 0,
                KeyBits = 0,
                VRadix = 0,
                Flags = 0,
                LeafCount = 0,
                Key = Key,
                MirrorTid = MirrorTid,
                ModifyTid = Ctx.ModifySeq++,
                DataOff = 0,
                UpdateTid = 0
            };
            Hammer2Format.WriteU64(R.Embed, 0, Entry.Target.Inum);
            Hammer2Format.WriteU16(R.Embed, 8, (uint)NameLen);
            R.Embed[10] = Entry.Target.ObjType;
            if (NameLen <= 64)
            {
                Buffer.BlockCopy(Entry.NameBytes, 0, R.Check, 0, NameLen);
            }
            else
            {
                var Buf = new byte[1024];
                Buffer.BlockCopy(Entry.NameBytes, 0, Buf, 0, NameLen);
                var A = Allocate(Ctx, Buf.Length);
                WriteChunk(Ctx, A.Offset, Buf);
                R.DataOff = Hammer2Format.MakeDataOff(A.Offset, 10);
                Hammer2Format.SetCheck(R, Buf, 0, Buf.Length);
            }
            return R;
        }

        private static void BuildFinalStructures(PlanContext Ctx)
        {
            // Super-root inode with one PFS root reference.
            var SRootInode = new Hammer2Inode
            {
                Version = 1,
                Type = Hammer2Format.ObjDirectory,
                OpFlags = 0,
                Mode = 0x1C0, // 0700
                Inum = 0,
                Size = 0,
                NLinks = 2,
                IParent = 0,
                NameKey = 0,
                NameLen = 7,
                CompAlgo = 0,
                CheckAlgo = Hammer2Format.CheckXxhash64,
                PfsType = Hammer2Format.PfsTypeSupRoot
            };
            byte[] SName = Encoding.ASCII.GetBytes("SUPROOT");
            Buffer.BlockCopy(SName, 0, SRootInode.Filename, 0, SName.Length);
            Buffer.BlockCopy(Hammer2Format.SuperRootClid, 0, SRootInode.PfsClid, 0, 16);
            Buffer.BlockCopy(Hammer2Format.SuperRootFsid, 0, SRootInode.PfsFsid, 0, 16);
            SRootInode.CTime = Ctx.Root.InodeBytes != null
                ? Hammer2Format.ToHammerTime(EffectiveCreated(Ctx.Root.Created, Ctx.Root.Modified)) : 0;
            SRootInode.BTime = SRootInode.CTime;
            SRootInode.MTime = Hammer2Format.ToHammerTime(Ctx.Root.Modified);
            SRootInode.ATime = SRootInode.MTime;

            byte[] LabelBytes = Encoding.UTF8.GetBytes(Ctx.Label);
            Hammer2Ref PfsRef = MakeInodeRef(Ctx, Ctx.Root, Hammer2Format.BrefFlagPfsRoot, Ctx.Nodes.Count - 1);
            PfsRef.CopyId = 0xFF;
            PfsRef.Key = Hammer2Format.DirHash(LabelBytes);
            PfsRef.Write(SRootInode.Data, 0);

            byte[] SRootBytes = SRootInode.ToBytes();
            ulong SRootHash = Hammer2Format.XxHash64(SRootBytes);
            var SRAlloc = Allocate(Ctx, Hammer2Format.InodeBytes);
            WriteChunk(Ctx, SRAlloc.Offset, SRootBytes);

            var VolSRootRef = new Hammer2Ref
            {
                Type = Hammer2Format.BrefTypeInode,
                Methods = Hammer2Format.EncMethods(Hammer2Format.CheckXxhash64, Hammer2Format.CompNone),
                CopyId = 0xFF,
                KeyBits = 0,
                VRadix = 10,
                Flags = 0,
                LeafCount = 1,
                Key = 0,
                MirrorTid = MirrorTid,
                ModifyTid = Ctx.ModifySeq++,
                DataOff = Hammer2Format.MakeDataOff(SRAlloc.Offset, 10),
                UpdateTid = 0
            };
            VolSRootRef.SetCheckU64(0, SRootHash);

            // Freemap leaf (maps the first 1 GiB zone; the writer keeps all data there).
            byte[] Freemap = BuildFreemap(Ctx, out ulong FreemapFree);
            WriteChunk(Ctx, Hammer2Format.FreemapLeafOffset, Freemap);
            var FreemapRef = new Hammer2Ref
            {
                Type = Hammer2Format.BrefTypeFreemapLeaf,
                Methods = Hammer2Format.EncMethods(Hammer2Format.CheckFreemap, Hammer2Format.CompNone),
                CopyId = 0,
                KeyBits = 30,
                VRadix = 0,
                Flags = 0,
                LeafCount = 1,
                Key = 0,
                MirrorTid = MirrorTid,
                ModifyTid = MirrorTid,
                DataOff = Hammer2Format.MakeDataOff(Hammer2Format.FreemapLeafOffset,
                    Hammer2Format.FreemapLeafRadix),
                UpdateTid = 0
            };
            FreemapRef.SetCheckU32(0, Hammer2Format.Crc32c(Freemap));
            FreemapRef.SetCheckU32(4, 0xFFFFFFFFU);
            FreemapRef.SetCheckU64(8, FreemapFree);

            ulong AllocSize = (ulong)Math.Max(0, Ctx.VolumeSize - 0x16000000L);
            ulong Used = (ulong)Math.Max(0, Ctx.NextAlloc - Hammer2Format.AllocatorStart);
            ulong AllocFree = (AllocSize > Used) ? (AllocSize - Used) : 0;

            var VH = new Hammer2VolumeHeader
            {
                Version = 2,
                Flags = 0,
                CopyId = 0,
                FreemapVersion = 0,
                PeerType = 3,
                VolumeId = 0,
                NVolumes = 1,
                BootBeg = Hammer2Format.BootBeg,
                BootEnd = Hammer2Format.BootEnd,
                AuxBeg = Hammer2Format.AuxBeg,
                AuxEnd = Hammer2Format.AuxEnd,
                VolumeSize = (ulong)Ctx.VolumeSize,
                TotalSize = (ulong)Ctx.VolumeSize,
                AllocatorSize = AllocSize,
                AllocatorFree = AllocFree,
                AllocatorBeg = (ulong)Hammer2Format.AllocatorStart,
                MirrorTid = MirrorTid,
                FreemapTid = MirrorTid,
                BulkfreeTid = 0
            };
            Buffer.BlockCopy(VolumeFsId, 0, VH.FsId, 0, 16);
            Buffer.BlockCopy(Hammer2Format.Hammer2FsTypeUuid, 0, VH.FsType, 0, 16);
            VH.SRoot[0] = VolSRootRef;
            VH.Freemap[0] = FreemapRef;
            byte[] VolBytes = VH.ToBytes();
            for (int I = 0; I < Hammer2Format.NumVolhdrs; I++)
                WriteChunk(Ctx, I * Hammer2Format.ZoneBytes, VolBytes);
        }

        private static byte[] BuildFreemap(PlanContext Ctx, out ulong FreeBytes)
        {
            const int ChunkSize = 16384;
            const int BmapSize = 4 * 1024 * 1024;
            const int Bmaps = 256;
            const int ChunksPerBmap = 256;
            var Used = new bool[Bmaps * ChunksPerBmap];

            void MarkRange(long Start, long End)
            {
                if (End <= Start)
                    return;
                if (Start >= AllocLimit)
                    return;
                if (End > AllocLimit)
                    End = AllocLimit;
                long C0 = Start / ChunkSize;
                long C1 = (End - 1) / ChunkSize;
                for (long C = C0; C <= C1; C++)
                {
                    if ((C >= 0) && (C < Used.Length))
                        Used[C] = true;
                }
            }

            MarkRange(0, Hammer2Format.AllocatorStart);
            foreach (var A in Ctx.Allocations)
                MarkRange(A.Start, A.End);
            MarkRange(Hammer2Format.FreemapLeafOffset, Hammer2Format.FreemapLeafOffset + Hammer2Format.FreemapLeafBytes);

            var Leaf = new byte[Hammer2Format.FreemapLeafBytes];
            ulong Free = 0;
            for (int B = 0; B < Bmaps; B++)
            {
                int Off = B * 128;
                int UsedCount = 0;
                for (int C = 0; C < ChunksPerBmap; C++)
                    if (Used[B * ChunksPerBmap + C])
                        UsedCount++;
                int FreeCount = ChunksPerBmap - UsedCount;
                Free += (ulong)FreeCount * ChunkSize;
                if (UsedCount == 0)
                {
                    Hammer2Format.WriteU32(Leaf, Off + 0x1C, BmapSize);
                }
                else if (UsedCount == ChunksPerBmap)
                {
                    Hammer2Format.WriteI32(Leaf, Off + 0x00, BmapSize);
                    Hammer2Format.WriteU32(Leaf, Off + 0x1C, 0);
                    for (int Q = 0; Q < 8; Q++)
                        Hammer2Format.WriteU64(Leaf, Off + 0x40 + Q * 8, 0xFFFFFFFFFFFFFFFFUL);
                }
                else
                {
                    Hammer2Format.WriteI32(Leaf, Off + 0x00, 0);
                    Hammer2Format.WriteU32(Leaf, Off + 0x1C, (uint)(FreeCount * ChunkSize));
                    var Bits = new ulong[8];
                    for (int C = 0; C < ChunksPerBmap; C++)
                    {
                        if (Used[B * ChunksPerBmap + C])
                            Bits[C / 32] |= 3UL << ((C % 32) * 2);
                    }
                    for (int Q = 0; Q < 8; Q++)
                        Hammer2Format.WriteU64(Leaf, Off + 0x40 + Q * 8, Bits[Q]);
                }
            }
            FreeBytes = Free;
            return Leaf;
        }
    }
}
