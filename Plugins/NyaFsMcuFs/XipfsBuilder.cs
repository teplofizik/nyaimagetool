using System;
using System.Collections.Generic;
using System.Text;
using NyaFs.Filesystem.Universal;

namespace NyaFsMcuFs
{
    /// <summary>
    /// NuttX XIPFS builder. Produces a fresh valid on-disk volume:
    /// dual 40-byte superblocks, a four-slot metadata ring with the current
    /// generation (seq 2) plus the stale empty format generation (seq 1),
    /// 64-byte dirents, and whole-erase-block contiguous file extents.
    /// Writer geometry defaults to 512-byte read/write blocks, 4096-byte
    /// erase blocks and 64 erase blocks (preserved from a loaded image).
    /// </summary>
    public sealed class XipfsBuilder : IFilesystemBuilder
    {
        private const int DefaultBlocks = 64;
        private const int MaxNodes = 65535;

        private sealed class Node
        {
            public string Name;
            public byte[] NameBytes;
            public bool IsDirectory;
            public Node Parent;
            public List<Node> Children = new List<Node>();
            public byte[] Content = Array.Empty<byte>();
            public ushort Id;
            public ushort ParentId;
            public uint StartBlock;
            public uint BlockCount;
        }

        private readonly long TargetSize;
        private readonly int RequestedBlockSize;
        private readonly int RequestedEraseSize;
        private readonly int RequestedBlocks;
        private readonly Node Root = new Node
        {
            Name = "",
            NameBytes = Array.Empty<byte>(),
            IsDirectory = true
        };
        private string Error;

        public XipfsBuilder(long Size = 0, int BlockSize = 512, int EraseSize = 4096, int Blocks = 0)
        {
            TargetSize = Size;
            RequestedBlockSize = BlockSize;
            RequestedEraseSize = EraseSize;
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
                Error = "empty XIPFS name";
                return false;
            }
            if ((Name == ".") || (Name == ".."))
            {
                Error = $"invalid XIPFS name '{Name}'";
                return false;
            }
            if (Name.IndexOf('/') >= 0 || Name.IndexOf('\\') >= 0 || Name.IndexOf('\0') >= 0)
            {
                Error = $"invalid XIPFS name '{Name}'";
                return false;
            }
            byte[] Raw;
            try
            {
                Raw = new UTF8Encoding(false, true).GetBytes(Name);
            }
            catch
            {
                Error = $"invalid UTF-8 XIPFS name '{Name}'";
                return false;
            }
            if ((Raw.Length == 0) || (Raw.Length > XipfsImage.MaxNameLength))
            {
                Error = $"XIPFS name '{Name}' is too long (max {XipfsImage.MaxNameLength} UTF-8 bytes)";
                return false;
            }
            Bytes = Raw;
            return true;
        }

