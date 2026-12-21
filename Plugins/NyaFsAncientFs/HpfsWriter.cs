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
    /// Builds a fresh OS/2 HPFS filesystem image (512-byte sectors, v2 layout):
    /// boot sector, superblock (sector 16), spareblock (sector 17), band
    /// allocation bitmaps, code page tables, directory band with 4-sector
    /// DNODEs, FNODEs, EAs (UID/GID/MODE/DEV/SYMLINK) and contiguous file data.
    /// </summary>
    public sealed class HpfsWriter : Writer
    {
        private const int SectorSize = HpfsFormat.SectorSize;
        private const int HotfixCount = 100;
        private const int SpareDirBlkCount = 20;
        private const int DirBandSectorLimit = 0x4000;
        private const int MinAutoSectors = 32768; // 16 MiB
        private const int BandSectorShift = 14;
        private const int BandSpan = 1 << BandSectorShift; // 16384 sectors = 8 MiB

        private enum NodeKind
        {
            File,
            Directory,
            SymLink,
            Char,
            Block,
            Fifo,
            Socket
        }

        private sealed class WNode
        {
            public string Name;
            public byte[] NameBytes = Array.Empty<byte>();
            public NodeKind Kind;
            public uint User;
            public uint Group;
            public uint Perm;
            public DateTime Created;
            public DateTime Modified;
            public byte[] Content = Array.Empty<byte>();
            public string Target = "";
            public uint Major;
            public uint Minor;
            public WNode Parent;
            public readonly List<WNode> Children = new List<WNode>();
            public readonly List<KeyValuePair<string, byte[]>> ExtraXattrs = new List<KeyValuePair<string, byte[]>>();
            public byte[] EaList = Array.Empty<byte>();
            public bool EaExternal;
            public uint FnodeLba;
            public uint EaSecno;
            public uint DataSecno;
            public uint DataSectors;
            public uint RootDnodeLba;
            public DirPlan RootPlan;
        }

        private sealed class DirKey
        {
            public WNode Child; // null for the synthetic ".." entry
            public byte[] NameBytes;
            public bool Special;

            public int LeafSize => Special ? 36 : ((HpfsFormat.DirentHeaderSize + NameBytes.Length + 3) & ~3);
            public int InternalSize => LeafSize + 4;
        }

        private sealed class DirPlan
        {
            public WNode Dir;
            public List<DirKey> Keys;
            public int Height;
            public int Start;
            public int Count;
            public DirPlan Parent;
            public readonly List<DirPlan> Children = new List<DirPlan>();
            public readonly List<int> SeparatorIndices = new List<int>();
            public uint Lba;
            public uint ParentLba;
            public bool IsLeaf => Height == 0;
        }

        private sealed class Layout
        {
            public int Sectors;
            public int Bands;
            public uint BitmapDirLba;
            public uint[] BandBmpLbas;
            public uint BadListLba;
            public uint HotfixMapLba;
            public uint HotfixSparesLba;
            public uint CpInfoLba;
            public uint CpDataLba;
            public uint UidTableLba;
            public uint DirBandMapLba;
            public uint DirBandStart;
            public int DirBandSectors;
            public uint[] SpareDirBlks;
            public bool[] Used;
        }

        private byte[] FsData;
        public override bool HasRawStreamData => FsData != null;
        public override byte[] RawStream => FsData;

        private WNode Root;
        private readonly List<WNode> AllNodes = new List<WNode>();
        private int TotalDirPlans;
        private string VolumeLabel = "NYAHPFS";

        private static uint TypeBits(NodeKind Kind)
        {
            switch (Kind)
            {
                case NodeKind.Directory: return HpfsFormat.TypeDirectory;
                case NodeKind.SymLink: return HpfsFormat.TypeSymLink;
                case NodeKind.Char: return HpfsFormat.TypeChar;
                case NodeKind.Block: return HpfsFormat.TypeBlock;
                case NodeKind.Fifo: return HpfsFormat.TypeFifo;
                case NodeKind.Socket: return HpfsFormat.TypeSocket;
                default: return HpfsFormat.TypeRegular;
            }
        }

        private static uint ToUnix(DateTime Time)
        {
            if (Time == DateTime.MinValue)
                return 0;
            DateTime Utc;
            if (Time.Kind == DateTimeKind.Utc)
                Utc = Time;
            else if (Time.Kind == DateTimeKind.Local)
                Utc = Time.ToUniversalTime();
            else
                Utc = DateTime.SpecifyKind(Time, DateTimeKind.Utc);
            long Sec = new DateTimeOffset(Utc).ToUnixTimeSeconds();
            if (Sec <= 0)
                return 0;
            if (Sec > UInt32.MaxValue)
                return UInt32.MaxValue;
            return (uint)Sec;
        }

        private static void PutAscii(byte[] Buffer, int Offset, string Text, int Length, char Pad = '\0')
        {
            for (int I = 0; I < Length; I++)
                Buffer[Offset + I] = (byte)((I < Text.Length) ? Text[I] : Pad);
        }

        private void Reset()
        {
            FsData = null;
            Root = null;
            AllNodes.Clear();
            TotalDirPlans = 0;
            VolumeLabel = "NYAHPFS";
        }

        private void ParseOptions(LinuxFilesystem Fs)
        {
            string LabelOpt = Fs.GetFilesystemOption("hpfs", "label", "NYAHPFS");
            if (String.IsNullOrEmpty(LabelOpt))
                LabelOpt = "NYAHPFS";
            if (LabelOpt.Length > 11)
                throw new InvalidOperationException("HPFS: volume label is limited to 11 ASCII characters");
            foreach (char C in LabelOpt)
                if ((C < 0x20) || (C > 0x7E))
                    throw new InvalidOperationException("HPFS: volume label must be ASCII");
            VolumeLabel = LabelOpt;
        }

        private static byte[] ReadU16Value(uint Value)
        {
            byte[] B = new byte[2];
            HpfsFormat.WriteU16(B, 0, Value);
            return B;
        }

        private static byte[] ReadU32Value(uint Value)
        {
            byte[] B = new byte[4];
            HpfsFormat.WriteU32(B, 0, Value);
            return B;
        }

        private static void AddEa(List<KeyValuePair<string, byte[]>> Eas, string Name, byte[] Value)
        {
            Eas.Add(new KeyValuePair<string, byte[]>(Name, Value));
        }

        private void BuildEaList(WNode Node)
        {
            var Eas = new List<KeyValuePair<string, byte[]>>();
            AddEa(Eas, "UID", ReadU16Value(Node.User & 0xFFFF));
            AddEa(Eas, "GID", ReadU16Value(Node.Group & 0xFFFF));
            if (Node.Kind == NodeKind.SymLink)
            {
                byte[] Target = HpfsFormat.EncodeName(Node.Target, true);
                AddEa(Eas, "SYMLINK", Target);
            }
            else
            {
                uint FullMode = TypeBits(Node.Kind) | (Node.Perm & 0xFFF);
                AddEa(Eas, "MODE", ReadU16Value(FullMode));
                if ((Node.Kind == NodeKind.Char) || (Node.Kind == NodeKind.Block))
                    AddEa(Eas, "DEV", ReadU32Value(HpfsFormat.DeviceToUnix(Node.Major, Node.Minor)));
            }
            foreach (var X in Node.ExtraXattrs)
            {
                if ((X.Key == "UID") || (X.Key == "GID") || (X.Key == "MODE") ||
                    (X.Key == "SYMLINK") || (X.Key == "DEV"))
                    continue;
                byte[] NameBytes = Encoding.UTF8.GetBytes(X.Key ?? "");
                if ((NameBytes.Length == 0) || (NameBytes.Length > 255) ||
                    Array.IndexOf(NameBytes, (byte)0) >= 0)
                    throw new InvalidOperationException("HPFS: invalid extended attribute name");
                Eas.Add(new KeyValuePair<string, byte[]>(X.Key, X.Value ?? Array.Empty<byte>()));
            }

            var Buffer = new List<byte>();
            foreach (var Pair in Eas)
            {
                byte[] NameBytes = Encoding.UTF8.GetBytes(Pair.Key);
                byte[] Value = Pair.Value ?? Array.Empty<byte>();
                if ((NameBytes.Length == 0) || (NameBytes.Length > 255) || (Value.Length > 65535))
                    throw new InvalidOperationException("HPFS: extended attribute is too large");
                Buffer.Add(0); // inline value, not NEEDEA
                Buffer.Add((byte)NameBytes.Length);
                Buffer.Add((byte)Value.Length);
                Buffer.Add((byte)(Value.Length >> 8));
                Buffer.AddRange(NameBytes);
                Buffer.Add(0);
                Buffer.AddRange(Value);
            }
            Node.EaList = Buffer.ToArray();
            Node.EaExternal = Node.EaList.Length > 316;
        }

        private static NodeKind KindFromItem(FilesystemItem Item)
        {
            switch (Item.ItemType)
            {
                case FilesystemItemType.Directory: return NodeKind.Directory;
                case FilesystemItemType.File: return NodeKind.File;
                case FilesystemItemType.SymLink: return NodeKind.SymLink;
                case FilesystemItemType.Character: return NodeKind.Char;
                case FilesystemItemType.Block: return NodeKind.Block;
                case FilesystemItemType.Fifo: return NodeKind.Fifo;
                case FilesystemItemType.Socket: return NodeKind.Socket;
                default:
                    throw new InvalidOperationException("HPFS: unsupported item type " + Item.ItemType);
            }
        }

        private WNode ConvertNode(FilesystemItem Item, WNode Parent, int Depth)
        {
            if (Depth > 64)
                throw new InvalidOperationException("HPFS: directory tree is too deep");
            var Node = new WNode
            {
                Parent = Parent,
                Kind = KindFromItem(Item),
                User = Item.User,
                Group = Item.Group,
                Perm = Item.Mode & 0xFFF,
                Created = Item.Created,
                Modified = Item.Modified
            };
            if (Parent == null)
                Node.Name = "";
            else
            {
                Node.Name = Item.ShortFilename ?? "";
                Node.NameBytes = HpfsFormat.EncodeName(Node.Name);
                if (Node.NameBytes.Length > 254)
                    throw new InvalidOperationException("HPFS: filename is longer than 254 bytes");
            }
            foreach (var X in Item.Xattrs)
                Node.ExtraXattrs.Add(new KeyValuePair<string, byte[]>(X.Key, X.Value));
            Node.ExtraXattrs.Sort((A, B) => StringComparer.Ordinal.Compare(A.Key, B.Key));

            switch (Node.Kind)
            {
                case NodeKind.File:
                    {
                        var File = (File)Item;
                        Node.Content = File.Content ?? Array.Empty<byte>();
                        break;
                    }
                case NodeKind.SymLink:
                    {
                        var Link = (SymLink)Item;
                        Node.Target = Link.Target ?? "";
                        break;
                    }
                case NodeKind.Char:
                    {
                        var Dev = (NyaFs.Filesystem.Universal.Items.Char)Item;
                        Node.Major = Dev.Major;
                        Node.Minor = Dev.Minor;
                        break;
                    }
                case NodeKind.Block:
                    {
                        var Dev = (NyaFs.Filesystem.Universal.Items.Block)Item;
                        Node.Major = Dev.Major;
                        Node.Minor = Dev.Minor;
                        break;
                    }
                case NodeKind.Directory:
                    {
                        var Dir = (Dir)Item;
                        foreach (FilesystemItem ChildItem in Dir.Items)
                            Node.Children.Add(ConvertNode(ChildItem, Node, Depth + 1));
                        break;
                    }
            }
            BuildEaList(Node);
            AllNodes.Add(Node);
            return Node;
        }

        private DirPlan BuildPlanNode(WNode Dir, List<DirKey> Keys, int Start, int Count,
            int Height, DirPlan Parent, long[] Caps, int IntCap)
        {
            TotalDirPlans++;
            var Plan = new DirPlan
            {
                Dir = Dir,
                Keys = Keys,
                Height = Height,
                Start = Start,
                Count = Count,
                Parent = Parent
            };
            if (Height == 0)
                return Plan;

            long ChildCap = Caps[Height - 1];
            int M = 2;
            while (M <= IntCap + 1)
            {
                long Remaining = Count - (M - 1);
                if ((Remaining >= M) && (Remaining <= (long)M * ChildCap))
                    break;
                M++;
            }
            if (M > IntCap + 1)
                throw new InvalidOperationException("HPFS: cannot build directory B-tree");
            long R = Count - (M - 1);
            int Base = (int)(R / M);
            int Rem = (int)(R % M);
            int Cursor = Start;
            for (int I = 0; I < M; I++)
            {
                int ChildCount = Base + (I < Rem ? 1 : 0);
                if (ChildCount < 1)
                    throw new InvalidOperationException("HPFS: empty directory B-tree child");
                DirPlan Child = BuildPlanNode(Dir, Keys, Cursor, ChildCount, Height - 1, Plan, Caps, IntCap);
                Plan.Children.Add(Child);
                Cursor += ChildCount;
                if (I < M - 1)
                {
                    Plan.SeparatorIndices.Add(Cursor);
                    Cursor++;
                }
            }
            if (Cursor != Start + Count)
                throw new InvalidOperationException("HPFS: directory B-tree partition mismatch");
            return Plan;
        }

        private void PlanDirectory(WNode Dir)
        {
            var Keys = new List<DirKey>
            {
                new DirKey { Special = true, NameBytes = new byte[] { 1, 1 } }
            };
            var Children = new List<DirKey>();
            foreach (WNode Child in Dir.Children)
                Children.Add(new DirKey { Child = Child, NameBytes = Child.NameBytes });
            Children.Sort((A, B) => HpfsFormat.CompareNames(A.NameBytes, B.NameBytes));
            for (int I = 1; I < Children.Count; I++)
            {
                if (HpfsFormat.CompareNames(Children[I - 1].NameBytes, Children[I].NameBytes) == 0)
                    throw new InvalidOperationException("HPFS: duplicate filename '" +
                        HpfsFormat.DecodeName(Children[I].NameBytes) + "'");
            }
            Keys.AddRange(Children);
            int KeyCount = Keys.Count;

            int MaxLeafSize = 36;
            foreach (DirKey Key in Keys)
                if (Key.LeafSize > MaxLeafSize)
                    MaxLeafSize = Key.LeafSize;
            int LeafCap = Math.Max(1, (HpfsFormat.DnodeSize - 32) / MaxLeafSize);

            int MaxInternalSize = 36;
            foreach (DirKey Key in Children)
                if (Key.InternalSize > MaxInternalSize)
                    MaxInternalSize = Key.InternalSize;
            int IntCap = Math.Max(1, (HpfsFormat.DnodeSize - 36) / MaxInternalSize);

            long[] Caps = new long[8];
            Caps[0] = LeafCap;
            int Height = 0;
            while (Caps[Height] < KeyCount)
            {
                Height++;
                if (Height >= Caps.Length)
                    throw new InvalidOperationException("HPFS: directory is too large");
                long Next = (long)(IntCap + 1) * Caps[Height - 1] + IntCap;
                Caps[Height] = Math.Min(Next, (long)Int32.MaxValue);
            }
            Dir.RootPlan = BuildPlanNode(Dir, Keys, 0, KeyCount, Height, null, Caps, IntCap);
            foreach (WNode Child in Dir.Children)
                if (Child.Kind == NodeKind.Directory)
                    PlanDirectory(Child);
        }

        private static bool AllocateRun(bool[] Used, int StartOffset, int Count, int Alignment, out int Start, ref int Next)
        {
            Start = -1;
            int S = Next;
            if (Alignment > 1)
                S = ((S + Alignment - 1) / Alignment) * Alignment;
            while (S + Count <= Used.Length)
            {
                int Conflict = -1;
                for (int I = 0; I < Count; I++)
                {
                    if (Used[S + I])
                    {
                        Conflict = S + I;
                        break;
                    }
                }
                if (Conflict < 0)
                {
                    for (int I = 0; I < Count; I++)
                        Used[S + I] = true;
                    Start = S;
                    Next = S + Count;
                    return true;
                }
                S = Conflict + 1;
                if (Alignment > 1)
                    S = ((S + Alignment - 1) / Alignment) * Alignment;
            }
            return false;
        }

        private bool TryLayout(int Sectors, out Layout Result)
        {
            Result = null;
            if ((Sectors <= 28) || ((long)Sectors * SectorSize > Int32.MaxValue))
                return false;
            int Bands = (Sectors + BandSpan - 1) >> BandSectorShift;
            if (Bands < 1)
                Bands = 1;
            int BitmapDirBlocks = (Bands + 511) / 512;
            int BitmapDirSectors = BitmapDirBlocks * 4;
            var L = new Layout
            {
                Sectors = Sectors,
                Bands = Bands,
                BandBmpLbas = new uint[Bands],
                Used = new bool[Sectors]
            };

            void Mark(int Start, int Count)
            {
                for (int I = 0; I < Count; I++)
                    L.Used[Start + I] = true;
            }

            Mark(0, 20);
            L.BitmapDirLba = 20;
            if (20 + BitmapDirSectors > Sectors)
                return false;
            Mark(20, BitmapDirSectors);
            int Next = 20 + BitmapDirSectors;

            for (int I = 0; I < Bands; I++)
            {
                int Loc;
                if (I == 0)
                    Loc = Next;
                else if ((I & 1) == 0)
                    Loc = I * BandSpan;
                else
                    Loc = Math.Min((I + 1) * BandSpan, Sectors) - 4;
                if ((Loc < 0) || (Loc + 4 > Sectors) || ((Loc & 3) != 0))
                    return false;
                for (int J = 0; J < 4; J++)
                    if (L.Used[Loc + J])
                        return false;
                Mark(Loc, 4);
                L.BandBmpLbas[I] = (uint)Loc;
                if (I == 0)
                    Next = Loc + 4;
            }

            bool A4(int Count, out uint Lba)
            {
                if (!AllocateRun(L.Used, Next, Count, 4, out int S, ref Next))
                {
                    Lba = 0;
                    return false;
                }
                Lba = (uint)S;
                return true;
            }
            bool A1(int Count, out uint Lba)
            {
                if (!AllocateRun(L.Used, Next, Count, 1, out int S, ref Next))
                {
                    Lba = 0;
                    return false;
                }
                Lba = (uint)S;
                return true;
            }

            if (!A4(4, out L.BadListLba)) return false;
            if (!A4(4, out L.HotfixMapLba)) return false;
            if (!A1(HotfixCount, out L.HotfixSparesLba)) return false;
            if (!A1(1, out L.CpInfoLba)) return false;
            if (!A1(1, out L.CpDataLba)) return false;
            if (!A1(8, out L.UidTableLba)) return false;
            if (!A4(4, out L.DirBandMapLba)) return false;

            L.SpareDirBlks = new uint[SpareDirBlkCount];
            for (int I = 0; I < SpareDirBlkCount; I++)
                if (!A4(4, out L.SpareDirBlks[I])) return false;

            long DirBandReq = Math.Max(64L, (long)TotalDirPlans * 4L);
            DirBandReq = (DirBandReq + 3) & ~3L;
            if (DirBandReq > DirBandSectorLimit)
                throw new InvalidOperationException("HPFS: too many directories for the directory band");
            L.DirBandSectors = (int)DirBandReq;
            if (!A4(L.DirBandSectors, out L.DirBandStart)) return false;

            foreach (WNode Node in AllNodes)
                if (!A1(1, out Node.FnodeLba)) return false;

            foreach (WNode Node in AllNodes)
            {
                if (Node.EaExternal)
                {
                    int SectorsNeeded = (Node.EaList.Length + SectorSize - 1) / SectorSize;
                    if (!A1(SectorsNeeded, out Node.EaSecno)) return false;
                }
                else
                    Node.EaSecno = 0;
            }

            foreach (WNode Node in AllNodes)
            {
                if ((Node.Kind == NodeKind.File) && (Node.Content.Length > 0))
                {
                    int SectorsNeeded = (Node.Content.Length + SectorSize - 1) / SectorSize;
                    if (!A1(SectorsNeeded, out Node.DataSecno)) return false;
                    Node.DataSectors = (uint)SectorsNeeded;
                }
                else
                {
                    Node.DataSecno = 0;
                    Node.DataSectors = 0;
                }
            }
            Result = L;
            return true;
        }

        private void AssignDnodeLbas(DirPlan Plan, Layout L, ref int Slot)
        {
            if (Slot * 4 >= L.DirBandSectors)
                throw new InvalidOperationException("HPFS: directory band overflow");
            Plan.Lba = L.DirBandStart + (uint)(Slot * 4);
            Plan.ParentLba = (Plan.Parent == null) ? Plan.Dir.FnodeLba : Plan.Parent.Lba;
            Slot++;
            foreach (DirPlan Child in Plan.Children)
                AssignDnodeLbas(Child, L, ref Slot);
        }

        private void WriteSlots(byte[] Img, uint Lba, int Sectors, byte[] Data)
        {
            Buffer.BlockCopy(Data, 0, Img, checked((int)(Lba * SectorSize)), Sectors * SectorSize);
        }

        private static void WriteBootSector(byte[] Img, int Sectors, string Label)
        {
            byte[] Boot = new byte[512];
            Boot[0] = 0xEB;
            Boot[1] = 0x3C;
            Boot[2] = 0x90;
            PutAscii(Boot, 3, "OS2 20.0", 8);
            HpfsFormat.WriteU16(Boot, 0x0B, 512);
            Boot[0x0D] = 8;
            HpfsFormat.WriteU16(Boot, 0x0E, 1);
            Boot[0x10] = 0;
            HpfsFormat.WriteU16(Boot, 0x11, 512);
            HpfsFormat.WriteU16(Boot, 0x13, 0);
            Boot[0x15] = 0xF8;
            HpfsFormat.WriteU16(Boot, 0x16, 0x86);
            HpfsFormat.WriteU16(Boot, 0x18, 63);
            HpfsFormat.WriteU16(Boot, 0x1A, 16);
            HpfsFormat.WriteU32(Boot, 0x1C, 0);
            HpfsFormat.WriteU32(Boot, 0x20, (uint)Sectors);
            Boot[0x24] = 0x80;
            Boot[0x25] = 0;
            Boot[0x26] = 0x28;
            HpfsFormat.WriteU32(Boot, 0x27, 0x12345678);
            PutAscii(Boot, 0x2B, Label, 11, ' ');
            PutAscii(Boot, 0x36, "HPFS    ", 8);
            Boot[0x1FE] = 0x55;
            Boot[0x1FF] = 0xAA;
            Buffer.BlockCopy(Boot, 0, Img, 0, 512);
        }

        private static void WriteCodePages(byte[] Img, Layout L)
        {
            byte[] Data = new byte[512];
            HpfsFormat.WriteU32(Data, 0, HpfsFormat.CpDataMagic);
            HpfsFormat.WriteU16(Data, 4, 1); // count
            HpfsFormat.WriteU16(Data, 6, 0); // first index
            int EntryOff = 26;
            HpfsFormat.WriteU16(Data, EntryOff + 0, 1); // country
            HpfsFormat.WriteU16(Data, EntryOff + 2, 437); // code page
            HpfsFormat.WriteU16(Data, EntryOff + 4, 0); // DBCS ranges
            for (int I = 0; I < 128; I++)
                Data[EntryOff + 6 + I] = (byte)(0x80 + I);
            Data[EntryOff + 6 + 128] = 0;
            Data[EntryOff + 6 + 129] = 0;
            uint Checksum = HpfsFormat.Checksum(Data, EntryOff, 136);
            HpfsFormat.WriteU32(Data, 8, Checksum);
            HpfsFormat.WriteU16(Data, 20, (uint)EntryOff);

            byte[] Info = new byte[512];
            HpfsFormat.WriteU32(Info, 0, HpfsFormat.CpInfoMagic);
            HpfsFormat.WriteU32(Info, 4, 1);
            HpfsFormat.WriteU32(Info, 8, 0);
            HpfsFormat.WriteU32(Info, 12, 0);
            HpfsFormat.WriteU16(Info, 16 + 0, 1);
            HpfsFormat.WriteU16(Info, 16 + 2, 437);
            HpfsFormat.WriteU32(Info, 16 + 4, Checksum);
            HpfsFormat.WriteU32(Info, 16 + 8, L.CpDataLba);
            HpfsFormat.WriteU16(Info, 16 + 12, 0);
            HpfsFormat.WriteU16(Info, 16 + 14, 0);

            WriteSlotsStatic(Img, L.CpDataLba, 1, Data);
            WriteSlotsStatic(Img, L.CpInfoLba, 1, Info);
        }

        private static void WriteSlotsStatic(byte[] Img, uint Lba, int Sectors, byte[] Data)
        {
            Buffer.BlockCopy(Data, 0, Img, checked((int)(Lba * SectorSize)), Sectors * SectorSize);
        }

        private static void WriteSuperAndSpare(byte[] Img, Layout L, WNode Root, string Label)
        {
            byte[] Super = new byte[512];
            HpfsFormat.WriteU32(Super, 0, HpfsFormat.SuperMagic0);
            HpfsFormat.WriteU32(Super, 4, HpfsFormat.SuperMagic1);
            Super[8] = 2;
            Super[9] = 2;
            HpfsFormat.WriteU32(Super, 0x0C, Root.FnodeLba);
            HpfsFormat.WriteU32(Super, 0x10, (uint)L.Sectors);
            HpfsFormat.WriteU32(Super, 0x14, 0);
            HpfsFormat.WriteU32(Super, 0x18, L.BitmapDirLba);
            HpfsFormat.WriteU32(Super, 0x1C, 0);
            HpfsFormat.WriteU32(Super, 0x20, L.BadListLba);
            HpfsFormat.WriteU32(Super, 0x24, 0);
            HpfsFormat.WriteU32(Super, 0x28, 0);
            HpfsFormat.WriteU32(Super, 0x2C, 0);
            HpfsFormat.WriteU32(Super, 0x30, (uint)L.DirBandSectors);
            HpfsFormat.WriteU32(Super, 0x34, L.DirBandStart);
            HpfsFormat.WriteU32(Super, 0x38, L.DirBandStart + (uint)L.DirBandSectors - 1);
            HpfsFormat.WriteU32(Super, 0x3C, L.DirBandMapLba);
            PutAscii(Super, 0x40, Label, 32, ' ');
            HpfsFormat.WriteU32(Super, 0x60, L.UidTableLba);

            byte[] Spare = new byte[512];
            HpfsFormat.WriteU32(Spare, 0, HpfsFormat.SpareMagic0);
            HpfsFormat.WriteU32(Spare, 4, HpfsFormat.SpareMagic1);
            Spare[8] = 0x20; // fast formatted, clean, no used spares/hotfixes
            HpfsFormat.WriteU32(Spare, 0x0C, L.HotfixMapLba);
            HpfsFormat.WriteU32(Spare, 0x10, 0);
            HpfsFormat.WriteU32(Spare, 0x14, HotfixCount);
            HpfsFormat.WriteU32(Spare, 0x18, SpareDirBlkCount);
            HpfsFormat.WriteU32(Spare, 0x1C, SpareDirBlkCount);
            HpfsFormat.WriteU32(Spare, 0x20, L.CpInfoLba);
            HpfsFormat.WriteU32(Spare, 0x24, 1);
            HpfsFormat.WriteU32(Spare, 0x28, HpfsFormat.Checksum(Super, 0, 512));
            for (int I = 0; I < SpareDirBlkCount; I++)
                HpfsFormat.WriteU32(Spare, 0x6C + I * 4, L.SpareDirBlks[I]);
            byte[] Tmp = (byte[])Spare.Clone();
            Tmp[8] = (byte)(Tmp[8] & 0xA0);
            HpfsFormat.WriteU32(Tmp, 0x2C, 0);
            HpfsFormat.WriteU32(Spare, 0x2C, HpfsFormat.Checksum(Tmp, 0, 512));

            Buffer.BlockCopy(Super, 0, Img, 16 * 512, 512);
            Buffer.BlockCopy(Spare, 0, Img, 17 * 512, 512);
        }

        private static void WriteBitmaps(byte[] Img, Layout L, int UsedSlots)
        {
            int Blocks = (L.Bands + 511) / 512;
            byte[] DirTable = new byte[Blocks * 4 * 512];
            for (int I = 0; I < L.Bands; I++)
                HpfsFormat.WriteU32(DirTable, I * 4, L.BandBmpLbas[I]);
            Buffer.BlockCopy(DirTable, 0, Img, checked((int)(L.BitmapDirLba * 512)), DirTable.Length);

            for (int Band = 0; Band < L.Bands; Band++)
            {
                byte[] Bmp = new byte[2048];
                int BandStart = Band * BandSpan;
                for (int Off = 0; Off < BandSpan; Off++)
                {
                    int Sector = BandStart + Off;
                    bool Free = (Sector < L.Sectors) && !L.Used[Sector];
                    if (Free)
                        Bmp[Off >> 3] |= (byte)(1 << (Off & 7));
                }
                Buffer.BlockCopy(Bmp, 0, Img,
                    checked((int)(L.BandBmpLbas[Band] * 512)), 2048);
            }

            // Hotfix map: from[0..HotfixCount) = 0, to[0..HotfixCount) = spare sectors.
            byte[] Hotfix = new byte[2048];
            for (int I = 0; I < HotfixCount; I++)
                HpfsFormat.WriteU32(Hotfix, (HotfixCount + I) * 4, L.HotfixSparesLba + (uint)I);
            Buffer.BlockCopy(Hotfix, 0, Img, checked((int)(L.HotfixMapLba * 512)), 2048);

            byte[] DirBmp = new byte[2048];
            int Slots = L.DirBandSectors / 4;
            for (int Slot = UsedSlots; Slot < Slots; Slot++)
                DirBmp[Slot >> 3] |= (byte)(1 << (Slot & 7));
            Buffer.BlockCopy(DirBmp, 0, Img, checked((int)(L.DirBandMapLba * 512)), 2048);
        }

        private byte[] BuildDirent(WNode Dir, DirKey Key, bool WithDown, uint DownPtr)
        {
            int NameLen = Key.NameBytes.Length;
            int Size = ((HpfsFormat.DirentHeaderSize + NameLen + 3) & ~3) + (WithDown ? 4 : 0);
            byte[] Entry = new byte[Size];
            HpfsFormat.WriteU16(Entry, 0, (uint)Size);
            byte Flags = 0;
            if (Key.Special)
                Flags |= HpfsFormat.FlagFirst;
            if (WithDown)
                Flags |= HpfsFormat.FlagDown;
            Entry[2] = Flags;

            byte Attr = 0;
            DateTime Created;
            DateTime Modified;
            uint FnodeLba;
            uint FileSize = 0;
            uint EaSize = 0;
            if (Key.Special)
            {
                Attr |= HpfsFormat.AttrDirectory;
                if ((Dir.Perm & 0x92) == 0)
                    Attr |= HpfsFormat.AttrReadOnly;
                Created = Dir.Created;
                Modified = Dir.Modified;
                FnodeLba = Dir.FnodeLba;
            }
            else
            {
                WNode Child = Key.Child;
                if (Child.Kind == NodeKind.Directory)
                    Attr |= HpfsFormat.AttrDirectory;
                else
                    Attr |= HpfsFormat.AttrArchive;
                if ((Child.Perm & 0x92) == 0)
                    Attr |= HpfsFormat.AttrReadOnly;
                if ((NameLen > 0) && (Key.NameBytes[0] == (byte)'.'))
                    Attr |= HpfsFormat.AttrHidden;
                if (!HpfsFormat.IsFatName(Key.NameBytes))
                    Attr |= HpfsFormat.AttrLongName;
                Created = Child.Created;
                Modified = Child.Modified;
                FnodeLba = Child.FnodeLba;
                FileSize = (Child.Kind == NodeKind.File) ? (uint)Child.Content.Length : 0;
                EaSize = (uint)Child.EaList.Length;
            }
            Entry[3] = Attr;
            HpfsFormat.WriteU32(Entry, 4, FnodeLba);
            uint MTime = ToUnix(Modified);
            uint CTime = ToUnix(Created);
            HpfsFormat.WriteU32(Entry, 8, MTime);
            HpfsFormat.WriteU32(Entry, 12, FileSize);
            HpfsFormat.WriteU32(Entry, 16, MTime);
            HpfsFormat.WriteU32(Entry, 20, CTime);
            HpfsFormat.WriteU32(Entry, 24, EaSize);
            Entry[28] = 0;
            Entry[29] = 0;
            Entry[30] = (byte)NameLen;
            Buffer.BlockCopy(Key.NameBytes, 0, Entry, HpfsFormat.DirentHeaderSize, NameLen);
            if (WithDown)
                HpfsFormat.WriteU32(Entry, Size - 4, DownPtr);
            return Entry;
        }

        private static byte[] BuildEndDirent(bool WithDown, uint DownPtr)
        {
            int Size = WithDown ? 36 : 32;
            byte[] Entry = new byte[Size];
            HpfsFormat.WriteU16(Entry, 0, (uint)Size);
            Entry[2] = (byte)(HpfsFormat.FlagLast | (WithDown ? HpfsFormat.FlagDown : 0));
            Entry[30] = 1;
            Entry[31] = 0xFF;
            if (WithDown)
                HpfsFormat.WriteU32(Entry, Size - 4, DownPtr);
            return Entry;
        }

        private void WriteDnode(byte[] Img, DirPlan Plan)
        {
            byte[] D = new byte[HpfsFormat.DnodeSize];
            HpfsFormat.WriteU32(D, 0, HpfsFormat.DnodeMagic);
            D[8] = (byte)(Plan.Parent == null ? 1 : 0);
            HpfsFormat.WriteU32(D, 12, Plan.ParentLba);
            HpfsFormat.WriteU32(D, 16, Plan.Lba);
            int Off = HpfsFormat.DnodeHeaderSize;
            if (Plan.IsLeaf)
            {
                for (int I = Plan.Start; I < Plan.Start + Plan.Count; I++)
                {
                    byte[] E = BuildDirent(Plan.Dir, Plan.Keys[I], false, 0);
                    Buffer.BlockCopy(E, 0, D, Off, E.Length);
                    Off += E.Length;
                }
                byte[] End = BuildEndDirent(false, 0);
                Buffer.BlockCopy(End, 0, D, Off, End.Length);
                Off += End.Length;
            }
            else
            {
                for (int I = 0; I < Plan.Children.Count - 1; I++)
                {
                    int KeyIndex = Plan.SeparatorIndices[I];
                    uint Down = Plan.Children[I].Lba;
                    byte[] E = BuildDirent(Plan.Dir, Plan.Keys[KeyIndex], true, Down);
                    Buffer.BlockCopy(E, 0, D, Off, E.Length);
                    Off += E.Length;
                }
                byte[] End = BuildEndDirent(true, Plan.Children[Plan.Children.Count - 1].Lba);
                Buffer.BlockCopy(End, 0, D, Off, End.Length);
                Off += End.Length;
            }
            if (Off > HpfsFormat.DnodeSize)
                throw new InvalidOperationException("HPFS: DNODE overflow");
            HpfsFormat.WriteU32(D, 4, (uint)Off);
            Buffer.BlockCopy(D, 0, Img, checked((int)(Plan.Lba * SectorSize)), HpfsFormat.DnodeSize);
        }

        private void WriteDnodes(byte[] Img)
        {
            foreach (WNode Node in AllNodes)
                if ((Node.Kind == NodeKind.Directory) && (Node.RootPlan != null))
                    WriteDnodesRecursive(Img, Node.RootPlan);
        }

        private void WriteDnodesRecursive(byte[] Img, DirPlan Plan)
        {
            WriteDnode(Img, Plan);
            foreach (DirPlan Child in Plan.Children)
                WriteDnodesRecursive(Img, Child);
        }

        private void WriteFnode(byte[] Img, WNode Node)
        {
            byte[] F = new byte[512];
            HpfsFormat.WriteU32(F, 0, HpfsFormat.FnodeMagic);
            byte[] NameBytes = Node.NameBytes ?? Array.Empty<byte>();
            F[0x0C] = (byte)Math.Min(NameBytes.Length, 255);
            int CopyLen = Math.Min(NameBytes.Length, 15);
            if (CopyLen > 0)
                Buffer.BlockCopy(NameBytes, 0, F, 0x0D, CopyLen);
            HpfsFormat.WriteU32(F, 0x1C, Node.Parent == null ? Node.FnodeLba : Node.Parent.FnodeLba);

            if (Node.EaList.Length > 0)
            {
                if (Node.EaExternal)
                {
                    HpfsFormat.WriteU32(F, 0x2C, (uint)Node.EaList.Length);
                    HpfsFormat.WriteU32(F, 0x30, Node.EaSecno);
                    HpfsFormat.WriteU16(F, 0x34, 0);
                }
                else
                {
                    Buffer.BlockCopy(Node.EaList, 0, F, 0xC4, Node.EaList.Length);
                    HpfsFormat.WriteU16(F, 0x34, (uint)Node.EaList.Length);
                }
            }
            ushort Flags = (ushort)(Node.Kind == NodeKind.Directory ? HpfsFormat.FnodeFlagDirectory : 0);
            HpfsFormat.WriteU16(F, 0x36, Flags);
            if (Node.Kind == NodeKind.Directory)
            {
                F[0x3C] = 7;
                F[0x3D] = 1;
                HpfsFormat.WriteU16(F, 0x3E, 0x14);
                HpfsFormat.WriteU32(F, 0x40, 0);
                HpfsFormat.WriteU32(F, 0x44, 0);
                HpfsFormat.WriteU32(F, 0x48, Node.RootDnodeLba);
            }
            else
            {
                bool HasData = (Node.Kind == NodeKind.File) && (Node.DataSectors > 0);
                F[0x3C] = (byte)(HasData ? 7 : 8);
                F[0x3D] = (byte)(HasData ? 1 : 0);
                HpfsFormat.WriteU16(F, 0x3E, (uint)(HasData ? 0x14 : 0x08));
                if (HasData)
                {
                    HpfsFormat.WriteU32(F, 0x40, 0);
                    HpfsFormat.WriteU32(F, 0x44, Node.DataSectors);
                    HpfsFormat.WriteU32(F, 0x48, Node.DataSecno);
                }
                HpfsFormat.WriteU32(F, 0xA0,
                    Node.Kind == NodeKind.File ? (uint)Node.Content.Length : 0);
            }
            HpfsFormat.WriteU32(F, 0xA4, 0);
            HpfsFormat.WriteU16(F, 0xB8, 0xC4);
            Buffer.BlockCopy(F, 0, Img, checked((int)(Node.FnodeLba * SectorSize)), 512);
        }

        private byte[] BuildImage(LinuxFilesystem Fs)
        {
            Reset();
            if ((Fs == null) || (Fs.Fs?.Root == null))
                throw new InvalidOperationException("HPFS: empty filesystem tree");
            ParseOptions(Fs);
            Root = ConvertNode(Fs.Fs.Root, null, 0);
            PlanDirectory(Root);

            bool HasFixedSize = Fs.FsSize > 0;
            bool ExplicitBlocks = false;
            int ConfiguredSectors = 0;
            if (HasFixedSize)
            {
                if (Fs.FsSize > Int32.MaxValue)
                    throw new InvalidOperationException("HPFS: image is too large");
                long Sectors = (Fs.FsSize + SectorSize - 1) / SectorSize;
                Sectors = (Sectors + 3) & ~3L;
                if (Sectors > Int32.MaxValue / SectorSize)
                    throw new InvalidOperationException("HPFS: image is too large");
                ConfiguredSectors = checked((int)Sectors);
            }
            else
            {
                string BlocksOpt = Fs.GetFilesystemOption("hpfs", "blocks", null);
                if (!String.IsNullOrEmpty(BlocksOpt))
                {
                    if (!Int32.TryParse(BlocksOpt.Trim(), NumberStyles.Integer,
                        CultureInfo.InvariantCulture, out ConfiguredSectors) ||
                        (ConfiguredSectors <= 0))
                        throw new InvalidOperationException("HPFS: invalid hpfs.blocks option");
                    ExplicitBlocks = true;
                    if ((long)ConfiguredSectors * SectorSize > Int32.MaxValue)
                        throw new InvalidOperationException("HPFS: image is too large");
                    ConfiguredSectors = (ConfiguredSectors + 3) & ~3;
                }
            }

            Layout L = null;
            if (HasFixedSize || ExplicitBlocks)
            {
                if (!TryLayout(ConfiguredSectors, out L))
                    throw new InvalidOperationException("HPFS: filesystem is too small for this tree");
            }
            else
            {
                int Sectors = MinAutoSectors;
                while (true)
                {
                    if (TryLayout(Sectors, out L))
                        break;
                    Sectors += BandSpan;
                    if ((long)Sectors * SectorSize > Int32.MaxValue)
                        throw new InvalidOperationException("HPFS: image is too large");
                }
            }

            int Slot = 0;
            foreach (WNode Node in AllNodes)
                if ((Node.Kind == NodeKind.Directory) && (Node.RootPlan != null))
                    AssignDnodeLbas(Node.RootPlan, L, ref Slot);
            foreach (WNode Node in AllNodes)
                if ((Node.Kind == NodeKind.Directory) && (Node.RootPlan != null))
                    Node.RootDnodeLba = Node.RootPlan.Lba;

            byte[] Img = new byte[checked(L.Sectors * SectorSize)];
            WriteBootSector(Img, L.Sectors, VolumeLabel);
            WriteCodePages(Img, L);
            WriteSuperAndSpare(Img, L, Root, VolumeLabel);
            WriteBitmaps(Img, L, Slot);
            WriteDnodes(Img);
            foreach (WNode Node in AllNodes)
                WriteFnode(Img, Node);

            foreach (WNode Node in AllNodes)
            {
                if (Node.EaExternal && (Node.EaList.Length > 0))
                    Buffer.BlockCopy(Node.EaList, 0, Img,
                        checked((int)(Node.EaSecno * SectorSize)), Node.EaList.Length);
                if ((Node.Kind == NodeKind.File) && (Node.Content.Length > 0))
                    Buffer.BlockCopy(Node.Content, 0, Img,
                        checked((int)(Node.DataSecno * SectorSize)), Node.Content.Length);
            }
            return Img;
        }

        public override bool CheckFilesystem(LinuxFilesystem Fs)
        {
            if ((Fs == null) || (Fs.Fs?.Root == null))
                return false;
            try
            {
                new HpfsWriter().BuildImage(Fs);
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
                    "HPFS writer cannot build the filesystem (check names, types, size or free space): " +
                    E.Message, E);
            }
        }
    }
}
