using System;
using System.Collections.Generic;
using System.Text;
using NyaFs.Filesystem.Universal;

namespace NyaFsMcuFs
{
    /// <summary>
    /// NuttX MNEMOFS builder. Produces a fresh clean volume: 26-byte
    /// superblock in block 0 page 0, one erase block per directory (root in
    /// block 1, subdirectories following), packed 64-byte history-head
    /// direntries with checksums/namehash, and CTZ page chains with backward
    /// pointers for regular files. Directory metadata uses NuttX crc8 for
    /// root and folded hash for subdirectories, matching the reference code.
    /// </summary>
    public sealed class MnemoFsBuilder : IFilesystemBuilder, IFilesystemTimeBuilder
    {
        private const int DefaultBlocks = 32;
        private const long MaxEraseSize = 16L * 1024 * 1024;

        private sealed class Node
        {
            public string Name;
            public byte[] NameBytes;
            public bool IsDirectory;
            public Node Parent;
            public List<Node> Children = new List<Node>();
            public byte[] Content = Array.Empty<byte>();
            public uint Perms;
            public ulong CTime;
            public ulong MTime;
            public int DirBlock;
            public uint HeadPage;
            public int HeadIndex;
            public uint[] Pages;
        }

        private readonly long TargetSize;
        private readonly int RequestedPageSize;
        private readonly int RequestedPagesPerBlock;
        private readonly int RequestedBlocks;
        private readonly Node Root = new Node
        {
            Name = "",
            NameBytes = Array.Empty<byte>(),
            IsDirectory = true,
            Perms = MnemoFsImage.DefaultRootMode
        };
        private string Error;

        public MnemoFsBuilder(long Size = 0, int PageSize = 512, int PagesPerBlock = 16,
            int Blocks = 0)
        {
            TargetSize = Size;
            RequestedPageSize = PageSize;
            RequestedPagesPerBlock = PagesPerBlock;
            RequestedBlocks = Blocks;
        }

        private void Fail(string Message)
        {
            if (Error == null)
                Error = Message;
        }

        public static bool ValidateName(string Name, out byte[] Bytes, out string Error)
        {
            Bytes = null;
            Error = null;
            if (string.IsNullOrEmpty(Name))
            {
                Error = "empty MNEMOFS name";
                return false;
            }
            if ((Name == ".") || (Name == ".."))
            {
                Error = $"invalid MNEMOFS name '{Name}'";
                return false;
            }
            if (Name.IndexOf('/') >= 0 || Name.IndexOf('\\') >= 0 || Name.IndexOf('\0') >= 0)
            {
                Error = $"invalid MNEMOFS name '{Name}'";
                return false;
            }
            byte[] Raw;
            try
            {
                Raw = new UTF8Encoding(false, true).GetBytes(Name);
            }
            catch
            {
                Error = $"invalid UTF-8 MNEMOFS name '{Name}'";
                return false;
            }
            if ((Raw.Length == 0) || (Raw.Length > MnemoFsImage.MaxNameLength))
            {
                Error = $"MNEMOFS name '{Name}' is too long (max {MnemoFsImage.MaxNameLength} UTF-8 bytes)";
                return false;
            }
            Bytes = Raw;
            return true;
        }

