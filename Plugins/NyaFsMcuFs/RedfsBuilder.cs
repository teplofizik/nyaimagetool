using System;
using System.Collections.Generic;
using System.Text;
using NyaFs.Filesystem.Universal;

namespace NyaFsMcuFs
{
    /// <summary>
    /// Tuxera Reliance Edge builder. Produces a fresh clean layout-version-5
    /// volume: master block, stale and active metaroots, inline or external
    /// allocation bitmap, doubly allocated inode blocks, INDI/DBLI pointer
    /// nodes, DIRD directory blocks and regular file data blocks.
    /// </summary>
    public sealed class RedfsBuilder : IFilesystemBuilder, IFilesystemTimeBuilder, IFilesystemHardlinkBuilder
    {
        public const int BlockSize = 4096;
        public const int MaxNameLen = 12;
        public const int DirectPointers = 4;
        public const int IndirectPointers = 32;
        public const int MinSectorSize = 128;
        public const int MaxSectorSize = 4096;
        public const int InodeEntries = (BlockSize - 60) / 4;       // 1009
        public const int IndirectEntries = (BlockSize - 20) / 4;    // 1019
        public const int MetaHeaderSize = 44;
        public const int MetaRootEntries = (BlockSize - MetaHeaderSize) * 8; // 32416
        public const int ImapNodeEntries = (BlockSize - 16) * 8;    // 32640
        public const int DirentSize = 16;
        public const int DirentsPerBlock = (BlockSize - 16) / DirentSize; // 255
        public const int MetaSequence = 1;
        public const int ActiveMetarootSequence = 2;
        public const int StaleMetarootSequence = 0;
        public const int MasterSequence = 3;

        private sealed class EntryRef
        {
            public string Name;
            public Node Target;
        }

        private sealed class Node
        {
            public bool IsDirectory;
            public bool IsSymLink;
            public string Name;
            public Node Parent;
            public List<EntryRef> Entries = new List<EntryRef>();
            public byte[] Content = Array.Empty<byte>();
            public string Target;
            public uint User;
            public uint Group;
            public uint Perms;
            public uint ModTime;
            public uint Inode;
            public uint ParentInode;
            public uint NLink;
            public ushort RawMode;

            // Filled during serialization.
            public ulong StoredSize;
            public uint StoredBlocks;
            public uint[] InodePointers;
        }

        private readonly long TargetSize;
        private readonly int RequestedInodes;
        private readonly int SectorSize;
        private readonly Node Root;
        private string Error;

        public RedfsBuilder(long Size = 0, int Inodes = 0, int SectorSize = 512)
        {
            TargetSize = Size;
            RequestedInodes = Inodes;
            this.SectorSize = SectorSize;
            Root = new Node { Name = "", IsDirectory = true, Perms = 0x1FF };
        }

        private void Fail(string Message)
        {
            if (Error == null)
                Error = Message;
        }

        public static bool ValidateName(string Name, out string Error)
        {
            Error = null;
            if (string.IsNullOrEmpty(Name))
            {
                Error = "empty Reliance Edge name";
                return false;
            }
            if ((Name == ".") || (Name == ".."))
            {
                Error = $"invalid Reliance Edge name '{Name}'";
                return false;
            }
            if (Name.IndexOf('/') >= 0 || Name.IndexOf('\\') >= 0 || Name.IndexOf('\0') >= 0)
            {
                Error = $"invalid Reliance Edge name '{Name}'";
                return false;
            }
            int Length;
            try
            {
                Length = Encoding.UTF8.GetBytes(Name).Length;
            }
            catch
            {
                Error = $"invalid UTF-8 Reliance Edge name '{Name}'";
                return false;
            }
            if (Length > MaxNameLen)
            {
                Error = $"Reliance Edge name '{Name}' is too long (max {MaxNameLen} UTF-8 bytes)";
                return false;
            }
            return true;
        }

        private static string Normalize(string Path) => RedfsImage.NormalizePath(Path);

        private static string[] Split(string Path)
        {
            string P = Normalize(Path);
            if (P.Length == 0)
                return Array.Empty<string>();
            return P.Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries);
        }

        private static EntryRef FindEntry(Node Dir, string Name)
        {
            foreach (var E in Dir.Entries)
                if (E.Name == Name)
                    return E;
            return null;
        }

        private Node FindNode(string Path)
        {
            string[] Parts = Split(Path);
            Node Cur = Root;
            foreach (string Part in Parts)
            {
                if (!Cur.IsDirectory)
                    return null;
                var E = FindEntry(Cur, Part);
                if (E == null)
                    return null;
                Cur = E.Target;
            }
            return Cur;
        }

