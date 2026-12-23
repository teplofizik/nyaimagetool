using System;
using System.Collections.Generic;
using System.Text;

namespace NyaFsMcuFs
{
    /// <summary>
    /// NuttX CROMFS (Compressed Read-Only File System) image parser.
    ///
    /// Flat in-memory compressed ROM image:
    ///   volume header (20 bytes LE):
    ///     u32 magic 0x4d4f5243 ("CROM"), u16 nnodes, u16 nblocks,
    ///     u32 root offset, u32 image size, u32 block size (512)
    ///   packed 20-byte nodes:
    ///     u16 mode, u16 pad, u32 name offset, u32 size, u32 peer,
    ///     u32 child / link / blocks offset (union)
    ///   names are NUL-terminated bytes at cn_name.
    /// Directories chain children through cn_peer starting at cn_child; the
    /// first two children are "." and ".." hardlink nodes (mode IFLNK,
    /// cn_link to a directory child-list offset). File data is a stream of
    /// ZV blocks: type 0 uncompressed (big-endian u16 length), type 1 LZF
    /// (big-endian u16 compressed/uncompressed lengths).
    ///
    /// Reference: apache/nuttx fs/cromfs/{cromfs.h,fs_cromfs.c} and
    /// tools/gencromfs.c (Apache-2.0).
    /// </summary>
    public sealed class CromfsImage
    {
        public const int VolumeHeaderSize = 20;
        public const int NodeSize = 20;
        public const uint Magic = 0x4D4F5243u; // "CROM"
        public const int DefaultBlockSize = 512;
        public const int MaxNameLength = 255;
        public const long MaxSize = 128L * 1024 * 1024;

        public const uint ModeMask = 0xF000;
        public const uint ModeFifo = 0x1000;
        public const uint ModeChar = 0x2000;
        public const uint ModeDir = 0x4000;
        public const uint ModeBlock = 0x6000;
        public const uint ModeReg = 0x8000;
        public const uint ModeLink = 0xA000;
        public const uint ModeSocket = 0xC000;

        public sealed class Entry
        {
            public string Name;
            public string Path;
            public bool IsDirectory;
            public byte[] Content;
            public uint Mode;
            public uint NodeOffset;
        }

        private sealed class Node
        {
            public int Offset;
            public ushort Mode;
            public uint NameOffset;
            public uint Size;
            public uint Peer;
            public uint Union;
            public string Name;
        }

        private sealed class Resolved
        {
            public string Name;
            public uint Peer;
            public ushort Mode;
            public uint Size;
            public uint Union;
            public int TargetOffset;
            public bool FromLink;
        }

        public readonly byte[] Raw;
        public readonly ushort NodeCount;
        public readonly ushort BlockCount;
        public readonly uint RootOffset;
        public readonly uint FileSystemSize;
        public readonly int BlockSize;
        public readonly bool Complete;
        public readonly Entry[] Entries;
        public readonly uint RootMode;

        public long TotalSize => Raw.Length;

        private CromfsImage(byte[] Raw, ushort NodeCount, ushort BlockCount, uint RootOffset,
            uint FileSystemSize, int BlockSize, bool Complete, Entry[] Entries, uint RootMode)
        {
            this.Raw = Raw;
            this.NodeCount = NodeCount;
            this.BlockCount = BlockCount;
            this.RootOffset = RootOffset;
            this.FileSystemSize = FileSystemSize;
            this.BlockSize = BlockSize;
            this.Complete = Complete;
            this.Entries = Entries;
            this.RootMode = RootMode;
        }

        public static ushort ReadU16(byte[] B, int O) =>
            (ushort)(B[O] | (B[O + 1] << 8));

        public static uint ReadU32(byte[] B, int O) =>
            (uint)(B[O] | (B[O + 1] << 8) | (B[O + 2] << 16) | (B[O + 3] << 24));

        public static void WriteU16(byte[] B, int O, ushort V)
        {
            B[O] = (byte)V;
            B[O + 1] = (byte)(V >> 8);
        }