        public static bool ValidateGeometry(long TargetSize, int PageSize, int PagesPerBlock,
            int Blocks, out int TotalBlocks, out int EraseSize, out string Error)
        {
            TotalBlocks = 0;
            EraseSize = 0;
            Error = null;
            if ((PageSize < MnemoFsImage.DirentSize) || (PageSize > MnemoFsImage.MaxPageSize) ||
                ((PageSize & (PageSize - 1)) != 0))
            {
                Error = $"mnemofs.page-size must be a power of two in {MnemoFsImage.DirentSize}..{MnemoFsImage.MaxPageSize}";
                return false;
            }
            if ((PagesPerBlock < MnemoFsImage.MinPagesPerBlock) || (PagesPerBlock > 65536))
            {
                Error = $"mnemofs.pages-per-block must be in {MnemoFsImage.MinPagesPerBlock}..65536";
                return false;
            }
            long Erase = (long)PageSize * PagesPerBlock;
            if ((Erase <= PageSize) || (Erase > MaxEraseSize) || (Erase > Int32.MaxValue))
            {
                Error = $"MNEMOFS erase block size ({Erase} bytes) is out of range";
                return false;
            }
            EraseSize = (int)Erase;
            if ((TargetSize < 0) || (TargetSize > MnemoFsImage.MaxSize))
            {
                Error = $"MNEMOFS image size is out of range (max {MnemoFsImage.MaxSize} bytes)";
                return false;
            }
            if (TargetSize > 0)
            {
                if ((TargetSize % EraseSize) != 0)
                {
                    Error = $"MNEMOFS size {TargetSize} is not a multiple of erase-size {EraseSize}";
                    return false;
                }
                long Count = TargetSize / EraseSize;
                if (Count > Int32.MaxValue)
                {
                    Error = "MNEMOFS block count is too large";
                    return false;
                }
                TotalBlocks = (int)Count;
                if ((Blocks > 0) && (Blocks != TotalBlocks))
                {
                    Error = $"mnemofs.blocks ({Blocks}) conflicts with FsSize ({(long)TotalBlocks} erase blocks)";
                    return false;
                }
            }
            else
            {
                if (Blocks < 0)
                {
                    Error = "mnemofs.blocks must be 0 (auto) or positive";
                    return false;
                }
                TotalBlocks = (Blocks > 0) ? Blocks : DefaultBlocks;
                if ((long)TotalBlocks * EraseSize > MnemoFsImage.MaxSize)
                {
                    Error = $"MNEMOFS image size ({(long)TotalBlocks * EraseSize} bytes) exceeds max {MnemoFsImage.MaxSize}";
                    return false;
                }
            }
            if (TotalBlocks < 2)
            {
                Error = $"MNEMOFS volume needs at least 2 erase blocks (got {TotalBlocks})";
                return false;
            }
            return true;
        }

        private static string Normalize(string Path) => MnemoFsImage.NormalizePath(Path);

        private static string[] Split(string Path)
        {
            string P = Normalize(Path);
            if (P.Length == 0)
                return Array.Empty<string>();
            return P.Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries);
        }

        private static Node FindChild(Node Dir, string Name)
        {
            foreach (var C in Dir.Children)
                if (C.Name == Name)
                    return C;
            return null;
        }

        private Node EnsureDirectories(string[] Parts, int Count, out string Error)
        {
            Error = null;
            Node Cur = Root;
            for (int I = 0; I < Count; I++)
            {
                string Part = Parts[I];
                if (!ValidateName(Part, out byte[] Bytes, out Error))
                    return null;
                Node Child = FindChild(Cur, Part);
                if (Child == null)
                {
                    Child = new Node
                    {
                        Name = Part,
                        NameBytes = Bytes,
                        IsDirectory = true,
                        Parent = Cur,
                        Perms = 0x1ED
                    };
                    Cur.Children.Add(Child);
                }
                else if (!Child.IsDirectory)
                {
                    Error = $"MNEMOFS path component '{Part}' is not a directory";
                    return null;
                }
                Cur = Child;
            }
            return Cur;
        }

        private Node FindNode(string Path)
        {
            string[] Parts = Split(Path);
            Node Cur = Root;
            foreach (string Part in Parts)
            {
                var E = FindChild(Cur, Part);
                if (E == null)
                    return null;
                Cur = E;
            }
            return Cur;
        }

        public void Directory(string Path, uint User, uint Group, uint Mode)
        {
            if (Error != null)
                return;
            string[] Parts = Split(Path);
            Node Dir = EnsureDirectories(Parts, Parts.Length, out string DirError);
            if (Dir == null)
            {
                Fail(DirError);
                return;
            }
            if (!Dir.IsDirectory)
                Fail($"MNEMOFS path component '{Normalize(Path)}' is not a directory");
            else if (Dir != Root)
                Dir.Perms = Mode & 0xFFFu;
        }

