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
    /// Builds a fresh SGI IRIX EFS (Extent File System) volume:
    /// 512-byte basic blocks, superblock at block 1, block bitmap from
    /// block 2, one cylinder group with inode table, extent-based files and
    /// directories (direct and indirect extent descriptors), inline/remote
    /// symlinks, device nodes, FIFOs and sockets.
    /// </summary>
    public sealed class SgiEfsWriter : Writer
    {
        private const int BlockSize = SgiEfsFormat.BlockSize;

        private enum NodeKind
        {
            File,
            Directory,
            SymLink,
            Character,
            Block,
            Fifo,
            Socket
        }

        private sealed class Node
        {
            public string Name;
            public byte[] NameBytes = Array.Empty<byte>();
            public string Path;
            public NodeKind Kind;
            public Node Parent;
            public readonly List<Node> Children = new List<Node>();
            public uint Ino;
            public uint Perm;
            public uint User;
            public uint Group;
            public uint Size;
            public uint Major;
            public uint Minor;
            public DateTime Modified = DateTime.MinValue;
            public DateTime Created = DateTime.MinValue;
            public byte[] Content = Array.Empty<byte>();
            public byte[] TargetBytes = Array.Empty<byte>();
            public byte[] DirBytes = Array.Empty<byte>();
            public int DataBlocks;
            public int LeafCount;
            public int IndirectBlocks;
            public bool InlineSymLink;
            public int DataStart;
            public int IndirectStart;
            public List<SgiEfsExtent> LeafExtents = new List<SgiEfsExtent>();
            public List<SgiEfsExtent> InodeExtents = new List<SgiEfsExtent>();
        }

        private sealed class Layout
        {
            public int TotalBlocks;
            public int BitmapBytes;
            public int BitmapBlocks;
            public int FirstCg;
            public int CgInodeBlocks;
            public int CgSize;
            public int CgCount = 1;
            public int NextBlock;
        }

        private byte[] FsData;
        public override bool HasRawStreamData => FsData != null;
        public override byte[] RawStream => FsData;

        private string FsName = "NYAEFS";
        private string FsPack = "NOPACK";
        private int SectorsPerTrack = 32;
        private int Heads = 10;
        private int ExplicitBlocks = 0;
        private bool HasExplicitBlocks = false;

        private readonly List<Node> AllNodes = new List<Node>();
        private readonly List<Node> Directories = new List<Node>();
        private uint NextInode;
        private int ContentBlocks;

        private void Reset()
        {
            FsData = null;
            AllNodes.Clear();
            Directories.Clear();
            NextInode = SgiEfsFormat.RootInode + 1;
            ContentBlocks = 0;
        }

        private static byte[] EncodeFixed(string Text, int Length, string OptionName)
        {
            if (Text == null)
                Text = "";
            byte[] Bytes = Encoding.Latin1.GetBytes(Text);
            if (Bytes.Length > Length)
                throw new InvalidOperationException(
                    "EFS: " + OptionName + " is limited to " + Length + " Latin-1 characters");
            foreach (byte B in Bytes)
                if (B < 0x20)
                    throw new InvalidOperationException("EFS: invalid character in " + OptionName);
            byte[] Result = new byte[Length];
            Buffer.BlockCopy(Bytes, 0, Result, 0, Bytes.Length);
            return Result;
        }

        private void ParseOptions(LinuxFilesystem Fs)
        {
            string NameOpt = Fs.GetFilesystemOption("efs", "name", "NYAEFS");
            FsName = String.IsNullOrEmpty(NameOpt) ? "NYAEFS" : NameOpt;
            EncodeFixed(FsName, 6, "efs.name");
            string PackOpt = Fs.GetFilesystemOption("efs", "pack", "NOPACK");
            FsPack = String.IsNullOrEmpty(PackOpt) ? "NOPACK" : PackOpt;
            EncodeFixed(FsPack, 6, "efs.pack");

            string SectorsOpt = Fs.GetFilesystemOption("efs", "sectors", "32");
            if (!Int32.TryParse(SectorsOpt, NumberStyles.Integer, CultureInfo.InvariantCulture,
                    out SectorsPerTrack) || (SectorsPerTrack < 1) || (SectorsPerTrack > 0xFFFF))
                throw new InvalidOperationException("EFS: invalid efs.sectors option");
            string HeadsOpt = Fs.GetFilesystemOption("efs", "heads", "10");
            if (!Int32.TryParse(HeadsOpt, NumberStyles.Integer, CultureInfo.InvariantCulture,
                    out Heads) || (Heads < 1) || (Heads > 0xFFFF))
                throw new InvalidOperationException("EFS: invalid efs.heads option");

            string BlocksOpt = Fs.GetFilesystemOption("efs", "blocks", null);
            if (!String.IsNullOrEmpty(BlocksOpt))
            {
                if (!Int32.TryParse(BlocksOpt.Trim(), NumberStyles.Integer,
                        CultureInfo.InvariantCulture, out ExplicitBlocks) || (ExplicitBlocks < 64))
                    throw new InvalidOperationException("EFS: invalid efs.blocks option");
                HasExplicitBlocks = true;
            }
        }

        private static DateTime PickTime(FilesystemItem Item, DateTime Fallback)
        {
            if ((Item.Modified != DateTime.MinValue) && (Item.Modified > DateTime.MinValue))
                return Item.Modified;
            return Fallback;
        }

        private Node ConvertNode(FilesystemItem Item, Node Parent, int Depth)
        {
            if (Depth > 64)
                throw new InvalidOperationException("EFS: directory tree is too deep");
            if ((Item.User > UInt16.MaxValue) || (Item.Group > UInt16.MaxValue))
                throw new InvalidOperationException("EFS: UID/GID must fit in 16 bits");

            var N = new Node
            {
                Parent = Parent,
                Perm = Item.Mode & 0xFFFu,
                User = Item.User,
                Group = Item.Group,
                Modified = Item.Modified,
                Created = Item.Created
            };

            if (Parent == null)
            {
                N.Name = "";
                N.Path = "";
                N.Kind = NodeKind.Directory;
                N.Ino = SgiEfsFormat.RootInode;
            }
            else
            {
                N.Name = Item.ShortFilename ?? "";
                if (!SgiEfsFormat.IsValidName(N.Name))
                    throw new InvalidOperationException("EFS: invalid filename '" + N.Name + "'");
                N.NameBytes = SgiEfsFormat.EncodeName(N.Name);
                N.Path = Parent.Path.Length == 0 ? N.Name : Parent.Path + "/" + N.Name;
                N.Ino = NextInode++;
            }

            switch (Item.ItemType)
            {
                case FilesystemItemType.Directory:
                    N.Kind = NodeKind.Directory;
                    if (Parent != null)
                        Directories.Add(N);
                    break;
                case FilesystemItemType.File:
                    N.Kind = NodeKind.File;
                    N.Content = ((NyaFs.Filesystem.Universal.Items.File)Item).Content ?? Array.Empty<byte>();
                    N.Size = (uint)N.Content.Length;
                    break;
                case FilesystemItemType.SymLink:
                    N.Kind = NodeKind.SymLink;
                    string Target = ((SymLink)Item).Target ?? "";
                    N.TargetBytes = SgiEfsFormat.EncodeName(Target);
                    N.Size = (uint)N.TargetBytes.Length;
                    N.InlineSymLink = N.TargetBytes.Length <= 96;
                    if (!N.InlineSymLink)
                        N.Content = N.TargetBytes;
                    break;
                case FilesystemItemType.Character:
                case FilesystemItemType.Block:
                    N.Kind = Item.ItemType == FilesystemItemType.Character
                        ? NodeKind.Character : NodeKind.Block;
                    if (Item is NyaFs.Filesystem.Universal.Items.Char CharItem)
                    {
                        N.Major = CharItem.Major;
                        N.Minor = CharItem.Minor;
                    }
                    else if (Item is NyaFs.Filesystem.Universal.Items.Block BlockItem)
                    {
                        N.Major = BlockItem.Major;
                        N.Minor = BlockItem.Minor;
                    }
                    ValidateDevice(N.Major, N.Minor);
                    break;
                case FilesystemItemType.Fifo:
                    N.Kind = NodeKind.Fifo;
                    break;
                case FilesystemItemType.Socket:
                    N.Kind = NodeKind.Socket;
                    break;
                default:
                    throw new InvalidOperationException("EFS: unsupported item type " + Item.ItemType);
            }

            AllNodes.Add(N);
            if (Parent != null)
            {
                foreach (Node Existing in Parent.Children)
                    if (Existing.Name == N.Name)
                        throw new InvalidOperationException("EFS: duplicate filename '" + N.Name + "'");
                Parent.Children.Add(N);
            }

            if (N.Kind == NodeKind.Directory)
            {
                var Dir = (NyaFs.Filesystem.Universal.Items.Dir)Item;
                foreach (FilesystemItem Child in Dir.Items)
                    ConvertNode(Child, N, Depth + 1);
                N.Size = 0;
            }
            return N;
        }

        private static void ValidateDevice(uint Major, uint Minor)
        {
            if ((Major > 0x1FFu) || (Minor > 0x3FFFFu))
                throw new InvalidOperationException("EFS: device numbers exceed 9-bit major / 18-bit minor");
        }

        private static byte[] BuildDirectoryBlock(List<(byte[] Name, uint Ino)> Entries, ref int Index)
        {
            byte[] Block = new byte[BlockSize];
            int Cursor = BlockSize;
            int Slots = 0;
            int First = BlockSize;
            while ((Index < Entries.Count))
            {
                var Entry = Entries[Index];
                int Len = Entry.Name.Length;
                int Size = 6 + Len - (Len & 1);
                if (Cursor - Size < SgiEfsFormat.DirectoryHeaderSize + Slots + 1)
                    break;
                if (Slots >= 255)
                    break;
                Cursor -= Size;
                if (Cursor < First)
                    First = Cursor;
                SgiEfsFormat.WriteBe32(Block, Cursor, Entry.Ino);
                Block[Cursor + 4] = (byte)Len;
                Buffer.BlockCopy(Entry.Name, 0, Block, Cursor + 5, Len);
                Block[SgiEfsFormat.DirectoryHeaderSize + Slots] = (byte)(Cursor >> 1);
                Slots++;
                Index++;
            }
            SgiEfsFormat.WriteBe16(Block, 0, SgiEfsFormat.DirMagic);
            Block[2] = (byte)(First >> 1);
            Block[3] = (byte)Slots;
            return Block;
        }

        private byte[] BuildDirectory(Node Dir)
        {
            var Entries = new List<(byte[] Name, uint Ino)>
            {
                (new byte[] { (byte)'.' }, Dir.Ino),
                (new byte[] { (byte)'.', (byte)'.' }, Dir.Parent != null ? Dir.Parent.Ino : Dir.Ino)
            };
            foreach (Node Child in Dir.Children)
                Entries.Add((Child.NameBytes, Child.Ino));
            var Blocks = new List<byte[]>();
            int Index = 0;
            while (Index < Entries.Count)
            {
                int Before = Index;
                byte[] Block = BuildDirectoryBlock(Entries, ref Index);
                if (Index == Before)
                    throw new InvalidOperationException("EFS: directory entry does not fit in a block");
                Blocks.Add(Block);
            }
            byte[] Result = new byte[Blocks.Count * BlockSize];
            for (int I = 0; I < Blocks.Count; I++)
                Buffer.BlockCopy(Blocks[I], 0, Result, I * BlockSize, BlockSize);
            Dir.DirBytes = Result;
            Dir.Size = (uint)Result.Length;
            return Result;
        }

        private static int CalcBitmapBlocks(int BitmapBytes) =>
            (BitmapBytes + BlockSize - 1) / BlockSize;

        private static int CalcFirstCg(int TotalBlocks)
        {
            int BitmapBytes = (TotalBlocks + 7) / 8;
            int BitmapBlocks = CalcBitmapBlocks(BitmapBytes);
            int Needed = Math.Max(32, 2 + BitmapBlocks);
            return (Needed + 31) & ~31;
        }

        private bool TryCalcLayout(int TotalBlocks, int InodeBlocks, out Layout Plan)
        {
            Plan = null;
            if ((TotalBlocks < 64) || (TotalBlocks > SgiEfsFormat.MaxBlocks))
                return false;
            int BitmapBytes = (TotalBlocks + 7) / 8;
            int BitmapBlocks = CalcBitmapBlocks(BitmapBytes);
            int FirstCg = CalcFirstCg(TotalBlocks);
            if ((InodeBlocks < 4) || (InodeBlocks > UInt16.MaxValue))
                return false;
            if ((long)FirstCg + InodeBlocks + ContentBlocks > TotalBlocks)
                return false;
            int CgSize = TotalBlocks - FirstCg;
            if (CgSize <= InodeBlocks)
                return false;
            Plan = new Layout
            {
                TotalBlocks = TotalBlocks,
                BitmapBytes = BitmapBytes,
                BitmapBlocks = BitmapBlocks,
                FirstCg = FirstCg,
                CgInodeBlocks = InodeBlocks,
                CgSize = CgSize,
                CgCount = 1,
                NextBlock = FirstCg + InodeBlocks + ContentBlocks
            };
            return true;
        }

        private void PlanNodeData()
        {
            ContentBlocks = 0;
            foreach (Node Node in AllNodes)
            {
                byte[] Data = null;
                if (Node.Kind == NodeKind.Directory)
                    Data = BuildDirectory(Node);
                else if (Node.Kind == NodeKind.File)
                    Data = Node.Content;
                else if ((Node.Kind == NodeKind.SymLink) && !Node.InlineSymLink)
                    Data = Node.TargetBytes;

                if ((Data == null) || (Data.Length == 0))
                {
                    Node.DataBlocks = 0;
                    Node.LeafCount = 0;
                    Node.IndirectBlocks = 0;
                    Node.Size = (Node.Kind == NodeKind.SymLink) ? (uint)Node.TargetBytes.Length
                        : (Node.Kind == NodeKind.File) ? (uint)(Node.Content?.Length ?? 0) : 0;
                    continue;
                }
                int Blocks = (Data.Length + BlockSize - 1) / BlockSize;
                int Leafs = (Blocks + SgiEfsFormat.MaxExtentBlocks - 1) / SgiEfsFormat.MaxExtentBlocks;
                if (Leafs > Int16.MaxValue)
                    throw new InvalidOperationException("EFS: file has too many extents");
                Node.DataBlocks = Blocks;
                Node.LeafCount = Leafs;
                Node.IndirectBlocks = 0;
                if (Leafs > SgiEfsFormat.DirectExtents)
                {
                    Node.IndirectBlocks = (Leafs + SgiEfsFormat.ExtentsPerBlock - 1) /
                        SgiEfsFormat.ExtentsPerBlock;
                    int Groups = (Node.IndirectBlocks + SgiEfsFormat.MaxExtentBlocks - 1) /
                        SgiEfsFormat.MaxExtentBlocks;
                    if (Groups > SgiEfsFormat.DirectExtents)
                        throw new InvalidOperationException("EFS: file requires too many indirect descriptors");
                }
                ContentBlocks = checked(ContentBlocks + Blocks + Node.IndirectBlocks);
            }
        }

        private byte[] AllocateNodeData(Node Node, int Start, byte[] Image)
        {
            if (Node.DataBlocks == 0)
            {
                Node.InodeExtents = new List<SgiEfsExtent>();
                return Image;
            }
            Node.DataStart = Start;
            int Remaining = Node.DataBlocks;
            int Logical = 0;
            int Cursor = Start;
            while (Remaining > 0)
            {
                int Len = Math.Min(SgiEfsFormat.MaxExtentBlocks, Remaining);
                Node.LeafExtents.Add(new SgiEfsExtent
                {
                    Magic = 0,
                    Block = (uint)Cursor,
                    Length = (byte)Len,
                    Offset = (uint)Logical
                });
                Cursor += Len;
                Logical += Len;
                Remaining -= Len;
            }

            byte[] Data = null;
            if (Node.Kind == NodeKind.Directory)
                Data = Node.DirBytes;
            else if (Node.Kind == NodeKind.File)
                Data = Node.Content;
            else if ((Node.Kind == NodeKind.SymLink) && !Node.InlineSymLink)
                Data = Node.TargetBytes;
            if ((Data != null) && (Data.Length > 0))
                Buffer.BlockCopy(Data, 0, Image, checked(Node.DataStart * BlockSize), Data.Length);

            if (Node.LeafCount <= SgiEfsFormat.DirectExtents)
            {
                Node.InodeExtents = Node.LeafExtents;
                return Image;
            }

            Node.IndirectStart = Cursor;
            Node.LeafExtents.Capacity = Node.LeafCount;
            Node.InodeExtents = new List<SgiEfsExtent>();
            int IndirectRemaining = Node.IndirectBlocks;
            int GroupStart = 0;
            int DescriptorIndex = 0;
            int TotalGroups = (Node.IndirectBlocks + SgiEfsFormat.MaxExtentBlocks - 1) /
                SgiEfsFormat.MaxExtentBlocks;
            while (IndirectRemaining > 0)
            {
                int Len = Math.Min(SgiEfsFormat.MaxExtentBlocks, IndirectRemaining);
                Node.InodeExtents.Add(new SgiEfsExtent
                {
                    Magic = 0,
                    Block = (uint)(Node.IndirectStart + GroupStart),
                    Length = (byte)Len,
                    Offset = DescriptorIndex == 0 ? (uint)TotalGroups : 0u
                });
                GroupStart += Len;
                IndirectRemaining -= Len;
                DescriptorIndex++;
            }

            for (int I = 0; I < Node.LeafExtents.Count; I++)
            {
                int BlockIdx = I / SgiEfsFormat.ExtentsPerBlock;
                int EntryIdx = I % SgiEfsFormat.ExtentsPerBlock;
                int Offset = (Node.IndirectStart + BlockIdx) * BlockSize + EntryIdx * 8;
                Node.LeafExtents[I].Write(Image, Offset);
            }
            return Image;
        }

        private void WriteInode(byte[] Image, Node Node, Layout Plan, uint Ctime)
        {
            uint Ino = Node.Ino;
            int Block = Plan.FirstCg + checked((int)(Ino / SgiEfsFormat.InodesPerBlock));
            int Slot = checked((int)(Ino % SgiEfsFormat.InodesPerBlock));
            int Offset = Block * BlockSize + Slot * SgiEfsFormat.InodeSize;
            byte[] Buf = new byte[SgiEfsFormat.InodeSize];

            ushort Type;
            switch (Node.Kind)
            {
                case NodeKind.Directory: Type = SgiEfsFormat.ModeDir; break;
                case NodeKind.File: Type = SgiEfsFormat.ModeFile; break;
                case NodeKind.SymLink: Type = SgiEfsFormat.ModeSymLink; break;
                case NodeKind.Character: Type = SgiEfsFormat.ModeChar; break;
                case NodeKind.Block: Type = SgiEfsFormat.ModeBlock; break;
                case NodeKind.Fifo: Type = SgiEfsFormat.ModeFifo; break;
                case NodeKind.Socket: Type = SgiEfsFormat.ModeSocket; break;
                default: throw new InvalidOperationException("EFS: invalid node kind");
            }
            ushort Mode = (ushort)(Type | (Node.Perm & 0xFFFu));
            uint Nlink;
            if (Node.Kind == NodeKind.Directory)
            {
                uint Subdirs = 0;
                foreach (Node Child in Node.Children)
                    if (Child.Kind == NodeKind.Directory)
                        Subdirs++;
                Nlink = 2 + Subdirs;
            }
            else
                Nlink = 1;

            uint Mtime = SgiEfsFormat.TimeToUnix(Node.Modified);
            uint Ct = SgiEfsFormat.TimeToUnix(
                Node.Created != DateTime.MinValue ? Node.Created : Node.Modified);

            SgiEfsFormat.WriteBe16(Buf, 0, Mode);
            SgiEfsFormat.WriteBe16(Buf, 2, Nlink);
            SgiEfsFormat.WriteBe16(Buf, 4, Node.User);
            SgiEfsFormat.WriteBe16(Buf, 6, Node.Group);
            SgiEfsFormat.WriteBe32(Buf, 8, Node.Size);
            SgiEfsFormat.WriteBe32(Buf, 12, Mtime);
            SgiEfsFormat.WriteBe32(Buf, 16, Mtime);
            SgiEfsFormat.WriteBe32(Buf, 20, Ct);
            SgiEfsFormat.WriteBe32(Buf, 24, Ctime);
            SgiEfsFormat.WriteBe16(Buf, 28,
                Node.Kind == NodeKind.SymLink && Node.InlineSymLink ? 0u
                : (uint)Node.LeafCount);
            Buf[30] = 0; // di_version
            Buf[31] = 0; // di_spare

            if ((Node.Kind == NodeKind.SymLink) && Node.InlineSymLink)
            {
                if (Node.TargetBytes.Length > 96)
                    throw new InvalidOperationException("EFS: inline symlink target too long");
                Buffer.BlockCopy(Node.TargetBytes, 0, Buf, 32, Node.TargetBytes.Length);
            }
            else if ((Node.Kind == NodeKind.Character) || (Node.Kind == NodeKind.Block))
            {
                ValidateDevice(Node.Major, Node.Minor);
                if ((Node.Major <= 0x7Fu) && (Node.Minor <= 0xFFu))
                {
                    uint OldDev = (Node.Major << 8) | Node.Minor;
                    SgiEfsFormat.WriteBe16(Buf, 32, OldDev);
                    SgiEfsFormat.WriteBe32(Buf, 34, 0);
                }
                else
                {
                    uint NewDev = (Node.Major << 18) | Node.Minor;
                    SgiEfsFormat.WriteBe16(Buf, 32, 0xFFFF);
                    SgiEfsFormat.WriteBe32(Buf, 34, NewDev);
                }
            }
            else
            {
                for (int I = 0; I < Node.InodeExtents.Count && I < SgiEfsFormat.DirectExtents; I++)
                    Node.InodeExtents[I].Write(Buf, 32 + I * 8);
            }

            Buffer.BlockCopy(Buf, 0, Image, Offset, Buf.Length);
        }

        private byte[] BuildImage(LinuxFilesystem Fs)
        {
            Reset();
            if ((Fs == null) || (Fs.Fs?.Root == null))
                throw new InvalidOperationException("EFS: empty filesystem tree");
            ParseOptions(Fs);
            ConvertNode(Fs.Fs.Root, null, 0);
            PlanNodeData();

            int InodeBlocks = Math.Max(4, checked((int)((NextInode + SgiEfsFormat.InodesPerBlock - 1) /
                SgiEfsFormat.InodesPerBlock)));
            if (InodeBlocks > UInt16.MaxValue)
                throw new InvalidOperationException("EFS: too many inodes for one cylinder group");

            Layout Plan = null;
            if (Fs.FsSize > 0)
            {
                if ((Fs.FsSize % BlockSize) != 0)
                    throw new InvalidOperationException("EFS: FsSize must be a multiple of 512 bytes");
                if (Fs.FsSize > (long)SgiEfsFormat.MaxBlocks * BlockSize)
                    throw new InvalidOperationException("EFS: filesystem exceeds the 8 GiB EFS limit");
                int Blocks = checked((int)(Fs.FsSize / BlockSize));
                if (!TryCalcLayout(Blocks, InodeBlocks, out Plan))
                    throw new InvalidOperationException("EFS: filesystem is too small for this tree");
            }
            else if (HasExplicitBlocks)
            {
                if (!TryCalcLayout(ExplicitBlocks, InodeBlocks, out Plan))
                    throw new InvalidOperationException("EFS: efs.blocks is too small for this tree");
            }
            else
            {
                int Blocks = 4096;
                int MaxBlocks = (int)SgiEfsFormat.MaxBlocks;
                while (Blocks <= MaxBlocks)
                {
                    if (TryCalcLayout(Blocks, InodeBlocks, out Plan))
                        break;
                    if (Blocks > MaxBlocks / 2)
                        Blocks = MaxBlocks;
                    else
                        Blocks *= 2;
                    if (Blocks == MaxBlocks)
                    {
                        if (!TryCalcLayout(Blocks, InodeBlocks, out Plan))
                            throw new InvalidOperationException("EFS: filesystem is too large");
                        break;
                    }
                }
                if (Plan == null)
                    throw new InvalidOperationException("EFS: filesystem is too large");
            }

            byte[] Image = new byte[checked(Plan.TotalBlocks * BlockSize)];

            int Cursor = Plan.FirstCg + InodeBlocks;
            foreach (Node Node in AllNodes)
            {
                if (Node.DataBlocks == 0)
                    continue;
                Node.DataStart = Cursor;
                Node.IndirectStart = Cursor + Node.DataBlocks;
                Cursor += Node.DataBlocks + Node.IndirectBlocks;
            }
            if (Cursor != Plan.NextBlock)
                throw new InvalidOperationException("EFS: internal allocation mismatch");

            foreach (Node Node in AllNodes)
                AllocateNodeData(Node, Node.DataStart, Image);

            uint Now = SgiEfsFormat.TimeToUnix(DateTime.UtcNow);
            foreach (Node Node in AllNodes)
                WriteInode(Image, Node, Plan, Now);

            // Bitmap: MSB-first, 0 = used, 1 = free.
            for (int I = 0; I < Plan.TotalBlocks; I++)
            {
                if (I >= Plan.NextBlock)
                {
                    int ByteIdx = I >> 3;
                    int BitIdx = 7 - (I & 7);
                    Image[2 * BlockSize + ByteIdx] |= (byte)(1 << BitIdx);
                }
            }

            // Superblock.
            int Sb = BlockSize;
            uint ChecksumTime = Now;
            SgiEfsFormat.WriteBe32(Image, Sb + 0, (uint)Plan.TotalBlocks);
            SgiEfsFormat.WriteBe32(Image, Sb + 4, (uint)Plan.FirstCg);
            SgiEfsFormat.WriteBe32(Image, Sb + 8, (uint)Plan.CgSize);
            SgiEfsFormat.WriteBe16(Image, Sb + 12, (uint)Plan.CgInodeBlocks);
            SgiEfsFormat.WriteBe16(Image, Sb + 14, (uint)SectorsPerTrack);
            SgiEfsFormat.WriteBe16(Image, Sb + 16, (uint)Heads);
            SgiEfsFormat.WriteBe16(Image, Sb + 18, (uint)Plan.CgCount);
            SgiEfsFormat.WriteBe16(Image, Sb + 20, 0); // clean
            SgiEfsFormat.WriteBe16(Image, Sb + 22, 0);
            SgiEfsFormat.WriteBe32(Image, Sb + 24, ChecksumTime);
            SgiEfsFormat.WriteBe32(Image, Sb + 28, SgiEfsFormat.OldMagic);
            Buffer.BlockCopy(EncodeFixed(FsName, 6, "efs.name"), 0, Image, Sb + 32, 6);
            Buffer.BlockCopy(EncodeFixed(FsPack, 6, "efs.pack"), 0, Image, Sb + 38, 6);
            SgiEfsFormat.WriteBe32(Image, Sb + 44, (uint)Plan.BitmapBytes);
            uint TotalInodes = (uint)(Plan.CgInodeBlocks * SgiEfsFormat.InodesPerBlock);
            SgiEfsFormat.WriteBe32(Image, Sb + 48, (uint)(Plan.TotalBlocks - Plan.NextBlock));
            SgiEfsFormat.WriteBe32(Image, Sb + 52, TotalInodes - NextInode);
            SgiEfsFormat.WriteBe32(Image, Sb + 56, 0); // old-layout bitmap at block 2
            SgiEfsFormat.WriteBe32(Image, Sb + 60, 0); // no replica superblock
            SgiEfsFormat.WriteBe32(Image, Sb + 64, NextInode - 1);
            uint Checksum = SgiEfsFormat.SuperblockChecksum(Image, Sb, true);
            SgiEfsFormat.WriteBe32(Image, Sb + 88, Checksum);
            return Image;
        }

        public override bool CheckFilesystem(LinuxFilesystem Fs)
        {
            if ((Fs == null) || (Fs.Fs?.Root == null))
                return false;
            try
            {
                new SgiEfsWriter().BuildImage(Fs);
                return true;
            }
            catch
            {
                return false;
            }
        }

        public override void WriteFs(LinuxFilesystem Fs)
        {
            try
            {
                FsData = BuildImage(Fs);
            }
            catch (Exception E)
            {
                throw new InvalidOperationException(
                    "EFS writer cannot build the filesystem (check names, types, size or free space): " +
                    E.Message, E);
            }
        }
    }
}
