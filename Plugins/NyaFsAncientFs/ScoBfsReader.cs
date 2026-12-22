using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Types;
using NyaFs.ImageFormat;
using System;
using System.Collections.Generic;
using System.Text;

namespace NyaFsAncientFs
{
    /// <summary>
    /// Read-only reader for the SCO UnixWare/OpenServer BFS filesystem
    /// (512-byte blocks, flat root directory with 14-byte names, contiguous
    /// files, 64-byte inodes).
    /// </summary>
    public sealed class ScoBfsReader : IFilesystemReader, IReadCompleteness, IRootFsInfo, IDirectoryIdentity
    {
        private sealed class FileNode
        {
            public string Name;
            public uint Ino;
            public uint Mode;
            public uint Size;
            public uint Uid;
            public uint Gid;
            public uint NLink;
            public DateTime Modified;
            public byte[] Content;
        }

        private readonly byte[] Data;
        private readonly ScoBfsSuperblock Sb;
        private readonly ScoBfsInode RootInode;
        private readonly List<FileNode> Files = new List<FileNode>();
        private readonly Dictionary<string, FileNode> ByName = new Dictionary<string, FileNode>(StringComparer.Ordinal);
        private bool Complete = true;

        public bool IsComplete => Complete;
        public long VolumeBytes => (long)Sb.End + 1;
        public string FsName => Sb.FsName;
        public string Volume => Sb.Volume;
        public uint SStart => Sb.Start;
        public uint SEnd => Sb.End;
        public int InodeCount { get; private set; }
        public int InodeBlocks { get; private set; }
        public int TotalBlocks { get; private set; }
        public bool IsUnclean => Sb.From != -1 && Sb.To != -1;

        public ScoBfsReader(byte[] Data)
        {
            if (Data == null)
                throw new InvalidOperationException("SCO BFS: no image data");
            this.Data = Data;
            Sb = ScoBfsSuperblock.Parse(Data);
            if (Sb.Magic != ScoBfsFormat.Magic)
                throw new InvalidOperationException("SCO BFS: bad superblock magic");
            if (Sb.Start < ScoBfsFormat.SuperblockSize + ScoBfsFormat.InodeSize ||
                Sb.Start > Sb.End)
                throw new InvalidOperationException("SCO BFS: invalid data start/end");
            long InodeBytes = (long)Sb.Start - ScoBfsFormat.SuperblockSize;
            if (InodeBytes <= 0 || InodeBytes % ScoBfsFormat.InodeSize != 0)
                throw new InvalidOperationException("SCO BFS: invalid inode table size");
            long Cnt = InodeBytes / ScoBfsFormat.InodeSize;
            if (Cnt < 1 || Cnt > ScoBfsFormat.MaxInodes)
                throw new InvalidOperationException("SCO BFS: unsupported inode count");
            InodeCount = (int)Cnt;
            InodeBlocks = ScoBfsFormat.InodeBlocks(InodeCount);
            long EndBytes = (long)Sb.End + 1;
            if (EndBytes <= 0 || EndBytes % ScoBfsFormat.BlockSize != 0 ||
                EndBytes > Data.Length || EndBytes > Int32.MaxValue)
                throw new InvalidOperationException("SCO BFS: invalid volume size");
            TotalBlocks = (int)(EndBytes / ScoBfsFormat.BlockSize);
            if (TotalBlocks <= 1 + InodeBlocks)
                throw new InvalidOperationException("SCO BFS: volume is too small");

            RootInode = ScoBfsInode.Parse(Data, InodeCount, ScoBfsFormat.RootIno);
            if (RootInode.VType != ScoBfsFormat.TypeDir)
                throw new InvalidOperationException("SCO BFS: root inode is not a directory");
            if (!ValidDataInode(RootInode, true, out _))
                throw new InvalidOperationException("SCO BFS: invalid root directory inode");

            long DirCap = ((long)RootInode.EBlock - RootInode.SBlock + 1) * ScoBfsFormat.BlockSize;
            long DirSize = RootInode.SBlock == 0 ? 0 : RootInode.FileSize();
            if (DirSize < 0 || DirSize > DirCap || DirSize > Int32.MaxValue)
                throw new InvalidOperationException("SCO BFS: invalid root directory size");
            if (DirSize % ScoBfsFormat.DirEntrySize != 0)
                Complete = false;
            if (Sb.From != -1 && Sb.To != -1)
                Complete = false;

            ParseRootDirectory((int)DirSize);
        }