        public void File(string Path, byte[] Content, uint User, uint Group, uint Mode)
        {
            if (Error != null)
                return;
            string[] Parts = Split(Path);
            if (Parts.Length == 0)
            {
                Fail("MNEMOFS file path is empty");
                return;
            }
            Node Parent = EnsureDirectories(Parts, Parts.Length - 1, out string DirError);
            if (Parent == null)
            {
                Fail(DirError);
                return;
            }
            string Name = Parts[Parts.Length - 1];
            if (!ValidateName(Name, out byte[] Bytes, out string NameError))
            {
                Fail(NameError);
                return;
            }
            if (FindChild(Parent, Name) != null)
            {
                Fail($"duplicate MNEMOFS path '{Normalize(Path)}'");
                return;
            }
            Parent.Children.Add(new Node
            {
                Name = Name,
                NameBytes = Bytes,
                IsDirectory = false,
                Parent = Parent,
                Perms = Mode & 0xFFFu,
                Content = Content ?? Array.Empty<byte>()
            });
        }

        public void SymLink(string Path, string Target, uint User, uint Group, uint Mode) =>
            Fail("MNEMOFS does not support symlinks");
        public void Block(string Path, uint Major, uint Minor, uint User, uint Group, uint Mode) =>
            Fail("MNEMOFS does not support block devices");
        public void Char(string Path, uint Major, uint Minor, uint User, uint Group, uint Mode) =>
            Fail("MNEMOFS does not support character devices");
        public void Fifo(string Path, uint User, uint Group, uint Mode) =>
            Fail("MNEMOFS does not support fifos");
        public void Socket(string Path, uint User, uint Group, uint Mode) =>
            Fail("MNEMOFS does not support sockets");

        public void SetItemTimes(string Path, DateTime Created, DateTime Modified)
        {
            if (Error != null)
                return;
            Node Node = FindNode(Path);
            if ((Node == null) || (Node == Root))
                return;
            Node.CTime = ToUnix(Created);
            Node.MTime = ToUnix(Modified);
        }

        private static ulong ToUnix(DateTime T)
        {
            if (T == DateTime.MinValue)
                return 0;
            try
            {
                long Sec = new DateTimeOffset(DateTime.SpecifyKind(T, DateTimeKind.Utc))
                    .ToUnixTimeSeconds();
                if (Sec < 0)
                    return 0;
                return (ulong)Sec;
            }
            catch
            {
                return 0;
            }
        }

        private static int CompareBytes(byte[] A, byte[] B)
        {
            int Len = Math.Min(A.Length, B.Length);
            for (int I = 0; I < Len; I++)
                if (A[I] != B[I])
                    return A[I] < B[I] ? -1 : 1;
            return A.Length.CompareTo(B.Length);
        }

        private void SortTree(Node Dir)
        {
            Dir.Children.Sort((A, B) => CompareBytes(A.NameBytes, B.NameBytes));
            foreach (var C in Dir.Children)
                if (C.IsDirectory)
                    SortTree(C);
        }

        private void Collect(Node Dir, List<Node> Dirs, List<Node> Files)
        {
            if (Dir.IsDirectory)
                Dirs.Add(Dir);
            foreach (var C in Dir.Children)
            {
                if (C.IsDirectory)
                    Collect(C, Dirs, Files);
                else
                    Files.Add(C);
            }
        }

        private static int UnitsForSize(int PageSize, int Length)
        {
            if ((Length < 0) || ((ulong)Length > UInt32.MaxValue))
                throw new InvalidOperationException("MNEMOFS file is too large");
            if (!MnemoFsImage.FinalIndexFromSize(PageSize, (uint)Length, out uint Final))
                throw new InvalidOperationException("MNEMOFS file size cannot be mapped to CTZ units");
            if ((ulong)Final + 1 > Int32.MaxValue)
                throw new InvalidOperationException("MNEMOFS file has too many CTZ units");
            return (int)Final + 1;
        }

        private static void WriteDirmetaPage(byte[] Raw, long Offset, int PageSize, bool IsRoot,
            int ParentBlock)
        {
            byte[] Page = new byte[PageSize];
            Page[0] = MnemoFsImage.DirMagic;
            MnemoFsImage.WriteU32(Page, 1, (uint)ParentBlock);
            Page[5] = IsRoot ? MnemoFsImage.RootDirmetaChecksum(Page, 0)
                             : MnemoFsImage.SubdirDirmetaChecksum(Page, 0);
            Buffer.BlockCopy(Page, 0, Raw, (int)Offset, PageSize);
        }