        public static void WriteU32(byte[] B, int O, uint V)
        {
            B[O] = (byte)V;
            B[O + 1] = (byte)(V >> 8);
            B[O + 2] = (byte)(V >> 16);
            B[O + 3] = (byte)(V >> 24);
        }

        public static string NormalizePath(string Path)
        {
            if (string.IsNullOrEmpty(Path))
                return "";
            Path = Path.Replace('\\', '/');
            while (Path.StartsWith("./"))
                Path = Path.Substring(2);
            while (Path.Contains("//"))
                Path = Path.Replace("//", "/");
            if (Path.StartsWith("/"))
                Path = Path.Substring(1);
            return Path.Trim('/');
        }

        public static string Normalize(string Path) => NormalizePath(Path);

        private bool ReadNode(int Offset, out Node Node)
        {
            Node = null;
            if ((Offset < VolumeHeaderSize) || ((long)Offset + NodeSize > FileSystemSize))
                return false;
            ushort Mode = ReadU16(Raw, Offset);
            uint NameOff = ReadU32(Raw, Offset + 4);
            uint Size = ReadU32(Raw, Offset + 8);
            uint Peer = ReadU32(Raw, Offset + 12);
            uint Union = ReadU32(Raw, Offset + 16);
            if ((NameOff < VolumeHeaderSize) || (NameOff >= FileSystemSize))
                return false;
            int End = (int)NameOff;
            int Limit = (int)Math.Min((long)FileSystemSize, (long)NameOff + MaxNameLength + 1);
            while ((End < Limit) && (Raw[End] != 0))
                End++;
            if ((End >= Limit) || (Raw[End] != 0))
                return false;
            int Len = End - (int)NameOff;
            if (Len <= 0)
                return false;
            string Name;
            try
            {
                Name = new UTF8Encoding(false, true).GetString(Raw, (int)NameOff, Len);
            }
            catch
            {
                return false;
            }
            Node = new Node
            {
                Offset = Offset,
                Mode = Mode,
                NameOffset = NameOff,
                Size = Size,
                Peer = Peer,
                Union = Union,
                Name = Name
            };
            return true;
        }

        private bool ResolveNode(int Offset, ref bool Complete, out Resolved Result)
        {
            Result = null;
            int Cur = Offset;
            int Limit = 64;
            for (int Link = 0; Link < Limit; Link++)
            {
                if (!ReadNode(Cur, out Node Node))
                {
                    Complete = false;
                    return false;
                }
                if (Link == 0)
                {
                    Result = new Resolved
                    {
                        Name = Node.Name,
                        Peer = Node.Peer,
                        Mode = Node.Mode,
                        Size = Node.Size,
                        Union = Node.Union,
                        TargetOffset = Cur
                    };
                }
                uint Type = Node.Mode & ModeMask;
                if (Type != ModeLink)
                {
                    Result.Mode = Node.Mode;
                    Result.Size = Node.Size;
                    Result.Union = Node.Union;
                    Result.TargetOffset = Cur;
                    return true;
                }
                if ((Node.Name == ".") || (Node.Name == ".."))
                {
                    Result.Mode = (ushort)(ModeDir | (Node.Mode & 0x0FFF));
                    Result.Size = 0;
                    Result.Union = Node.Union;
                    Result.TargetOffset = Cur;
                    return true;
                }
                Result.FromLink = true;
                if ((Node.Union < VolumeHeaderSize) || (Node.Union >= FileSystemSize))
                {
                    Complete = false;
                    return false;
                }
                Cur = (int)Node.Union;
            }
            Complete = false;
            return false;
        }