        public static bool IsScoBfs(ImageData Image)
        {
            if (Image == null || Image.Length < ScoBfsFormat.SuperblockSize)
                return false;
            try
            {
                byte[] H = Image.ReadArray(0, ScoBfsFormat.SuperblockSize);
                if (ScoBfsFormat.ReadU32(H, 0) != ScoBfsFormat.Magic)
                    return false;
                uint Start = ScoBfsFormat.ReadU32(H, 4);
                uint End = ScoBfsFormat.ReadU32(H, 8);
                if (Start < ScoBfsFormat.SuperblockSize + ScoBfsFormat.InodeSize || Start > End)
                    return false;
                long InodeBytes = (long)Start - ScoBfsFormat.SuperblockSize;
                if (InodeBytes <= 0 || InodeBytes % ScoBfsFormat.InodeSize != 0)
                    return false;
                long Inodes = InodeBytes / ScoBfsFormat.InodeSize;
                if (Inodes < 1 || Inodes > ScoBfsFormat.MaxInodes)
                    return false;
                long EndBytes = (long)End + 1;
                if (EndBytes <= 0 || EndBytes % ScoBfsFormat.BlockSize != 0 ||
                    EndBytes > Image.Length || EndBytes > Int32.MaxValue)
                    return false;
                return EndBytes > (1 + ScoBfsFormat.InodeBlocks((int)Inodes)) * (long)ScoBfsFormat.BlockSize;
            }
            catch
            {
                return false;
            }
        }

        private bool ValidDataInode(ScoBfsInode I, bool IsRoot, out string Error)
        {
            Error = null;
            if (I.VType != ScoBfsFormat.TypeDir && I.VType != ScoBfsFormat.TypeFile)
            {
                Error = "unsupported inode type";
                return false;
            }
            if (IsRoot && I.VType != ScoBfsFormat.TypeDir)
            {
                Error = "root is not a directory";
                return false;
            }
            if (!IsRoot && I.VType == ScoBfsFormat.TypeDir)
            {
                Error = "non-root directories are not supported by SCO BFS";
                return false;
            }
            long FirstData = 1L + InodeBlocks;
            if (I.SBlock == 0)
            {
                if (I.EBlock != 0 || I.EOffset != ScoBfsFormat.EmptyEOffset)
                {
                    Error = "invalid empty inode block fields";
                    return false;
                }
                return true;
            }
            if (I.SBlock < FirstData || I.EBlock < I.SBlock || I.EBlock >= TotalBlocks)
            {
                Error = "file block range is out of bounds";
                return false;
            }
            if (!IsRoot && RootInode != null && I.SBlock <= RootInode.EBlock)
            {
                Error = "file overlaps the reserved root directory blocks";
                return false;
            }
            long First = (long)I.SBlock * ScoBfsFormat.BlockSize;
            if (I.EOffset == ScoBfsFormat.EmptyEOffset || I.EOffset < First ||
                (long)I.EOffset > (long)(I.EBlock + 1) * ScoBfsFormat.BlockSize - 1)
            {
                Error = "file end offset is out of range";
                return false;
            }
            if (First + ((long)I.EOffset - First + 1) > Data.Length)
            {
                Error = "file data is truncated";
                return false;
            }
            return true;
        }

        private static string DecodeName(byte[] B, int Offset)
        {
            int Len = 0;
            while (Len < ScoBfsFormat.NameLength && B[Offset + Len] != 0)
                Len++;
            if (Len == 0)
                return null;
            try
            {
                var Strict = new UTF8Encoding(false, true);
                return Strict.GetString(B, Offset, Len);
            }
            catch
            {
                return Encoding.Latin1.GetString(B, Offset, Len);
            }
        }

