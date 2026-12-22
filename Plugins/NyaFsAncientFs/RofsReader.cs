using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Types;
using NyaFs.ImageFormat;
using System;
using System.Collections.Generic;
using System.Text;

namespace NyaFsAncientFs
{
    /// <summary>
    /// Reader for Symbian OS / EPOC ROFS images (magic ROFS, format 0x200;
    /// legacy ROFL entries without the 16-byte UID/header cache are also
    /// accepted when the format version is below 0x200).
    /// </summary>
    public sealed class RofsReader : IFilesystemReader, IReadCompleteness, IRootFsInfo, IDirectoryIdentity
    {
        private sealed class Node
        {
            public string Name;
            public string Path;
            public bool IsDir;
            public uint Mode;
            public uint Size;
            public byte Att;
            public byte AttExtra;
            public byte[] Content;
            public long DirOffset;
            public DateTime Modified;
            public readonly List<Node> Children = new List<Node>();
        }

        private readonly byte[] Data;
        private readonly RofsHeader Header;
        private readonly Node Root;
        private readonly Dictionary<string, Node> ByPath = new Dictionary<string, Node>(StringComparer.Ordinal);
        private bool Complete = true;

        public bool IsComplete => Complete;
        public long VolumeBytes => Data.Length;
        public string Magic => Header.Magic;
        public ushort FormatVersion => Header.FormatVersion;
        public uint ImageSize => Header.ImageSize;
        public uint MaxImageSize => Header.MaxImageSize;
        public uint Checksum => Header.Checksum;
        public byte VersionMajor => Header.VersionMajor;
        public byte VersionMinor => Header.VersionMinor;
        public ushort VersionBuild => Header.VersionBuild;
        public DateTime ImageTime => RofsFormat.FromSymbianTime(Header.Time);

        public RofsReader(byte[] Data)
        {
            if (Data == null)
                throw new InvalidOperationException("ROFS: no image data");
            this.Data = Data;
            Header = RofsHeader.Parse(Data);
            if (!Header.ValidateGeometry(Data.Length, out string Error))
                throw new InvalidOperationException(Error);

            DateTime Time = RofsFormat.FromSymbianTime(Header.Time);
            long DirTreeEnd = (long)Header.DirTreeOffset + Header.DirTreeSize;
            Root = new Node
            {
                Name = "",
                Path = "",
                IsDir = true,
                Mode = RofsFormat.ModeDir,
                DirOffset = Header.DirTreeOffset,
                Modified = Time
            };
            ByPath[""] = Root;

            var Active = new HashSet<long> { Header.DirTreeOffset };
            if (!ParseDirectory(Root, DirTreeEnd, Time, 0, Active))
                throw new InvalidOperationException("ROFS: invalid root directory");
            if (Header.ImageSize > Data.Length)
                Complete = false;
        }

        public static bool IsRofs(ImageData Image)
        {
            if (Image == null || Image.Length < RofsFormat.HeaderSize)
                return false;
            try
            {
                byte[] H = Image.ReadArray(0, RofsFormat.HeaderSize);
                var Header = RofsHeader.Parse(H);
                if (Header.HeaderSize < RofsFormat.HeaderSize)
                    return false;
                if (Header.ImageSize < RofsFormat.HeaderSize || Header.ImageSize > Image.Length)
                    return false;
                if (Image.Length > Int32.MaxValue)
                    return false;
                return Header.ValidateGeometry((int)Image.Length, out _);
            }
            catch
            {
                return false;
            }
        }

        private bool InRange(long Offset, long Count)
        {
            return Offset >= 0 && Count >= 0 && Offset <= Data.Length && Count <= Data.Length - Offset;
        }