        private byte[] ReadFile(uint BlocksOffset, uint Size, ref bool Complete)
        {
            if (Size == 0)
                return Array.Empty<byte>();
            if ((Size > (uint)MaxSize) || (BlocksOffset < VolumeHeaderSize) ||
                (BlocksOffset >= FileSystemSize))
            {
                Complete = false;
                return Array.Empty<byte>();
            }
            byte[] Content = new byte[Size];
            int Filled = 0;
            int Pos = (int)BlocksOffset;
            byte[] Tmp = new byte[BlockSize];
            int Guards = 0;
            while (Filled < Content.Length)
            {
                if (++Guards > (Content.Length + BlockSize - 1) / BlockSize + 16)
                {
                    Complete = false;
                    break;
                }
                if ((long)Pos + 5 > FileSystemSize)
                {
                    Complete = false;
                    break;
                }
                if ((Raw[Pos] != (byte)'Z') || (Raw[Pos + 1] != (byte)'V'))
                {
                    Complete = false;
                    break;
                }
                int Type = Raw[Pos + 2];
                int NextPos;
                int BlockLen;
                if (Type == 0)
                {
                    int Ulen = (Raw[Pos + 3] << 8) | Raw[Pos + 4];
                    if ((Ulen <= 0) || (Ulen > BlockSize) ||
                        ((long)Pos + 5 + Ulen > FileSystemSize))
                    {
                        Complete = false;
                        break;
                    }
                    NextPos = Pos + 5 + Ulen;
                    BlockLen = Ulen;
                    int Copy = Math.Min(Ulen, Content.Length - Filled);
                    Buffer.BlockCopy(Raw, Pos + 5, Content, Filled, Copy);
                    Filled += Copy;
                }
                else if (Type == 1)
                {
                    if ((long)Pos + 7 > FileSystemSize)
                    {
                        Complete = false;
                        break;
                    }
                    int Clen = (Raw[Pos + 3] << 8) | Raw[Pos + 4];
                    int Ulen = (Raw[Pos + 5] << 8) | Raw[Pos + 6];
                    if ((Clen <= 0) || (Ulen <= 0) || (Ulen > BlockSize) ||
                        ((long)Pos + 7 + Clen > FileSystemSize))
                    {
                        Complete = false;
                        break;
                    }
                    int Got = CromfsLzf.Decompress(Raw, Pos + 7, Clen, Tmp, BlockSize);
                    if ((Got < 0) || (Got != Ulen))
                    {
                        Complete = false;
                        break;
                    }
                    NextPos = Pos + 7 + Clen;
                    BlockLen = Ulen;
                    int Copy = Math.Min(Ulen, Content.Length - Filled);
                    Buffer.BlockCopy(Tmp, 0, Content, Filled, Copy);
                    Filled += Copy;
                }
                else
                {
                    Complete = false;
                    break;
                }
                if (NextPos <= Pos)
                {
                    Complete = false;
                    break;
                }
                Pos = NextPos;
            }
            if (Filled < Content.Length)
            {
                Complete = false;
                Array.Resize(ref Content, Filled);
            }
            return Content;
        }

