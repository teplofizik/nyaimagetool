using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;

namespace NyaFsMcuFs
{
    /// <summary>
    /// RT-Thread CROMFS (compressed ROM filesystem) image parser.
    ///
    /// Layout (little-endian):
    ///   256-byte partition header:
    ///     magic "CROMFSMG" @0, version u32 @8, attribute u32 @12,
    ///     partition_size u32 @16, root_dir_pos u32 @20, root_dir_size u32 @24
    ///   directories are raw uncompressed byte streams of 16-byte-aligned
    ///   entries:
    ///     attr u16 (0 file, 1 directory), name_size u16, file_size u32
    ///     (compressed size for files, raw dir data length for dirs),
    ///     file_origin_size u32 (uncompressed size for files),
    ///     part_pos u32, then name bytes padded to a 16-byte boundary.
    ///   regular file payload is a zlib stream (uncompress() compatible) of
    ///   file_size bytes at part_pos, decompressing to file_origin_size.
    ///
    /// Reference: RT-Thread components/dfs/dfs_v1/filesystems/cromfs/
    /// dfs_cromfs.c (Apache-2.0). This is a different format from NuttX
    /// CROMFS (magic "CROM"), which has its own fs.cromfs plugin.
    /// </summary>
    public sealed class RtCromfsImage
    {
        public const int HeaderSize = 256;
        public const int DirentHeaderSize = 16;
        public const int AlignSize = 16;
        public const int MaxNameLength = 255;
        public const int MaxSize = 128 * 1024 * 1024;
        public const uint WriterVersion = 1;
        public const uint FileMode = 0x1B6u; // 0666
        public const uint DirMode = 0x1FFu;  // 0777
        public static readonly byte[] Magic = Encoding.ASCII.GetBytes("CROMFSMG");

        public sealed class Entry
        {
            public string Name;
            public string Path;
            public bool IsDirectory;
            public byte[] Content;
            public uint Mode;
            public uint Location;
            public uint StoredSize;
            public uint OriginSize;
        }

        public readonly byte[] Raw;
        public readonly uint Version;
        public readonly uint Attribute;
        public readonly uint PartitionSize;
        public readonly uint RootDirPos;
        public readonly uint RootDirSize;
        public readonly bool Complete;
        public readonly Entry[] Entries;
        public readonly uint RootMode;

        public long TotalSize => Raw.Length;

