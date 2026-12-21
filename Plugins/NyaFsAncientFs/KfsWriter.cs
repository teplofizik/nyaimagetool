using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Items;
using NyaFs.Filesystem.Universal.Types;
using NyaFs.ImageFormat.Elements.Fs;
using NyaFs.ImageFormat.Elements.Fs.Writer;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace NyaFsAncientFs
{
    /// <summary>
    /// Builds a fresh Plan 9 kfs volume. Block 0 holds the
    /// "kfs wren device\n&lt;blocksize&gt;\n" note, block 1 the superblock and
    /// its free-list cache, block 2 the root Dentry. Files and directories
    /// are stored as six direct blocks plus single/double indirect pointer
    /// blocks (Tind1/Tind2); directory entries are 88-byte Dentry records in
    /// Tdir blocks. The writer stores only files and directories (kfs has no
    /// symlinks, devices or extended attributes).
    /// </summary>
    public sealed class KfsWriter : Writer
    {
        private const int MaxDepth = 64;

        private sealed class WNode
        {
            public string Name = "";
            public byte[] NameBytes = Array.Empty<byte>();
            public string Path = "";
            public bool IsDir;
            public uint Qid;
            public ushort UidRaw;
            public ushort GidRaw;
            public ushort Perms;
            public uint Atime;
            public uint Mtime;
            public byte[] Content = Array.Empty<byte>();
            public readonly List<WNode> Children = new List<WNode>();
            public readonly uint[] Dblock = new uint[KfsFormat.DirectBlocks];
            public uint Iblock;
            public uint Diblock;
            public uint[] DataBlocks = Array.Empty<uint>();
            public uint[] IblockEntries = Array.Empty<uint>();
            public uint[] DiblockEntries = Array.Empty<uint>();
            public uint[][] SubBlocks = Array.Empty<uint[]>();

            public int Size => Content.Length;
        }

        private sealed class Plan
        {
            public int BlockSize;
            public int BufSize;
            public int DirPerBuf;
            public int IndPerBuf;
            public int FreeEntriesPerBuf;
            public uint QidGen;
            public long UsedEnd;
            public int TotalBlocks;
            public WNode Root;
            public readonly List<WNode> AllNodes = new List<WNode>();
        }

        private byte[] FsData;

        public override bool HasRawStreamData => FsData != null;
        public override byte[] RawStream => FsData;

        public override bool CheckFilesystem(LinuxFilesystem Fs) => TryPlan(Fs, out _);

        private static bool TryParseOptionInt(string Value, out int Result) =>
            Int32.TryParse((Value ?? "").Trim(), NumberStyles.AllowLeadingSign,
                CultureInfo.InvariantCulture, out Result);

        private static bool TryParseOptionLong(string Value, out long Result) =>
            Int64.TryParse((Value ?? "").Trim(), NumberStyles.AllowLeadingSign,
                CultureInfo.InvariantCulture, out Result);

        private static bool TryMapId(uint Value, out ushort Raw)
        {
            if (Value == UInt32.MaxValue)
            {
                Raw = 0xFFFF;
                return true;
            }
            if (Value >= 0xFFFFu)
            {
                Raw = 0;
                return false;
            }
            Raw = (ushort)Value;
            return true;
        }

        private static uint ToUnixSeconds(DateTime Modified, DateTime Created)
        {
            DateTime Time = (Modified != DateTime.MinValue) ? Modified : Created;
            if (Time == DateTime.MinValue)
                return 0;
            DateTime Utc = (Time.Kind == DateTimeKind.Utc) ?
                Time : Time.ToUniversalTime();
            long Seconds = new DateTimeOffset(Utc).ToUnixTimeSeconds();
            if (Seconds < 0)
                return 0;
            if (Seconds > Int32.MaxValue)
                return (uint)Int32.MaxValue;
            return (uint)Seconds;
        }

        private static bool TryPlan(LinuxFilesystem Fs, out Plan Plan)
        {
            Plan = null;
            if ((Fs == null) || (Fs.Fs?.Root == null))
                return false;

            string BufText = Fs.GetFilesystemOption("kfs", "bufsize",
                KfsFormat.DefaultBlockSize.ToString(CultureInfo.InvariantCulture));
            if (!TryParseOptionInt(BufText, out int BlockSize))
                return false;
            if ((BlockSize < KfsFormat.MinBlockSize) ||
                (BlockSize > KfsFormat.MaxBlockSize) ||
                ((BlockSize % 512) != 0))
                return false;

            string BlocksText = Fs.GetFilesystemOption("kfs", "blocks", "0");
            if (!TryParseOptionLong(BlocksText, out long OptionBlocks))
                return false;
            if (OptionBlocks < 0)
                return false;

            long? ExplicitTotal = null;
            if (OptionBlocks > 0)
                ExplicitTotal = OptionBlocks;

            if (Fs.FsSize > 0)
            {
                if ((Fs.FsSize % BlockSize) != 0)
                    return false;
                long SizeBlocks = Fs.FsSize / BlockSize;
                if (SizeBlocks < 3)
                    return false;
                if (ExplicitTotal.HasValue && (ExplicitTotal.Value != SizeBlocks))
                    return false;
                ExplicitTotal = SizeBlocks;
            }

            var P = new Plan
            {
                BlockSize = BlockSize,
                BufSize = KfsFormat.BufferSize(BlockSize),
                DirPerBuf = KfsFormat.DirPerBuf(BlockSize),
                IndPerBuf = KfsFormat.IndPerBuf(BlockSize),
                FreeEntriesPerBuf = KfsFormat.FreeEntriesPerBuf(BlockSize)
            };
            if ((P.BufSize < KfsFormat.DentrySize) || (P.DirPerBuf < 1) ||
                (P.IndPerBuf < 1) || (P.FreeEntriesPerBuf < 2))
                return false;

            var Root = new WNode
            {
                Name = "/",
                NameBytes = new byte[] { (byte)'/' },
                Path = "/",
                IsDir = true,
                Qid = KfsFormat.QpRoot,
                Perms = (ushort)(Fs.Fs.Root.Mode & 0x1FF)
            };
            if (!TryMapId(Fs.Fs.Root.User, out Root.UidRaw) ||
                !TryMapId(Fs.Fs.Root.Group, out Root.GidRaw))
                return false;
            Root.Mtime = ToUnixSeconds(Fs.Fs.Root.Modified, Fs.Fs.Root.Created);
            Root.Atime = Root.Mtime;

            P.Root = Root;
            P.AllNodes.Add(Root);
            uint NextQid = 10;
            if (!TryBuildChildren(Fs.Fs.Root, Root, 0, P, ref NextQid))
                return false;
            P.QidGen = NextQid;

            if (!TryAllocateStreams(P, ref NextQid))
                return false;
            if (!TryResolveVolumeSize(P, ExplicitTotal))
                return false;
            Plan = P;
            return true;
        }

        private static bool TryBuildChildren(Dir Source, WNode Parent, int Depth,
            Plan P, ref uint NextQid)
        {
            if (Depth > MaxDepth)
                return false;
            var Names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var Item in Source.Items)
            {
                if (Item == null)
                    return false;
                string Name = Item.ShortFilename ?? "";
                if (!KfsFormat.IsValidName(Name))
                    return false;
                if (!Names.Add(Name))
                    return false;
                byte[] NameBytes = Encoding.UTF8.GetBytes(Name);
                if ((NameBytes.Length == 0) ||
                    (NameBytes.Length >= KfsFormat.NameLength))
                    return false;
                if (NextQid >= (KfsFormat.QpDir - 1))
                    return false;
                NextQid++;

                var Node = new WNode
                {
                    Name = Name,
                    NameBytes = NameBytes,
                    Path = (Parent.Path == "/") ? "/" + Name : Parent.Path + "/" + Name,
                    Qid = NextQid,
                    Perms = (ushort)(Item.Mode & 0x1FF)
                };
                if (!TryMapId(Item.User, out Node.UidRaw) ||
                    !TryMapId(Item.Group, out Node.GidRaw))
                    return false;
                Node.Mtime = ToUnixSeconds(Item.Modified, Item.Created);
                Node.Atime = Node.Mtime;

                if (Item.ItemType == FilesystemItemType.Directory)
                {
                    if (!(Item is Dir DirItem))
                        return false;
                    Node.IsDir = true;
                    if (!TryBuildChildren(DirItem, Node, Depth + 1, P, ref NextQid))
                        return false;
                }
                else if (Item.ItemType == FilesystemItemType.File)
                {
                    if (!(Item is File FileItem))
                        return false;
                    Node.IsDir = false;
                    Node.Content = FileItem.Content ?? Array.Empty<byte>();
                }
                else
                {
                    // kfs has only regular files and directories.
                    return false;
                }

                Parent.Children.Add(Node);
                P.AllNodes.Add(Node);
            }
            return true;
        }

        private static bool TryAllocateStreams(Plan P, ref uint UnusedNextQid)
        {
            // qids are allocated during tree construction; P.QidGen holds the
            // last assigned value. Check it fits the signed 31-bit path space.
            if (P.QidGen >= KfsFormat.QpDir)
                return false;
            long MaxStreamBlocks = (long)KfsFormat.DirectBlocks +
                P.IndPerBuf + (long)P.IndPerBuf * P.IndPerBuf;
            long NextBlock = 3;

            foreach (var Node in P.AllNodes)
            {
                long StreamBlocks = Node.IsDir ?
                    ((long)Node.Children.Count + P.DirPerBuf - 1) / P.DirPerBuf :
                    ((long)Node.Content.Length + P.BufSize - 1) / P.BufSize;
                if (StreamBlocks > MaxStreamBlocks)
                    return false;

                int DataCount = (int)StreamBlocks;
                Node.DataBlocks = new uint[DataCount];
                for (int I = 0; I < DataCount; I++)
                {
                    if (!TryAllocBlock(P, ref NextBlock, out uint Addr))
                        return false;
                    Node.DataBlocks[I] = Addr;
                }
                for (int I = 0; (I < DataCount) && (I < KfsFormat.DirectBlocks); I++)
                    Node.Dblock[I] = Node.DataBlocks[I];

                if (DataCount > KfsFormat.DirectBlocks)
                {
                    int FirstIndirect = Math.Min(
                        DataCount - KfsFormat.DirectBlocks, P.IndPerBuf);
                    if (!TryAllocBlock(P, ref NextBlock, out Node.Iblock))
                        return false;
                    Node.IblockEntries = new uint[FirstIndirect];
                    Array.Copy(Node.DataBlocks, KfsFormat.DirectBlocks,
                        Node.IblockEntries, 0, FirstIndirect);

                    int Remaining = DataCount - KfsFormat.DirectBlocks - P.IndPerBuf;
                    if (Remaining > 0)
                    {
                        if (!TryAllocBlock(P, ref NextBlock, out Node.Diblock))
                            return false;
                        int SubCount = (Remaining + P.IndPerBuf - 1) / P.IndPerBuf;
                        Node.DiblockEntries = new uint[SubCount];
                        Node.SubBlocks = new uint[SubCount][];
                        int SourceIndex = KfsFormat.DirectBlocks + P.IndPerBuf;
                        for (int S = 0; S < SubCount; S++)
                        {
                            if (!TryAllocBlock(P, ref NextBlock,
                                    out Node.DiblockEntries[S]))
                                return false;
                            int Count = Math.Min(P.IndPerBuf,
                                Remaining - S * P.IndPerBuf);
                            Node.SubBlocks[S] = new uint[Count];
                            Array.Copy(Node.DataBlocks, SourceIndex,
                                Node.SubBlocks[S], 0, Count);
                            SourceIndex += Count;
                        }
                    }
                }
            }

            P.UsedEnd = NextBlock;
            return true;
        }

        private static bool TryAllocBlock(Plan P, ref long NextBlock, out uint Addr)
        {
            Addr = 0;
            if (NextBlock >= (long)KfsFormat.QpDir)
                return false;
            Addr = (uint)NextBlock;
            NextBlock++;
            return true;
        }

        private static bool TryResolveVolumeSize(Plan P, long? ExplicitTotal)
        {
            long Required = P.UsedEnd;
            long Total;
            if (ExplicitTotal.HasValue)
            {
                Total = ExplicitTotal.Value;
                if (Total < Required)
                    return false;
            }
            else
            {
                long Slack = Math.Max(16L, Required / 16L);
                Total = Required + Slack;
                if (Total < 256)
                    Total = 256;
            }

            if ((Total < 3) || (Total > Int32.MaxValue))
                return false;
            if ((Total >= (long)KfsFormat.QpDir) ||
                (Total * (long)P.BlockSize > Int32.MaxValue))
                return false;
            P.TotalBlocks = (int)Total;
            return true;
        }

        public override void WriteFs(LinuxFilesystem Fs)
        {
            if (!TryPlan(Fs, out Plan P))
                throw new InvalidOperationException(
                    "kfs cannot store this filesystem (only files and directories, " +
                    "names up to 27 bytes with bytes > 0x20, 16-bit owners, and a " +
                    "volume large enough for the contents)");
            FsData = Render(P);
        }

        private static byte[] Render(Plan P)
        {
            byte[] Image = new byte[(int)((long)P.TotalBlocks * P.BlockSize)];

            // Block 0: "kfs wren device\n<blocksize>\n" at byte offset 256.
            byte[] Note = Encoding.ASCII.GetBytes(
                KfsFormat.WrenMagic + P.BlockSize.ToString(CultureInfo.InvariantCulture) + "\n");
            Array.Copy(Note, 0, Image, 256, Note.Length);

            foreach (var Node in P.AllNodes)
                RenderNode(P, Image, Node);

            // Block 2: the root Dentry (slot 0); the rest is unused.
            byte[] RootBlock = new byte[P.BlockSize];
            WriteDentry(RootBlock, 0, P.Root);
            KfsFormat.WriteTag(RootBlock, P.BlockSize, KfsFormat.TagDir,
                KfsFormat.QpRoot);
            CopyBlock(Image, P, 2, RootBlock);

            // Free list: blocks [UsedEnd, TotalBlocks) are unused. Build the
            // Superb/Fbuf chain exactly like kfs addfree() (descending order).
            int Fep = P.FreeEntriesPerBuf;
            uint[] FreeArr = new uint[Fep];
            int NFree = 1;
            FreeArr[0] = 0;
            long TFree = 0;
            for (long A = (long)P.TotalBlocks - 1; A >= P.UsedEnd; A--)
            {
                if (NFree >= Fep)
                {
                    byte[] Continuation = new byte[P.BlockSize];
                    KfsFormat.WriteI32(Continuation, 0, NFree);
                    for (int I = 0; I < Fep; I++)
                        KfsFormat.WriteI32(Continuation, 4 + I * 4, (int)FreeArr[I]);
                    KfsFormat.WriteTag(Continuation, P.BlockSize,
                        KfsFormat.TagFree, KfsFormat.QpNone);
                    CopyBlock(Image, P, (uint)A, Continuation);
                    NFree = 0;
                }
                FreeArr[NFree++] = (uint)A;
                TFree++;
            }

            // Block 1: Superb (Super1 + Fbuf) followed by the Tag.
            byte[] Super = new byte[P.BlockSize];
            KfsFormat.WriteI32(Super, 0, 1);                // fstart
            KfsFormat.WriteI32(Super, 4, P.TotalBlocks);    // fsize
            KfsFormat.WriteI32(Super, 8, (int)TFree);       // tfree
            KfsFormat.WriteI32(Super, 12, (int)P.QidGen);   // qidgen
            KfsFormat.WriteI32(Super, 16, 1);               // fsok (clean)
            KfsFormat.WriteI32(Super, 20, 0);               // roraddr
            KfsFormat.WriteI32(Super, 24, 0);               // last
            KfsFormat.WriteI32(Super, 28, 0);               // next
            KfsFormat.WriteI32(Super, 32, NFree);
            for (int I = 0; I < Fep; I++)
                KfsFormat.WriteI32(Super, 36 + I * 4, (int)FreeArr[I]);
            KfsFormat.WriteTag(Super, P.BlockSize, KfsFormat.TagSuper,
                KfsFormat.QpSuper);
            CopyBlock(Image, P, 1, Super);

            return Image;
        }

        private static void RenderNode(Plan P, byte[] Image, WNode Node)
        {
            if (Node.IsDir)
            {
                for (int I = 0; I < Node.DataBlocks.Length; I++)
                {
                    byte[] Block = new byte[P.BlockSize];
                    for (int Slot = 0; Slot < P.DirPerBuf; Slot++)
                    {
                        int ChildIndex = I * P.DirPerBuf + Slot;
                        if (ChildIndex >= Node.Children.Count)
                            break;
                        WriteDentry(Block, Slot * KfsFormat.DentrySize,
                            Node.Children[ChildIndex]);
                    }
                    KfsFormat.WriteTag(Block, P.BlockSize, KfsFormat.TagDir,
                        Node.Qid);
                    CopyBlock(Image, P, Node.DataBlocks[I], Block);
                }
            }
            else
            {
                for (int I = 0; I < Node.DataBlocks.Length; I++)
                {
                    byte[] Block = new byte[P.BlockSize];
                    int SourceOffset = I * P.BufSize;
                    int Count = Math.Min(P.BufSize, Node.Content.Length - SourceOffset);
                    if (Count > 0)
                        Array.Copy(Node.Content, SourceOffset, Block, 0, Count);
                    KfsFormat.WriteTag(Block, P.BlockSize, KfsFormat.TagFile,
                        Node.Qid);
                    CopyBlock(Image, P, Node.DataBlocks[I], Block);
                }
            }

            if (Node.Iblock != 0)
                RenderIndirect(P, Image, Node, Node.Iblock, KfsFormat.TagInd1,
                    Node.IblockEntries);
            if (Node.Diblock != 0)
            {
                RenderIndirect(P, Image, Node, Node.Diblock, KfsFormat.TagInd2,
                    Node.DiblockEntries);
                foreach (var Sub in Node.SubBlocks)
                {
                    int Index = Array.IndexOf(Node.SubBlocks, Sub);
                    RenderIndirect(P, Image, Node, Node.DiblockEntries[Index],
                        KfsFormat.TagInd1, Sub);
                }
            }
        }

        private static void RenderIndirect(Plan P, byte[] Image, WNode Node,
            uint BlockAddr, int Tag, uint[] Entries)
        {
            byte[] Block = new byte[P.BlockSize];
            for (int I = 0; I < Entries.Length; I++)
                KfsFormat.WriteU32(Block, I * 4, Entries[I]);
            KfsFormat.WriteTag(Block, P.BlockSize, Tag, Node.Qid);
            CopyBlock(Image, P, BlockAddr, Block);
        }

        private static void WriteDentry(byte[] Block, int Off, WNode Node)
        {
            Array.Copy(Node.NameBytes, 0, Block, Off, Node.NameBytes.Length);
            KfsFormat.WriteU16(Block, Off + 28, Node.UidRaw);
            KfsFormat.WriteU16(Block, Off + 30, Node.GidRaw);
            ushort Mode = (ushort)(KfsFormat.ModeAllocated |
                (Node.IsDir ? KfsFormat.ModeDirectory : 0) |
                (Node.Perms & 0x1FF));
            KfsFormat.WriteU16(Block, Off + 32, Mode);
            KfsFormat.WriteU16(Block, Off + 34, 0);
            uint Qid = Node.Qid | (Node.IsDir ? KfsFormat.QpDir : 0);
            KfsFormat.WriteU32(Block, Off + 36, Qid);
            KfsFormat.WriteU32(Block, Off + 40, 0);
            KfsFormat.WriteI32(Block, Off + 44, Node.IsDir ? 0 : Node.Size);
            for (int I = 0; I < KfsFormat.DirectBlocks; I++)
                KfsFormat.WriteU32(Block, Off + 48 + I * 4, Node.Dblock[I]);
            KfsFormat.WriteU32(Block, Off + 72, Node.Iblock);
            KfsFormat.WriteU32(Block, Off + 76, Node.Diblock);
            KfsFormat.WriteU32(Block, Off + 80, Node.Atime);
            KfsFormat.WriteU32(Block, Off + 84, Node.Mtime);
        }

        private static void CopyBlock(byte[] Image, Plan P, uint BlockAddr,
            byte[] Block)
        {
            long Offset = (long)BlockAddr * P.BlockSize;
            Array.Copy(Block, 0, Image, Offset, P.BlockSize);
        }
    }
}