        private RofsEntryInfo ReadEntry(long Offset, bool Modern, out bool Ok)
        {
            Ok = false;
            int FixedSize = Modern ? RofsFormat.ModernEntryHeaderSize : RofsFormat.LegacyEntryHeaderSize;
            if (!InRange(Offset, FixedSize))
                return null;
            ushort Size = RofsFormat.ReadU16(Data, Offset);
            if (Size < FixedSize)
                return null;
            int NameOffset = Data[Offset + (Modern ? 18 : 2)];
            byte Att = Data[Offset + (Modern ? 19 : 3)];
            uint FileSize = RofsFormat.ReadU32(Data, Offset + (Modern ? 20 : 4));
            uint FileAddr = RofsFormat.ReadU32(Data, Offset + (Modern ? 24 : 8));
            byte AttExtra = Data[Offset + (Modern ? 28 : 12)];
            int NameLength = Data[Offset + (Modern ? 29 : 13)];
            if (NameLength <= 0 || NameLength > RofsFormat.MaxNameLength)
                return null;
            if (NameOffset < FixedSize || NameOffset + NameLength * 2 > Size)
                return null;
            if (!InRange(Offset + NameOffset, NameLength * 2))
                return null;
            string Name;
            try
            {
                Name = Encoding.Unicode.GetString(Data, (int)(Offset + NameOffset), NameLength * 2);
            }
            catch
            {
                return null;
            }
            if (Name.Length != NameLength || Name.Length == 0 || Name.IndexOf('\0') >= 0 ||
                Name == "." || Name == ".." || Name.IndexOf('/') >= 0)
                return null;
            Ok = true;
            return new RofsEntryInfo
            {
                Name = Name,
                StructSize = Size,
                Att = Att,
                AttExtra = AttExtra,
                FileSize = FileSize,
                FileAddress = FileAddr,
                NameLength = NameLength,
                Offset = Offset
            };
        }

        private bool ParseDirectory(Node Dir, long DirTreeEnd, DateTime Time, int Depth, HashSet<long> Active)
        {
            if (!InRange(Dir.DirOffset, 12))
                return false;
            ushort StructSize = RofsFormat.ReadU16(Data, Dir.DirOffset);
            byte FirstEntry = Data[Dir.DirOffset + 3];
            uint FileBlockAddr = RofsFormat.ReadU32(Data, Dir.DirOffset + 4);
            uint FileBlockSize = RofsFormat.ReadU32(Data, Dir.DirOffset + 8);
            if (StructSize < 12 || FirstEntry < 12)
                return false;
            long SortOffset = Dir.DirOffset + StructSize;
            if (!InRange(SortOffset, 4) || SortOffset + 4 > DirTreeEnd)
                return false;
            int SubCount = RofsFormat.ReadU16(Data, SortOffset);
            int FileCount = RofsFormat.ReadU16(Data, SortOffset + 2);
            long SortLen = 4L + 2L * (SubCount + FileCount);
            if (!InRange(SortOffset, SortLen) || SortOffset + SortLen > DirTreeEnd)
                return false;
            if (FileCount > 0)
            {
                if (FileBlockAddr == 0 || FileBlockAddr == RofsFormat.HiddenAddress)
                    return false;
                if (!InRange(FileBlockAddr, FileBlockSize))
                    return false;
            }

            var Seen = new HashSet<string>(StringComparer.Ordinal);
            bool Modern = Header.IsModern;

            for (int I = 0; I < SubCount; I++)
            {
                ushort WordOff = RofsFormat.ReadU16(Data, SortOffset + 4 + 2L * I);
                long EntryOff = Dir.DirOffset + (long)WordOff * 4;
                if (WordOff * 4L < FirstEntry || EntryOff >= Dir.DirOffset + StructSize)
                {
                    Complete = false;
                    continue;
                }
                RofsEntryInfo E = ReadEntry(EntryOff, Modern, out bool Ok);
                if (!Ok)
                {
                    Complete = false;
                    continue;
                }
                if (!Seen.Add(E.Name))
                {
                    Complete = false;
                    continue;
                }
                string ChildPath = String.IsNullOrEmpty(Dir.Path) ? E.Name : Dir.Path + "/" + E.Name;
                if (Depth + 1 > RofsFormat.MaxDirDepth ||
                    E.FileAddress < Header.DirTreeOffset ||
                    E.FileAddress >= DirTreeEnd ||
                    E.FileAddress + 12 > DirTreeEnd ||
                    Active.Contains(E.FileAddress))
                {
                    Complete = false;
                    continue;
                }
                var Child = new Node
                {
                    Name = E.Name,
                    Path = ChildPath,
                    IsDir = true,
                    Att = E.Att,
                    AttExtra = E.AttExtra,
                    Mode = (E.Att & RofsFormat.AttReadOnly) != 0 ? RofsFormat.ModeDirReadOnly : RofsFormat.ModeDir,
                    DirOffset = E.FileAddress,
                    Modified = Time
                };
                Active.Add(E.FileAddress);
                bool SubOk = ParseDirectory(Child, DirTreeEnd, Time, Depth + 1, Active);
                Active.Remove(E.FileAddress);
                if (!SubOk)
                {
                    Complete = false;
                    continue;
                }
                // The entry size of a subdirectory is its TRofsDir header size (without sort info).
                if (RofsFormat.ReadU16(Data, E.FileAddress) != E.FileSize)
                    Complete = false;
                Dir.Children.Add(Child);
                ByPath[ChildPath] = Child;
            }

            for (int I = 0; I < FileCount; I++)
            {
                ushort WordOff = RofsFormat.ReadU16(Data, SortOffset + 4 + 2L * (SubCount + I));
                long EntryOff = (long)FileBlockAddr + (long)WordOff * 4;
                if (FileBlockSize == 0 || EntryOff < FileBlockAddr ||
                    EntryOff >= FileBlockAddr + FileBlockSize)
                {
                    Complete = false;
                    continue;
                }
                RofsEntryInfo E = ReadEntry(EntryOff, Modern, out bool Ok);
                if (!Ok)
                {
                    Complete = false;
                    continue;
                }
                if (!Seen.Add(E.Name))
                {
                    Complete = false;
                    continue;
                }
                // Hidden entries (hide= in rollfsbuild, or the ROFx core reference marker).
                if (E.FileAddress == RofsFormat.HiddenAddress ||
                    (E.FileAddress == 0 && E.FileSize > 0))
                    continue;
                string ChildPath = String.IsNullOrEmpty(Dir.Path) ? E.Name : Dir.Path + "/" + E.Name;
                var Child = new Node
                {
                    Name = E.Name,
                    Path = ChildPath,
                    IsDir = false,
                    Att = E.Att,
                    AttExtra = E.AttExtra,
                    Mode = (E.Att & RofsFormat.AttReadOnly) != 0 ? RofsFormat.ModeFileReadOnly : RofsFormat.ModeFile,
                    Size = E.FileSize,
                    Modified = Time
                };
                if (E.FileSize == 0)
                {
                    Child.Content = Array.Empty<byte>();
                }
                else if (InRange(E.FileAddress, E.FileSize))
                {
                    byte[] Content = new byte[E.FileSize];
                    Buffer.BlockCopy(Data, (int)E.FileAddress, Content, 0, (int)E.FileSize);
                    Child.Content = Content;
                }
                else
                {
                    Complete = false;
                    Child.Content = null;
                }
                Dir.Children.Add(Child);
                ByPath[ChildPath] = Child;
            }
            return true;
        }