        public static bool ValidateGeometry(long TargetSize, int BlockSize, int EraseSize,
            int Blocks, out int TotalBlocks, out int MaxEntries, out string Error)
        {
            TotalBlocks = 0;
            MaxEntries = 0;
            Error = null;
            if ((BlockSize < XipfsImage.DirentSize) || (BlockSize > XipfsImage.MaxBlockSize) ||
                ((BlockSize & (BlockSize - 1)) != 0))
            {
                Error = $"xipfs.block-size must be a power of two in {XipfsImage.DirentSize}..{XipfsImage.MaxBlockSize}";
                return false;
            }
            if ((EraseSize <= BlockSize) || (EraseSize > XipfsImage.MaxEraseSize) ||
                (EraseSize % BlockSize != 0))
            {
                Error = $"xipfs.erase-size must be a multiple of block-size ({BlockSize}), " +
                        $"greater than it and at most {XipfsImage.MaxEraseSize}";
                return false;
            }
            if ((TargetSize < 0) || (TargetSize > XipfsImage.MaxSize))
            {
                Error = $"XIPFS image size is out of range (max {XipfsImage.MaxSize} bytes)";
                return false;
            }
            if (TargetSize > 0)
            {
                if ((TargetSize % EraseSize) != 0)
                {
                    Error = $"XIPFS size {TargetSize} is not a multiple of erase-size {EraseSize}";
                    return false;
                }
                long Count = TargetSize / EraseSize;
                if (Count > int.MaxValue)
                {
                    Error = "XIPFS erase block count is too large";
                    return false;
                }
                TotalBlocks = (int)Count;
                if ((Blocks > 0) && (Blocks != TotalBlocks))
                {
                    Error = $"xipfs.blocks ({Blocks}) conflicts with FsSize ({(long)TotalBlocks} erase blocks)";
                    return false;
                }
            }
            else
            {
                if (Blocks < 0)
                {
                    Error = "xipfs.blocks must be 0 (auto) or positive";
                    return false;
                }
                TotalBlocks = (Blocks > 0) ? Blocks : DefaultBlocks;
                if ((long)TotalBlocks * EraseSize > XipfsImage.MaxSize)
                {
                    Error = $"XIPFS image size ({(long)TotalBlocks * EraseSize} bytes) exceeds max {XipfsImage.MaxSize}";
                    return false;
                }
            }
            if (TotalBlocks < XipfsImage.MinBlocks)
            {
                Error = $"XIPFS volume needs at least {XipfsImage.MinBlocks} erase blocks (got {TotalBlocks})";
                return false;
            }
            MaxEntries = (EraseSize / BlockSize - 1) * (BlockSize / XipfsImage.DirentSize);
            if (MaxEntries <= 0)
            {
                Error = "XIPFS geometry has no room for directory entries";
                return false;
            }
            return true;
        }