        private void WalkDirectory(uint ChildOffset, string ParentPath, HashSet<int> ActiveDirs,
            int Depth, ref bool Complete, List<Entry> Entries, ref int Steps)
        {
            if (Depth > 64)
            {
                Complete = false;
                return;
            }
            int Cur = (int)ChildOffset;
            var ChainSeen = new HashSet<int>();
            var SeenNames = new HashSet<string>(StringComparer.Ordinal);
            while (Cur != 0)
            {
                if (++Steps > NodeCount * 4 + 64)
                {
                    Complete = false;
                    return;
                }
                if ((Cur < VolumeHeaderSize) || (Cur >= FileSystemSize) || !ChainSeen.Add(Cur))
                {
                    Complete = false;
                    return;
                }
                if (!ReadNode(Cur, out Node RawNode))
                {
                    Complete = false;
                    return;
                }
                uint Next = RawNode.Peer;
                if (!ResolveNode(Cur, ref Complete, out Resolved Node))
                {
                    Complete = false;
                    Cur = (int)Next;
                    continue;
                }
                if ((Node.Name == ".") || (Node.Name == ".."))
                {
                    Cur = (int)Next;
                    continue;
                }
                if ((Node.Name.Length == 0) || (Node.Name.IndexOf('\0') >= 0) ||
                    (Node.Name.IndexOf('/') >= 0) || (Node.Name.IndexOf('\\') >= 0))
                {
                    Complete = false;
                    Cur = (int)Next;
                    continue;
                }
                if (!SeenNames.Add(Node.Name))
                {
                    Complete = false;
                    Cur = (int)Next;
                    continue;
                }
                string ChildPath = (ParentPath.Length == 0) ? Node.Name : ParentPath + "/" + Node.Name;
                uint Type = Node.Mode & ModeMask;
                if (Type == ModeDir)
                {
                    var DirEntry = new Entry
                    {
                        Name = Node.Name,
                        Path = ChildPath,
                        IsDirectory = true,
                        Content = Array.Empty<byte>(),
                        Mode = (uint)(Node.Mode & 0xFFF),
                        NodeOffset = (uint)Node.TargetOffset
                    };
                    Entries.Add(DirEntry);
                    if (ActiveDirs.Add(Node.TargetOffset))
                    {
                        WalkDirectory(Node.Union, ChildPath, ActiveDirs, Depth + 1,
                            ref Complete, Entries, ref Steps);
                        ActiveDirs.Remove(Node.TargetOffset);
                    }
                    else
                    {
                        Complete = false;
                    }
                }
                else if (Type == ModeReg)
                {
                    byte[] Content = ReadFile(Node.Union, Node.Size, ref Complete);
                    Entries.Add(new Entry
                    {
                        Name = Node.Name,
                        Path = ChildPath,
                        IsDirectory = false,
                        Content = Content,
                        Mode = (uint)(Node.Mode & 0xFFF),
                        NodeOffset = (uint)Node.TargetOffset
                    });
                }
                else
                {
                    Complete = false;
                }
                Cur = (int)Next;
            }
        }

        public static bool Detect(byte[] Raw) => TryParse(Raw) != null;

        public static CromfsImage TryParse(byte[] Raw)
        {
            if ((Raw == null) || (Raw.Length < VolumeHeaderSize) || (Raw.Length > MaxSize))
                return null;
            if (ReadU32(Raw, 0) != Magic)
                return null;
            ushort NodeCount = ReadU16(Raw, 4);
            ushort BlockCount = ReadU16(Raw, 6);
            uint Root = ReadU32(Raw, 8);
            uint Fsize = ReadU32(Raw, 12);
            uint Bsize = ReadU32(Raw, 16);
            if ((Fsize < VolumeHeaderSize) || ((long)Fsize > Raw.Length))
                return null;
            if ((Root < VolumeHeaderSize) || (Root >= Fsize))
                return null;
            if ((Bsize < 64) || (Bsize > 65536) || ((Bsize & (Bsize - 1)) != 0))
                return null;
            if (NodeCount == 0)
                return null;

            var Image = new CromfsImage(Raw, NodeCount, BlockCount, Root, Fsize, (int)Bsize,
                true, Array.Empty<Entry>(), 0);
            bool Complete = true;
            if (!Image.ResolveNode((int)Root, ref Complete, out Resolved RootNode))
                return null;
            if (((RootNode.Mode & ModeMask) != ModeDir))
                return null;
            uint RootMode = (uint)(RootNode.Mode & 0xFFF);
            var Entries = new List<Entry>();
            var ActiveDirs = new HashSet<int>();
            ActiveDirs.Add(RootNode.TargetOffset);
            int Steps = 0;
            Image.WalkDirectory(RootNode.Union, "", ActiveDirs, 0, ref Complete, Entries, ref Steps);
            ActiveDirs.Remove(RootNode.TargetOffset);
            return new CromfsImage(Raw, NodeCount, BlockCount, Root, Fsize, (int)Bsize,
                Complete, Entries.ToArray(), RootMode);
        }
    }
}