        private Node EnsureDirectories(string[] Parts, int Count, out string Error)
        {
            Error = null;
            Node Cur = Root;
            for (int I = 0; I < Count; I++)
            {
                string Part = Parts[I];
                if (!ValidateName(Part, out Error))
                    return null;
                var E = FindEntry(Cur, Part);
                if (E == null)
                {
                    if (!Cur.IsDirectory)
                    {
                        Error = "parent path is not a directory";
                        return null;
                    }
                    var Child = new Node
                    {
                        Name = Part,
                        IsDirectory = true,
                        Parent = Cur,
                        Perms = 0x1ED,
                        User = 0,
                        Group = 0
                    };
                    Cur.Entries.Add(new EntryRef { Name = Part, Target = Child });
                    Cur = Child;
                }
                else
                {
                    if (!E.Target.IsDirectory)
                    {
                        Error = $"path component '{Part}' is not a directory";
                        return null;
                    }
                    Cur = E.Target;
                }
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
            Dir.User = User;
            Dir.Group = Group;
            Dir.Perms = Mode & 0xFFF;
        }

        public void File(string Path, byte[] Content, uint User, uint Group, uint Mode)
        {
            if (Error != null)
                return;
            string[] Parts = Split(Path);
            if (Parts.Length == 0)
            {
                Fail("Reliance Edge file path is empty");
                return;
            }
            Node Parent = EnsureDirectories(Parts, Parts.Length - 1, out string DirError);
            if (Parent == null)
            {
                Fail(DirError);
                return;
            }
            string Name = Parts[Parts.Length - 1];
            if (!ValidateName(Name, out string NameError))
            {
                Fail(NameError);
                return;
            }
            if (FindEntry(Parent, Name) != null)
            {
                Fail($"duplicate Reliance Edge path '{Normalize(Path)}'");
                return;
            }
            byte[] Data = Content ?? Array.Empty<byte>();
            if (Data.Length > int.MaxValue - 1)
            {
                Fail("Reliance Edge file is too large");
                return;
            }
            var Child = new Node
            {
                Name = Name,
                Parent = Parent,
                IsDirectory = false,
                IsSymLink = false,
                Content = Data,
                User = User,
                Group = Group,
                Perms = Mode & 0xFFF
            };
            Parent.Entries.Add(new EntryRef { Name = Name, Target = Child });
        }

        public void SymLink(string Path, string Target, uint User, uint Group, uint Mode)
        {
            if (Error != null)
                return;
            if (Target == null)
            {
                Fail("Reliance Edge symlink target is null");
                return;
            }
            if (Target.IndexOf('\0') >= 0)
            {
                Fail("Reliance Edge symlink target contains NUL");
                return;
            }
            string[] Parts = Split(Path);
            if (Parts.Length == 0)
            {
                Fail("Reliance Edge symlink path is empty");
                return;
            }
            Node Parent = EnsureDirectories(Parts, Parts.Length - 1, out string DirError);
            if (Parent == null)
            {
                Fail(DirError);
                return;
            }
            string Name = Parts[Parts.Length - 1];
            if (!ValidateName(Name, out string NameError))
            {
                Fail(NameError);
                return;
            }
            if (FindEntry(Parent, Name) != null)
            {
                Fail($"duplicate Reliance Edge path '{Normalize(Path)}'");
                return;
            }
            byte[] TargetBytes = Encoding.UTF8.GetBytes(Target);
            byte[] Content = new byte[TargetBytes.Length + 1];
            Buffer.BlockCopy(TargetBytes, 0, Content, 0, TargetBytes.Length);
            Content[TargetBytes.Length] = 0;
            var Child = new Node
            {
                Name = Name,
                Parent = Parent,
                IsDirectory = false,
                IsSymLink = true,
                Target = Target,
                Content = Content,
                User = User,
                Group = Group,
                Perms = Mode & 0xFFF
            };
            Parent.Entries.Add(new EntryRef { Name = Name, Target = Child });
        }

        public void HardLink(string Path, string TargetPath, uint User, uint Group, uint Mode)
        {
            if (Error != null)
                return;
            Node Target = FindNode(TargetPath);
            if (Target == null)
            {
                Fail($"Reliance Edge hardlink target '{TargetPath}' does not exist");
                return;
            }
            if (Target.IsDirectory)
            {
                Fail($"Reliance Edge directory '{TargetPath}' cannot be hard linked");
                return;
            }
            string[] Parts = Split(Path);
            if (Parts.Length == 0)
            {
                Fail("Reliance Edge hardlink path is empty");
                return;
            }
            Node Parent = NeedExistingParent(Parts, out string ParentError);
            if (Parent == null)
            {
                Fail(ParentError);
                return;
            }
            string Name = Parts[Parts.Length - 1];
            if (!ValidateName(Name, out string NameError))
            {
                Fail(NameError);
                return;
            }
            if (FindEntry(Parent, Name) != null)
            {
                Fail($"duplicate Reliance Edge path '{Normalize(Path)}'");
                return;
            }
            Parent.Entries.Add(new EntryRef { Name = Name, Target = Target });
        }

        private Node NeedExistingParent(string[] Parts, out string ParentError)
        {
            ParentError = null;
            Node Cur = Root;
            for (int I = 0; I < Parts.Length - 1; I++)
            {
                var E = FindEntry(Cur, Parts[I]);
                if ((E == null) || !E.Target.IsDirectory)
                {
                    ParentError = $"Reliance Edge parent directory for '{string.Join("/", Parts)}' does not exist";
                    return null;
                }
                Cur = E.Target;
            }
            return Cur;
        }

        public void Block(string Path, uint Major, uint Minor, uint User, uint Group, uint Mode) =>
            Fail("Reliance Edge does not support block devices");
        public void Char(string Path, uint Major, uint Minor, uint User, uint Group, uint Mode) =>
            Fail("Reliance Edge does not support character devices");
        public void Fifo(string Path, uint User, uint Group, uint Mode) =>
            Fail("Reliance Edge does not support fifos");
        public void Socket(string Path, uint User, uint Group, uint Mode) =>
            Fail("Reliance Edge does not support sockets");

        public void SetItemTimes(string Path, DateTime Created, DateTime Modified)
        {
            if (Error != null)
                return;
            Node Node = FindNode(Path);
            if (Node == null)
                return;
            DateTime T = (Modified != DateTime.MinValue) ? Modified : Created;
            if (T == DateTime.MinValue)
                return;
            long Sec;
            try
            {
                Sec = new DateTimeOffset(DateTime.SpecifyKind(T, DateTimeKind.Utc)).ToUnixTimeSeconds();
            }
            catch
            {
                return;
            }
            if (Sec < 0)
                Sec = 0;
            if (Sec > UInt32.MaxValue)
                Sec = UInt32.MaxValue;
            Node.ModTime = (uint)Sec;
        }

        private static int CompareName(string A, string B)
        {
            byte[] X = Encoding.UTF8.GetBytes(A);
            byte[] Y = Encoding.UTF8.GetBytes(B);
            int Len = Math.Min(X.Length, Y.Length);
            for (int I = 0; I < Len; I++)
                if (X[I] != Y[I])
                    return X[I] < Y[I] ? -1 : 1;
            return X.Length.CompareTo(Y.Length);
        }

        private static int CountIndirectMetaNodes(int DataBlocks, out int DindirNodes)
        {
            DindirNodes = 0;
            if (DataBlocks <= DirectPointers)
                return 0;
            long Rem = DataBlocks - DirectPointers;
            long MainCap = (long)IndirectPointers * IndirectEntries;
            if (Rem <= MainCap)
                return (int)((Rem + IndirectEntries - 1) / IndirectEntries);
            Rem -= MainCap;
            long DindirCap = (long)IndirectEntries * IndirectEntries;
            long IndCount = IndirectPointers;
            while (Rem > 0)
            {
                DindirNodes++;
                long Chunk = Math.Min(Rem, DindirCap);
                IndCount += (Chunk + IndirectEntries - 1) / IndirectEntries;
                Rem -= Chunk;
                if ((long)DirectPointers + IndirectPointers + DindirNodes > InodeEntries)
                    throw new InvalidOperationException("Reliance Edge file exceeds maximum inode size");
            }
            return (int)IndCount;
        }

        private static long DirSizeForEntries(int Entries, out int Blocks)
        {
            if (Entries == 0)
            {
                Blocks = 0;
                return 0;
            }
            Blocks = (Entries + DirentsPerBlock - 1) / DirentsPerBlock;
            int Last = Entries - (Blocks - 1) * DirentsPerBlock;
            return (long)(Blocks - 1) * BlockSize + 16L + Last * DirentSize;
        }

        private static long NodeDataSize(Node N)
        {
            if (N.IsDirectory)
                return 0;
            return N.Content.LongLength;
        }

        private void ComputeLayout(long InodeCount, int BlockCount, long TotalAllocBlocks,
            out bool ImapInline, out long ImapNodeCount, out int InodeTableStart,
            out int FirstAllocable)
        {
            ImapInline = ((long)BlockCount - 3) <= MetaRootEntries;
            ImapNodeCount = 0;
            InodeTableStart = 3;
            if (!ImapInline)
            {
                long Denom = (long)ImapNodeEntries + 2;
                ImapNodeCount = ((long)BlockCount - 3 + Denom - 1) / Denom;
                if (ImapNodeCount > MetaRootEntries)
                    throw new InvalidOperationException("Reliance Edge volume is too large for the external imap");
                InodeTableStart = (int)(3 + ImapNodeCount * 2);
            }
            long First = (long)InodeTableStart + InodeCount * 2;
            if (First > BlockCount)
                throw new InvalidOperationException(
                    "Reliance Edge inode table does not fit in the image size");
            FirstAllocable = (int)First;
            if (First + TotalAllocBlocks > BlockCount)
                throw new InvalidOperationException(
                    "Reliance Edge filesystem contents do not fit in the image size");
        }

        private static uint AllocBlock(List<uint> Allocated, ref int NextAlloc, int BlockCount)
        {
            if (NextAlloc >= BlockCount)
                throw new InvalidOperationException("Reliance Edge volume ran out of blocks");
            uint B = (uint)NextAlloc++;
            Allocated.Add(B);
            return B;
        }

        private static void FinalizeNode(byte[] Block, uint Signature, ulong Sequence, int BlockSize)
        {
            RedfsImage.WriteU32(Block, 0, Signature);
            RedfsImage.WriteU64(Block, 8, Sequence);
            uint Crc = RedfsImage.Crc32(Block, 8, BlockSize - 8);
            RedfsImage.WriteU32(Block, 4, Crc);
        }

        private void WriteNodeData(byte[] Raw, Node N, List<uint> Allocated, ref int NextAlloc,
            int BlockCount)
        {
            if (N.IsDirectory)
            {
                int DataBlocks = (N.Entries.Count == 0) ? 0 :
                    (N.Entries.Count + DirentsPerBlock - 1) / DirentsPerBlock;
                var DataBlockNumbers = new uint[DataBlocks];
                for (int B = 0; B < DataBlocks; B++)
                {
                    byte[] Block = new byte[BlockSize];
                    int Start = B * DirentsPerBlock;
                    int Count = Math.Min(DirentsPerBlock, N.Entries.Count - Start);
                    for (int I = 0; I < Count; I++)
                    {
                        var E = N.Entries[Start + I];
                        int Off = 16 + I * DirentSize;
                        RedfsImage.WriteU32(Block, Off, E.Target.Inode);
                        byte[] NameBytes = Encoding.UTF8.GetBytes(E.Name);
                        Buffer.BlockCopy(NameBytes, 0, Block, Off + 4, NameBytes.Length);
                    }
                    FinalizeNode(Block, RedfsImage.SigDirectory, MetaSequence, BlockSize);
                    uint Phys = AllocBlock(Allocated, ref NextAlloc, BlockCount);
                    Buffer.BlockCopy(Block, 0, Raw, (int)Phys * BlockSize, BlockSize);
                    DataBlockNumbers[B] = Phys;
                }
                N.StoredBlocks = (uint)DataBlocks;
                N.StoredSize = (ulong)DirSizeForEntries(N.Entries.Count, out _);
                BuildPointers(N, DataBlockNumbers, Raw, Allocated, ref NextAlloc, BlockCount);
                return;
            }

            if (N.Content.Length == 0)
            {
                N.StoredBlocks = 0;
                N.StoredSize = 0;
                N.InodePointers = new uint[InodeEntries];
                return;
            }
            int Blocks = (N.Content.Length + BlockSize - 1) / BlockSize;
            var DataBlocks2 = new uint[Blocks];
            for (int B = 0; B < Blocks; B++)
            {
                byte[] Block = new byte[BlockSize];
                int Copy = Math.Min(BlockSize, N.Content.Length - B * BlockSize);
                Buffer.BlockCopy(N.Content, B * BlockSize, Block, 0, Copy);
                uint Phys = AllocBlock(Allocated, ref NextAlloc, BlockCount);
                Buffer.BlockCopy(Block, 0, Raw, (int)Phys * BlockSize, BlockSize);
                DataBlocks2[B] = Phys;
            }
            N.StoredBlocks = (uint)Blocks;
            N.StoredSize = (ulong)N.Content.Length;
            BuildPointers(N, DataBlocks2, Raw, Allocated, ref NextAlloc, BlockCount);
        }

        private static void WriteMetaBlock(byte[] Raw, uint BlockNumber, byte[] Block, int BlockSize)
        {
            Buffer.BlockCopy(Block, 0, Raw, (int)BlockNumber * BlockSize, BlockSize);
        }

        private static void BuildPointers(Node N, uint[] DataBlocks, byte[] Raw,
            List<uint> Allocated, ref int NextAlloc, int BlockCount)
        {
            var Ptr = new uint[InodeEntries];
            int NData = DataBlocks.Length;
            int Direct = Math.Min(NData, DirectPointers);
            for (int I = 0; I < Direct; I++)
                Ptr[I] = DataBlocks[I];
            int DataIndex = Direct;
            if (DataIndex < NData)
            {
                long MainCap = (long)IndirectPointers * IndirectEntries;
                int MainTake = (int)Math.Min(NData - DataIndex, MainCap);
                int MainIndCount = (MainTake + IndirectEntries - 1) / IndirectEntries;
                for (int Ind = 0; Ind < MainIndCount; Ind++)
                {
                    uint IndBlock = AllocBlock(Allocated, ref NextAlloc, BlockCount);
                    Ptr[DirectPointers + Ind] = IndBlock;
                    byte[] Block = new byte[BlockSize];
                    RedfsImage.WriteU32(Block, 16, N.Inode);
                    int BaseIdx = DataIndex + Ind * IndirectEntries;
                    int Count = Math.Min(IndirectEntries, (DataIndex + MainTake) - BaseIdx);
                    for (int I = 0; I < Count; I++)
                        RedfsImage.WriteU32(Block, 20 + I * 4, DataBlocks[BaseIdx + I]);
                    FinalizeNode(Block, RedfsImage.SigIndir, MetaSequence, BlockSize);
                    WriteMetaBlock(Raw, IndBlock, Block, BlockSize);
                }
                DataIndex += MainTake;
                while (DataIndex < NData)
                {
                    // The next free double-indirect inode pointer.
                    // Count how many already used: find first zero after direct+indirect.
                    int Slot = DirectPointers + IndirectPointers;
                    while ((Slot < InodeEntries) && (Ptr[Slot] != 0))
                        Slot++;
                    if (Slot >= InodeEntries)
                        throw new InvalidOperationException("Reliance Edge file is too large for inode pointers");
                    uint DBlock = AllocBlock(Allocated, ref NextAlloc, BlockCount);
                    Ptr[Slot] = DBlock;
                    byte[] DBlockBytes = new byte[BlockSize];
                    RedfsImage.WriteU32(DBlockBytes, 16, N.Inode);
                    int Outer = 0;
                    while ((DataIndex < NData) && (Outer < IndirectEntries))
                    {
                        uint IndBlock = AllocBlock(Allocated, ref NextAlloc, BlockCount);
                        RedfsImage.WriteU32(DBlockBytes, 20 + Outer * 4, IndBlock);
                        byte[] IndBytes = new byte[BlockSize];
                        RedfsImage.WriteU32(IndBytes, 16, N.Inode);
                        int Count = Math.Min(IndirectEntries, NData - DataIndex);
                        for (int I = 0; I < Count; I++)
                            RedfsImage.WriteU32(IndBytes, 20 + I * 4, DataBlocks[DataIndex + I]);
                        FinalizeNode(IndBytes, RedfsImage.SigIndir, MetaSequence, BlockSize);
                        WriteMetaBlock(Raw, IndBlock, IndBytes, BlockSize);
                        DataIndex += Count;
                        Outer++;
                    }
                    FinalizeNode(DBlockBytes, RedfsImage.SigDindir, MetaSequence, BlockSize);
                    WriteMetaBlock(Raw, DBlock, DBlockBytes, BlockSize);
                }
            }
            N.InodePointers = Ptr;
        }

        public byte[] GetFilesystemImage()
        {
            if (Error != null)
                throw new InvalidOperationException(Error);
            if ((SectorSize < MinSectorSize) || (SectorSize > MaxSectorSize) ||
                ((SectorSize & (SectorSize - 1)) != 0))
                throw new InvalidOperationException(
                    $"Reliance Edge sector size must be a power of two in {MinSectorSize}..{MaxSectorSize}");
            if (TargetSize < 0 || TargetSize > RedfsImage.MaxSize)
                throw new InvalidOperationException(
                    $"Reliance Edge image size must be at most {RedfsImage.MaxSize} bytes");
            if (TargetSize > 0 && ((TargetSize % BlockSize) != 0))
                throw new InvalidOperationException(
                    "Reliance Edge image size must be a multiple of 4096 bytes");
            if (RequestedInodes < 0)
                throw new InvalidOperationException("Reliance Edge inode count cannot be negative");

            // Build deterministic node list (preorder, entries sorted by raw name).
            var Nodes = new List<Node>();
            int NextInode = 2;
            Root.Inode = (uint)NextInode++;
            void Walk(Node Dir)
            {
                if (!Nodes.Contains(Dir))
                    Nodes.Add(Dir);
                Dir.Entries.Sort((A, B) => CompareName(A.Name, B.Name));
                foreach (var E in Dir.Entries)
                {
                    if (E.Target.Inode == 0)
                        E.Target.Inode = (uint)NextInode++;
                    if (E.Target.IsDirectory)
                        Walk(E.Target);
                    else if (!Nodes.Contains(E.Target))
                        Nodes.Add(E.Target);
                }
            }
            Walk(Root);
            // Parent inodes and link counts.
            Root.ParentInode = 0;
            Root.NLink = 1;
            uint MaxUsedInode = 2;
            foreach (var N in Nodes)
            {
                if (N.Inode > MaxUsedInode)
                    MaxUsedInode = N.Inode;
                if (N.Parent != null)
                    N.ParentInode = N.Parent.Inode;
                if (N.IsDirectory || (N == Root))
                    N.NLink = 1;
                else
                {
                    uint Refs = 0;
                    void CountRefs(Node Dir)
                    {
                        foreach (var E in Dir.Entries)
                        {
                            if (ReferenceEquals(E.Target, N))
                                Refs++;
                            if (E.Target.IsDirectory)
                                CountRefs(E.Target);
                        }
                    }
                    CountRefs(Root);
                    N.NLink = (Refs == 0) ? 1 : Refs;
                }
            }
            int UsedInodes = (int)(MaxUsedInode - 2 + 1);
            if ((RequestedInodes > 0) && (RequestedInodes < UsedInodes))
                throw new InvalidOperationException(
                    $"Reliance Edge inode count {RequestedInodes} is smaller than required {UsedInodes}");

            long TotalAllocBlocks = 0;
            foreach (var N in Nodes)
            {
                if (N.IsDirectory)
                {
                    int DB = (N.Entries.Count == 0) ? 0 :
                        (N.Entries.Count + DirentsPerBlock - 1) / DirentsPerBlock;
                    int Ind = CountIndirectMetaNodes(DB, out int Dind);
                    TotalAllocBlocks += DB + Ind + Dind;
                }
                else
                {
                    long Size = N.Content.LongLength;
                    if (Size > (long)int.MaxValue)
                        throw new InvalidOperationException("Reliance Edge file is too large");
                    int DB = (int)((Size + BlockSize - 1) / BlockSize);
                    int Ind = CountIndirectMetaNodes(DB, out int Dind);
                    TotalAllocBlocks += DB + Ind + Dind;
                }
            }

            long InodeCount;
            long BlockCount = 0;
            if (TargetSize > 0)
            {
                BlockCount = TargetSize / BlockSize;
                if (BlockCount < 5)
                    throw new InvalidOperationException("Reliance Edge image is too small (minimum 5 blocks)");
                if (RequestedInodes > 0)
                    InodeCount = RequestedInodes;
                else
                    InodeCount = Math.Max(UsedInodes, RedfsImage.ComputeAutoInodeCount(
                        BlockCount, BlockSize, DirectPointers, IndirectPointers));
                if ((ulong)InodeCount > uint.MaxValue)
                    throw new InvalidOperationException("Reliance Edge inode count is too large");
            }
            else
            {
                InodeCount = (RequestedInodes > 0) ? RequestedInodes : Math.Max(UsedInodes, 16);
                for (int Iter = 0; Iter < 16; Iter++)
                {
                    long Denom = (long)ImapNodeEntries + 2;
                    bool InlineGuess = ((InodeCount * 2 + 3 + TotalAllocBlocks + 8) - 3) <= MetaRootEntries;
                    long ImapNodes = InlineGuess ? 0 :
                        ((InodeCount * 2 + 3 + TotalAllocBlocks + 8) - 3 + Denom - 1) / Denom;
                    long First = 3 + ImapNodes * 2 + InodeCount * 2;
                    long BlocksGuess = Math.Max(5, First + TotalAllocBlocks + 8);
                    BlockCount = BlocksGuess;
                    if (RequestedInodes == 0)
                    {
                        long Desired = Math.Max(UsedInodes,
                            RedfsImage.ComputeAutoInodeCount(BlocksGuess, BlockSize,
                                DirectPointers, IndirectPointers));
                        if (Desired > InodeCount)
                        {
                            InodeCount = Desired;
                            continue;
                        }
                    }
                    break;
                }
                if ((ulong)InodeCount > uint.MaxValue)
                    throw new InvalidOperationException("Reliance Edge inode count is too large");
            }
            if ((ulong)InodeCount > uint.MaxValue)
                throw new InvalidOperationException("Reliance Edge inode count is too large");
            if (BlockCount > int.MaxValue)
                throw new InvalidOperationException("Reliance Edge image has too many blocks");
            if (BlockCount * BlockSize > RedfsImage.MaxSize)
                throw new InvalidOperationException("Reliance Edge image is too large");

            bool ImapInline;
            long ImapNodeCountLong;
            int InodeTableStart;
            int FirstAllocable;
            ComputeLayout(InodeCount, (int)BlockCount, TotalAllocBlocks,
                out ImapInline, out ImapNodeCountLong, out InodeTableStart, out FirstAllocable);

            byte[] Raw = new byte[(int)BlockCount * BlockSize];
            var Allocated = new List<uint>();
            int NextAlloc = FirstAllocable;
            foreach (var N in Nodes)
                WriteNodeData(Raw, N, Allocated, ref NextAlloc, (int)BlockCount);

            int ExpectedEnd = FirstAllocable + (int)TotalAllocBlocks;
            if (NextAlloc != ExpectedEnd)
                throw new InvalidOperationException(
                    $"internal Reliance Edge allocation mismatch ({NextAlloc} != {ExpectedEnd})");

            // Write active inode nodes (copy 0; the inactive copy stays zero).
            foreach (var N in Nodes)
            {
                int BlockNumber = InodeTableStart + ((int)N.Inode - 2) * 2;
                byte[] Block = new byte[BlockSize];
                RedfsImage.WriteU64(Block, 16, N.StoredSize);
                RedfsImage.WriteU32(Block, 24, N.StoredBlocks);
                RedfsImage.WriteU32(Block, 28, N.ModTime);
                RedfsImage.WriteU32(Block, 32, N.ModTime);
                RedfsImage.WriteU32(Block, 36, N.ModTime);
                RedfsImage.WriteU32(Block, 40, N.User);
                RedfsImage.WriteU32(Block, 44, N.Group);
                uint ModeType = N.IsDirectory ? RedfsImage.ModeDir :
                    (N.IsSymLink ? RedfsImage.ModeLink : RedfsImage.ModeReg);
                ushort RawMode = (ushort)(ModeType | (N.Perms & 0xFFF));
                N.RawMode = RawMode;
                RedfsImage.WriteU16(Block, 48, RawMode);
                RedfsImage.WriteU16(Block, 50, (ushort)Math.Min(N.NLink, UInt16.MaxValue));
                RedfsImage.WriteU32(Block, 52, N.ParentInode);
                RedfsImage.WriteU32(Block, 56, 0);
                uint[] Ptr = N.InodePointers ?? new uint[InodeEntries];
                for (int I = 0; I < InodeEntries; I++)
                    RedfsImage.WriteU32(Block, 60 + I * 4, Ptr[I]);
                FinalizeNode(Block, RedfsImage.SigInode, MetaSequence, BlockSize);
                WriteMetaBlock(Raw, (uint)BlockNumber, Block, BlockSize);
                Allocated.Add((uint)BlockNumber);
            }

            int SectorP2 = 0;
            while ((1 << SectorP2) < SectorSize)
                SectorP2++;
            int MetaHeader = MetaHeaderSize;
            int BlocksAllocable = (int)BlockCount - FirstAllocable;
            int UsedAllocable = 0;
            foreach (uint B in Allocated)
                if (B >= (uint)FirstAllocable)
                    UsedAllocable++;
            uint FreeBlocks = (uint)(BlocksAllocable - UsedAllocable);
            uint FreeInodes = (uint)(InodeCount - UsedInodes);
            uint AllocNext = (NextAlloc >= BlockCount) ? (uint)FirstAllocable : (uint)NextAlloc;

            // Build the external imap node copies (if needed) and the MR bitmap bytes.
            byte[] InlineBitmap = new byte[MetaRootEntries / 8];
            byte[][] ExternalNodes = null;
            if (ImapInline)
            {
                foreach (uint B in Allocated)
                {
                    int Bit = (int)B - InodeTableStart;
                    if ((Bit < 0) || (Bit >= MetaRootEntries))
                        throw new InvalidOperationException("imap bit out of range");
                    RedfsImage.BitSetRaw(InlineBitmap, Bit, true);
                }
            }
            else
            {
                int NodeCount = (int)ImapNodeCountLong;
                ExternalNodes = new byte[NodeCount][];
                int BytesPerNode = (BlockSize - 16) / 8;
                for (int I = 0; I < NodeCount; I++)
                    ExternalNodes[I] = new byte[BytesPerNode];
                foreach (uint B in Allocated)
                {
                    long Off = (long)B - InodeTableStart;
                    int Node = (int)(Off / ImapNodeEntries);
                    int Bit = (int)(Off % ImapNodeEntries);
                    if ((Node < 0) || (Node >= NodeCount))
                        throw new InvalidOperationException("external imap bit out of range");
                    RedfsImage.BitSetRaw(ExternalNodes[Node], Bit, true);
                }
                for (int Node = 0; Node < NodeCount; Node++)
                {
                    for (int Copy = 0; Copy < 2; Copy++)
                    {
                        int Phys = 3 + Node * 2 + Copy;
                        byte[] Block = new byte[BlockSize];
                        Buffer.BlockCopy(ExternalNodes[Node], 0, Block, 16, ExternalNodes[Node].Length);
                        FinalizeNode(Block, RedfsImage.SigImap, MetaSequence, BlockSize);
                        WriteMetaBlock(Raw, (uint)Phys, Block, BlockSize);
                    }
                }
            }

            // Metaroot block 1: stale state, sequence 0.
            byte[] StaleMR = new byte[BlockSize];
            RedfsImage.WriteU64(StaleMR, 8, StaleMetarootSequence);
            RedfsImage.WriteU32(StaleMR, 20, (uint)BlocksAllocable);
            RedfsImage.WriteU32(StaleMR, 24, (uint)InodeCount);
            RedfsImage.WriteU32(StaleMR, 28, (uint)FirstAllocable);
            FinishMetaroot(StaleMR, BlockSize, SectorSize);
            WriteMetaBlock(Raw, RedfsImage.FirstMetarootBlock, StaleMR, BlockSize);

            // Metaroot block 2: active committed state, sequence 2.
            byte[] ActiveMR = new byte[BlockSize];
            RedfsImage.WriteU64(ActiveMR, 8, ActiveMetarootSequence);
            RedfsImage.WriteU32(ActiveMR, 20, FreeBlocks);
            RedfsImage.WriteU32(ActiveMR, 24, FreeInodes);
            RedfsImage.WriteU32(ActiveMR, 28, AllocNext);
            if (ImapInline)
                Buffer.BlockCopy(InlineBitmap, 0, ActiveMR, MetaHeader, InlineBitmap.Length);
            FinishMetaroot(ActiveMR, BlockSize, SectorSize);
            WriteMetaBlock(Raw, RedfsImage.FirstMetarootBlock + 1, ActiveMR, BlockSize);

            // Master block, written last, sequence 3.
            byte[] Master = new byte[BlockSize];
            RedfsImage.WriteU64(Master, 8, MasterSequence);
            RedfsImage.WriteU32(Master, 16, 5); // layout POSIXIER
            Master[20] = (byte)'0';
            RedfsImage.WriteU32(Master, 28, 0);
            RedfsImage.WriteU32(Master, 32, (uint)InodeCount);
            RedfsImage.WriteU32(Master, 36, (uint)BlockCount);
            RedfsImage.WriteU16(Master, 40, (ushort)MaxNameLen);
            RedfsImage.WriteU16(Master, 42, (ushort)DirectPointers);
            RedfsImage.WriteU16(Master, 44, (ushort)IndirectPointers);
            Master[46] = 12; // 4096-byte blocks
            Master[47] = 0x3F;
            RedfsImage.WriteU16(Master, 48, 0);
            RedfsImage.WriteU16(Master, 50, RedfsImage.FeatureSymlink);
            Master[52] = (byte)SectorP2;
            FinalizeNode(Master, RedfsImage.SigMaster, MasterSequence, BlockSize);
            WriteMetaBlock(Raw, 0, Master, BlockSize);

            return Raw;
        }

        private static void FinishMetaroot(byte[] Block, int BlockSize, int SectorSize)
        {
            RedfsImage.WriteU32(Block, 0, RedfsImage.SigMetaRoot);
            // Sector CRC field is zero while both CRCs are computed.
            RedfsImage.WriteU32(Block, 16, 0);
            uint SectorCrc = RedfsImage.Crc32(Block, 8, SectorSize - 8);
            uint NodeCrc = RedfsImage.Crc32(Block, SectorSize, BlockSize - SectorSize, SectorCrc);
            RedfsImage.WriteU32(Block, 4, NodeCrc);
            RedfsImage.WriteU32(Block, 16, SectorCrc);
        }
    }
}
