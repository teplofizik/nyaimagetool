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
    /// Builds a fresh QNX ETFS (Embedded Transaction File System) image.
    /// Emits page data followed by 16-byte transaction records, a .filetable
    /// with fixed reserved fids 0..5, extension-name entries for names over
    /// 32 bytes, and one transaction page per filetable/data cluster.
    /// </summary>
    public sealed class QnxEtfsWriter : Writer
    {
        private const int TransactionSize = QnxEtfsReader.TransactionSize;
        private const int EntrySize = QnxEtfsReader.EntrySize;
        private const int ShortNameMax = QnxEtfsReader.ShortNameMax;
        private const int ExtNameMax = QnxEtfsReader.ExtNameMax;
        private const int MaxNameBytes = QnxEtfsReader.MaxNameBytes;
        private const int FirstUserFid = QnxEtfsReader.FirstUserFid;

        private const ushort TypeMask = 0xF000;
        private const ushort TypeFifo = 0x1000;
        private const ushort TypeChar = 0x2000;
        private const ushort TypeDir = 0x4000;
        private const ushort TypeBlock = 0x6000;
        private const ushort TypeReg = 0x8000;
        private const ushort TypeLink = 0xA000;
        private const ushort TypeSocket = 0xC000;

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

        private sealed class FtDesc
        {
            public bool IsExtension;
            public int MainFid = -1;
            public int Efid;
            public int Pfid;
            public uint Mode;
            public uint Uid;
            public uint Gid;
            public uint ATime;
            public uint MTime;
            public uint CTime;
            public uint Size;
            public byte[] Name = Array.Empty<byte>();
            public byte[] ExtName = Array.Empty<byte>();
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
            public int Fid = -1;
            public int ExtFid = -1;
            public Node Parent;
            public readonly List<Node> Children = new List<Node>();
            public readonly List<int> PageIndices = new List<int>();
        }

        private byte[] FsData;
        public override bool HasRawStreamData => FsData != null;
        public override byte[] RawStream => FsData;

        private int PageSize;
        private int UnitSize;
        private int TotalPages;
        private int ConfiguredPages;
        private byte[] Image;
        private int NextPage;
        private readonly List<FtDesc> FileTable = new List<FtDesc>();
        private readonly List<Node> UserNodes = new List<Node>();

        private static string ShortName(string Filename)
        {
            if (String.IsNullOrEmpty(Filename))
                return "";
            int Pos = Filename.LastIndexOf('/');
            return (Pos >= 0) ? Filename.Substring(Pos + 1) : Filename;
        }

        private static void WriteU16(byte[] B, int O, uint V)
        {
            B[O] = (byte)V;
            B[O + 1] = (byte)(V >> 8);
        }

        private static void WriteU32(byte[] B, int O, uint V)
        {
            B[O] = (byte)V;
            B[O + 1] = (byte)(V >> 8);
            B[O + 2] = (byte)(V >> 16);
            B[O + 3] = (byte)(V >> 24);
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
                case NodeKind.Directory: return TypeDir;
                case NodeKind.SymLink: return TypeLink;
                case NodeKind.Fifo: return TypeFifo;
                case NodeKind.Socket: return TypeSocket;
                case NodeKind.Character: return TypeChar;
                case NodeKind.Block: return TypeBlock;
                default: return TypeReg;
            }
        }

        private static void ValidateName(string Name, byte[] Bytes)
        {
            if (String.IsNullOrEmpty(Name) || (Bytes.Length == 0) || (Bytes.Length > MaxNameBytes))
                throw new InvalidOperationException("ETFS: invalid file name length: '" + Name + "'");
            if ((Name == ".") || (Name == ".."))
                throw new InvalidOperationException("ETFS: invalid file name '" + Name + "'");
            foreach (byte B in Bytes)
                if ((B == 0) || (B == (byte)'/') || (B == (byte)'\\'))
                    throw new InvalidOperationException("ETFS: invalid character in file name '" + Name + "'");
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
                    throw new InvalidOperationException("ETFS: duplicate name '" + Name + "' in directory");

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
                        throw new InvalidOperationException("ETFS: unsupported item type " + Item.ItemType);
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

        private int AddDesc(FtDesc Desc)
        {
            int Fid = FileTable.Count;
            FileTable.Add(Desc);
            return Fid;
        }

        private void AssignFids(Node Dir)
        {
            foreach (Node Child in Dir.Children)
            {
                int MainFid = FileTable.Count;
                var Desc = new FtDesc
                {
                    MainFid = MainFid,
                    Pfid = Dir.Fid,
                    Mode = (uint)(ModeType(Child.Kind) | (Child.Perm & 0xFFF)),
                    Uid = Child.Uid,
                    Gid = Child.Gid,
                    ATime = ToUnix(Child.Modified),
                    MTime = ToUnix(Child.Modified),
                    CTime = ToUnix(Child.Modified),
                    Size = (Child.Kind == NodeKind.File || Child.Kind == NodeKind.SymLink)
                        ? (uint)(Child.Content?.Length ?? 0) : 0u
                };
                byte[] Short = new byte[ShortNameMax];
                int ShortLen = Math.Min(ShortNameMax, Child.NameBytes.Length);
                if (ShortLen > 0)
                    Buffer.BlockCopy(Child.NameBytes, 0, Short, 0, ShortLen);
                Desc.Name = Short;
                AddDesc(Desc);
                Child.Fid = MainFid;
                UserNodes.Add(Child);

                if (Child.NameBytes.Length > ShortNameMax)
                {
                    int RestLen = Child.NameBytes.Length - ShortNameMax;
                    if (RestLen > ExtNameMax)
                        throw new InvalidOperationException("ETFS: name is too long: '" + Child.Name + "'");
                    var Ext = new byte[ExtNameMax];
                    Buffer.BlockCopy(Child.NameBytes, ShortNameMax, Ext, 0, RestLen);
                    int ExtFid = FileTable.Count;
                    AddDesc(new FtDesc
                    {
                        IsExtension = true,
                        MainFid = MainFid,
                        Pfid = MainFid,
                        Name = Ext
                    });
                    Child.ExtFid = ExtFid;
                    Desc.Efid = ExtFid;
                }
                if (Child.Kind == NodeKind.Directory)
                    AssignFids(Child);
            }
        }

        private void ParseOptions(LinuxFilesystem Fs)
        {
            string PsOpt = (Fs.GetFilesystemOption("etfs", "page-size", "1024") ?? "1024").Trim();
            int Ps;
            if (!Int32.TryParse(PsOpt, NumberStyles.Integer, CultureInfo.InvariantCulture, out Ps) ||
                ((Ps != 512) && (Ps != 1024) && (Ps != 2048) && (Ps != 4096) && (Ps != 8192) && (Ps != 16384)))
                throw new InvalidOperationException("ETFS: invalid etfs.page-size option");
            PageSize = Ps;
            UnitSize = PageSize + TransactionSize;

            if (Fs.FsSize > 0)
            {
                if ((Fs.FsSize % UnitSize) != 0)
                    throw new InvalidOperationException("ETFS: filesystem size must be a multiple of page size + 16");
                long Pages = Fs.FsSize / UnitSize;
                if ((Pages < 1) || (Pages > (Int32.MaxValue / UnitSize)))
                    throw new InvalidOperationException("ETFS: unsupported filesystem size");
                TotalPages = (int)Pages;
            }
            else
            {
                string PagesOpt = (Fs.GetFilesystemOption("etfs", "pages", "256") ?? "256").Trim();
                if (!Int32.TryParse(PagesOpt, NumberStyles.Integer, CultureInfo.InvariantCulture, out ConfiguredPages) ||
                    (ConfiguredPages < 1) || ((long)ConfiguredPages * UnitSize > Int32.MaxValue))
                    throw new InvalidOperationException("ETFS: invalid etfs.pages option");
                TotalPages = ConfiguredPages;
            }
        }

        private int AllocPage()
        {
            if (NextPage >= TotalPages)
                throw new InvalidOperationException("ETFS: filesystem is full");
            return NextPage++;
        }

        private void WritePage(int PageIndex, uint Fid, uint Cluster, byte[] DataPage)
        {
            long Off = (long)PageIndex * UnitSize;
            if ((Off < 0) || (Off + UnitSize > Image.Length))
                throw new InvalidOperationException("ETFS: page outside image");
            int O = (int)Off;
            int Copy = Math.Min(PageSize, DataPage.Length);
            if (Copy > 0)
                Buffer.BlockCopy(DataPage, 0, Image, O, Copy);
            int T = O + PageSize;
            WriteU32(Image, T, Fid);
            WriteU32(Image, T + 4, Cluster);
            WriteU16(Image, T + 8, 1);
            Image[T + 10] = 0;
            Image[T + 11] = 0;
            WriteU32(Image, T + 12, 1);
        }

        private static byte[] BuildEntry(FtDesc Desc)
        {
            var Raw = new byte[EntrySize];
            if (Desc.IsExtension)
            {
                WriteU16(Raw, 0, 0x8000);
                WriteU16(Raw, 2, (uint)(Desc.Pfid & 0xFFFF));
                if (Desc.Name != null)
                    Buffer.BlockCopy(Desc.Name, 0, Raw, 4, Math.Min(ExtNameMax, Desc.Name.Length));
                Raw[63] = 0;
                return Raw;
            }
            WriteU16(Raw, 0, (uint)(Desc.Efid & 0xFFFF));
            WriteU16(Raw, 2, (uint)(Desc.Pfid & 0xFFFF));
            WriteU32(Raw, 4, Desc.Mode);
            WriteU32(Raw, 8, Desc.Uid);
            WriteU32(Raw, 12, Desc.Gid);
            WriteU32(Raw, 16, Desc.ATime);
            WriteU32(Raw, 20, Desc.MTime);
            WriteU32(Raw, 24, Desc.CTime);
            WriteU32(Raw, 28, Desc.Size);
            if (Desc.Name != null)
                Buffer.BlockCopy(Desc.Name, 0, Raw, 32, Math.Min(ShortNameMax, Desc.Name.Length));
            return Raw;
        }

        private byte[] BuildImage(LinuxFilesystem Fs)
        {
            Reset();
            if ((Fs == null) || (Fs.Fs?.Root == null))
                throw new InvalidOperationException("ETFS: empty filesystem tree");
            ParseOptions(Fs);
            Image = new byte[checked(TotalPages * UnitSize)];
            for (int I = 0; I < Image.Length; I++)
                Image[I] = 0xFF;

            Dir RootDir = Fs.Fs.Root;
            var Root = new Node
            {
                Name = "/",
                NameBytes = new byte[] { (byte)'/' },
                Kind = NodeKind.Directory,
                Perm = RootDir.Mode & 0xFFF,
                Uid = RootDir.User,
                Gid = RootDir.Group,
                Created = RootDir.Created,
                Modified = RootDir.Modified,
                Fid = 0
            };
            CollectChildren(RootDir, Root);
            SortTree(Root);

            // Fixed fids 0..5.
            AddDesc(new FtDesc
            {
                MainFid = 0, Efid = 0, Pfid = 0,
                Mode = TypeDir | Root.Perm,
                Uid = Root.Uid, Gid = Root.Gid,
                ATime = ToUnix(Root.Modified), MTime = ToUnix(Root.Modified), CTime = ToUnix(Root.Modified),
                Size = 0, Name = Array.Empty<byte>()
            });
            AddReserved(1, ".filetable", TypeReg | 0x124, 0);
            AddReserved(2, ".badblks", TypeReg | 0x124, 0);
            AddReserved(3, ".counts", TypeReg | 0x124, 0);
            AddReserved(4, ".lost+found", TypeDir | 0x1ED, 0);
            AddReserved(5, ".reserved", TypeReg | 0x124, 0);

            AssignFids(Root);

            int FidCount = FileTable.Count;
            int FtBytes = checked(FidCount * EntrySize);
            int FtPages = (FtBytes + PageSize - 1) / PageSize;
            FileTable[1].Size = (uint)(FtPages * PageSize);
            FileTable[2].Size = (uint)PageSize;
            FileTable[3].Size = 40;
            FileTable[4].Size = 0;
            FileTable[5].Size = 0;

            // Allocate pages: filetable clusters, .badblks, .counts, then file data.
            var FtPageIndices = new List<int>();
            for (int I = 0; I < FtPages; I++)
                FtPageIndices.Add(AllocPage());
            int BadBlksPage = AllocPage();
            int CountsPage = AllocPage();
            foreach (Node N in UserNodes)
            {
                if (N.Kind != NodeKind.File && N.Kind != NodeKind.SymLink)
                    continue;
                int Len = N.Content?.Length ?? 0;
                int Clusters = (Len + PageSize - 1) / PageSize;
                for (int C = 0; C < Clusters; C++)
                    N.PageIndices.Add(AllocPage());
            }

            // Filetable image.
            var FtData = new byte[FtPages * PageSize];
            for (int I = 0; I < FtData.Length; I++)
                FtData[I] = 0xFF;
            for (int Fid = 0; Fid < FileTable.Count; Fid++)
            {
                byte[] Raw = BuildEntry(FileTable[Fid]);
                Buffer.BlockCopy(Raw, 0, FtData, Fid * EntrySize, EntrySize);
            }
            for (int Cluster = 0; Cluster < FtPages; Cluster++)
            {
                var Page = new byte[PageSize];
                Buffer.BlockCopy(FtData, Cluster * PageSize, Page, 0, PageSize);
                WritePage(FtPageIndices[Cluster], 1, (uint)Cluster, Page);
            }

            // .badblks (all 0xFF) and .counts (zero page, advertised size 40).
            var BadPage = new byte[PageSize];
            for (int I = 0; I < BadPage.Length; I++)
                BadPage[I] = 0xFF;
            WritePage(BadBlksPage, 2, 0, BadPage);
            WritePage(CountsPage, 3, 0, new byte[PageSize]);

            // File and symlink data pages.
            foreach (Node N in UserNodes)
            {
                if (N.Kind != NodeKind.File && N.Kind != NodeKind.SymLink)
                    continue;
                byte[] Content = N.Content ?? Array.Empty<byte>();
                int Clusters = (Content.Length + PageSize - 1) / PageSize;
                for (int C = 0; C < Clusters; C++)
                {
                    var Page = new byte[PageSize];
                    int Off = C * PageSize;
                    int Take = Math.Min(PageSize, Content.Length - Off);
                    if (Take > 0)
                        Buffer.BlockCopy(Content, Off, Page, 0, Take);
                    WritePage(N.PageIndices[C], (uint)N.Fid, (uint)C, Page);
                }
            }

            return Image;
        }

        private void AddReserved(int Fid, string Name, ushort Mode, uint Size)
        {
            var NameBytes = new byte[ShortNameMax];
            byte[] Text = Encoding.ASCII.GetBytes(Name);
            Buffer.BlockCopy(Text, 0, NameBytes, 0, Math.Min(ShortNameMax, Text.Length));
            var Desc = new FtDesc
            {
                MainFid = Fid, Efid = 0, Pfid = 0,
                Mode = Mode,
                ATime = 0, MTime = 0, CTime = 0,
                Size = Size,
                Name = NameBytes
            };
            AddDesc(Desc);
        }

        private void Reset()
        {
            FsData = null;
            Image = null;
            FileTable.Clear();
            UserNodes.Clear();
            NextPage = 0;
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
                    "ETFS writer cannot build the filesystem (check names, types, size or free space): " + E.Message, E);
            }
        }
    }
}