        private Node FindNode(string Path)
        {
            if (Path == null)
                return null;
            string P = Path.Replace('\\', '/').Trim('/');
            if (P.Length == 0)
                return Root;
            return ByPath.TryGetValue(P, out Node N) ? N : null;
        }

        public FilesystemEntry[] ReadDir(string Path)
        {
            Node Dir = FindNode(Path);
            if (Dir == null || !Dir.IsDir)
                return Array.Empty<FilesystemEntry>();
            var Result = new List<FilesystemEntry>();
            foreach (Node C in Dir.Children)
            {
                var E = new FilesystemEntry(C.IsDir ? FilesystemItemType.Directory : FilesystemItemType.File,
                    C.Path, 0, 0, C.Mode, C.IsDir ? 0u : C.Size);
                if (C.Modified != DateTime.MinValue)
                    E.Modified = C.Modified;
                Result.Add(E);
            }
            return Result.ToArray();
        }

        public byte[] Read(string Path)
        {
            Node N = FindNode(Path);
            if (N == null || N.IsDir)
                return null;
            return N.Content;
        }

        public string ReadLink(string Path) => null;

        public DeviceInfo ReadDevice(string Path) => null;

        public bool TryGetRootFsItem(out uint User, out uint Group, out uint Mode)
        {
            User = 0;
            Group = 0;
            Mode = RofsFormat.ModeDir;
            return true;
        }

        public string GetDirectoryIdentity(string Path)
        {
            Node N = FindNode(Path);
            if (N == null || !N.IsDir)
                return null;
            return "rofs:" + N.DirOffset.ToString();
        }
    }
}