        private void ParseRootDirectory(int DirSize)
        {
            if (RootInode.SBlock == 0)
                return;
            long Base = (long)RootInode.SBlock * ScoBfsFormat.BlockSize;
            var Seen = new HashSet<string>(StringComparer.Ordinal);
            var InodeData = new Dictionary<uint, byte[]>();
            var InodeCache = new Dictionary<uint, ScoBfsInode>();
            var RefCounts = new Dictionary<uint, uint>();

            int Count = DirSize / ScoBfsFormat.DirEntrySize;
            for (int I = 0; I < Count; I++)
            {
                long Off = Base + (long)I * ScoBfsFormat.DirEntrySize;
                if (Off < 0 || Off + ScoBfsFormat.DirEntrySize > Data.Length)
                {
                    Complete = false;
                    break;
                }
                uint Ino = ScoBfsFormat.ReadU16(Data, Off);
                if (Ino == 0)
                    continue;
                string Name = DecodeName(Data, (int)Off + 2);
                if (String.IsNullOrEmpty(Name) || Name.IndexOf('/') >= 0 || Name.IndexOf('\0') >= 0)
                {
                    Complete = false;
                    continue;
                }
                if (Name == "." || Name == "..")
                    continue;
                if (Ino < ScoBfsFormat.RootIno || Ino > InodeCount + 1 || Ino == ScoBfsFormat.RootIno)
                {
                    Complete = false;
                    continue;
                }
                if (!Seen.Add(Name))
                {
                    Complete = false;
                    continue;
                }
                if (!InodeCache.TryGetValue(Ino, out ScoBfsInode Inode))
                {
                    Inode = ScoBfsInode.Parse(Data, InodeCount, (int)Ino);
                    if (!ValidDataInode(Inode, false, out _))
                    {
                        Complete = false;
                        continue;
                    }
                    if (Inode.Ino != Ino)
                    {
                        Complete = false;
                        continue;
                    }
                    InodeCache[Ino] = Inode;
                }
                if (!InodeData.TryGetValue(Ino, out byte[] Content))
                {
                    long Size = Inode.FileSize();
                    if (Size < 0 || Size > Int32.MaxValue)
                    {
                        Complete = false;
                        Content = null;
                    }
                    else if (Size == 0)
                    {
                        Content = Array.Empty<byte>();
                    }
                    else
                    {
                        long First = (long)Inode.SBlock * ScoBfsFormat.BlockSize;
                        if (First < 0 || First + Size > Data.Length)
                        {
                            Complete = false;
                            Content = null;
                        }
                        else
                        {
                            Content = new byte[Size];
                            Buffer.BlockCopy(Data, (int)First, Content, 0, (int)Size);
                        }
                    }
                    InodeData[Ino] = Content;
                }
                uint NLink = Inode.NLink;
                if (NLink == 0)
                {
                    Complete = false;
                    NLink = 1;
                }
                RefCounts.TryGetValue(Ino, out uint Ref);
                RefCounts[Ino] = Ref + 1;
                var N = new FileNode
                {
                    Name = Name,
                    Ino = Ino,
                    Mode = Inode.Mode & ScoBfsFormat.ModePermMask,
                    Size = (uint)Inode.FileSize(),
                    Uid = Inode.Uid,
                    Gid = Inode.Gid,
                    NLink = NLink,
                    Modified = ScoBfsFormat.FromUnix(Inode.MTime),
                    Content = Content
                };
                Files.Add(N);
                ByName[Name] = N;
            }
            foreach (var KV in InodeCache)
            {
                uint Ref = RefCounts.TryGetValue(KV.Key, out uint R) ? R : 0;
                if (KV.Value.NLink != 0 && Ref != KV.Value.NLink)
                    Complete = false;
            }
        }

        private static string Normalize(string Path)
        {
            if (Path == null)
                return null;
            return Path.Replace('\\', '/').Trim('/');
        }

        public FilesystemEntry[] ReadDir(string Path)
        {
            string P = Normalize(Path);
            if (!String.IsNullOrEmpty(P))
                return Array.Empty<FilesystemEntry>();
            var Result = new List<FilesystemEntry>();
            foreach (var F in Files)
            {
                var E = new FilesystemEntry(FilesystemItemType.File, F.Name, F.Uid, F.Gid,
                    F.Mode, F.Size)
                {
                    InodeId = F.Ino,
                    LinkCount = F.NLink
                };
                if (F.Modified != DateTime.MinValue)
                    E.Modified = F.Modified;
                Result.Add(E);
            }
            return Result.ToArray();
        }

        public byte[] Read(string Path)
        {
            string P = Normalize(Path);
            if (String.IsNullOrEmpty(P) || P.IndexOf('/') >= 0)
                return null;
            return ByName.TryGetValue(P, out FileNode F) ? F.Content : null;
        }

        public string ReadLink(string Path) => null;

        public DeviceInfo ReadDevice(string Path) => null;

        public bool TryGetRootFsItem(out uint User, out uint Group, out uint Mode)
        {
            User = RootInode.Uid;
            Group = RootInode.Gid;
            Mode = RootInode.Mode & ScoBfsFormat.ModePermMask;
            return true;
        }

        public string GetDirectoryIdentity(string Path)
        {
            string P = Normalize(Path);
            if (!String.IsNullOrEmpty(P))
                return null;
            return "sco-bfs:root";
        }
    }
}