        private static string Normalize(string Path) => XipfsImage.NormalizePath(Path);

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
                        Parent = Cur
                    };
                    Cur.Children.Add(Child);
                }
                else if (!Child.IsDirectory)
                {
                    Error = $"XIPFS path component '{Part}' is not a directory";
                    return null;
                }
                Cur = Child;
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
        }

        public void File(string Path, byte[] Content, uint User, uint Group, uint Mode)
        {
            if (Error != null)
                return;
            string[] Parts = Split(Path);
            if (Parts.Length == 0)
            {
                Fail("XIPFS file path is empty");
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
                Fail($"duplicate XIPFS path '{Normalize(Path)}'");
                return;
            }
            Parent.Children.Add(new Node
            {
                Name = Name,
                NameBytes = Bytes,
                IsDirectory = false,
                Parent = Parent,
                Content = Content ?? Array.Empty<byte>()
            });
        }

        public void SymLink(string Path, string Target, uint User, uint Group, uint Mode) =>
            Fail("XIPFS does not support symlinks");
        public void Block(string Path, uint Major, uint Minor, uint User, uint Group, uint Mode) =>
            Fail("XIPFS does not support block devices");
        public void Char(string Path, uint Major, uint Minor, uint User, uint Group, uint Mode) =>
            Fail("XIPFS does not support character devices");
        public void Fifo(string Path, uint User, uint Group, uint Mode) =>
            Fail("XIPFS does not support fifos");
        public void Socket(string Path, uint User, uint Group, uint Mode) =>
            Fail("XIPFS does not support sockets");

        private static int CompareBytes(byte[] A, byte[] B)
        {
            int Len = Math.Min(A.Length, B.Length);
            for (int I = 0; I < Len; I++)
                if (A[I] != B[I])
                    return A[I] < B[I] ? -1 : 1;
            return A.Length.CompareTo(B.Length);
        }

        private void AssignIds(Node Dir, ushort ParentId, List<Node> Ordered, ref int NextId)
        {
            Dir.Children.Sort((A, B) => CompareBytes(A.NameBytes, B.NameBytes));
            foreach (var Child in Dir.Children)
            {
                if (NextId > ushort.MaxValue)
                    throw new InvalidOperationException("XIPFS tree has too many entries (max 65535)");
                Child.Id = (ushort)NextId++;
                Child.ParentId = ParentId;
                Ordered.Add(Child);
                if (Child.IsDirectory)
                    AssignIds(Child, Child.Id, Ordered, ref NextId);
            }
        }

        private static void WriteSuperblock(byte[] Raw, int Offset, int BlockSize, int EraseSize,
            int TotalBlocks)
        {
            byte[] Sb = new byte[XipfsImage.SuperblockSize];
            XipfsImage.WriteU32(Sb, 0, XipfsImage.Magic);
            XipfsImage.WriteU32(Sb, 4, XipfsImage.Version);
            XipfsImage.WriteU32(Sb, 8, (uint)EraseSize);
            XipfsImage.WriteU32(Sb, 12, (uint)BlockSize);
            XipfsImage.WriteU32(Sb, 16, (uint)TotalBlocks);
            XipfsImage.WriteU32(Sb, 20, XipfsImage.MetaStart);
            XipfsImage.WriteU32(Sb, 24, XipfsImage.MetaBlocks);
            XipfsImage.WriteU32(Sb, 28, XipfsImage.DataStart);
            XipfsImage.WriteU32(Sb, 32, (uint)(TotalBlocks - XipfsImage.DataStart));
            XipfsImage.WriteU32(Sb, 36, XipfsImage.Crc32(Sb, 0, 36));
            Buffer.BlockCopy(Sb, 0, Raw, Offset, Sb.Length);
        }

        private static void WriteGenerationHeader(byte[] Raw, int Offset, uint Seq, uint Count,
            uint Crc)
        {
            XipfsImage.WriteU32(Raw, Offset, XipfsImage.GenMagic);
            XipfsImage.WriteU32(Raw, Offset + 4, Seq);
            XipfsImage.WriteU32(Raw, Offset + 8, Count);
            XipfsImage.WriteU32(Raw, Offset + 12, Crc);
        }

        private static void WriteGeneration(byte[] Raw, int BaseOffset, int BlockSize, uint Seq,
            List<Node> Entries)
        {
            int EntriesPerBlock = BlockSize / XipfsImage.DirentSize;
            int Body = (Entries.Count == 0) ? 0 :
                ((Entries.Count + EntriesPerBlock - 1) / EntriesPerBlock);
            byte[] Fields = new byte[12];
            XipfsImage.WriteU32(Fields, 0, XipfsImage.GenMagic);
            XipfsImage.WriteU32(Fields, 4, Seq);
            XipfsImage.WriteU32(Fields, 8, (uint)Entries.Count);
            uint Crc = XipfsImage.Crc32Part(Fields, 0, 12, 0);

            int Index = 0;
            for (int Bi = 0; Bi < Body; Bi++)
            {
                int BlockOff = BaseOffset + (Bi + 1) * BlockSize;
                for (int J = 0; J < EntriesPerBlock && Index < Entries.Count; J++, Index++)
                {
                    Node N = Entries[Index];
                    int Off = BlockOff + J * XipfsImage.DirentSize;
                    for (int K = 0; K < XipfsImage.DirentSize; K++)
                        Raw[Off + K] = 0;
                    Buffer.BlockCopy(N.NameBytes, 0, Raw, Off, N.NameBytes.Length);
                    uint Size = N.IsDirectory ? 0u : (uint)N.Content.Length;
                    uint Start = N.IsDirectory ? 0u : N.StartBlock;
                    uint Blocks = N.IsDirectory ? 0u : N.BlockCount;
                    uint Flags = N.IsDirectory ? XipfsImage.FlagDirectory : 0u;
                    XipfsImage.WriteU32(Raw, Off + 32, Size);
                    XipfsImage.WriteU32(Raw, Off + 36, Start);
                    XipfsImage.WriteU32(Raw, Off + 40, Blocks);
                    XipfsImage.WriteU32(Raw, Off + 44, Flags);
                    XipfsImage.WriteU16(Raw, Off + 48, N.Id);
                    XipfsImage.WriteU16(Raw, Off + 50, N.ParentId);
                }
                Crc = XipfsImage.Crc32Part(Raw, BlockOff, BlockSize, Crc);
            }
            WriteGenerationHeader(Raw, BaseOffset, Seq, (uint)Entries.Count, Crc);
        }

        public byte[] GetFilesystemImage()
        {
            if (Error != null)
                throw new InvalidOperationException(Error);
            if (!ValidateGeometry(TargetSize, RequestedBlockSize, RequestedEraseSize,
                RequestedBlocks, out int TotalBlocks, out int MaxEntries, out string GeometryError))
                throw new InvalidOperationException(GeometryError);
            long TotalSize = (long)TotalBlocks * RequestedEraseSize;
            if ((TotalSize > XipfsImage.MaxSize) || (TotalSize > int.MaxValue))
                throw new InvalidOperationException("XIPFS image is too large");

            var Ordered = new List<Node>();
            int NextId = 1;
            AssignIds(Root, 0, Ordered, ref NextId);
            if (Ordered.Count > MaxEntries)
                throw new InvalidOperationException(
                    $"XIPFS tree has {Ordered.Count} entries, geometry holds at most {MaxEntries}");

            int DataBlocks = TotalBlocks - XipfsImage.DataStart;
            int NextBlock = XipfsImage.DataStart;
            foreach (var N in Ordered)
            {
                if (N.IsDirectory)
                    continue;
                if (N.Content.Length > int.MaxValue)
                    throw new InvalidOperationException("XIPFS file is too large");
                long Blocks = (N.Content.Length == 0) ? 1 :
                    (((long)N.Content.Length + RequestedEraseSize - 1) / RequestedEraseSize);
                if (NextBlock + Blocks > XipfsImage.DataStart + DataBlocks)
                    throw new InvalidOperationException(
                        $"XIPFS contents do not fit in the volume's {DataBlocks} data blocks");
                N.StartBlock = (uint)NextBlock;
                N.BlockCount = (uint)Blocks;
                NextBlock += (int)Blocks;
            }

            byte[] Raw = new byte[(int)TotalSize];
            for (int I = 0; I < Raw.Length; I++)
                Raw[I] = 0xFF;

            // Dual superblocks at erase blocks 0 and 1.
            WriteSuperblock(Raw, XipfsImage.SuperblockA * RequestedEraseSize,
                RequestedBlockSize, RequestedEraseSize, TotalBlocks);
            WriteSuperblock(Raw, XipfsImage.SuperblockB * RequestedEraseSize,
                RequestedBlockSize, RequestedEraseSize, TotalBlocks);

            // Stale empty generation 1 in ring slot 0 (as after format).
            int Slot0 = (int)XipfsImage.MetaStart * RequestedEraseSize;
            byte[] EmptyFields = new byte[12];
            XipfsImage.WriteU32(EmptyFields, 0, XipfsImage.GenMagic);
            XipfsImage.WriteU32(EmptyFields, 4, 1);
            XipfsImage.WriteU32(EmptyFields, 8, 0);
            uint EmptyCrc = XipfsImage.Crc32Part(EmptyFields, 0, 12, 0);
            WriteGenerationHeader(Raw, Slot0, 1, 0, EmptyCrc);

            // Current generation 2 in ring slot 1.
            int Slot1 = (int)(XipfsImage.MetaStart + 1) * RequestedEraseSize;
            WriteGeneration(Raw, Slot1, RequestedBlockSize, 2, Ordered);

            // Contiguous data extents; the remainder of every erase block is
            // erased 0xFF, matching page writes padded with the erased value.
            foreach (var N in Ordered)
            {
                if (N.IsDirectory || N.Content.Length == 0)
                    continue;
                long Off = (long)N.StartBlock * RequestedEraseSize;
                Buffer.BlockCopy(N.Content, 0, Raw, (int)Off, N.Content.Length);
            }
            return Raw;
        }
    }
}
