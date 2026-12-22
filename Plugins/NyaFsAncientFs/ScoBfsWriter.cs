using NyaFs;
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
    /// Writes a fresh SCO UnixWare/OpenServer BFS volume. The layout follows
    /// mkfs.bfs: block 0 superblock, blocks 1.. inode table (64-byte inodes),
    /// reserved root directory blocks, then contiguous file data.
    /// </summary>
    public sealed class ScoBfsWriter : Writer
    {
        private sealed class WGroup
        {
            public byte[] Content;
            public uint Mode;
            public uint Uid;
            public uint Gid;
            public DateTime Modified;
            public int Ino;
            public uint SBlock;
            public uint EBlock;
            public uint EOffset;
            public uint NLink;
        }

        private sealed class WFile
        {
            public string Name;
            public byte[] NameBytes;
            public WGroup Group;
        }

        private sealed class Layout
        {
            public List<WFile> Files = new List<WFile>();
            public List<WGroup> Groups = new List<WGroup>();
            public uint RootMode;
            public uint RootUid;
            public uint RootGid;
            public DateTime RootModified;
            public byte[] FsName = new byte[6];
            public byte[] Volume = new byte[6];
            public int InodeCount;
            public int TotalBlocks;
            public int FirstDataBlock;
            public int RootDirBlocks;
            public int RootDirSize;
        }

        private byte[] LastImage;

        public override byte[] RawStream => LastImage;

        public override bool CheckFilesystem(LinuxFilesystem Fs)
        {
            if (!Build(Fs, false, out _, out string Error))
            {
                Log.Error(0, Error);
                return false;
            }
            return true;
        }

        public override void WriteFs(LinuxFilesystem Fs)
        {
            LastImage = null;
            if (!Build(Fs, true, out byte[] Image, out string Error))
                throw new InvalidOperationException(Error);
            LastImage = Image;
        }

        private static bool Fail(out string Error, string Message)
        {
            Error = Message;
            return false;
        }

        private static bool TryParseCount(string Text, out long Value)
        {
            Value = 0;
            if (String.IsNullOrWhiteSpace(Text))
                return false;
            string T = Text.Trim();
            long N;
            bool Ok;
            if (T.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            {
                T = T.Substring(2);
                if (T.Length == 0)
                    return false;
                ulong U;
                Ok = UInt64.TryParse(T, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out U) &&
                    U <= Int64.MaxValue;
                N = Ok ? (long)U : 0;
            }
            else
            {
                Ok = Int64.TryParse(T, NumberStyles.None, CultureInfo.InvariantCulture, out N);
            }
            if (!Ok || N < 0)
                return false;
            Value = N;
            return true;
        }

        private static bool TryLabelBytes(string Text, string OptionName, out byte[] Bytes, out string Error)
        {
            Bytes = new byte[6];
            Error = null;
            if (String.IsNullOrEmpty(Text))
                return Fail(out Error, "SCO BFS: " + OptionName + " must be 1..6 bytes");
            byte[] Raw;
            try
            {
                Raw = Encoding.UTF8.GetBytes(Text);
            }
            catch
            {
                return Fail(out Error, "SCO BFS: invalid " + OptionName);
            }
            if (Raw.Length < 1 || Raw.Length > 6)
                return Fail(out Error, "SCO BFS: " + OptionName + " must be 1..6 bytes");
            for (int I = 0; I < Raw.Length; I++)
                if (Raw[I] == 0)
                    return Fail(out Error, "SCO BFS: " + OptionName + " contains NUL");
            Buffer.BlockCopy(Raw, 0, Bytes, 0, Raw.Length);
            return true;
        }

        private static int RequiredInodesForEntries(int EntryCount)
        {
            // Root dir reservation = ceil(inodes/32) blocks = 32*that slots.
            for (int N = 1; N <= ScoBfsFormat.MaxInodes; N++)
            {
                int Capacity = ScoBfsFormat.RootDirBlocks(N) * 32;
                if (Capacity >= EntryCount)
                    return N;
            }
            return ScoBfsFormat.MaxInodes + 1;
        }

        private static bool Build(LinuxFilesystem Fs, bool Emit, out byte[] Image, out string Error)
        {
            Image = null;
            Error = null;
            if (Fs == null || Fs.Fs == null || Fs.Fs.Root == null)
                return Fail(out Error, "SCO BFS: no filesystem tree");
            if (Fs.Fs.Root.Xattrs != null && Fs.Fs.Root.Xattrs.Count != 0)
                return Fail(out Error, "SCO BFS: xattrs are not supported");
            if (Fs.Fs.Root.Mode == 0)
                return Fail(out Error, "SCO BFS: invalid root mode");

            string BlocksOpt = Fs.GetFilesystemOption("sco-bfs", "blocks", "0");
            string InodesOpt = Fs.GetFilesystemOption("sco-bfs", "inodes", "0");
            string VolumeOpt = Fs.GetFilesystemOption("sco-bfs", "volume", "      ");
            string FsNameOpt = Fs.GetFilesystemOption("sco-bfs", "fsname", "      ");
            if (!TryParseCount(BlocksOpt, out long RequestedBlocks) || RequestedBlocks < 0)
                return Fail(out Error, "SCO BFS: invalid blocks option");
            if (!TryParseCount(InodesOpt, out long RequestedInodes) || RequestedInodes < 0 ||
                RequestedInodes > ScoBfsFormat.MaxInodes)
                return Fail(out Error, "SCO BFS: invalid inodes option (0..512)");
            if (!TryLabelBytes(VolumeOpt, "volume", out byte[] VolumeBytes, out Error) ||
                !TryLabelBytes(FsNameOpt, "fsname", out byte[] FsNameBytes, out Error))
                return false;

            var L = new Layout
            {
                RootMode = Fs.Fs.Root.Mode & ScoBfsFormat.ModePermMask,
                RootUid = Fs.Fs.Root.User,
                RootGid = Fs.Fs.Root.Group,
                RootModified = Fs.Fs.Root.Modified,
                Volume = VolumeBytes,
                FsName = FsNameBytes
            };

            var Hardlinks = new Dictionary<ulong, WGroup>();
            var Names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var Item in Fs.Fs.Root.Items)
            {
                if (Item.ItemType != FilesystemItemType.File)
                    return Fail(out Error, "SCO BFS: only a flat root directory of regular files is supported ('" + Item.ShortFilename + "')");
                string Name = Item.ShortFilename;
                if (String.IsNullOrEmpty(Name) || Name == "." || Name == ".." ||
                    Name.IndexOf('/') >= 0 || Name.IndexOf('\0') >= 0)
                    return Fail(out Error, "SCO BFS: invalid file name");
                byte[] NameBytes;
                try
                {
                    NameBytes = Encoding.UTF8.GetBytes(Name);
                }
                catch
                {
                    return Fail(out Error, "SCO BFS: invalid file name encoding");
                }
                if (NameBytes.Length < 1 || NameBytes.Length > ScoBfsFormat.NameLength)
                    return Fail(out Error, "SCO BFS: name exceeds 14 UTF-8 bytes: " + Name);
                if (!Names.Add(Name))
                    return Fail(out Error, "SCO BFS: duplicate file name '" + Name + "'");
                if (Item.Xattrs != null && Item.Xattrs.Count != 0)
                    return Fail(out Error, "SCO BFS: xattrs are not supported for '" + Name + "'");

                WGroup G = null;
                if (Item.HardlinkId.HasValue)
                {
                    if (!Hardlinks.TryGetValue(Item.HardlinkId.Value, out G))
                    {
                        G = CreateGroup(Item);
                        Hardlinks[Item.HardlinkId.Value] = G;
                        L.Groups.Add(G);
                    }
                }
                else
                {
                    G = CreateGroup(Item);
                    L.Groups.Add(G);
                }
                G.NLink++;
                L.Files.Add(new WFile { Name = Name, NameBytes = NameBytes, Group = G });
            }

            if (L.Groups.Count > ScoBfsFormat.MaxInodes - 1)
                return Fail(out Error, "SCO BFS: too many unique file inodes (max 511)");
            int EntryCount = 2 + L.Files.Count;
            int CapacityInodes = RequiredInodesForEntries(EntryCount);
            if (CapacityInodes > ScoBfsFormat.MaxInodes)
                return Fail(out Error, "SCO BFS: too many root directory entries for 512 inodes");

            long TotalBlocks;
            if (RequestedBlocks > 0)
                TotalBlocks = RequestedBlocks;
            else if (Fs.FsSize > 0)
            {
                if (Fs.FsSize % ScoBfsFormat.BlockSize != 0)
                    return Fail(out Error, "SCO BFS: FsSize must be a multiple of 512");
                TotalBlocks = Fs.FsSize / ScoBfsFormat.BlockSize;
            }
            else
                TotalBlocks = 0;

            int InodeCount;
            if (RequestedInodes > 0)
            {
                InodeCount = (int)RequestedInodes;
            }
            else
            {
                if (TotalBlocks > 0)
                {
                    long Formula = 8 * (TotalBlocks / 800);
                    if (Formula < 48) Formula = 48;
                    if (Formula > 512) Formula = 512;
                    InodeCount = (int)Formula;
                }
                else
                {
                    InodeCount = 48;
                }
                InodeCount = Math.Max(InodeCount, 1 + L.Groups.Count);
                InodeCount = Math.Max(InodeCount, CapacityInodes);
                if (InodeCount > ScoBfsFormat.MaxInodes)
                    return Fail(out Error, "SCO BFS: too many files/inodes (max 512)");
            }
            if (InodeCount < 1 || InodeCount > ScoBfsFormat.MaxInodes)
                return Fail(out Error, "SCO BFS: inodes must be 1..512");
            if (1 + L.Groups.Count > InodeCount)
                return Fail(out Error, "SCO BFS: the selected inode count cannot hold all files");
            int RootDirBlocks = ScoBfsFormat.RootDirBlocks(InodeCount);
            if (RootDirBlocks * 32 < EntryCount)
                return Fail(out Error, "SCO BFS: root directory is full for the selected inode count");

            int InoBlocks = ScoBfsFormat.InodeBlocks(InodeCount);
            long DataBlocks = 0;
            foreach (var G in L.Groups)
                if (G.Content.Length > 0)
                    DataBlocks += ((long)G.Content.Length + ScoBfsFormat.BlockSize - 1) / ScoBfsFormat.BlockSize;
            long MinBlocks = 1L + InoBlocks + RootDirBlocks + DataBlocks;
            long MkfsMin = 1L + InoBlocks + 32;
            if (MinBlocks < MkfsMin)
                MinBlocks = MkfsMin;
            if (TotalBlocks == 0)
                TotalBlocks = MinBlocks;
            if (TotalBlocks < MinBlocks)
                return Fail(out Error, "SCO BFS: volume is too small for the selected files");
            long MaxBlocks = Int32.MaxValue / ScoBfsFormat.BlockSize;
            if (TotalBlocks > MaxBlocks || TotalBlocks > 8388608)
                return Fail(out Error, "SCO BFS: volume is too large");
            if (TotalBlocks * ScoBfsFormat.BlockSize > UInt32.MaxValue)
                return Fail(out Error, "SCO BFS: volume exceeds 32-bit block addresses");

            L.InodeCount = InodeCount;
            L.TotalBlocks = (int)TotalBlocks;
            L.FirstDataBlock = 1 + InoBlocks;
            L.RootDirBlocks = RootDirBlocks;
            L.RootDirSize = EntryCount * ScoBfsFormat.DirEntrySize;
            if (L.FirstDataBlock > TotalBlocks)
                return Fail(out Error, "SCO BFS: metadata exceeds volume");

            // Assign inodes 3.. to unique file groups, then contiguous data blocks.
            long NextBlock = (long)L.FirstDataBlock + RootDirBlocks;
            int NextIno = 3;
            foreach (var G in L.Groups)
            {
                if (NextIno > InodeCount + 1)
                    return Fail(out Error, "SCO BFS: inode table exhausted");
                G.Ino = NextIno++;
                if (G.Content.Length == 0)
                {
                    G.SBlock = 0;
                    G.EBlock = 0;
                    G.EOffset = ScoBfsFormat.EmptyEOffset;
                    continue;
                }
                long Blocks = ((long)G.Content.Length + ScoBfsFormat.BlockSize - 1) / ScoBfsFormat.BlockSize;
                if (NextBlock + Blocks > TotalBlocks)
                    return Fail(out Error, "SCO BFS: file data exceeds volume");
                long EndOffset = NextBlock * ScoBfsFormat.BlockSize + G.Content.Length - 1;
                if (EndOffset > UInt32.MaxValue)
                    return Fail(out Error, "SCO BFS: file exceeds 32-bit end offset");
                G.SBlock = (uint)NextBlock;
                G.EBlock = (uint)(NextBlock + Blocks - 1);
                G.EOffset = (uint)EndOffset;
                NextBlock += Blocks;
            }

            if (!Emit)
                return true;

            int ImageSize = checked((int)(TotalBlocks * ScoBfsFormat.BlockSize));
            Image = new byte[ImageSize];

            // Superblock.
            ScoBfsFormat.WriteU32(Image, 0, ScoBfsFormat.Magic);
            ScoBfsFormat.WriteU32(Image, 4, (uint)(ScoBfsFormat.SuperblockSize + InodeCount * ScoBfsFormat.InodeSize));
            ScoBfsFormat.WriteU32(Image, 8, (uint)(TotalBlocks * ScoBfsFormat.BlockSize - 1));
            ScoBfsFormat.WriteU32(Image, 12, 0xFFFFFFFFu);
            ScoBfsFormat.WriteU32(Image, 16, 0xFFFFFFFFu);
            ScoBfsFormat.WriteU32(Image, 20, 0xFFFFFFFFu);
            ScoBfsFormat.WriteU32(Image, 24, 0xFFFFFFFFu);
            Buffer.BlockCopy(L.FsName, 0, Image, 28, 6);
            Buffer.BlockCopy(L.Volume, 0, Image, 34, 6);

            uint RootMTime = ScoBfsFormat.ToUnix(L.RootModified);
            var Root = new ScoBfsInode
            {
                Ino = ScoBfsFormat.RootIno,
                SBlock = (uint)L.FirstDataBlock,
                EBlock = (uint)(L.FirstDataBlock + L.RootDirBlocks - 1),
                EOffset = (uint)(L.FirstDataBlock * ScoBfsFormat.BlockSize + L.RootDirSize - 1),
                VType = ScoBfsFormat.TypeDir,
                Mode = ScoBfsFormat.ModeTypeDir | L.RootMode,
                Uid = L.RootUid,
                Gid = L.RootGid,
                NLink = 2,
                ATime = RootMTime,
                MTime = RootMTime,
                CTime = RootMTime
            };
            ScoBfsInode.Write(Image, InodeCount, ScoBfsFormat.RootIno, Root);

            foreach (var G in L.Groups)
            {
                uint Time = ScoBfsFormat.ToUnix(G.Modified);
                var Inode = new ScoBfsInode
                {
                    Ino = (ushort)G.Ino,
                    SBlock = G.SBlock,
                    EBlock = G.EBlock,
                    EOffset = G.EOffset,
                    VType = ScoBfsFormat.TypeFile,
                    Mode = ScoBfsFormat.ModeTypeReg | (G.Mode & ScoBfsFormat.ModePermMask),
                    Uid = G.Uid,
                    Gid = G.Gid,
                    NLink = G.NLink,
                    ATime = Time,
                    MTime = Time,
                    CTime = Time
                };
                ScoBfsInode.Write(Image, InodeCount, G.Ino, Inode);
                if (G.Content.Length > 0)
                {
                    int Offset = checked((int)((long)G.SBlock * ScoBfsFormat.BlockSize));
                    Buffer.BlockCopy(G.Content, 0, Image, Offset, G.Content.Length);
                }
            }

            // Root directory data: "." and ".." followed by file names.
            int DirOffset = L.FirstDataBlock * ScoBfsFormat.BlockSize;
            WriteDirEntry(Image, DirOffset, ScoBfsFormat.RootIno, new byte[] { (byte)'.' });
            WriteDirEntry(Image, DirOffset + ScoBfsFormat.DirEntrySize, ScoBfsFormat.RootIno,
                new byte[] { (byte)'.', (byte)'.' });
            int Pos = DirOffset + 2 * ScoBfsFormat.DirEntrySize;
            foreach (var F in L.Files)
            {
                WriteDirEntry(Image, Pos, (ushort)F.Group.Ino, F.NameBytes);
                Pos += ScoBfsFormat.DirEntrySize;
            }
            return true;
        }

        private static WGroup CreateGroup(FilesystemItem Item)
        {
            var F = (File)Item;
            return new WGroup
            {
                Content = F.Content ?? Array.Empty<byte>(),
                Mode = F.Mode & ScoBfsFormat.ModePermMask,
                Uid = F.User,
                Gid = F.Group,
                Modified = F.Modified,
                NLink = 0
            };
        }

        private static void WriteDirEntry(byte[] Image, int Offset, ushort Ino, byte[] Name)
        {
            ScoBfsFormat.WriteU16(Image, Offset, Ino);
            Buffer.BlockCopy(Name, 0, Image, Offset + 2, Name.Length);
            // Remaining name bytes stay zero from the zero-initialized image.
        }
    }
}