        private RtCromfsImage(byte[] Raw, uint Version, uint Attribute, uint PartitionSize,
            uint RootDirPos, uint RootDirSize, bool Complete, Entry[] Entries)
        {
            this.Raw = Raw;
            this.Version = Version;
            this.Attribute = Attribute;
            this.PartitionSize = PartitionSize;
            this.RootDirPos = RootDirPos;
            this.RootDirSize = RootDirSize;
            this.Complete = Complete;
            this.Entries = Entries;
            RootMode = DirMode;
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

        public static int Align16(int Length) => (Length + 15) & ~15;

        private bool DecompressFile(byte[] Raw, uint PartPos, uint StoredSize,
            uint OriginSize, out byte[] Content)
        {
            Content = Array.Empty<byte>();
            if (OriginSize == 0)
                return true;
            if ((StoredSize == 0) || ((long)PartPos + StoredSize > Raw.Length))
                return false;
            try
            {
                using var Input = new MemoryStream(Raw, (int)PartPos, (int)StoredSize, false);
                using var Z = new ZLibStream(Input, CompressionMode.Decompress);
                using var Out = new MemoryStream();
                Z.CopyTo(Out);
                byte[] Data = Out.ToArray();
                if ((uint)Data.Length != OriginSize)
                    return false;
                Content = Data;
                return true;
            }
            catch
            {
                return false;
            }
        }

        private void WalkDirectory(uint Pos, uint Size, string ParentPath, int Depth,
            HashSet<ulong> Active, HashSet<ulong> Visited, ref bool Complete,
            List<Entry> Entries)
        {
            if (Depth > 64)
            {
                Complete = false;
                return;
            }
            if (((ulong)Pos + Size > PartitionSize) || ((ulong)Pos < HeaderSize))
            {
                Complete = false;
                return;
            }
            ulong Key = ((ulong)Pos << 32) | Size;
            if (!Active.Add(Key))
            {
                Complete = false;
                return;
            }
            if (!Visited.Add(Key))
            {
                Complete = false;
                Active.Remove(Key);
                return;
            }
            var SeenNames = new HashSet<string>(StringComparer.Ordinal);
            int Offset = 0;
            while (Offset < (int)Size)
            {
                if (Offset + DirentHeaderSize > (int)Size)
                {
                    Complete = false;
                    break;
                }
                int BaseOff = (int)Pos + Offset;
                ushort Attr = ReadU16(Raw, BaseOff);
                ushort NameSize = ReadU16(Raw, BaseOff + 2);
                uint FileSize = ReadU32(Raw, BaseOff + 4);
                uint OriginSize = ReadU32(Raw, BaseOff + 8);
                uint PartPos = ReadU32(Raw, BaseOff + 12);
                int NameBlock = (NameSize + AlignSize - 1) >> 4;
                int EntrySize = DirentHeaderSize + NameBlock * AlignSize;
                if ((NameSize == 0) || (NameSize > MaxNameLength) ||
                    (Offset + EntrySize > (int)Size) ||
                    (BaseOff + DirentHeaderSize + NameSize > Raw.Length))
                {
                    Complete = false;
                    break;
                }
                string Name;
                try
                {
                    Name = new UTF8Encoding(false, true).GetString(Raw,
                        BaseOff + DirentHeaderSize, NameSize);
                }
                catch
                {
                    Complete = false;
                    Offset += EntrySize;
                    continue;
                }
                if ((Name.Length == 0) || (Name == ".") || (Name == "..") ||
                    (Name.IndexOf('/') >= 0) || (Name.IndexOf('\\') >= 0))
                {
                    Complete = false;
                    Offset += EntrySize;
                    continue;
                }
                if ((Attr != 0) && (Attr != 1))
                {
                    Complete = false;
                    Offset += EntrySize;
                    continue;
                }
                bool IsDir = Attr == 1;
                if (!SeenNames.Add(Name))
                {
                    Complete = false;
                    Offset += EntrySize;
                    continue;
                }
                string ChildPath = (ParentPath.Length == 0) ? Name : ParentPath + "/" + Name;
                var E = new Entry
                {
                    Name = Name,
                    Path = ChildPath,
                    IsDirectory = IsDir,
                    Content = Array.Empty<byte>(),
                    Mode = IsDir ? DirMode : FileMode,
                    Location = PartPos,
                    StoredSize = FileSize,
                    OriginSize = OriginSize
                };
                if (IsDir)
                {
                    if (((ulong)PartPos + FileSize > PartitionSize) || (PartPos < HeaderSize))
                    {
                        Complete = false;
                        Entries.Add(E);
                    }
                    else
                    {
                        Entries.Add(E);
                        WalkDirectory(PartPos, FileSize, ChildPath, Depth + 1,
                            Active, Visited, ref Complete, Entries);
                    }
                }
                else
                {
                    if (((ulong)PartPos + FileSize > PartitionSize) || (PartPos < HeaderSize))
                    {
                        Complete = false;
                    }
                    else if (DecompressFile(Raw, PartPos, FileSize, OriginSize, out byte[] Content))
                    {
                        E.Content = Content;
                    }
                    else
                    {
                        Complete = false;
                    }
                    Entries.Add(E);
                }
                Offset += EntrySize;
            }
            Active.Remove(Key);
        }

        public static bool Detect(byte[] Raw)
        {
            if ((Raw == null) || (Raw.Length < HeaderSize) || (Raw.Length > MaxSize))
                return false;
            for (int I = 0; I < Magic.Length; I++)
                if (Raw[I] != Magic[I])
                    return false;
            return true;
        }

        public static RtCromfsImage TryParse(byte[] Raw)
        {
            if ((Raw == null) || (Raw.Length < HeaderSize) || (Raw.Length > MaxSize))
                return null;
            for (int I = 0; I < Magic.Length; I++)
                if (Raw[I] != Magic[I])
                    return null;
            uint Version = ReadU32(Raw, 8);
            uint Attribute = ReadU32(Raw, 12);
            uint PartitionSize = ReadU32(Raw, 16);
            uint RootPos = ReadU32(Raw, 20);
            uint RootSize = ReadU32(Raw, 24);
            if ((PartitionSize < HeaderSize) || ((ulong)PartitionSize > (ulong)Raw.Length))
                return null;
            if ((RootPos < HeaderSize) || ((ulong)RootPos + RootSize > PartitionSize))
                return null;
            bool Complete = true;
            var Entries = new List<Entry>();
            var Active = new HashSet<ulong>();
            var Visited = new HashSet<ulong>();
            var Temp = new RtCromfsImage(Raw, Version, Attribute, PartitionSize,
                RootPos, RootSize, true, Array.Empty<Entry>());
            Temp.WalkDirectory(RootPos, RootSize, "", 0, Active, Visited,
                ref Complete, Entries);
            return new RtCromfsImage(Raw, Version, Attribute, PartitionSize,
                RootPos, RootSize, Complete, Entries.ToArray());
        }
    }
}