        private static void EncodeDirent(byte[] Entry, Node Child, int EraseSize)
        {
            for (int I = 0; I < MnemoFsImage.DirentSize; I++)
                Entry[I] = 0;
            Entry[0] = MnemoFsImage.DirentMagic;
            uint RawMode = (Child.IsDirectory ? MnemoFsImage.ModeDir : MnemoFsImage.ModeReg) |
                           (Child.Perms & 0xFFFu);
            MnemoFsImage.WriteU16(Entry, 1, (ushort)RawMode);
            MnemoFsImage.WriteU32(Entry, 3, MnemoFsImage.LocationInvalid);
            MnemoFsImage.WriteU32(Entry, 7,
                Child.IsDirectory ? (uint)Child.DirBlock : Child.HeadPage);
            MnemoFsImage.WriteU16(Entry, 11,
                MnemoFsImage.NameHash(Child.NameBytes, Child.NameBytes.Length));
            Buffer.BlockCopy(Child.NameBytes, 0, Entry, 13, Child.NameBytes.Length);
            MnemoFsImage.WriteU64(Entry, 43, Child.CTime);
            MnemoFsImage.WriteU64(Entry, 51, Child.MTime);
            MnemoFsImage.WriteU32(Entry, 59,
                Child.IsDirectory ? (uint)EraseSize : (uint)Child.Content.Length);
            Entry[63] = MnemoFsImage.FoldedHash8(Entry, 0, MnemoFsImage.DirentSize - 1);
        }

