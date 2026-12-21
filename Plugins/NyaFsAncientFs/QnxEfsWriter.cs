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
    /// Builds a fresh QNX EFS (F3S / Flash 3) partition image.
    /// Units contain unit_info/unit_logi extents at index 0/1, a boot record
    /// at index 2 of logical unit 1, a root directory entry at index 3, and
    /// downward-growing 32-byte extent headers at the end of each unit.
    /// Supports little/big endian, selectable unit size and alignment,
    /// nested directories, files, symlinks, long names and special modes.
    /// </summary>
    public sealed class QnxEfsWriter : Writer
    {
        private const int ExtentHeaderSize = QnxEfsReader.ExtentHeaderSize;
        private const uint NoNext = 0x02;
        private const uint NoSuper = 0x04;
        private const uint NoSplit = 0x08;
        private const uint CondAlloc = 0x30;
        private const uint LastBit = 0x80;
        private const uint TypeSys = 0x100;
        private const uint TypeDir = 0x200;
        private const uint TypeFile = 0x300;
        private const uint BasicBit = 0x400;
        private const uint HighBits = 0xFFFFF800u;

        private const ushort ModeFifo = 0x1000;
        private const ushort ModeChar = 0x2000;
        private const ushort ModeDir = 0x4000;
        private const ushort ModeBlock = 0x6000;
        private const ushort ModeReg = 0x8000;
        private const ushort ModeLink = 0xA000;
        private const ushort ModeSocket = 0xC000;

        private enum NodeKind
        {
            File,
            Directory,
            SymLink,
            Fifo,
            Socket,
            Character,
            Block
        }

        private sealed class EfsExtent
        {
            public enum ExtentKind
            {
                System,
                DirEntry,
                FileData
            }

            public ExtentKind Kind;
            public uint TypeBits;
            public byte[] Text;
            public Node Owner;
            public EfsExtent NextExtent;
            public EfsUnit Unit;
            public int TextOffset;
            public int Index;

            public int Logi => Unit == null ? 0 : Unit.Logi;

            public void GetPtr(out ushort Logi, out ushort IndexOut)
            {
                Logi = Unit == null ? (ushort)0xFFFF : (ushort)Unit.Logi;
                IndexOut = Unit == null ? (ushort)0xFFFF : (ushort)Index;
            }
        }

        private sealed class EfsUnit
        {
            public int Logi;
            public int PhysicalIndex;
            public int TextCursor;
            public readonly List<EfsExtent> Extents = new List<EfsExtent>();
        }

        private sealed class Node
        {
            public string Name;
            public byte[] NameBytes;
            public NodeKind Kind;
            public uint Perm;
            public uint Uid;
            public uint Gid;
            public DateTime Created;
            public DateTime Modified;
            public byte[] Content;
            public Node Parent;
            public bool IsRoot;
            public EfsExtent DirEntryExtent;
            public EfsExtent FirstExtent;
            public readonly List<EfsExtent> DataExtents = new List<EfsExtent>();
            public readonly List<Node> Children = new List<Node>();
        }

        private byte[] FsData;
        public override bool HasRawStreamData => FsData != null;
        public override byte[] RawStream => FsData;

        private int UnitSize;
        private int UnitPow2;
        private int UnitTotal;
        private int UnitSpare;
        private int AlignPow2;
        private bool BigEndian;
        private int ConfiguredUnits;
        private int ChunkSize;
        private byte[] Image;
        private readonly List<Node> AllNodes = new List<Node>();
        private readonly List<EfsExtent> AllExtents = new List<EfsExtent>();
        private readonly List<EfsUnit> Units = new List<EfsUnit>();
        private int LogicalUnits;
        private Node RootNode;
        private EfsExtent RootEntryExtent;

        private static string ShortName(string Filename)
        {
            if (String.IsNullOrEmpty(Filename))
                return "";
            int Pos = Filename.LastIndexOf('/');
            return (Pos >= 0) ? Filename.Substring(Pos + 1) : Filename;
        }

        private static void WriteU16(byte[] B, int O, uint V, bool Be)
        {
            if (Be)
            {
                B[O] = (byte)(V >> 8);
                B[O + 1] = (byte)V;
            }
            else
            {
                B[O] = (byte)V;
                B[O + 1] = (byte)(V >> 8);
            }
        }

        private static void WriteU32(byte[] B, int O, uint V, bool Be)
        {
            if (Be)
            {
                B[O] = (byte)(V >> 24);
                B[O + 1] = (byte)(V >> 16);
                B[O + 2] = (byte)(V >> 8);
                B[O + 3] = (byte)V;
            }
            else
            {
                B[O] = (byte)V;
                B[O + 1] = (byte)(V >> 8);
                B[O + 2] = (byte)(V >> 16);
                B[O + 3] = (byte)(V >> 24);
            }
        }

        private static uint ToUnix(DateTime Time)
        {
            if (Time <= DateTime.UnixEpoch)
                return 0;
            long Sec = new DateTimeOffset(DateTime.SpecifyKind(Time, DateTimeKind.Utc)).ToUnixTimeSeconds();
            if (Sec <= 0)
                return 0;
            if (Sec > UInt32.MaxValue)
                return UInt32.MaxValue;
            return (uint)Sec;
        }

        private static ushort ModeType(NodeKind Kind)
        {
            switch (Kind)
            {
                case NodeKind.Directory: return ModeDir;
                case NodeKind.SymLink: return ModeLink;
                case NodeKind.Fifo: return ModeFifo;
                case NodeKind.Socket: return ModeSocket;
                case NodeKind.Character: return ModeChar;
                case NodeKind.Block: return ModeBlock;
                default: return ModeReg;
            }
        }

        private static void ValidateName(string Name, byte[] Bytes)
        {
            if (String.IsNullOrEmpty(Name) || (Bytes.Length == 0) || (Bytes.Length > 254))
                throw new InvalidOperationException("EFS: invalid file name length: '" + Name + "'");
            if ((Name == ".") || (Name == ".."))
                throw new InvalidOperationException("EFS: invalid file name '" + Name + "'");
            foreach (byte B in Bytes)
                if ((B == 0) || (B == (byte)'/'))
                    throw new InvalidOperationException("EFS: invalid character in file name '" + Name + "'");
        }

        private void CollectChildren(Dir Dir, Node Parent)
        {
            var Seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (FilesystemItem Item in Dir.Items)
            {
                string Name = ShortName(Item.Filename);
                byte[] NameBytes = Encoding.UTF8.GetBytes(Name ?? "");
                ValidateName(Name, NameBytes);
                if (!Seen.Add(Name))
                    throw new InvalidOperationException("EFS: duplicate name '" + Name + "' in directory");

                NodeKind Kind;
                byte[] Content = null;
                switch (Item.ItemType)
                {
                    case FilesystemItemType.Directory:
                        Kind = NodeKind.Directory;
                        break;
                    case FilesystemItemType.File:
                        Kind = NodeKind.File;
                        Content = ((File)Item).Content ?? Array.Empty<byte>();
                        break;
                    case FilesystemItemType.SymLink:
                        Kind = NodeKind.SymLink;
                        Content = Encoding.UTF8.GetBytes(((SymLink)Item).Target ?? "");
                        break;
                    case FilesystemItemType.Fifo:
                        Kind = NodeKind.Fifo;
                        Content = Array.Empty<byte>();
                        break;
                    case FilesystemItemType.Socket:
                        Kind = NodeKind.Socket;
                        Content = Array.Empty<byte>();
                        break;
                    case FilesystemItemType.Character:
                        Kind = NodeKind.Character;
                        Content = Array.Empty<byte>();
                        break;
                    case FilesystemItemType.Block:
                        Kind = NodeKind.Block;
                        Content = Array.Empty<byte>();
                        break;
                    default:
                        throw new InvalidOperationException("EFS: unsupported item type " + Item.ItemType);
                }
                var Node = new Node
                {
                    Name = Name,
                    NameBytes = NameBytes,
                    Kind = Kind,
                    Perm = Item.Mode & 0xFFF,
                    Uid = Item.User,
                    Gid = Item.Group,
                    Created = Item.Created,
                    Modified = Item.Modified,
                    Content = Content,
                    Parent = Parent
                };
                Parent.Children.Add(Node);
                if (Kind == NodeKind.Directory)
                    CollectChildren((Dir)Item, Node);
            }
        }

        private static void SortTree(Node Dir)
        {
            Dir.Children.Sort((A, B) => String.CompareOrdinal(A.Name, B.Name));
            foreach (Node Child in Dir.Children)
                if (Child.Kind == NodeKind.Directory)
                    SortTree(Child);
        }

        private static int EntryTextLength(byte[] NameBytes)
        {
            int NameLen = (NameBytes?.Length ?? 0) + 1;
            int Padded = (NameLen + 3) & ~3;
            return 8 + Padded + 20;
        }

        private EfsExtent MakeDirEntryExtent(Node N)
        {
            byte[] Name = N.IsRoot ? Array.Empty<byte>() : N.NameBytes;
            var Ext = new EfsExtent
            {
                Kind = EfsExtent.ExtentKind.DirEntry,
                TypeBits = TypeDir,
                Text = new byte[EntryTextLength(Name)],
                Owner = N
            };
            N.DirEntryExtent = Ext;
            AllExtents.Add(Ext);
            return Ext;
        }

        private EfsExtent MakeDataExtent(byte[] Text)
        {
            var Ext = new EfsExtent
            {
                Kind = EfsExtent.ExtentKind.FileData,
                TypeBits = TypeFile,
                Text = Text ?? Array.Empty<byte>()
            };
            AllExtents.Add(Ext);
            return Ext;
        }

        private void BuildExtentsForChildren(Node Dir)
        {
            foreach (Node Child in Dir.Children)
            {
                AllNodes.Add(Child);
                MakeDirEntryExtent(Child);
                if (Child.Kind == NodeKind.Directory)
                {
                    BuildExtentsForChildren(Child);
                    if (Child.Children.Count == 0)
                    {
                        var Empty = new EfsExtent
                        {
                            Kind = EfsExtent.ExtentKind.FileData,
                            TypeBits = TypeDir,
                            Text = Array.Empty<byte>(),
                            Owner = Child
                        };
                        AllExtents.Add(Empty);
                        Child.FirstExtent = Empty;
                    }
                    else
                    {
                        for (int I = 0; I < Child.Children.Count; I++)
                        {
                            Node C = Child.Children[I];
                            C.DirEntryExtent.NextExtent = (I + 1 < Child.Children.Count)
                                ? Child.Children[I + 1].DirEntryExtent : null;
                        }
                        Child.FirstExtent = Child.Children[0].DirEntryExtent;
                    }
                }
                else
                {
                    byte[] Content = Child.Content ?? Array.Empty<byte>();
                    if (Content.Length == 0)
                    {
                        EfsExtent Empty = MakeDataExtent(Array.Empty<byte>());
                        Child.FirstExtent = Empty;
                        Child.DataExtents.Add(Empty);
                    }
                    else
                    {
                        int Pos = 0;
                        EfsExtent First = null;
                        EfsExtent Prev = null;
                        while (Pos < Content.Length)
                        {
                            int Take = Math.Min(ChunkSize, Content.Length - Pos);
                            var Buf = new byte[Take];
                            Buffer.BlockCopy(Content, Pos, Buf, 0, Take);
                            EfsExtent Ext = MakeDataExtent(Buf);
                            if (First == null)
                                First = Ext;
                            if (Prev != null)
                                Prev.NextExtent = Ext;
                            Prev = Ext;
                            Child.DataExtents.Add(Ext);
                            Pos += Take;
                        }
                        Child.FirstExtent = First;
                    }
                }
            }
            // Link this directory's own children as sibling dir_entry chain.
            if (Dir.Children.Count > 0)
            {
                for (int I = 0; I < Dir.Children.Count; I++)
                {
                    Node C = Dir.Children[I];
                    C.DirEntryExtent.NextExtent = (I + 1 < Dir.Children.Count)
                        ? Dir.Children[I + 1].DirEntryExtent : null;
                }
                Dir.FirstExtent = Dir.Children[0].DirEntryExtent;
            }
        }

        private void ParseOptions(LinuxFilesystem Fs)
        {
            string AlignOpt = (Fs.GetFilesystemOption("efs", "align", "2") ?? "2").Trim();
            if (!Int32.TryParse(AlignOpt, NumberStyles.Integer, CultureInfo.InvariantCulture, out AlignPow2) ||
                (AlignPow2 < 0) || (AlignPow2 > 24))
                throw new InvalidOperationException("EFS: invalid efs.align option");

            string EndianOpt = (Fs.GetFilesystemOption("efs", "endian", "little") ?? "little").Trim().ToLowerInvariant();
            if ((EndianOpt == "little") || (EndianOpt == "le") || (EndianOpt == "l"))
                BigEndian = false;
            else if ((EndianOpt == "big") || (EndianOpt == "be") || (EndianOpt == "b"))
                BigEndian = true;
            else
                throw new InvalidOperationException("EFS: invalid efs.endian option");

            string UsOpt = (Fs.GetFilesystemOption("efs", "unit-bytes", "4096") ?? "4096").Trim();
            int Us;
            if (!Int32.TryParse(UsOpt, NumberStyles.Integer, CultureInfo.InvariantCulture, out Us) ||
                (Us < 512) || (Us > (1 << 24)) || ((Us & (Us - 1)) != 0))
                throw new InvalidOperationException("EFS: invalid efs.unit-bytes option (power of two 512..16777216)");
            UnitSize = Us;
            UnitPow2 = 0;
            while ((1 << UnitPow2) < UnitSize)
                UnitPow2++;
            if ((1 << AlignPow2) > UnitSize)
                throw new InvalidOperationException("EFS: align is larger than unit size");

            string SpareOpt = (Fs.GetFilesystemOption("efs", "spare", "1") ?? "1").Trim();
            if (!Int32.TryParse(SpareOpt, NumberStyles.Integer, CultureInfo.InvariantCulture, out UnitSpare) ||
                (UnitSpare < 0))
                throw new InvalidOperationException("EFS: invalid efs.spare option");

            if (Fs.FsSize > 0)
            {
                if ((Fs.FsSize % UnitSize) != 0)
                    throw new InvalidOperationException("EFS: filesystem size must be a multiple of the unit size");
                long Count = Fs.FsSize / UnitSize;
                if ((Count < 1) || (Count > UInt16.MaxValue) || (Count > (Int32.MaxValue / UnitSize)))
                    throw new InvalidOperationException("EFS: unsupported filesystem size");
                UnitTotal = (int)Count;
            }
            else
            {
                string UnitsOpt = (Fs.GetFilesystemOption("efs", "units", "16") ?? "16").Trim();
                if (!Int32.TryParse(UnitsOpt, NumberStyles.Integer, CultureInfo.InvariantCulture, out ConfiguredUnits) ||
                    (ConfiguredUnits < 1) || (ConfiguredUnits > UInt16.MaxValue) ||
                    ((long)ConfiguredUnits * UnitSize > Int32.MaxValue))
                    throw new InvalidOperationException("EFS: invalid efs.units option");
                UnitTotal = ConfiguredUnits;
            }
            if (UnitSpare >= UnitTotal)
                throw new InvalidOperationException("EFS: spare units must be less than total units");
            LogicalUnits = UnitTotal - UnitSpare;
            if (LogicalUnits < 1)
                throw new InvalidOperationException("EFS: no logical units available");
            ChunkSize = Math.Max(16, Math.Min(4096, UnitSize / 4));
        }

        private int AlignUp(int Value)
        {
            int A = 1 << AlignPow2;
            return (Value + A - 1) & ~(A - 1);
        }

        private void AddExtentToUnit(EfsUnit Unit, EfsExtent Ext)
        {
            int TextLen = Ext.Text?.Length ?? 0;
            if (TextLen > UInt16.MaxValue)
                throw new InvalidOperationException("EFS: extent text exceeds 64 KiB");
            int NewOffset = AlignUp(Unit.TextCursor);
            int NewHeaderCount = Unit.Extents.Count + 1;
            long HeaderStart = UnitSize - (long)ExtentHeaderSize * NewHeaderCount;
            if ((NewOffset + TextLen) > HeaderStart)
                throw new InvalidOperationException("EFS: unit is full");
            Ext.Unit = Unit;
            Ext.TextOffset = NewOffset;
            Ext.Index = Unit.Extents.Count;
            Unit.Extents.Add(Ext);
            Unit.TextCursor = NewOffset + TextLen;
        }

        private EfsExtent SystemExtent(byte[] Text)
        {
            return new EfsExtent
            {
                Kind = EfsExtent.ExtentKind.System,
                TypeBits = TypeSys,
                Text = Text
            };
        }

        private byte[] BuildUnitInfoText(int PhysicalIndex)
        {
            var B = new byte[16];
            WriteU16(B, 0, 0x10, BigEndian);
            B[2] = (byte)(BigEndian ? 'B' : 'L');
            B[3] = 0xFF;
            WriteU16(B, 4, (uint)UnitPow2, BigEndian);
            WriteU16(B, 6, 0xFFFF, BigEndian);
            WriteU32(B, 8, (uint)(7 + PhysicalIndex), BigEndian);
            WriteU16(B, 12, 1, BigEndian);
            WriteU16(B, 14, 2, BigEndian);
            return B;
        }

        private byte[] BuildUnitLogiText(int Logi)
        {
            var B = new byte[24];
            WriteU16(B, 0, 0x18, BigEndian);
            WriteU16(B, 2, (uint)Logi, BigEndian);
            WriteU32(B, 4, (uint)(100 + Logi), BigEndian);
            return B;
        }

        private byte[] BuildBootInfoText()
        {
            var B = new byte[24];
            WriteU16(B, 0, 0x18, BigEndian);
            B[2] = 3;
            B[3] = 0;
            byte[] Sig = Encoding.ASCII.GetBytes("QSSL_F3S");
            Buffer.BlockCopy(Sig, 0, B, 4, 8);
            WriteU16(B, 12, 0, BigEndian); // boot unit_index
            WriteU16(B, 14, (uint)UnitTotal, BigEndian);
            WriteU16(B, 16, (uint)UnitSpare, BigEndian);
            WriteU16(B, 18, (uint)AlignPow2, BigEndian);
            WriteU16(B, 20, 1, BigEndian); // root logi
            WriteU16(B, 22, 3, BigEndian); // root extent index
            return B;
        }

        private EfsUnit CreateLogicalUnit(int Logi)
        {
            if (Logi > LogicalUnits)
                throw new InvalidOperationException("EFS: no free logical units (filesystem full)");
            var Unit = new EfsUnit { Logi = Logi, PhysicalIndex = Logi - 1 };
            AddExtentToUnit(Unit, SystemExtent(BuildUnitInfoText(Unit.PhysicalIndex)));
            AddExtentToUnit(Unit, SystemExtent(BuildUnitLogiText(Logi)));
            if (Logi == 1)
            {
                AddExtentToUnit(Unit, SystemExtent(BuildBootInfoText()));
                RootEntryExtent.Unit = null;
                AddExtentToUnit(Unit, RootEntryExtent);
            }
            Units.Add(Unit);
            return Unit;
        }

        private void AllocateAllExtents()
        {
            RootEntryExtent = MakeDirEntryExtent(RootNode);
            EfsUnit Current = CreateLogicalUnit(1);
            foreach (EfsExtent Ext in AllExtents)
            {
                if (Ext.Unit != null)
                    continue;
                bool Placed = false;
                while (!Placed)
                {
                    try
                    {
                        AddExtentToUnit(Current, Ext);
                        Placed = true;
                    }
                    catch (InvalidOperationException)
                    {
                        if (Units.Count >= LogicalUnits)
                            throw new InvalidOperationException("EFS: filesystem is full");
                        Current = CreateLogicalUnit(Units.Count + 1);
                        int Needed = (Ext.Text?.Length ?? 0);
                        int MinUse = AlignUp(Current.TextCursor) + Needed + ExtentHeaderSize * (Current.Extents.Count + 1);
                        if (MinUse > UnitSize)
                            throw new InvalidOperationException("EFS: extent does not fit in a unit");
                    }
                }
            }
            while (Units.Count < LogicalUnits)
                CreateLogicalUnit(Units.Count + 1);
        }

        private void FillDirEntry(Node N)
        {
            byte[] Name = N.IsRoot ? Array.Empty<byte>() : N.NameBytes;
            var Buf = N.DirEntryExtent.Text;
            int NameLen = Name.Length + 1;
            int Padded = (NameLen + 3) & ~3;
            int StatOff = 8 + Padded;
            WriteU16(Buf, 0, 8, BigEndian);
            Buf[2] = 0;
            Buf[3] = (byte)NameLen;
            ushort FirstLogi, FirstIndex;
            if (N.FirstExtent != null)
                N.FirstExtent.GetPtr(out FirstLogi, out FirstIndex);
            else
            {
                FirstLogi = 0xFFFF;
                FirstIndex = 0xFFFF;
            }
            WriteU16(Buf, 4, FirstLogi, BigEndian);
            WriteU16(Buf, 6, FirstIndex, BigEndian);
            if (Name.Length > 0)
                Buffer.BlockCopy(Name, 0, Buf, 8, Name.Length);
            Buf[8 + Name.Length] = 0;
            WriteU16(Buf, StatOff, 0x14, BigEndian);
            WriteU16(Buf, StatOff + 2, (uint)(ModeType(N.Kind) | (N.Perm & 0xFFF)), BigEndian);
            WriteU32(Buf, StatOff + 4, N.Uid, BigEndian);
            WriteU32(Buf, StatOff + 8, N.Gid, BigEndian);
            uint MTime = ToUnix(N.Modified);
            WriteU32(Buf, StatOff + 12, MTime, BigEndian);
            WriteU32(Buf, StatOff + 16, MTime, BigEndian);
        }

        private void WriteUnit(EfsUnit Unit, int PhysicalIndex, bool Spare)
        {
            var Buf = new byte[UnitSize];
            for (int I = 0; I < Buf.Length; I++)
                Buf[I] = 0xFF;
            int UnitOff = checked(PhysicalIndex * UnitSize);
            if (Spare)
            {
                byte[] Info = BuildUnitInfoText(PhysicalIndex);
                Buffer.BlockCopy(Info, 0, Buf, 0, Info.Length);
                int HOff = UnitSize - ExtentHeaderSize;
                uint S0 = HighBits | BasicBit | TypeSys | CondAlloc | NoSplit | NoSuper | NoNext | LastBit;
                WriteU32(Buf, HOff, S0, BigEndian);
                WriteU32(Buf, HOff + 4, 0xFFFFFFFFu, BigEndian);
                WriteU32(Buf, HOff + 8, 0xFFFFFFFFu, BigEndian);
                for (int I = 12; I < 18; I++)
                    Buf[HOff + I] = 0xFF;
                Buf[HOff + 18] = 0xFF;
                Buf[HOff + 19] = 0;
                WriteU16(Buf, HOff + 20, 0, BigEndian);
                WriteU16(Buf, HOff + 22, 16, BigEndian);
                WriteU16(Buf, HOff + 24, 0xFFFF, BigEndian);
                WriteU16(Buf, HOff + 26, 0xFFFF, BigEndian);
                WriteU16(Buf, HOff + 28, 0xFFFF, BigEndian);
                WriteU16(Buf, HOff + 30, 0xFFFF, BigEndian);
                Buffer.BlockCopy(Buf, 0, Image, UnitOff, UnitSize);
                return;
            }

            foreach (EfsExtent Ext in Unit.Extents)
            {
                int TextLen = Ext.Text?.Length ?? 0;
                if ((TextLen > 0) && (Ext.TextOffset + TextLen <= Buf.Length))
                    Buffer.BlockCopy(Ext.Text, 0, Buf, Ext.TextOffset, TextLen);
                int HOff = UnitSize - ExtentHeaderSize * (Ext.Index + 1);
                bool NoNextBit = Ext.NextExtent == null;
                bool Last = Ext.Index == Unit.Extents.Count - 1;
                uint S0 = HighBits | BasicBit | Ext.TypeBits | CondAlloc | NoSplit | NoSuper |
                    (NoNextBit ? NoNext : 0u) | (Last ? LastBit : 0u);
                WriteU32(Buf, HOff, S0, BigEndian);
                WriteU32(Buf, HOff + 4, S0, BigEndian);
                WriteU32(Buf, HOff + 8, S0, BigEndian);
                for (int I = 12; I < 18; I++)
                    Buf[HOff + I] = 0xFF;
                Buf[HOff + 18] = 0xFF;
                long Shifted = (long)Ext.TextOffset >> AlignPow2;
                Buf[HOff + 19] = (byte)((Shifted >> 16) & 0xFF);
                WriteU16(Buf, HOff + 20, (uint)(Shifted & 0xFFFF), BigEndian);
                WriteU16(Buf, HOff + 22, (uint)TextLen, BigEndian);
                ushort NextLogi = 0xFFFF, NextIndex = 0xFFFF;
                if (Ext.NextExtent != null)
                    Ext.NextExtent.GetPtr(out NextLogi, out NextIndex);
                WriteU16(Buf, HOff + 24, NextLogi, BigEndian);
                WriteU16(Buf, HOff + 26, NextIndex, BigEndian);
                WriteU16(Buf, HOff + 28, 0xFFFF, BigEndian);
                WriteU16(Buf, HOff + 30, 0xFFFF, BigEndian);
            }
            Buffer.BlockCopy(Buf, 0, Image, UnitOff, UnitSize);
        }

        private byte[] BuildImage(LinuxFilesystem Fs)
        {
            Reset();
            if ((Fs == null) || (Fs.Fs?.Root == null))
                throw new InvalidOperationException("EFS: empty filesystem tree");
            ParseOptions(Fs);
            Image = new byte[checked(UnitTotal * UnitSize)];

            Dir RootDir = Fs.Fs.Root;
            RootNode = new Node
            {
                Name = "/",
                NameBytes = new byte[] { (byte)'/' },
                Kind = NodeKind.Directory,
                Perm = RootDir.Mode & 0xFFF,
                Uid = RootDir.User,
                Gid = RootDir.Group,
                Created = RootDir.Created,
                Modified = RootDir.Modified,
                Parent = null,
                IsRoot = true,
                Content = Array.Empty<byte>()
            };
            AllNodes.Add(RootNode);
            CollectChildren(RootDir, RootNode);
            SortTree(RootNode);

            // Create dir entries for all children and data extents.
            BuildExtentsForChildren(RootNode);
            if (RootNode.Children.Count == 0)
            {
                var Empty = new EfsExtent
                {
                    Kind = EfsExtent.ExtentKind.FileData,
                    TypeBits = TypeDir,
                    Text = Array.Empty<byte>(),
                    Owner = RootNode
                };
                AllExtents.Add(Empty);
                RootNode.FirstExtent = Empty;
            }
            else
            {
                for (int I = 0; I < RootNode.Children.Count; I++)
                {
                    Node C = RootNode.Children[I];
                    C.DirEntryExtent.NextExtent = (I + 1 < RootNode.Children.Count)
                        ? RootNode.Children[I + 1].DirEntryExtent : null;
                }
                RootNode.FirstExtent = RootNode.Children[0].DirEntryExtent;
            }

            AllocateAllExtents();
            foreach (Node N in AllNodes)
                FillDirEntry(N);

            for (int I = 0; I < Units.Count; I++)
                WriteUnit(Units[I], Units[I].PhysicalIndex, false);
            for (int I = 0; I < UnitSpare; I++)
            {
                int Phys = LogicalUnits + I;
                WriteUnit(null, Phys, true);
            }
            return Image;
        }

        private void Reset()
        {
            FsData = null;
            Image = null;
            AllNodes.Clear();
            AllExtents.Clear();
            Units.Clear();
            RootNode = null;
            RootEntryExtent = null;
            UnitTotal = 0;
            UnitSpare = 0;
            LogicalUnits = 0;
        }

        public override bool CheckFilesystem(LinuxFilesystem Fs)
        {
            if ((Fs == null) || (Fs.Fs?.Root == null))
                return false;
            try
            {
                Reset();
                BuildImage(Fs);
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
                Reset();
                FsData = BuildImage(Fs);
            }
            catch (Exception E)
            {
                throw new InvalidOperationException(
                    "EFS writer cannot build the filesystem (check names, types, size or free space): " + E.Message, E);
            }
        }
    }
}
