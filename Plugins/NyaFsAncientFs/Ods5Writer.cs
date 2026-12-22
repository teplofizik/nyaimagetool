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
    /// Builds a fresh OpenVMS Files-11 ODS-5 (Extended File Specifications)
    /// volume: 512-byte blocks, ODS-5 home blocks, level-5 file headers with
    /// FI5 ident records, ISO Latin-1/UCS-2 names up to 236 bytes, case
    /// preservation, deep directories, symbolic links, hardlinks and format-3
    /// contiguous extents.
    /// </summary>
    public sealed class Ods5Writer : Writer
    {
        private const int MaxDepth = 64;

        private enum WKind
        {
            File,
            Directory,
            SymLink
        }

        private sealed class WNode
        {
            public string Name = "";
            public string RecordName = "";
            public byte[] RecordNameBytes = Array.Empty<byte>();
            public byte RecordNameKind;
            public WKind Kind;
            public bool IsDir => Kind == WKind.Directory;
            public bool IsAlias;
            public WNode AliasTarget;
            public WNode Effective => AliasTarget ?? this;
            public uint FileNum;
            public ushort Seq;
            public uint User;
            public uint Group;
            public uint Mode;
            public DateTime Created;
            public DateTime Modified;
            public byte[] Content = Array.Empty<byte>();
            public byte[] DirData;
            public ushort LinkCount = 1;
            public readonly List<WNode> Children = new List<WNode>();
            public uint StartLbn;
            public uint BlockCount;
            public uint ParentFileNum;
            public ushort ParentSeq;
            public bool IsRoot;
        }

        private sealed class Plan
        {
            public int TotalBlocks;
            public int MaxFiles;
            public int IbmapBlocks;
            public int IndexBlocks;
            public int HeaderStart;
            public WNode Root;
            public readonly List<WNode> UserNodes = new List<WNode>();
            public readonly Dictionary<ulong, WNode> Hardlinks = new Dictionary<ulong, WNode>();
            public uint File2Start;
            public uint File2Blocks;
            public long UsedEnd;
            public Ods5Home Home;
            public string Label = "NYAODS5";
            public uint RootUser;
            public uint RootGroup;
            public uint RootMode;
            public DateTime RootCreated;
            public DateTime RootModified;
        }

        private byte[] FsData;

        public override bool HasRawStreamData => FsData != null;
        public override byte[] RawStream => FsData;

        public override bool CheckFilesystem(LinuxFilesystem Fs) => TryPlan(Fs, out _);

        private static bool TryParseLong(string V, out long R) =>
            Int64.TryParse((V ?? "").Trim(), NumberStyles.AllowLeadingSign,
                CultureInfo.InvariantCulture, out R);

        private static bool TryRecordName(string Name, WKind Kind,
            out string RecordName, out byte[] RecordBytes, out byte RecordKind)
        {
            RecordName = null;
            RecordBytes = null;
            RecordKind = 0;
            if (!Ods5Format.IsValidName(Name, Kind == WKind.Directory))
                return false;
            bool IsDir = Kind == WKind.Directory;
            if (IsDir)
                RecordName = Name + ".DIR";
            else
                RecordName = (Name.IndexOf('.') >= 0) ? Name : Name + ".";
            try
            {
                RecordBytes = Ods5Format.EncodeName(RecordName, IsDir, out RecordKind);
            }
            catch
            {
                return false;
            }
            if ((RecordBytes.Length == 0) || (RecordBytes.Length > 236))
                return false;
            return true;
        }

        private static bool TryPlan(LinuxFilesystem Fs, out Plan Plan)
        {
            Plan = null;
            if ((Fs == null) || (Fs.Fs?.Root == null))
                return false;
            string Label = Fs.GetFilesystemOption("ods5", "name", "NYAODS5") ?? "NYAODS5";
            if ((Label.Length > 12) || (Label.IndexOf('\0') >= 0))
                return false;
            foreach (char C in Label)
                if ((C < 0x20) || (C > 0x7E))
                    return false;

            if (!TryParseLong(Fs.GetFilesystemOption("ods5", "blocks", "0"),
                    out long OptBlocks) || (OptBlocks < 0))
                return false;
            if (!TryParseLong(Fs.GetFilesystemOption("ods5", "maxfiles", "0"),
                    out long OptMaxFiles) || (OptMaxFiles < 0) || (OptMaxFiles > 0xFFFFFF))
                return false;

            if ((Fs.Fs.Root.User > 0xFFFF) || (Fs.Fs.Root.Group > 0xFFFF))
                return false;
            if ((Fs.Fs.Root.Xattrs != null) && (Fs.Fs.Root.Xattrs.Count > 0))
                return false;
            var P = new Plan
            {
                Label = Label,
                RootUser = Fs.Fs.Root.User,
                RootGroup = Fs.Fs.Root.Group,
                RootMode = Fs.Fs.Root.Mode & 0x1FF,
                RootCreated = (Fs.Fs.Root.Created > DateTime.UnixEpoch) ?
                    Fs.Fs.Root.Created : Fs.Fs.Root.Modified,
                RootModified = Fs.Fs.Root.Modified
            };
            var Root = new WNode
            {
                Name = "",
                RecordName = "000000.DIR",
                RecordNameBytes = Encoding.ASCII.GetBytes("000000.DIR"),
                RecordNameKind = Ods5Format.Fi5Ods2,
                Kind = WKind.Directory,
                FileNum = 4,
                Seq = 4,
                User = P.RootUser,
                Group = P.RootGroup,
                Mode = P.RootMode,
                Created = P.RootCreated,
                Modified = P.RootModified,
                IsRoot = true
            };
            P.Root = Root;
            uint NextFile = 6;
            if (!TryBuildChildren(Fs.Fs.Root, Root, 0, P, ref NextFile))
                return false;
            if (NextFile > 0xFFFFFFu)
                return false;
            long Needed = NextFile - 1;
            long MaxFiles = (OptMaxFiles > 0) ? OptMaxFiles :
                Math.Max(64L, ((Needed + 63) / 64) * 64);
            if (MaxFiles < Needed)
                return false;
            if (MaxFiles > 0xFFFFFF)
                return false;
            P.MaxFiles = (int)MaxFiles;
            P.IbmapBlocks = (int)((MaxFiles + 4095) / 4096);
            P.HeaderStart = 4 + P.IbmapBlocks;
            long IndexBlocks = (long)P.HeaderStart + MaxFiles;
            if (IndexBlocks > 0x7FFFFFFF)
                return false;
            P.IndexBlocks = (int)IndexBlocks;

            // Compute links after aliases exist.
            Root.LinkCount = 1;
            foreach (WNode N in P.UserNodes)
                N.LinkCount = N.IsDir ? (ushort)1 : (ushort)0;
            foreach (WNode Dir in AllDirectories(P))
            {
                foreach (WNode Child in Dir.Children)
                {
                    WNode E = Child.Effective;
                    if (!E.IsDir)
                    {
                        if (E.LinkCount >= 32000)
                            return false;
                        E.LinkCount++;
                    }
                }
            }
            if (Root.LinkCount == 0)
                Root.LinkCount = 1;
            foreach (WNode N in P.UserNodes)
                if (!N.IsDir && (N.LinkCount == 0))
                    N.LinkCount = 1;

            if (!TryBuildDirectoryData(P.Root))
                return false;

            long? Explicit = null;
            if (Fs.FsSize > 0)
            {
                if ((Fs.FsSize % 512) != 0)
                    return false;
                long B = Fs.FsSize / 512;
                if (B < 16)
                    return false;
                if ((OptBlocks > 0) && (OptBlocks != B))
                    return false;
                Explicit = B;
            }
            else if (OptBlocks > 0)
            {
                Explicit = OptBlocks;
            }

            long Total = 0;
            if (Explicit.HasValue)
            {
                Total = Explicit.Value;
                if ((Total < 16) || (Total * 512L > Int32.MaxValue) ||
                    !TryComputeLayout(P, Total, out P.UsedEnd) ||
                    (P.UsedEnd > Total))
                    return false;
            }
            else
            {
                long Base = (long)P.IndexBlocks + 4 + Root.DirData.Length / 512;
                foreach (WNode N in P.UserNodes)
                    Base += N.IsDir ? (N.DirData.Length / 512) :
                        ((N.Content.Length + 511) / 512);
                Total = Math.Max(64L, Base + 16);
                for (int Iter = 0; Iter < 32; Iter++)
                {
                    if (Total * 512L > Int32.MaxValue)
                        return false;
                    if (!TryComputeLayout(P, Total, out long UsedNow))
                        return false;
                    long Slack = Math.Max(8L, UsedNow / 16L);
                    long Want = UsedNow + Slack;
                    if (Want == Total)
                        break;
                    Total = Want;
                }
                if (!TryComputeLayout(P, Total, out P.UsedEnd) ||
                    (P.UsedEnd > Total))
                    return false;
            }
            if (Total * 512L > Int32.MaxValue)
                return false;
            P.TotalBlocks = (int)Total;
            P.Home = new Ods5Home
            {
                HomeLbn = 1,
                AltHomeLbn = 2,
                AltIdxLbn = 3,
                StructureLevel = Ods5Format.StructureLevel,
                Cluster = 1,
                HomeVbn = 2,
                AltHomeVbn = 3,
                AltIdxVbn = 4,
                IbmapVbn = 5,
                IbmapLbn = 4,
                MaxFiles = (uint)P.MaxFiles,
                IbmapSize = (ushort)P.IbmapBlocks,
                ResFiles = 5,
                DevType = 0,
                Rvn = 0,
                SetCount = 0,
                VolChar = Ods5Format.VolumeCharHardlinks,
                Protect = 0,
                FileProt = (ushort)Ods2Format.EncodeProtection(P.RootMode),
                CreateDate = Ods2Format.ToVmsTime(P.RootCreated),
                Format = "DECFILE11B",
                StructName = "",
                VolumeName = Label,
                OwnerName = ""
            };
            Plan = P;
            return true;
        }

        private static IEnumerable<WNode> AllDirectories(Plan P)
        {
            yield return P.Root;
            foreach (WNode N in P.UserNodes)
                if (N.IsDir)
                    yield return N;
        }

        private static bool TryBuildChildren(Dir Source, WNode Parent, int Depth,
            Plan P, ref uint NextFile)
        {
            if (Depth > MaxDepth)
                return false;
            var Names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var Item in Source.Items)
            {
                if (Item == null)
                    return false;
                if ((Item.User > 0xFFFF) || (Item.Group > 0xFFFF))
                    return false;
                if ((Item.Xattrs != null) && (Item.Xattrs.Count > 0))
                    return false;
                WKind Kind;
                if (Item.ItemType == FilesystemItemType.Directory)
                    Kind = WKind.Directory;
                else if (Item.ItemType == FilesystemItemType.File)
                    Kind = WKind.File;
                else if (Item.ItemType == FilesystemItemType.SymLink)
                    Kind = WKind.SymLink;
                else
                    return false;
                string Name = Item.ShortFilename ?? "";
                if (!TryRecordName(Name, Kind,
                        out string RecordName, out byte[] RecordBytes, out byte RecordKind))
                    return false;
                if (!Names.Add(Name))
                    return false;
                if ((Parent.IsRoot) &&
                    ((String.Equals(Name, "INDEXF.SYS", StringComparison.OrdinalIgnoreCase)) ||
                     (String.Equals(Name, "BITMAP.SYS", StringComparison.OrdinalIgnoreCase)) ||
                     (String.Equals(Name, "BADBLK.SYS", StringComparison.OrdinalIgnoreCase)) ||
                     (String.Equals(Name, "000000.DIR", StringComparison.OrdinalIgnoreCase)) ||
                     (String.Equals(Name, "CORIMG.SYS", StringComparison.OrdinalIgnoreCase))))
                    return false;

                if ((Kind != WKind.Directory) && Item.HardlinkId.HasValue)
                {
                    if (P.Hardlinks.TryGetValue(Item.HardlinkId.Value, out WNode Existing))
                    {
                        if (Existing.Kind != Kind)
                            return false;
                        var Alias = new WNode
                        {
                            Name = Name,
                            RecordName = RecordName,
                            RecordNameBytes = RecordBytes,
                            RecordNameKind = RecordKind,
                            Kind = Kind,
                            IsAlias = true,
                            AliasTarget = Existing,
                            ParentFileNum = Parent.FileNum,
                            ParentSeq = Parent.Seq,
                            User = Item.User,
                            Group = Item.Group,
                            Mode = Item.Mode & 0x1FF,
                            Created = Existing.Created,
                            Modified = Existing.Modified
                        };
                        Parent.Children.Add(Alias);
                        continue;
                    }
                }

                uint FileNum = NextFile++;
                if (FileNum > 0xFFFFFFu)
                    return false;
                var Node = new WNode
                {
                    Name = Name,
                    RecordName = RecordName,
                    RecordNameBytes = RecordBytes,
                    RecordNameKind = RecordKind,
                    Kind = Kind,
                    FileNum = FileNum,
                    Seq = 1,
                    User = Item.User,
                    Group = Item.Group,
                    Mode = Item.Mode & 0x1FF,
                    Created = (Item.Created > DateTime.UnixEpoch) ?
                        Item.Created : Item.Modified,
                    Modified = Item.Modified,
                    ParentFileNum = Parent.FileNum,
                    ParentSeq = Parent.Seq
                };
                if ((Kind != WKind.Directory) && Item.HardlinkId.HasValue)
                    P.Hardlinks[Item.HardlinkId.Value] = Node;
                P.UserNodes.Add(Node);
                Parent.Children.Add(Node);
                if (Kind == WKind.Directory)
                {
                    if (!(Item is Dir D) ||
                        !TryBuildChildren(D, Node, Depth + 1, P, ref NextFile))
                        return false;
                }
                else if (Kind == WKind.File)
                {
                    if (!(Item is File F))
                        return false;
                    Node.Content = F.Content ?? Array.Empty<byte>();
                }
                else
                {
                    if (!(Item is SymLink L))
                        return false;
                    string Target = L.Target ?? "";
                    if ((Target.Length == 0) || (Target.IndexOf('\0') >= 0))
                        return false;
                    try
                    {
                        Node.Content = Ods5Format.Latin1Bytes(Target);
                    }
                    catch
                    {
                        return false;
                    }
                    if (Node.Content.Length > 512 * 1024)
                        return false;
                }
            }
            return true;
        }

        private static bool TryBuildDirectoryData(WNode Dir)
        {
            var Entries = new List<(string Key, byte[] Name, byte Kind, ushort Version,
                uint Num, ushort Seq)>();
            if (Dir.IsRoot)
            {
                AddReserved(Entries, "INDEXF.SYS", 1, 1);
                AddReserved(Entries, "BITMAP.SYS", 2, 2);
                AddReserved(Entries, "BADBLK.SYS", 3, 3);
                AddReserved(Entries, "000000.DIR", 4, 4);
                AddReserved(Entries, "CORIMG.SYS", 5, 5);
            }
            foreach (WNode C in Dir.Children)
            {
                WNode E = C.Effective;
                Entries.Add((C.RecordName.ToUpperInvariant(), C.RecordNameBytes,
                    C.RecordNameKind, 1, E.FileNum, E.Seq));
            }
            Entries.Sort((A, B) => String.Compare(A.Key, B.Key, StringComparison.Ordinal));
            Dir.DirData = PackDirectory(Entries);
            foreach (WNode C in Dir.Children)
            {
                if (!C.IsAlias && C.IsDir && !TryBuildDirectoryData(C))
                    return false;
            }
            return true;
        }

        private static void AddReserved(List<(string Key, byte[] Name, byte Kind,
            ushort Version, uint Num, ushort Seq)> Entries, string Name, uint Num, ushort Seq)
        {
            Entries.Add((Name.ToUpperInvariant(), Encoding.ASCII.GetBytes(Name),
                Ods5Format.DirNameOds2, 1, Num, Seq));
        }

        private static byte[] PackDirectory(List<(string Key, byte[] Name, byte Kind,
            ushort Version, uint Num, ushort Seq)> Entries)
        {
            var Blocks = new List<byte[]>();
            byte[] Current = new byte[512];
            int Off = 0;
            void Flush()
            {
                if (Off <= 510)
                    Ods2Format.WriteU16(Current, Off, 0xFFFF);
                Blocks.Add(Current);
                Current = new byte[512];
                Off = 0;
            }
            foreach (var E in Entries)
            {
                byte[] Name = E.Name;
                int Padded = (Name.Length + 1) & ~1;
                int RecordSize = 6 + Padded + 8;
                if (Off + RecordSize > 510)
                    Flush();
                Ods2Format.WriteU16(Current, Off, (ushort)(RecordSize - 2));
                Ods2Format.WriteU16(Current, Off + 2, 0);
                Current[Off + 4] = Ods5Format.DirFlags(E.Kind);
                Current[Off + 5] = (byte)Name.Length;
                Array.Copy(Name, 0, Current, Off + 6, Name.Length);
                int P = Off + 6 + Padded;
                Ods2Format.WriteU16(Current, P, E.Version);
                Ods2Format.WriteU16(Current, P + 2, (ushort)(E.Num & 0xFFFF));
                Ods2Format.WriteU16(Current, P + 4, E.Seq);
                Current[P + 6] = 0;
                Current[P + 7] = (byte)(E.Num >> 16);
                Off += RecordSize;
            }
            Flush();
            byte[] Result = new byte[Blocks.Count * 512];
            for (int I = 0; I < Blocks.Count; I++)
                Array.Copy(Blocks[I], 0, Result, I * 512, 512);
            return Result;
        }

        private static bool TryComputeLayout(Plan P, long TotalBlocks, out long UsedEnd)
        {
            UsedEnd = 0;
            if ((TotalBlocks < 16) || (TotalBlocks * 512L > Int32.MaxValue))
                return false;
            long Next = P.IndexBlocks;
            if (Next >= TotalBlocks)
                return false;
            long BmBlocks = 1 + (TotalBlocks + 4095) / 4096;
            P.File2Start = (uint)Next;
            P.File2Blocks = (uint)BmBlocks;
            Next += BmBlocks;
            P.Root.StartLbn = (uint)Next;
            P.Root.BlockCount = (uint)(P.Root.DirData.Length / 512);
            Next += P.Root.BlockCount;
            foreach (WNode N in P.UserNodes)
            {
                N.StartLbn = (uint)Next;
                N.BlockCount = N.IsDir ? (uint)(N.DirData.Length / 512) :
                    (uint)((N.Content.Length + 511) / 512);
                Next += N.BlockCount;
            }
            if (Next >= 0x7FFFFFFF)
                return false;
            UsedEnd = Next;
            return true;
        }

        public override void WriteFs(LinuxFilesystem Fs)
        {
            if (!TryPlan(Fs, out Plan P))
                throw new InvalidOperationException(
                    "ODS-5 cannot store this filesystem (files/directories/symlinks only, " +
                    "ODS-5 names up to 236 bytes, 16-bit owner UICs, Latin-1 symlink targets, " +
                    "label <=12 chars and a volume large enough for all files and headers)");
            FsData = Render(P);
        }

        private static byte[] Render(Plan P)
        {
            int Total = P.TotalBlocks;
            byte[] Image = new byte[Total * 512];

            // Storage bitmap file (#2): SCB + free bitmap (1 = free).
            int BmBlocks = (int)P.File2Blocks;
            byte[] File2 = new byte[BmBlocks * 512];
            Ods2Format.WriteU16(File2, 0, Ods5Format.StructureLevel);
            Ods2Format.WriteU16(File2, 2, 1);
            Ods2Format.WriteU32(File2, 4, (uint)Total);
            Ods2Format.WriteU32(File2, 8, 1);
            Ods2Format.WriteU32(File2, 12, 1);
            Ods2Format.WriteU32(File2, 16, 1);
            Ods2Format.WriteU32(File2, 20, 1);
            Ods2Format.WriteU64(File2, 46, Ods2Format.ToVmsTime(P.RootModified));
            for (int I = 50; I < 63; I++)
                File2[I] = (byte)' ';
            Ods2Format.UpdateChecksum(File2);
            for (long Lbn = P.UsedEnd; Lbn < Total; Lbn++)
            {
                int Byte = 512 + (int)(Lbn / 8);
                if (Byte < File2.Length)
                    File2[Byte] |= (byte)(1 << (int)(Lbn & 7));
            }

            Array.Copy(P.Home.Build(false), 0, Image, 1 * 512, 512);
            Array.Copy(P.Home.Build(true), 0, Image, 2 * 512, 512);

            // Index file bitmap (1 = used file number).
            for (int Block = 0; Block < P.IbmapBlocks; Block++)
            {
                byte[] Bm = new byte[512];
                for (uint FileNum = 1; FileNum <= (uint)P.MaxFiles; FileNum++)
                {
                    bool Used = FileNum <= 5;
                    if (!Used)
                    {
                        foreach (WNode N in P.UserNodes)
                            if (N.FileNum == FileNum) { Used = true; break; }
                    }
                    if (!Used)
                        continue;
                    long Bit = FileNum - 1;
                    long Byte = Bit / 8;
                    if ((Byte / 512) == Block)
                        Bm[(int)(Byte % 512)] |= (byte)(1 << (int)(Bit & 7));
                }
                Array.Copy(Bm, 0, Image, (4 + Block) * 512, 512);
            }

            // File headers.
            var HeaderBlocks = new Dictionary<uint, byte[]>();
            byte[] IndexHeader = BuildHeader("INDEXF.SYS", WKind.File, 1,
                P.RootUser, P.RootGroup, P.RootMode, P.RootCreated, P.RootModified,
                1, 1, 0, (uint)P.IndexBlocks, P.IndexBlocks * 512, 4, 4);
            HeaderBlocks[1] = IndexHeader;
            HeaderBlocks[2] = BuildHeader("BITMAP.SYS", WKind.File, 1,
                P.RootUser, P.RootGroup, P.RootMode, P.RootCreated, P.RootModified,
                2, 2, P.File2Start, P.File2Blocks, File2.Length, 4, 4);
            HeaderBlocks[3] = BuildHeader("BADBLK.SYS", WKind.File, 1,
                P.RootUser, P.RootGroup, P.RootMode, P.RootCreated, P.RootModified,
                3, 3, 0, 0, 0, 4, 4);
            HeaderBlocks[4] = BuildHeader("000000.DIR", WKind.Directory, 1,
                P.RootUser, P.RootGroup, P.RootMode, P.RootCreated, P.RootModified,
                4, 4, P.Root.StartLbn, P.Root.BlockCount,
                P.Root.DirData.Length, 0, 0);
            HeaderBlocks[5] = BuildHeader("CORIMG.SYS", WKind.File, 1,
                P.RootUser, P.RootGroup, P.RootMode, P.RootCreated, P.RootModified,
                5, 5, 0, 0, 0, 4, 4);
            foreach (WNode N in P.UserNodes)
            {
                uint Bytes = N.IsDir ? (uint)N.DirData.Length : (uint)N.Content.Length;
                HeaderBlocks[N.FileNum] = BuildHeader(N.RecordName, N.Kind, N.LinkCount,
                    N.User, N.Group, N.Mode, N.Created, N.Modified,
                    N.FileNum, N.Seq, N.StartLbn, N.BlockCount, Bytes,
                    N.ParentFileNum, N.ParentSeq);
            }
            foreach (var Pair in HeaderBlocks)
            {
                uint FileNum = Pair.Key;
                long Lbn = (long)P.HeaderStart + FileNum - 1;
                Array.Copy(Pair.Value, 0, Image, Lbn * 512, 512);
            }
            Array.Copy(IndexHeader, 0, Image, 3 * 512, 512);

            // Data blocks.
            Array.Copy(File2, 0, Image, (long)P.File2Start * 512, File2.Length);
            Array.Copy(P.Root.DirData, 0, Image, (long)P.Root.StartLbn * 512,
                P.Root.DirData.Length);
            foreach (WNode N in P.UserNodes)
            {
                byte[] Bytes = N.IsDir ? N.DirData : N.Content;
                if (Bytes.Length > 0)
                    Array.Copy(Bytes, 0, Image, (long)N.StartLbn * 512, Bytes.Length);
            }
            return Image;
        }

        private static byte[] EncodeHeaderName(string RecordName, bool IsDirectory,
            out byte Control, out int Length)
        {
            byte[] NameBytes = Ods5Format.EncodeName(RecordName, IsDirectory, out Control);
            byte[] Suffix = (Control == Ods5Format.Fi5Ucs2) ?
                Ods5Format.Ucs2Bytes(";1") : Encoding.ASCII.GetBytes(";1");
            byte[] Full = new byte[NameBytes.Length + Suffix.Length];
            Array.Copy(NameBytes, 0, Full, 0, NameBytes.Length);
            Array.Copy(Suffix, 0, Full, NameBytes.Length, Suffix.Length);
            if (Full.Length > Ods5Format.Fi5NameCapacity)
                throw new InvalidOperationException("ODS-5 file header name overflow");
            Length = Full.Length;
            return Full;
        }

        private static byte[] BuildHeader(string RecordName, WKind Kind, ushort LinkCount,
            uint User, uint Group, uint Mode, DateTime Created, DateTime Modified,
            uint FileNum, ushort Seq, uint StartLbn, uint Blocks, long ByteSize,
            uint ParentFileNum, ushort ParentSeq)
        {
            byte[] B = new byte[512];
            bool IsDir = Kind == WKind.Directory;
            bool IsSymlink = Kind == WKind.SymLink;
            bool IsReserved = (FileNum >= 1) && (FileNum <= 5);
            var Fid = new Ods2Fid
            {
                Num = (ushort)(FileNum & 0xFFFF),
                Seq = Seq,
                Rvn = 0,
                Nmx = (byte)(FileNum >> 16)
            };
            var Back = new Ods2Fid
            {
                Num = (ushort)(ParentFileNum & 0xFFFF),
                Seq = ParentSeq,
                Rvn = 0,
                Nmx = (byte)(ParentFileNum >> 16)
            };
            int IdOffset = Ods5Format.DefaultIdOffset;
            int MpOffset = Ods5Format.DefaultMpOffset;
            byte[] NameFull = EncodeHeaderName(RecordName, IsDir,
                out byte Control, out int NameLen);
            int MapWords = (Blocks > 0) ? 4 : 0;
            int AcOffset = MpOffset + MapWords;
            int RsOffset = AcOffset;
            if (AcOffset > 255)
                throw new InvalidOperationException("ODS-5 header map overflow");

            B[0] = (byte)IdOffset;
            B[1] = (byte)MpOffset;
            B[2] = (byte)AcOffset;
            B[3] = (byte)RsOffset;
            Ods2Format.WriteU16(B, 4, 0);
            Ods2Format.WriteU16(B, 6, Ods5Format.StructureLevel);
            Fid.Write(B, 8);
            // ExtFid at 14 zero
            if (IsDir)
            {
                B[20] = Ods5Format.RecordTypeByte(2, 0);
                B[21] = 8; // NOSPAN
                Ods2Format.WriteU16(B, 22, 512);
                Ods2Format.WriteU16(B, 36, 512);
            }
            else if (IsSymlink)
            {
                B[20] = Ods5Format.RecordTypeByte(0, Ods5Format.FileOrgSpecial);
                B[21] = Ods5Format.SpecialSymlink;
            }
            else if (IsReserved)
            {
                B[20] = Ods5Format.RecordTypeByte(1, 0);
                Ods2Format.WriteU16(B, 22, 512);
                Ods2Format.WriteU16(B, 36, 512);
            }
            else
            {
                B[20] = 0; // undefined record format, sequential
                B[21] = 0;
            }
            uint Hi = Blocks;
            uint Ef;
            ushort Ff;
            if (ByteSize <= 0)
            {
                Hi = 0;
                Ef = 1;
                Ff = 0;
            }
            else
            {
                long Whole = (ByteSize + 511) / 512;
                Hi = (uint)Whole;
                if ((ByteSize % 512) == 0)
                {
                    Ef = (uint)(Whole + 1);
                    Ff = 0;
                }
                else
                {
                    Ef = (uint)Whole;
                    Ff = (ushort)(ByteSize % 512);
                }
            }
            Ods2Format.WriteSwapped32(B, 24, Hi);
            Ods2Format.WriteSwapped32(B, 28, Ef);
            Ods2Format.WriteU16(B, 32, Ff);
            Ods2Format.WriteU16(B, 50, 0);
            Ods2Format.WriteU32(B, 52, (IsDir ? Ods2Format.FchDirectory : 0u) | Ods2Format.FchContig);
            B[58] = (byte)MapWords;
            B[59] = 0;
            Ods2Format.WriteU16(B, 60, (ushort)User);
            Ods2Format.WriteU16(B, 62, (ushort)Group);
            Ods2Format.WriteU16(B, 64, (ushort)Ods2Format.EncodeProtection(Mode));
            Back.Write(B, 66);
            B[72] = 0;
            B[73] = 0;
            Ods2Format.WriteU16(B, 74, LinkCount == 0 ? (ushort)1 : LinkCount);
            Ods2Format.WriteU32(B, 76, (Blocks > 0) ? (Blocks + 1) : 0u);
            if (Blocks > 0)
            {
                uint Count = Blocks - 1;
                int W = MpOffset * 2;
                Ods2Format.WriteU16(B, W + 0, (ushort)(0xC000 | ((Count >> 16) & 0x3FFF)));
                Ods2Format.WriteU16(B, W + 2, (ushort)(Count & 0xFFFF));
                Ods2Format.WriteU16(B, W + 4, (ushort)(StartLbn & 0xFFFF));
                Ods2Format.WriteU16(B, W + 6, (ushort)(StartLbn >> 16));
            }

            // FI5 ident at word 40 (byte 80).
            int Ident = IdOffset * 2;
            B[Ident + 0] = Control;
            B[Ident + 1] = (byte)NameLen;
            Ods2Format.WriteU16(B, Ident + 2, 0); // revision
            DateTime CreatedUtc = (Created > DateTime.UnixEpoch) ? Created : Modified;
            ulong CDate = Ods2Format.ToVmsTime(CreatedUtc);
            ulong MDate = Ods2Format.ToVmsTime(Modified);
            Ods2Format.WriteU64(B, Ident + 4, CDate);
            Ods2Format.WriteU64(B, Ident + 12, MDate);
            Ods2Format.WriteU64(B, Ident + 20, 0);
            Ods2Format.WriteU64(B, Ident + 28, 0);
            Ods2Format.WriteU64(B, Ident + 36, MDate);
            Ods2Format.WriteU64(B, Ident + 44, MDate);
            Ods2Format.WriteU64(B, Ident + 52, 0);
            Ods2Format.WriteU64(B, Ident + 60, 0);
            Ods2Format.WriteU64(B, Ident + 68, 0);
            int NameOff = Ident + Ods5Format.Fi5NameOffset;
            if (Control == Ods5Format.Fi5Ucs2)
            {
                for (int I = 0; I < Ods5Format.Fi5NameCapacity; I += 2)
                {
                    B[NameOff + I] = 0x20;
                    B[NameOff + I + 1] = 0x00;
                }
            }
            else
            {
                for (int I = 0; I < Ods5Format.Fi5NameCapacity; I++)
                    B[NameOff + I] = 0x20;
            }
            Array.Copy(NameFull, 0, B, NameOff, NameFull.Length);
            Ods2Format.UpdateChecksum(B);
            return B;
        }
    }
}
