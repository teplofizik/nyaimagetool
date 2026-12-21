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
    /// Builds a fresh Files-11 ODS-2 (OpenVMS) volume: 512-byte blocks,
    /// canonical index file layout (boot, primary/backup home blocks, backup
    /// index header, index bitmap, maxFiles file headers starting at file #1),
    /// a storage bitmap file, an MFD listing the reserved files and user tree,
    /// packed variable-length directory records and format-3 retrieval
    /// pointers for contiguous file extents.
    /// </summary>
    public sealed class Ods2Writer : Writer
    {
        private const int MaxDepth = 64;

        private sealed class WNode
        {
            public string Name = "";
            public string RecordName = "";
            public string UpperKey = "";
            public bool IsDir;
            public uint FileNum;
            public ushort Seq;
            public uint User;
            public uint Group;
            public uint Mode;
            public DateTime Created;
            public DateTime Modified;
            public byte[] Content = Array.Empty<byte>();
            public byte[] DirData;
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
            public uint File2Start;
            public uint File2Blocks;
            public long UsedEnd;
            public Ods2Home Home;
            public string Label = "NYAVMS";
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

        private static bool IsAllowedNameChar(char C) =>
            ((C >= 'A') && (C <= 'Z')) || ((C >= 'a') && (C <= 'z')) ||
            ((C >= '0') && (C <= '9')) || (C == '$') || (C == '_') || (C == '-');

        private static bool TryRecordName(string Name, bool IsDir,
            out string RecordName, out string UpperKey)
        {
            RecordName = null;
            UpperKey = null;
            if (String.IsNullOrEmpty(Name))
                return false;
            if (IsDir)
            {
                if (Name.IndexOf('.') >= 0)
                    return false;
                if ((Name.Length < 1) || (Name.Length > 39))
                    return false;
                foreach (char C in Name)
                    if (!IsAllowedNameChar(C))
                        return false;
                RecordName = Name + ".DIR";
            }
            else
            {
                int Dot = Name.IndexOf('.');
                if ((Dot >= 0) && (Name.IndexOf('.', Dot + 1) >= 0))
                    return false;
                string Base = (Dot < 0) ? Name : Name.Substring(0, Dot);
                string Type = (Dot < 0) ? "" : Name.Substring(Dot + 1);
                if ((Base.Length < 1) || (Base.Length > 39) ||
                    (Type.Length > 39))
                    return false;
                foreach (char C in Base)
                    if (!IsAllowedNameChar(C))
                        return false;
                foreach (char C in Type)
                    if (!IsAllowedNameChar(C))
                        return false;
                RecordName = Base + "." + Type;
            }
            if (RecordName.Length > 80)
                return false;
            UpperKey = RecordName.ToUpperInvariant();
            return true;
        }

        private static bool TryPlan(LinuxFilesystem Fs, out Plan Plan)
        {
            Plan = null;
            if ((Fs == null) || (Fs.Fs?.Root == null))
                return false;
            string Label = Fs.GetFilesystemOption("ods2", "name", "NYAVMS") ?? "NYAVMS";
            if ((Label.Length > 12) || (Label.IndexOf('\0') >= 0))
                return false;
            foreach (char C in Label)
                if ((C < 0x20) || (C > 0x7E))
                    return false;

            if (!TryParseLong(Fs.GetFilesystemOption("ods2", "blocks", "0"),
                    out long OptBlocks) || (OptBlocks < 0))
                return false;
            if (!TryParseLong(Fs.GetFilesystemOption("ods2", "maxfiles", "0"),
                    out long OptMaxFiles) || (OptMaxFiles < 0) || (OptMaxFiles > 0xFFFFFF))
                return false;

            if ((Fs.Fs.Root.User > 0xFFFF) || (Fs.Fs.Root.Group > 0xFFFF))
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
                UpperKey = "000000.DIR",
                IsDir = true,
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
            long Needed = NextFile - 1; // highest assigned file number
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
            P.Home = new Ods2Home
            {
                HomeLbn = 1,
                AltHomeLbn = 2,
                AltIdxLbn = 3,
                StructureLevel = Ods2Format.StructureLevel,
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
                VolChar = 0,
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
                bool IsDir = Item.ItemType == FilesystemItemType.Directory;
                if (!IsDir && (Item.ItemType != FilesystemItemType.File))
                    return false;
                if (!TryRecordName(Item.ShortFilename ?? "", IsDir,
                        out string RecordName, out string UpperKey))
                    return false;
                if ((Parent.IsRoot) &&
                    ((UpperKey == "INDEXF.SYS") || (UpperKey == "BITMAP.SYS") ||
                     (UpperKey == "BADBLK.SYS") || (UpperKey == "000000.DIR") ||
                     (UpperKey == "CORIMG.SYS")))
                    return false;
                if (!Names.Add(UpperKey))
                    return false;
                uint FileNum = NextFile++;
                var Node = new WNode
                {
                    Name = Item.ShortFilename,
                    RecordName = RecordName,
                    UpperKey = UpperKey,
                    IsDir = IsDir,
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
                if (IsDir)
                {
                    if (!(Item is Dir D) ||
                        !TryBuildChildren(D, Node, Depth + 1, P, ref NextFile))
                        return false;
                }
                else
                {
                    if (!(Item is File F))
                        return false;
                    Node.Content = F.Content ?? Array.Empty<byte>();
                }
                Parent.Children.Add(Node);
                P.UserNodes.Add(Node);
            }
            return true;
        }

        private static bool TryBuildDirectoryData(WNode Dir)
        {
            var Entries = new List<(string Name, ushort Version, uint Num, ushort Seq)>();
            if (Dir.IsRoot)
            {
                Entries.Add(("INDEXF.SYS", 1, 1, 1));
                Entries.Add(("BITMAP.SYS", 1, 2, 2));
                Entries.Add(("BADBLK.SYS", 1, 3, 3));
                Entries.Add(("000000.DIR", 1, 4, 4));
                Entries.Add(("CORIMG.SYS", 1, 5, 5));
            }
            foreach (WNode C in Dir.Children)
                Entries.Add((C.RecordName, 1, C.FileNum, C.Seq));
            Entries.Sort((A, B) => String.Compare(A.Name.ToUpperInvariant(),
                B.Name.ToUpperInvariant(), StringComparison.Ordinal));
            Dir.DirData = PackDirectory(Entries);
            foreach (WNode C in Dir.Children)
                if (C.IsDir && !TryBuildDirectoryData(C))
                    return false;
            return true;
        }

        private static byte[] PackDirectory(
            List<(string Name, ushort Version, uint Num, ushort Seq)> Entries)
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
                byte[] Name = Encoding.ASCII.GetBytes(E.Name);
                int Padded = (Name.Length + 1) & ~1;
                int RecordSize = 6 + Padded + 8;
                if (Off + RecordSize > 512)
                    Flush();
                Ods2Format.WriteU16(Current, Off, (ushort)(RecordSize - 2));
                Ods2Format.WriteU16(Current, Off + 2, 0);
                Current[Off + 4] = 0; // flags: DIR$C_FID type 0
                Current[Off + 5] = (byte)Name.Length;
                Array.Copy(Name, 0, Current, Off + 6, Name.Length);
                int P = Off + 6 + Padded;
                Ods2Format.WriteU16(Current, P, E.Version);
                Ods2Format.WriteU16(Current, P + 2, (ushort)(E.Num & 0xFFFF));
                Ods2Format.WriteU16(Current, P + 4, E.Seq);
                Current[P + 6] = 0; // rvn
                Current[P + 7] = (byte)(E.Num >> 16); // nmx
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
                    "ODS-2 cannot store this filesystem (files/directories only, " +
                    "ASCII ODS-2 names, 16-bit owner UICs, label <=12 chars and a " +
                    "volume large enough for all files and headers)");
            FsData = Render(P);
        }

        private static byte[] Render(Plan P)
        {
            int Total = P.TotalBlocks;
            byte[] Image = new byte[Total * 512];

            // Build storage bitmap file (#2): SCB + free bitmap (1=free).
            int BmBlocks = (int)P.File2Blocks;
            byte[] File2 = new byte[BmBlocks * 512];
            Ods2Format.WriteU16(File2, 0, Ods2Format.StructureLevel);
            Ods2Format.WriteU16(File2, 2, 1); // cluster factor
            Ods2Format.WriteU32(File2, 4, (uint)Total);
            Ods2Format.WriteU32(File2, 8, 1);
            Ods2Format.WriteU32(File2, 12, 1);
            Ods2Format.WriteU32(File2, 16, 1);
            Ods2Format.WriteU32(File2, 20, 1);
            Ods2Format.WriteU64(File2, 46, Ods2Format.ToVmsTime(P.RootModified));
            for (int I = 50; I < 63; I++)
                File2[I] = (byte)' ';
            Ods2Format.UpdateChecksum(File2);
            int BmBytes = (int)(BmBlocks - 1) * 512;
            for (long Lbn = P.UsedEnd; Lbn < Total; Lbn++)
            {
                int Byte = 512 + (int)(Lbn / 8);
                if (Byte < File2.Length)
                    File2[Byte] |= (byte)(1 << (int)(Lbn & 7));
            }

            // Boot block 0 (zeros), home blocks and backup index header.
            Array.Copy(P.Home.Build(false), 0, Image, 1 * 512, 512);
            Array.Copy(P.Home.Build(true), 0, Image, 2 * 512, 512);

            // Index file bitmap (1 = file number in use), starting at LBN 4.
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
            byte[] IndexHeader = BuildHeader("INDEXF.SYS", false, P.RootUser,
                P.RootGroup, P.RootMode, P.RootCreated, P.RootModified,
                1, 1, 0, (uint)P.IndexBlocks, P.IndexBlocks * 512, 4, 4);
            HeaderBlocks[1] = IndexHeader;
            HeaderBlocks[2] = BuildHeader("BITMAP.SYS", false, P.RootUser,
                P.RootGroup, P.RootMode, P.RootCreated, P.RootModified,
                2, 2, P.File2Start, P.File2Blocks, File2.Length, 4, 4);
            HeaderBlocks[3] = BuildHeader("BADBLK.SYS", false, P.RootUser,
                P.RootGroup, P.RootMode, P.RootCreated, P.RootModified,
                3, 3, 0, 0, 0, 4, 4);
            HeaderBlocks[4] = BuildHeader("000000.DIR", true, P.RootUser,
                P.RootGroup, P.RootMode, P.RootCreated, P.RootModified,
                4, 4, P.Root.StartLbn, P.Root.BlockCount,
                P.Root.DirData.Length, 0, 0);
            HeaderBlocks[5] = BuildHeader("CORIMG.SYS", false, P.RootUser,
                P.RootGroup, P.RootMode, P.RootCreated, P.RootModified,
                5, 5, 0, 0, 0, 4, 4);
            foreach (WNode N in P.UserNodes)
            {
                uint Bytes = N.IsDir ? (uint)N.DirData.Length : (uint)N.Content.Length;
                HeaderBlocks[N.FileNum] = BuildHeader(N.RecordName, N.IsDir,
                    N.User, N.Group, N.Mode, N.Created, N.Modified,
                    N.FileNum, N.Seq, N.StartLbn, N.BlockCount, Bytes,
                    N.ParentFileNum, N.ParentSeq);
            }

            // Write headers into index file slots (header for file N at
            // LBN = HeaderStart + N - 1).
            foreach (var Pair in HeaderBlocks)
            {
                uint FileNum = Pair.Key;
                long Lbn = (long)P.HeaderStart + FileNum - 1;
                Array.Copy(Pair.Value, 0, Image, Lbn * 512, 512);
            }
            // Backup index file header at LBN 3.
            Array.Copy(IndexHeader, 0, Image, 3 * 512, 512);

            // Data blocks.
            Array.Copy(File2, 0, Image, (long)P.File2Start * 512, File2.Length);
            Array.Copy(P.Root.DirData, 0, Image, (long)P.Root.StartLbn * 512,
                P.Root.DirData.Length);
            foreach (WNode N in P.UserNodes)
            {
                byte[] Bytes = N.IsDir ? N.DirData : N.Content;
                if (Bytes.Length > 0)
                    Array.Copy(Bytes, 0, Image, (long)N.StartLbn * 512,
                        Bytes.Length);
            }
            return Image;
        }

        private static byte[] BuildHeader(string RecordName, bool IsDir,
            uint User, uint Group, uint Mode, DateTime Created, DateTime Modified,
            uint FileNum, ushort Seq, uint StartLbn, uint Blocks, long ByteSize,
            uint ParentFileNum, ushort ParentSeq)
        {
            var H = new Ods2FileHeader
            {
                SegNum = 0,
                StructureLevel = Ods2Format.StructureLevel,
                Fid = new Ods2Fid
                {
                    Num = (ushort)(FileNum & 0xFFFF),
                    Seq = Seq, Rvn = 0, Nmx = (byte)(FileNum >> 16)
                },
                ExtFid = new Ods2Fid(),
                BackLink = new Ods2Fid
                {
                    Num = (ushort)(ParentFileNum & 0xFFFF),
                    Seq = ParentSeq, Rvn = 0, Nmx = (byte)(ParentFileNum >> 16)
                },
                FileChar = (IsDir ? Ods2Format.FchDirectory : 0) | Ods2Format.FchContig,
                OwnerMember = (ushort)User,
                OwnerGroup = (ushort)Group,
                FileProt = (ushort)Ods2Format.EncodeProtection(Mode),
                IdentFileName = RecordName + ";1",
                Revision = 0,
                CreateDate = Ods2Format.ToVmsTime(
                    (Created > DateTime.UnixEpoch) ? Created : Modified),
                RevDate = Ods2Format.ToVmsTime(Modified),
                HighWater = (Blocks > 0) ? (uint)(Blocks + 1) : 0
            };
            if (IsDir)
            {
                H.RecordType = 2; // variable
                H.RecordAttrib = 8; // NOSPAN
                H.RecordSize = 512;
                H.MaxRecord = 512;
            }
            else if ((FileNum >= 1) && (FileNum <= 5))
            {
                H.RecordType = 1; // fixed 512
                H.RecordSize = 512;
                H.MaxRecord = 512;
            }
            else
            {
                // Undefined record format = binary stream: no record
                // delimiters, preserves arbitrary file bytes.
                H.RecordType = 0;
                H.RecordAttrib = 0;
            }
            H.HiBlock = Blocks;
            if (ByteSize <= 0)
            {
                H.EfBlock = 1;
                H.FirstFreeByte = 0;
                H.HiBlock = 0;
            }
            else
            {
                long Whole = (ByteSize + 511) / 512;
                H.HiBlock = (uint)Whole;
                if ((ByteSize % 512) == 0)
                {
                    H.EfBlock = (uint)(Whole + 1);
                    H.FirstFreeByte = 0;
                }
                else
                {
                    H.EfBlock = (uint)Whole;
                    H.FirstFreeByte = (ushort)(ByteSize % 512);
                }
            }
            if (Blocks > 0)
                H.Extents.Add(new Ods2Extent { StartLbn = StartLbn, BlockCount = Blocks });
            return H.Build();
        }
    }
}