        public byte[] GetFilesystemImage()
        {
            if (Error != null)
                throw new InvalidOperationException(Error);
            if (!ValidateGeometry(TargetSize, RequestedPageSize, RequestedPagesPerBlock,
                RequestedBlocks, out int TotalBlocks, out int EraseSize, out string GeometryError))
                throw new InvalidOperationException(GeometryError);
            long TotalSize = (long)TotalBlocks * EraseSize;
            if ((TotalSize > MnemoFsImage.MaxSize) || (TotalSize > Int32.MaxValue))
                throw new InvalidOperationException("MNEMOFS image is too large");

            int PageSize = RequestedPageSize;
            int PagesPerBlock = RequestedPagesPerBlock;
            int EntriesPerPage = PageSize / MnemoFsImage.DirentSize;
            int DirCapacity = (PagesPerBlock - 1) * EntriesPerPage;

            SortTree(Root);
            var Dirs = new List<Node>();
            var Files = new List<Node>();
            Collect(Root, Dirs, Files);
            if (Dirs.Count > TotalBlocks - 1)
                throw new InvalidOperationException(
                    $"MNEMOFS tree needs {Dirs.Count} directory blocks, volume has {TotalBlocks - 1}");
            foreach (var D in Dirs)
            {
                if (D.Children.Count > DirCapacity)
                    throw new InvalidOperationException(
                        $"MNEMOFS directory '{((D == Root) ? "/" : D.Name)}' has {D.Children.Count} entries, block holds at most {DirCapacity}");
            }

            int NextDirBlock = 1;
            foreach (var D in Dirs)
                D.DirBlock = NextDirBlock++;

            int NextFileBlock = NextDirBlock;
            int NextPageInBlock = 0;
            int TotalAvailablePages = (TotalBlocks - NextFileBlock) * PagesPerBlock;
            int AllocatedPages = 0;
            foreach (var F in Files)
            {
                if (F.Content.Length > Int32.MaxValue)
                    throw new InvalidOperationException("MNEMOFS file is too large");
                int Units = UnitsForSize(PageSize, F.Content.Length);
                if (AllocatedPages + Units > TotalAvailablePages)
                    throw new InvalidOperationException(
                        $"MNEMOFS contents need {AllocatedPages + Units} pages, volume has {TotalAvailablePages} data pages");
                uint[] Pages = new uint[Units];
                for (int I = 0; I < Units; I++)
                {
                    Pages[I] = (uint)(NextFileBlock * PagesPerBlock + NextPageInBlock);
                    NextPageInBlock++;
                    if (NextPageInBlock == PagesPerBlock)
                    {
                        NextPageInBlock = 0;
                        NextFileBlock++;
                    }
                }
                F.Pages = Pages;
                F.HeadPage = Pages[Units - 1];
                F.HeadIndex = Units - 1;
                AllocatedPages += Units;
            }

            byte[] Raw = new byte[(int)TotalSize];
            for (int I = 0; I < Raw.Length; I++)
                Raw[I] = 0xFF;

            // Superblock page in block 0.
            byte[] SbPage = new byte[PageSize];
            MnemoFsImage.WriteU32(SbPage, 0, MnemoFsImage.Magic);
            MnemoFsImage.WriteU32(SbPage, 4, (uint)(TotalBlocks * PagesPerBlock));
            MnemoFsImage.WriteU32(SbPage, 8, (uint)PageSize);
            MnemoFsImage.WriteU32(SbPage, 12, (uint)PagesPerBlock);
            MnemoFsImage.WriteU32(SbPage, 16, (uint)TotalBlocks);
            MnemoFsImage.WriteU32(SbPage, 20, (uint)Root.DirBlock);
            MnemoFsImage.WriteU16(SbPage, 24, MnemoFsImage.FormatVersion);
            Buffer.BlockCopy(SbPage, 0, Raw, 0, PageSize);

            // Directory blocks.
            foreach (var D in Dirs)
            {
                long BaseOff = (long)D.DirBlock * EraseSize;
                WriteDirmetaPage(Raw, BaseOff, PageSize, D == Root, D == Root ? D.DirBlock : D.Parent.DirBlock);
                int PagesUsed = (D.Children.Count == 0) ? 0 :
                    ((D.Children.Count + EntriesPerPage - 1) / EntriesPerPage);
                int ChildIndex = 0;
                byte[] Entry = new byte[MnemoFsImage.DirentSize];
                for (int P = 0; P < PagesUsed; P++)
                {
                    byte[] Page = new byte[PageSize];
                    for (int I = 0; I < PageSize; I++)
                        Page[I] = 0xFF;
                    for (int S = 0; S < EntriesPerPage && ChildIndex < D.Children.Count; S++, ChildIndex++)
                    {
                        EncodeDirent(Entry, D.Children[ChildIndex], EraseSize);
                        Buffer.BlockCopy(Entry, 0, Page, S * MnemoFsImage.DirentSize,
                            MnemoFsImage.DirentSize);
                    }
                    long Off = BaseOff + (long)(P + 1) * PageSize;
                    Buffer.BlockCopy(Page, 0, Raw, (int)Off, PageSize);
                }
            }

            // File CTZ pages.
            foreach (var F in Files)
            {
                int Size = F.Content.Length;
                int UnitOffset = 0;
                for (int Idx = 0; Idx < F.Pages.Length; Idx++)
                {
                    byte[] Page = new byte[PageSize];
                    int DataArea = MnemoFsImage.UnitDataArea((uint)Idx, PageSize);
                    if (DataArea <= 0)
                        throw new InvalidOperationException("MNEMOFS CTZ page has no data area");
                    int Take = Math.Min(DataArea, Size - UnitOffset);
                    if (Take > 0)
                    {
                        Buffer.BlockCopy(F.Content, UnitOffset, Page, 0, Take);
                        UnitOffset += Take;
                    }
                    int NPtrs = MnemoFsImage.Nptrs((uint)Idx);
                    for (int Pow = 0; Pow < NPtrs; Pow++)
                    {
                        uint TargetIdx = (uint)Idx - (1u << Pow);
                        int Off = PageSize - (Pow + 1) * 4;
                        MnemoFsImage.WriteU32(Page, Off, F.Pages[TargetIdx]);
                    }
                    long OffPage = (long)F.Pages[Idx] * PageSize;
                    Buffer.BlockCopy(Page, 0, Raw, (int)OffPage, PageSize);
                }
                if (UnitOffset != Size)
                    throw new InvalidOperationException("MNEMOFS CTZ encoding size mismatch");
            }
            return Raw;
        }
    }
}
