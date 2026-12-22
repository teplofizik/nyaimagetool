using NyaFs;
using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Items;
using NyaFs.Filesystem.Universal.Types;
using NyaFs.ImageFormat.Elements.Fs;
using NyaFs.ImageFormat.Elements.Fs.Writer;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace NyaFsAncientFs
{
    /// <summary>
    /// Writes a fresh Symbian OS / EPOC ROFS image (format version 0x200,
    /// magic ROFS). The layout follows the original Symbian ROFSBUILD tool:
    /// 48-byte header, directory tree, per-directory file entry blocks,
    /// then 4-byte aligned file contents with 0xFF padding.
    /// </summary>
    public sealed class RofsWriter : Writer
    {
        private sealed class WNode
        {
            public string Name;
            public bool IsDir;
            public byte[] Content;
            public readonly List<WNode> Children = new List<WNode>();
            public readonly List<WNode> SortedDirs = new List<WNode>();
            public readonly List<WNode> SortedFiles = new List<WNode>();

            public long DirOffset;
            public int DirStructSize;
            public int DirBlockSize;

            public long FileBlockOffset;
            public int FileBlockRawSize;
            public long ContentAddress;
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
                T = T.Substring(0, T.Length - 1).Trim();
            }
            long N;
            bool Parsed;
            if (T.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            {
                T = T.Substring(2);
                if (T.Length == 0)
                    return false;
                ulong U;
                Parsed = UInt64.TryParse(T, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out U) &&
                    U <= Int64.MaxValue;
                N = Parsed ? (long)U : 0;
            }
            else
            {
                Parsed = Int64.TryParse(T, NumberStyles.None, CultureInfo.InvariantCulture, out N);
            }
            if (!Parsed || N < 0)
                return false;
            try
            {
                Value = checked(N * Mul);
                return Value >= 0;
            }
            catch
            {
                return false;
            }
        }

        private static bool ValidateName(string Name, out string Error)
        {
            Error = null;
            if (String.IsNullOrEmpty(Name))
                return Fail(out Error, "ROFS: empty file name");
            if (Name == "." || Name == "..")
                return Fail(out Error, "ROFS: invalid file name '" + Name + "'");
            if (Name.IndexOf('/') >= 0 || Name.IndexOf('\0') >= 0)
                return Fail(out Error, "ROFS: invalid file name '" + Name + "'");
            if (Name.Length > RofsFormat.MaxNameLength)
                return Fail(out Error, "ROFS: name is too long (max 255 UTF-16 code units): " + Name);
            return true;
        }

        private static bool CollectTree(WNode Dir, IEnumerable<FilesystemItem> Items, int Depth,
            out string Error)
        {
            Error = null;
            if (Depth > RofsFormat.MaxDirDepth)
                return Fail(out Error, "ROFS: directory depth exceeds 64");
            var Seen = new HashSet<string>(StringComparer.Ordinal);
            var Dirs = new List<WNode>();
            var Files = new List<WNode>();
            foreach (var Item in Items)
            {
                string Name = Item.ShortFilename;
                if (!ValidateName(Name, out Error))
                    return false;
                if (Item.Xattrs != null && Item.Xattrs.Count != 0)
                    return Fail(out Error, "ROFS: xattrs are not supported for '" + Name + "'");
                if (Item.ItemType != FilesystemItemType.File &&
                    Item.ItemType != FilesystemItemType.Directory)
                    return Fail(out Error, "ROFS: unsupported entry type for '" + Name + "' (only files and directories)");
                if (Item.HardlinkId.HasValue && Item.ItemType == FilesystemItemType.Directory)
                    return Fail(out Error, "ROFS: directory hardlinks are not supported for '" + Name + "'");

                string KeyName = Name;
                if (Seen.Contains(KeyName))
                    return Fail(out Error, "ROFS: duplicate name '" + Name + "'");
                // Symbian ROFS lookup folds ASCII A-Z, so twins differing only by that case collide.
                foreach (string Existing in Seen)
                {
                    if (RofsFormat.CompareFolded(Existing, KeyName) == 0)
                        return Fail(out Error, "ROFS: duplicate (case-folded) name '" + Name + "'");
                }
                Seen.Add(KeyName);

                var N = new WNode
                {
                    Name = Name,
                    IsDir = Item.ItemType == FilesystemItemType.Directory
                };
                if (N.IsDir)
                {
                    if (!CollectTree(N, ((Dir)Item).Items, Depth + 1, out Error))
                        return false;
                    Dirs.Add(N);
                }
                else
                {
                    N.Content = ((File)Item).Content ?? Array.Empty<byte>();
                    if (N.Content.LongLength > UInt32.MaxValue)
                        return Fail(out Error, "ROFS: file is too large for the format: " + Name);
                    Files.Add(N);
                }
                Dir.Children.Add(N);
            }
            Dirs.Sort((A, B) => RofsFormat.CompareFolded(A.Name, B.Name));
            Files.Sort((A, B) => RofsFormat.CompareFolded(A.Name, B.Name));
            if (Dirs.Count > UInt16.MaxValue || Files.Count > UInt16.MaxValue)
                return Fail(out Error, "ROFS: too many entries in directory '" + Dir.Name + "'");
            Dir.SortedDirs.AddRange(Dirs);
            Dir.SortedFiles.AddRange(Files);
            return true;
        }

        private static int RawEntrySize(string Name) =>
            RofsFormat.ModernEntryHeaderSize + Name.Length * 2;

        private static void CollectPreOrder(WNode Dir, List<WNode> List)
        {
            List.Add(Dir);
            foreach (var D in Dir.SortedDirs)
                CollectPreOrder(D, List);
        }

        private static bool Build(LinuxFilesystem Fs, bool Emit, out byte[] Image, out string Error)
        {
            Image = null;
            Error = null;
            if (Fs == null || Fs.Fs == null || Fs.Fs.Root == null)
                return Fail(out Error, "ROFS: no filesystem tree");
            if (Fs.Fs.Root.Xattrs != null && Fs.Fs.Root.Xattrs.Count != 0)
                return Fail(out Error, "ROFS: xattrs are not supported on the root directory");

            string MaxOpt = Fs.GetFilesystemOption("rofs", "maxsize", "4194304");
            if (!TryParseSize(MaxOpt, out long MaxSize) || MaxSize <= 0 || MaxSize > UInt32.MaxValue)
                return Fail(out Error, "ROFS: invalid maxsize option");
            string VersionOpt = Fs.GetFilesystemOption("rofs", "version", "0.0.0");
            if (!ParseVersion(VersionOpt, out byte Major, out byte Minor, out ushort BuildNum))
                return Fail(out Error, "ROFS: invalid version option (expected major.minor[.build])");
            string TimeOpt = Fs.GetFilesystemOption("rofs", "time", "");
            DateTime Time;
            if (String.IsNullOrWhiteSpace(TimeOpt))
                Time = DateTime.UtcNow;
            else if (!DateTime.TryParse(TimeOpt, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out Time))
                return Fail(out Error, "ROFS: invalid time option (expected ISO-8601 timestamp)");

            var Root = new WNode { Name = "", IsDir = true };
            if (!CollectTree(Root, Fs.Fs.Root.Items, 0, out Error))
                return false;

            var Dirs = new List<WNode>();
            CollectPreOrder(Root, Dirs);
            if (Dirs.Count > 65536)
                return Fail(out Error, "ROFS: too many directories");

            // Directory layout: each block starts 4-byte aligned; entries are
            // aligned, except that the last subdirectory entry's trailing
            // padding is replaced by the sort table (the raw file size field
            // of a directory is the iStructSize without sort info).
            foreach (var D in Dirs)
            {
                int StructSize = 12;
                int Cumulative = 12;
                for (int I = 0; I < D.SortedDirs.Count; I++)
                {
                    var C = D.SortedDirs[I];
                    int Raw = RawEntrySize(C.Name);
                    int Aligned = RofsFormat.Align4(Raw);
                    if (Raw < RofsFormat.ModernEntryHeaderSize || Aligned > UInt16.MaxValue)
                        return Fail(out Error, "ROFS: directory entry is too large");
                    if (I + 1 < D.SortedDirs.Count)
                    {
                        if (Cumulative + Aligned > UInt16.MaxValue)
                            return Fail(out Error, "ROFS: directory block exceeds 65535 bytes");
                        Cumulative += Aligned;
                    }
                    else
                    {
                        StructSize = Cumulative + Raw;
                        if (StructSize > UInt16.MaxValue)
                            return Fail(out Error, "ROFS: directory block exceeds 65535 bytes");
                    }
                }
                if (D.SortedDirs.Count == 0)
                    StructSize = 12;
                int SortLen = 4 + 2 * (D.SortedDirs.Count + D.SortedFiles.Count);
                long BlockSize = (((long)StructSize + SortLen) + 3L) & ~3L;
                if (BlockSize > Int32.MaxValue)
                    return Fail(out Error, "ROFS: directory block is too large");
                // Sort-table offsets are 16-bit values in units of 4 bytes.
                int WordOff = 12;
                for (int I = 0; I < D.SortedDirs.Count; I++)
                {
                    if (WordOff / 4 > UInt16.MaxValue)
                        return Fail(out Error, "ROFS: directory sort offset exceeds 16-bit range");
                    WordOff += RofsFormat.Align4(RawEntrySize(D.SortedDirs[I].Name));
                }
                D.DirStructSize = StructSize;
                D.DirBlockSize = (int)BlockSize;
            }

            long Cursor = RofsFormat.HeaderSize;
            foreach (var D in Dirs)
            {
                D.DirOffset = Cursor;
                Cursor += D.DirBlockSize;
                if (Cursor > UInt32.MaxValue)
                    return Fail(out Error, "ROFS: directory tree is too large");
            }
            long DirTreeSize = Cursor - RofsFormat.HeaderSize;

            // File entry blocks follow the directory tree, in directory pre-order.
            long FileCursor = RofsFormat.HeaderSize + DirTreeSize;
            foreach (var D in Dirs)
            {
                if (D.SortedFiles.Count == 0)
                {
                    D.FileBlockOffset = 0;
                    D.FileBlockRawSize = 0;
                    continue;
                }
                D.FileBlockOffset = FileCursor;
                int Cumulative = 0;
                for (int I = 0; I < D.SortedFiles.Count; I++)
                {
                    var F = D.SortedFiles[I];
                    int Raw = RawEntrySize(F.Name);
                    int Aligned = RofsFormat.Align4(Raw);
                    if (Cumulative / 4 > UInt16.MaxValue)
                        return Fail(out Error, "ROFS: file entry sort offset exceeds 16-bit range");
                    Cumulative += (I + 1 < D.SortedFiles.Count) ? Aligned : Raw;
                }
                D.FileBlockRawSize = Cumulative;
                FileCursor += RofsFormat.Align4(Cumulative);
                if (FileCursor > UInt32.MaxValue)
                    return Fail(out Error, "ROFS: file entry table is too large");
            }
            long FileEntriesSize = FileCursor - (RofsFormat.HeaderSize + DirTreeSize);

            // File contents follow the file entry table, aligned to 4 bytes.
            long ContentCursor = FileCursor;
            foreach (var D in Dirs)
            {
                foreach (var F in D.SortedFiles)
                {
                    F.ContentAddress = ContentCursor;
                    if (F.Content.Length > 0)
                    {
                        long Aligned = ((long)F.Content.Length + 3) & ~3L;
                        ContentCursor += Aligned;
                    }
                }
            }
            long TotalImageSize = ContentCursor;
            if (TotalImageSize > Int32.MaxValue)
                return Fail(out Error, "ROFS: image is too large (2 GiB limit)");
            if (TotalImageSize > MaxSize)
                return Fail(out Error, "ROFS: image size " + TotalImageSize + " exceeds maxsize " + MaxSize);
            if (DirTreeSize + FileEntriesSize + RofsFormat.HeaderSize > UInt32.MaxValue)
                return Fail(out Error, "ROFS: metadata is too large");

            if (!Emit)
                return true;

            Image = new byte[(int)TotalImageSize];
            for (int I = 0; I < Image.Length; I++)
                Image[I] = 0xFF;

            // Header.
            byte[] Magic = Encoding.ASCII.GetBytes("ROFS");
            Buffer.BlockCopy(Magic, 0, Image, 0, 4);
            Image[4] = 0x30;
            Image[5] = 0xFF;
            RofsFormat.WriteU16(Image, 6, RofsFormat.ModernVersion);
            RofsFormat.WriteU32(Image, 8, (uint)RofsFormat.HeaderSize);
            RofsFormat.WriteU32(Image, 12, (uint)DirTreeSize);
            RofsFormat.WriteU32(Image, 16, (uint)(RofsFormat.HeaderSize + DirTreeSize));
            RofsFormat.WriteU32(Image, 20, (uint)FileEntriesSize);
            RofsFormat.WriteI64(Image, 24, RofsFormat.ToSymbianTime(Time));
            Image[32] = Major;
            Image[33] = Minor;
            RofsFormat.WriteU16(Image, 34, BuildNum);
            RofsFormat.WriteU32(Image, 36, (uint)TotalImageSize);
            RofsFormat.WriteU32(Image, 40, 0);
            RofsFormat.WriteU32(Image, 44, (uint)MaxSize);

            // Directory blocks.
            foreach (var D in Dirs)
            {
                long Off = D.DirOffset;
                RofsFormat.WriteU16(Image, Off, (ushort)D.DirStructSize);
                Image[Off + 2] = 0xFF;
                Image[Off + 3] = 12;
                RofsFormat.WriteU32(Image, Off + 4,
                    D.SortedFiles.Count > 0 ? (uint)D.FileBlockOffset : 0);
                RofsFormat.WriteU32(Image, Off + 8,
                    D.SortedFiles.Count > 0 ? (uint)D.FileBlockRawSize : 0);

                int EntryCursor = 12;
                var DirWordOffsets = new List<ushort>();
                for (int I = 0; I < D.SortedDirs.Count; I++)
                {
                    WNode C = D.SortedDirs[I];
                    int Raw = RawEntrySize(C.Name);
                    int Aligned = RofsFormat.Align4(Raw);
                    if (EntryCursor / 4 > UInt16.MaxValue)
                        return Fail(out Error, "ROFS: directory sort offset exceeds 16-bit range");
                    DirWordOffsets.Add((ushort)(EntryCursor / 4));
                    WriteEntry(Image, Off + EntryCursor, C.Name, 0x10, 0xFF,
                        (uint)C.DirStructSize, (uint)C.DirOffset, null);
                    EntryCursor += Aligned;
                }

                var FileWordOffsets = new List<ushort>();
                int FileOff = 0;
                for (int I = 0; I < D.SortedFiles.Count; I++)
                {
                    WNode F = D.SortedFiles[I];
                    if (FileOff / 4 > UInt16.MaxValue)
                        return Fail(out Error, "ROFS: file sort offset exceeds 16-bit range");
                    FileWordOffsets.Add((ushort)(FileOff / 4));
                    FileOff += RofsFormat.Align4(RawEntrySize(F.Name));
                }

                long SortOff = Off + D.DirStructSize;
                RofsFormat.WriteU16(Image, SortOff, (ushort)D.SortedDirs.Count);
                RofsFormat.WriteU16(Image, SortOff + 2, (ushort)D.SortedFiles.Count);
                int Pos = 4;
                foreach (ushort WO in DirWordOffsets)
                {
                    RofsFormat.WriteU16(Image, SortOff + Pos, WO);
                    Pos += 2;
                }
                foreach (ushort WO in FileWordOffsets)
                {
                    RofsFormat.WriteU16(Image, SortOff + Pos, WO);
                    Pos += 2;
                }
            }

            // File entry blocks.
            foreach (var D in Dirs)
            {
                if (D.SortedFiles.Count == 0)
                    continue;
                long Cur = D.FileBlockOffset;
                foreach (var F in D.SortedFiles)
                {
                    WriteEntry(Image, Cur, F.Name, 0x01, 0xFF, (uint)F.Content.Length,
                        (uint)F.ContentAddress, F.Content);
                    Cur += RofsFormat.Align4(RawEntrySize(F.Name));
                }
            }

            // File contents (padding bytes stay 0xFF).
            foreach (var D in Dirs)
            {
                foreach (var F in D.SortedFiles)
                {
                    if (F.Content.Length > 0)
                    {
                        Buffer.BlockCopy(F.Content, 0, Image, (int)F.ContentAddress, F.Content.Length);
                        if (F.Content.Length > Int32.MaxValue)
                            return Fail(out Error, "ROFS: file is too large");
                    }
                }
            }

            return true;
        }

        private static void WriteEntry(byte[] Image, long Off, string Name, byte Att,
            byte AttExtra, uint FileSize, uint FileAddress, byte[] Content)
        {
            int Raw = RawEntrySize(Name);
            int Aligned = RofsFormat.Align4(Raw);
            RofsFormat.WriteU16(Image, Off, (ushort)Aligned);
            // Header cache: first 16 bytes of the file, 0xFF padded (directories have no payload).
            if (Content != null)
            {
                int Copy = Math.Min(Content.Length, 16);
                if (Copy > 0)
                    Buffer.BlockCopy(Content, 0, Image, (int)Off + 2, Copy);
            }
            Image[Off + 18] = 0x1E;
            Image[Off + 19] = Att;
            RofsFormat.WriteU32(Image, Off + 20, FileSize);
            RofsFormat.WriteU32(Image, Off + 24, FileAddress);
            Image[Off + 28] = AttExtra;
            Image[Off + 29] = (byte)Name.Length;
            byte[] NameBytes = Encoding.Unicode.GetBytes(Name);
            if (NameBytes.Length != Name.Length * 2)
                throw new InvalidOperationException("ROFS: invalid UTF-16 name");
            Buffer.BlockCopy(NameBytes, 0, Image, (int)Off + 30, NameBytes.Length);
        }

        private static bool ParseVersion(string Text, out byte Major, out byte Minor, out ushort Build)
        {
            Major = Minor = 0;
            Build = 0;
            if (String.IsNullOrWhiteSpace(Text))
                return false;
            string[] Parts = Text.Trim().Split('.');
            if (Parts.Length < 2 || Parts.Length > 3)
                return false;
            int M, N;
            if (!Int32.TryParse(Parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out M) ||
                M < 0 || M > 255)
                return false;
            if (!Int32.TryParse(Parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out N) ||
                N < 0 || N > 255)
                return false;
            Major = (byte)M;
            Minor = (byte)N;
            if (Parts.Length == 3)
            {
                int B;
                if (!Int32.TryParse(Parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out B) ||
                    B < 0 || B > UInt16.MaxValue)
                    return false;
                Build = (ushort)B;
            }
            return true;
        }
    }
}
