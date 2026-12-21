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
    /// Builds a fresh RSX-11M Files-11 ODS-1 volume: 512-byte blocks,
    /// home block at LBN 1, index bitmap, index file headers, a modelled
    /// storage bitmap file, RADIX-50 packed directories and 4-byte
    /// retrieval pointers.
    /// </summary>
    public sealed class Ods1Writer : Writer
    {
        private const int MaxDepth = 64;
        private const int MaxFileBlocks = 102 * 256;

        private sealed class WNode
        {
            public string Name = "";
            public string BaseName = "";
            public string TypeName = "";
            public bool IsDir;
            public bool IsRoot;
            public ushort FileNum;
            public ushort Seq = 1;
            public uint User;
            public uint Group;
            public DateTime Created;
            public DateTime Modified;
            public byte[] Content = Array.Empty<byte>();
            public byte[] DirData;
            public readonly List<WNode> Children = new List<WNode>();
            public uint StartLbn;
            public uint BlockCount;
        }

        private sealed class Plan
        {
            public int TotalBlocks;
            public int MaxFiles;
            public int IbmapBlocks;
            public int HeaderStart;
            public int HeaderEnd;
            public int HighestFileNum;
            public WNode Root;
            public readonly List<WNode> UserNodes = new List<WNode>();
            public uint File2Start;
            public uint File2Blocks;
            public long UsedEnd;
            public Ods1Home Home;
            public string Label = "NYAVMS";
            public uint RootUser;
            public uint RootGroup;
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

        private static bool TryRecordName(string Name, bool IsDir,
            out string Base, out string Type, out string Display)
        {
            Base = Type = Display = "";
            if (IsDir)
            {
                if (!Ods1Format.TryNormalizeDirName(Name, out Base))
                    return false;
                Type = "DIR";
                Display = Base;
                return true;
            }
            if (!Ods1Format.TrySplitFileName(Name, out Base, out Type))
                return false;
            Display = (Type.Length == 0) ? Base : Base + "." + Type;
            return true;
        }

        private static bool IsReservedRootName(string Base, string Type)
        {
            string Key = Base + (Type.Length > 0 ? "." + Type : "");
            return (Key == "INDEXF.SYS") || (Key == "BITMAP.SYS") ||
                (Key == "BADBLK.SYS") || (Key == "000000.DIR") ||
                (Key == "CORIMG.SYS");
        }

        private static bool TryPlan(LinuxFilesystem Fs, out Plan P)
        {
            P = null;
            if ((Fs == null) || (Fs.Fs?.Root == null))
                return false;
            string Label = Fs.GetFilesystemOption("ods1", "name", "NYAVMS") ?? "NYAVMS";
            if ((Label.Length < 1) || (Label.Length > 12) ||
                (Label.IndexOf('\0') >= 0))
                return false;
            foreach (char C in Label)
                if ((C < 0x20) || (C > 0x7E))
                    return false;
            if (!TryParseLong(Fs.GetFilesystemOption("ods1", "blocks", "0"),
                    out long OptBlocks) || (OptBlocks < 0) || (OptBlocks > 65535))
                return false;
            if (!TryParseLong(Fs.GetFilesystemOption("ods1", "maxfiles", "0"),
                    out long OptMaxFiles) || (OptMaxFiles < 0) ||
                (OptMaxFiles > 65535))
                return false;
            if ((Fs.Fs.Root.User > 255) || (Fs.Fs.Root.Group > 255))
                return false;

            var Root = new WNode
            {
                Name = "", BaseName = "000000", TypeName = "DIR",
                IsDir = true, IsRoot = true, FileNum = 4, Seq = 4,
                User = Fs.Fs.Root.User, Group = Fs.Fs.Root.Group,
                Created = (Fs.Fs.Root.Created > DateTime.UnixEpoch) ?
                    Fs.Fs.Root.Created : Fs.Fs.Root.Modified,
                Modified = Fs.Fs.Root.Modified
            };
            var Plan0 = new Plan
            {
                Root = Root, Label = Label,
                RootUser = Fs.Fs.Root.User, RootGroup = Fs.Fs.Root.Group,
                RootCreated = Root.Created, RootModified = Root.Modified
            };
            int NextFile = 6;
            if (!TryBuildChildren(Fs.Fs.Root, Root, 0, Plan0, ref NextFile))
                return false;
            if ((NextFile - 1) > 65535)
                return false;
            long Needed = NextFile - 1;
            long MaxFiles = (OptMaxFiles > 0) ? OptMaxFiles :
                Math.Max(32L, ((Needed + 15) / 16) * 16);
            if ((MaxFiles < Needed) || (MaxFiles < 6) || (MaxFiles > 65535))
                return false;
            Plan0.MaxFiles = (int)MaxFiles;
            Plan0.HighestFileNum = (int)Needed;
            Plan0.IbmapBlocks = (int)((MaxFiles + 4095) / 4096);
            Plan0.HeaderStart = 2 + Plan0.IbmapBlocks;
            long HeaderEnd = (long)Plan0.HeaderStart + MaxFiles;
            if ((HeaderEnd > MaxFileBlocks) || (HeaderEnd > 0x7FFFFFFF))
                return false;
            Plan0.HeaderEnd = (int)HeaderEnd;

            if (!TryBuildDirectoryData(Plan0.Root))
                return false;

            long? Explicit = null;
            if (Fs.FsSize > 0)
            {
                if ((Fs.FsSize % 512) != 0)
                    return false;
                long B = Fs.FsSize / 512;
                if (B > 65535)
                    return false;
                if ((OptBlocks > 0) && (OptBlocks != B))
                    return false;
                Explicit = B;
            }
            else if (OptBlocks > 0)
            {
                Explicit = OptBlocks;
            }

            long Total;
            long UsedEnd;
            if (Explicit.HasValue)
            {
                Total = Explicit.Value;
                if ((Total < 16) || (Total > 65535) ||
                    !TryComputeLayout(Plan0, Total, out UsedEnd) ||
                    (UsedEnd > Total))
                    return false;
                Plan0.UsedEnd = UsedEnd;
            }
            else
            {
                long Estimate = (long)Plan0.HeaderEnd + 2 +
                    Plan0.Root.BlockCount;
                foreach (WNode N in Plan0.UserNodes)
                    Estimate += N.IsDir ?
                        Math.Max(1, (N.DirData.Length + 511) / 512) :
                        ((N.Content.Length + 511) / 512);
                Total = Math.Max(256L, Estimate + 16);
                if (Total > 65535)
                    return false;
                for (int Iter = 0; Iter < 32; Iter++)
                {
                    long Used;
                    if (!TryComputeLayout(Plan0, Total, out Used))
                        return false;
                    long NewTotal = Math.Max(256L,
                        Used + Math.Max(16L, Used / 16L));
                    if (NewTotal > 65535)
                        return false;
                    if (NewTotal == Total)
                    {
                        UsedEnd = Used;
                        break;
                    }
                    Total = NewTotal;
                    UsedEnd = Used;
                }
                if (!TryComputeLayout(Plan0, Total, out UsedEnd) ||
                    (UsedEnd > Total))
                    return false;
                Plan0.UsedEnd = UsedEnd;
            }
            Plan0.TotalBlocks = (int)Total;

            var Home = new Ods1Home
            {
                Ibsz = (ushort)Plan0.IbmapBlocks,
                Iblb = 2,
                Fmax = (ushort)Plan0.MaxFiles,
                Sbcl = 1,
                Dvty = 0,
                Vlev = Ods1Format.StructureLevel,
                VolumeName = Label,
                Vown = (ushort)(((Plan0.RootUser & 0xFF) << 8) |
                    (Plan0.RootGroup & 0xFF)),
                Vpro = 0,
                Vcha = 0,
                Fpro = Ods1Format.DefaultProtection,
                IndName = Label,
                Format = Ods1Format.FormatName
            };
            Home.IndOwner = Ods1Format.FormatUic(Home.Vown);
            byte[] Date = new byte[14];
            Ods1Format.TryWriteDateTime(Date, 0, 7, Plan0.RootCreated);
            Home.DateText = Encoding.ASCII.GetString(Date, 0, 13);
            Plan0.Home = Home;
            P = Plan0;
            return true;
        }

        private static bool TryBuildChildren(Dir Source, WNode Parent, int Depth,
            Plan P, ref int NextFile)
        {
            if (Depth > MaxDepth)
                return false;
            var Keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var Names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var Item in Source.Items)
            {
                if (Item == null)
                    return false;
                if ((Item.User > 255) || (Item.Group > 255))
                    return false;
                bool IsDir = Item.ItemType == FilesystemItemType.Directory;
                if (!IsDir && (Item.ItemType != FilesystemItemType.File))
                    return false;
                if (!TryRecordName(Item.ShortFilename ?? "", IsDir,
                        out string Base, out string Type, out string Display))
                    return false;
                if (Parent.IsRoot && IsReservedRootName(Base, Type))
                    return false;
                if (!Keys.Add(Base + "." + Type) || !Names.Add(Display))
                    return false;
                if (NextFile > 65535)
                    return false;
                ushort FileNum = (ushort)NextFile++;
                var Node = new WNode
                {
                    Name = Item.ShortFilename,
                    BaseName = Base, TypeName = Type, IsDir = IsDir,
                    FileNum = FileNum, Seq = 1,
                    User = Item.User, Group = Item.Group,
                    Created = (Item.Created > DateTime.UnixEpoch) ?
                        Item.Created : Item.Modified,
                    Modified = Item.Modified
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
            if (Dir.Children.Count == 0)
                Dir.DirData = new byte[512];
            else
                Dir.DirData = PackDirectory(Dir);
            foreach (WNode C in Dir.Children)
                if (C.IsDir && !TryBuildDirectoryData(C))
                    return false;
            return true;
        }

        private static byte[] PackDirectory(WNode Dir)
        {
            var Entries = new List<(string Base, string Type, ushort Ver,
                ushort Num, ushort Seq)>();
            if (Dir.IsRoot)
            {
                Entries.Add(("INDEXF", "SYS", 1, 1, 1));
                Entries.Add(("BITMAP", "SYS", 1, 2, 2));
                Entries.Add(("BADBLK", "SYS", 1, 3, 3));
                Entries.Add(("000000", "DIR", 1, 4, 4));
                Entries.Add(("CORIMG", "SYS", 1, 5, 5));
            }
            foreach (WNode C in Dir.Children)
                Entries.Add((C.BaseName, C.TypeName, 1, C.FileNum, C.Seq));
            Entries.Sort((A, B) =>
            {
                int Cmp = String.CompareOrdinal(A.Base, B.Base);
                if (Cmp != 0) return Cmp;
                return String.CompareOrdinal(A.Type, B.Type);
            });
            int Blocks = Math.Max(1, (Entries.Count + 31) / 32);
            byte[] Result = new byte[Blocks * 512];
            for (int I = 0; I < Entries.Count; I++)
            {
                int Off = (I / 32) * 512 + (I % 32) * 16;
                var E = new Ods1DirEntry
                {
                    FileNum = Entries[I].Num, Seq = Entries[I].Seq,
                    Rvn = 0, Name = Entries[I].Base,
                    Type = Entries[I].Type, Version = Entries[I].Ver
                };
                E.Write(Result, Off);
            }
            return Result;
        }

        private static bool TryComputeLayout(Plan P, long TotalBlocks,
            out long UsedEnd)
        {
            UsedEnd = 0;
            if ((TotalBlocks < 16) || (TotalBlocks > 65535))
                return false;
            long BmBlocks = (TotalBlocks + 4095) / 4096;
            long Next = P.HeaderEnd;
            P.File2Start = (uint)Next;
            P.File2Blocks = (uint)(1 + BmBlocks);
            Next += 1 + BmBlocks;
            P.Root.StartLbn = (uint)Next;
            P.Root.BlockCount = (uint)Math.Max(1, P.Root.DirData.Length / 512);
            Next += P.Root.BlockCount;
            if (Next >= 0x7FFFFFFF)
                return false;
            foreach (WNode N in P.UserNodes)
            {
                N.StartLbn = (uint)Next;
                N.BlockCount = N.IsDir ?
                    (uint)Math.Max(1, N.DirData.Length / 512) :
                    (uint)((N.Content.Length + 511) / 512);
                if (N.BlockCount > MaxFileBlocks)
                    return false;
                Next += N.BlockCount;
                if (Next >= 0x7FFFFFFF)
                    return false;
            }
            UsedEnd = Next;
            return true;
        }

        public override void WriteFs(LinuxFilesystem Fs)
        {
            if (!TryPlan(Fs, out Plan P))
                throw new InvalidOperationException(
                    "ODS-1 cannot store this filesystem (files/directories only, " +
                    "RADIX-50 names, 8-bit UIC group/member, label <=12 ASCII " +
                    "characters and a volume large enough for all files)");
            FsData = Render(P);
        }

        private static void AddExtents(Ods1FileHeader H, uint StartLbn, uint Blocks)
        {
            uint Cur = StartLbn;
            uint Left = Blocks;
            while (Left > 0)
            {
                uint Take = Math.Min(Left, 256u);
                H.Extents.Add(new Ods1Extent { StartLbn = Cur, BlockCount = Take });
                Cur += Take;
                Left -= Take;
            }
        }

        private static byte[] BuildHeader(WNode N, string OverrideBase = null,
            string OverrideType = null, ushort? OverrideSeq = null)
        {
            bool IsDir = N.IsDir;
            var H = new Ods1FileHeader
            {
                FileNum = N.FileNum,
                Seq = OverrideSeq ?? N.Seq,
                Flev = Ods1Format.StructureLevel,
                OwnerUic = (ushort)(((N.User & 0xFF) << 8) | (N.Group & 0xFF)),
                Protection = Ods1Format.DefaultProtection,
                Ucha = (byte)(IsDir ? 0x80 : 0),
                Scha = 0,
                Name = OverrideBase ?? N.BaseName,
                Type = OverrideType ?? N.TypeName,
                Version = 1,
                Revision = 0,
                Created = N.Created,
                Modified = N.Modified
            };
            if (IsDir)
            {
                H.RecordType = 1;
                H.RecordAttrib = 0;
                H.RecordSize = 16;
                H.EndBlock = (ushort)N.BlockCount;
                H.HiBlock = (ushort)N.BlockCount;
                H.FirstFree = 0;
            }
            else
            {
                H.RecordType = 0;
                H.RecordAttrib = 0;
                H.RecordSize = 0;
                long Size = N.Content.LongLength;
                if (Size > 0)
                {
                    uint Blocks = (uint)((Size + 511) / 512);
                    H.EndBlock = (ushort)Blocks;
                    H.HiBlock = (ushort)Blocks;
                    H.FirstFree = (ushort)((Size % 512) == 0 ? 0 : (Size % 512));
                }
                else
                {
                    H.EndBlock = 0;
                    H.HiBlock = 0;
                    H.FirstFree = 0;
                }
            }
            if (N.BlockCount > 0)
                AddExtents(H, N.StartLbn, N.BlockCount);
            return H.Build();
        }

        private static byte[] Render(Plan P)
        {
            int Total = P.TotalBlocks;
            byte[] Image = new byte[Total * 512];
            int BmBlocks = (int)P.File2Blocks - 1;

            // Home block at LBN 1.
            Array.Copy(P.Home.Build(), 0, Image, 512, 512);

            // Index file bitmap at LBN 2 (1 = file number used, LSB first).
            for (int Num = 1; Num <= P.HighestFileNum; Num++)
            {
                long Bit = Num - 1;
                long Byte = Bit / 8;
                int Block = (int)(Byte / 512);
                if (Block < P.IbmapBlocks)
                    Image[(2 + Block) * 512 + (int)(Byte % 512)] |=
                        (byte)(1 << (int)(Bit & 7));
            }

            // Storage bitmap file: one modelled SCB block + bitmap blocks.
            byte[] Scb = new byte[512];
            Scb[2] = 0;
            Scb[3] = (byte)BmBlocks;
            for (int I = 0; I < 3; I++)
            {
                Scb[4 + I * 4] = 0;
                Scb[5 + I * 4] = 0x10;
                Scb[6 + I * 4] = 0;
                Scb[7 + I * 4] = 0;
            }
            Scb[18] = (byte)(Total & 0xFF);
            Scb[19] = (byte)((Total >> 8) & 0xFF);
            Array.Copy(Scb, 0, Image, (long)P.File2Start * 512, 512);
            byte[] Bm = new byte[BmBlocks * 512];
            for (long Lbn = P.UsedEnd; Lbn < Total; Lbn++)
            {
                long Byte = Lbn / 8;
                if (Byte < Bm.Length)
                    Bm[Byte] |= (byte)(1 << (int)(Lbn & 7));
            }
            Array.Copy(Bm, 0, Image, ((long)P.File2Start + 1) * 512, Bm.Length);

            // Index file header (#1) maps the whole index area 0..HeaderEnd-1.
            var IndexH = new Ods1FileHeader
            {
                FileNum = 1, Seq = 1, Name = "INDEXF", Type = "SYS",
                Version = 1, OwnerUic = (ushort)(((P.RootUser & 0xFF) << 8) | (P.RootGroup & 0xFF)),
                Protection = Ods1Format.DefaultProtection,
                Created = P.RootCreated, Modified = P.RootModified
            };
            AddExtents(IndexH, 0, (uint)P.HeaderEnd);
            CopyHeader(Image, P, 1, IndexH.Build());

            var BitmapH = new Ods1FileHeader
            {
                FileNum = 2, Seq = 2, Name = "BITMAP", Type = "SYS",
                Version = 1, OwnerUic = (ushort)(((P.RootUser & 0xFF) << 8) | (P.RootGroup & 0xFF)),
                Protection = Ods1Format.DefaultProtection,
                Created = P.RootCreated, Modified = P.RootModified
            };
            BitmapH.Extents.Add(new Ods1Extent
            {
                StartLbn = P.File2Start, BlockCount = 1
            });
            if (BmBlocks > 0)
                AddExtents(BitmapH, P.File2Start + 1, (uint)BmBlocks);
            CopyHeader(Image, P, 2, BitmapH.Build());

            var BadH = new Ods1FileHeader
            {
                FileNum = 3, Seq = 3, Name = "BADBLK", Type = "SYS",
                Version = 1, OwnerUic = (ushort)(((P.RootUser & 0xFF) << 8) | (P.RootGroup & 0xFF)),
                Protection = Ods1Format.DefaultProtection,
                Created = P.RootCreated, Modified = P.RootModified
            };
            CopyHeader(Image, P, 3, BadH.Build());

            byte[] RootHeader = BuildHeader(P.Root, "000000", "DIR", 4);
            CopyHeader(Image, P, 4, RootHeader);

            var CorH = new Ods1FileHeader
            {
                FileNum = 5, Seq = 5, Name = "CORIMG", Type = "SYS",
                Version = 1, Ucha = 0x80,
                OwnerUic = (ushort)(((P.RootUser & 0xFF) << 8) | (P.RootGroup & 0xFF)),
                Protection = Ods1Format.DefaultProtection,
                Created = P.RootCreated, Modified = P.RootModified
            };
            CopyHeader(Image, P, 5, CorH.Build());

            foreach (WNode N in P.UserNodes)
            {
                byte[] Header = BuildHeader(N);
                CopyHeader(Image, P, N.FileNum, Header);
            }

            // Data blocks.
            if (P.Root.DirData != null && P.Root.DirData.Length > 0)
                Array.Copy(P.Root.DirData, 0, Image, (long)P.Root.StartLbn * 512,
                    P.Root.DirData.Length);
            foreach (WNode N in P.UserNodes)
            {
                byte[] Bytes = N.IsDir ? N.DirData : N.Content;
                if ((Bytes != null) && (Bytes.Length > 0))
                    Array.Copy(Bytes, 0, Image, (long)N.StartLbn * 512,
                        Bytes.Length);
            }
            return Image;
        }

        private static void CopyHeader(byte[] Image, Plan P, uint FileNum,
            byte[] Header)
        {
            if ((FileNum == 0) || (FileNum > (uint)P.MaxFiles))
                throw new InvalidOperationException("ODS-1 file number out of range");
            long Lbn = (long)P.HeaderStart + FileNum - 1;
            Array.Copy(Header, 0, Image, Lbn * 512, 512);
        }
    }
}
