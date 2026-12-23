using System;
using System.Collections.Generic;
using System.Text;
using NyaFs.Filesystem.Universal;

namespace NyaFsMcuFs
{
    /// <summary>
    /// NuttX CROMFS builder. Produces a fresh compressed read-only image with
    /// the standard 512-byte ZV LZF blocks, packed 20-byte nodes, directory
    /// chains including "."/".." hardlink nodes and read-only (0444/0555)
    /// permissions as produced by tools/gencromfs.c.
    /// </summary>
    public sealed class CromfsBuilder : IFilesystemBuilder
    {
        private const int BlockSize = 512;
        private const int LinkSize = 22;
        private const int DotDotSize = 23;
        private const uint ReadOnlyMask = 0x16D; // 0555: read + execute bits
        private const uint LinkMode = 0xA000u | ReadOnlyMask;

        private sealed class Node
        {
            public string Name;
            public byte[] NameBytes;
            public bool IsDirectory;
            public uint Perms;
            public Node Parent;
            public List<Node> Children = new List<Node>();
            public byte[] Content = Array.Empty<byte>();
            public byte[] Encoded = Array.Empty<byte>();
            public int Blocks;
            public int NodeCount;
            public long EntrySize;
            public long ContentSize;
        }

        private readonly Node Root = new Node
        {
            Name = "",
            NameBytes = Array.Empty<byte>(),
            IsDirectory = true,
            Perms = 0x1ED
        };
        private string Error;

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
                Error = "empty CROMFS name";
                return false;
            }
            if ((Name == ".") || (Name == ".."))
            {
                Error = $"invalid CROMFS name '{Name}'";
                return false;
            }
            if (Name.IndexOf('/') >= 0 || Name.IndexOf('\\') >= 0 || Name.IndexOf('\0') >= 0)
            {
                Error = $"invalid CROMFS name '{Name}'";
                return false;
            }
            byte[] Raw;
            try
            {
                Raw = Encoding.UTF8.GetBytes(Name);
            }
            catch
            {
                Error = $"invalid UTF-8 CROMFS name '{Name}'";
                return false;
            }
            if ((Raw.Length == 0) || (Raw.Length > CromfsImage.MaxNameLength))
            {
                Error = $"CROMFS name '{Name}' is too long (max {CromfsImage.MaxNameLength} UTF-8 bytes)";
                return false;
            }
            Bytes = Raw;
            return true;
        }

        private static string Normalize(string Path) => CromfsImage.NormalizePath(Path);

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
                        Perms = 0x1ED,
                        Parent = Cur
                    };
                    Cur.Children.Add(Child);
                }
                else if (!Child.IsDirectory)
                {
                    Error = $"CROMFS path component '{Part}' is not a directory";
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
            Dir.Perms = Mode;
        }

        public void File(string Path, byte[] Content, uint User, uint Group, uint Mode)
        {
            if (Error != null)
                return;
            string[] Parts = Split(Path);
            if (Parts.Length == 0)
            {
                Fail("CROMFS file path is empty");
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
                Fail($"duplicate CROMFS path '{Normalize(Path)}'");
                return;
            }
            Parent.Children.Add(new Node
            {
                Name = Name,
                NameBytes = Bytes,
                IsDirectory = false,
                Perms = Mode,
                Parent = Parent,
                Content = Content ?? Array.Empty<byte>()
            });
        }

        public void SymLink(string Path, string Target, uint User, uint Group, uint Mode) =>
            Fail("CROMFS does not support symlinks");
        public void Block(string Path, uint Major, uint Minor, uint User, uint Group, uint Mode) =>
            Fail("CROMFS does not support block devices");
        public void Char(string Path, uint Major, uint Minor, uint User, uint Group, uint Mode) =>
            Fail("CROMFS does not support character devices");
        public void Fifo(string Path, uint User, uint Group, uint Mode) =>
            Fail("CROMFS does not support fifos");
        public void Socket(string Path, uint User, uint Group, uint Mode) =>
            Fail("CROMFS does not support sockets");

        private static int CompareBytes(byte[] A, byte[] B)
        {
            int Len = Math.Min(A.Length, B.Length);
            for (int I = 0; I < Len; I++)
                if (A[I] != B[I])
                    return A[I] < B[I] ? -1 : 1;
            return A.Length.CompareTo(B.Length);
        }

        private static byte[] EncodeContent(byte[] Content, out int BlockCount)
        {
            using var Stream = new System.IO.MemoryStream();
            BlockCount = 0;
            int Pos = 0;
            while (Pos < Content.Length)
            {
                int Len = Math.Min(BlockSize, Content.Length - Pos);
                byte[] Compressed = CromfsLzf.Compress(Content, Pos, Len);
                if ((Compressed != null) && (Compressed.Length > 0) && (Compressed.Length <= 512))
                {
                    Stream.WriteByte((byte)'Z');
                    Stream.WriteByte((byte)'V');
                    Stream.WriteByte(1);
                    Stream.WriteByte((byte)(Compressed.Length >> 8));
                    Stream.WriteByte((byte)Compressed.Length);
                    Stream.WriteByte((byte)(Len >> 8));
                    Stream.WriteByte((byte)Len);
                    Stream.Write(Compressed, 0, Compressed.Length);
                }
                else
                {
                    Stream.WriteByte((byte)'Z');
                    Stream.WriteByte((byte)'V');
                    Stream.WriteByte(0);
                    Stream.WriteByte((byte)(Len >> 8));
                    Stream.WriteByte((byte)Len);
                    Stream.Write(Content, Pos, Len);
                }
                BlockCount++;
                Pos += Len;
            }
            return Stream.ToArray();
        }

        private void Prepare(Node N, bool IsRoot, ref int BlockCount)
        {
            if (!N.IsDirectory)
            {
                if (N.Content.Length > CromfsImage.MaxSize)
                    throw new InvalidOperationException("CROMFS file is too large");
                N.Encoded = EncodeContent(N.Content, out N.Blocks);
                N.NodeCount = 1;
                BlockCount += N.Blocks;
                N.EntrySize = 20 + N.NameBytes.Length + 1 + N.Encoded.Length;
                return;
            }
            N.Children.Sort((A, B) => CompareBytes(A.NameBytes, B.NameBytes));
            long Content = LinkSize;
            if (!IsRoot)
                Content += DotDotSize;
            int Count = IsRoot ? 1 : 3; // root "." or dir node + "." + ".."
            foreach (var C in N.Children)
            {
                Prepare(C, false, ref BlockCount);
                Content += C.EntrySize;
                Count += C.NodeCount;
            }
            N.NodeCount = Count;
            N.ContentSize = Content;
            N.EntrySize = IsRoot ? Content : (20 + N.NameBytes.Length + 1 + Content);
        }

        private static void WriteNode(byte[] Image, int Offset, ushort Mode, uint NameOffset,
            uint Size, uint Peer, uint Union)
        {
            CromfsImage.WriteU16(Image, Offset, Mode);
            CromfsImage.WriteU16(Image, Offset + 2, 0);
            CromfsImage.WriteU32(Image, Offset + 4, NameOffset);
            CromfsImage.WriteU32(Image, Offset + 8, Size);
            CromfsImage.WriteU32(Image, Offset + 12, Peer);
            CromfsImage.WriteU32(Image, Offset + 16, Union);
        }

        private static void WriteName(byte[] Image, int Offset, byte[] Bytes)
        {
            Buffer.BlockCopy(Bytes, 0, Image, Offset, Bytes.Length);
            Image[Offset + Bytes.Length] = 0;
        }

        private static void WriteLink(byte[] Image, int Offset, byte[] NameBytes, uint LinkTarget,
            uint Peer)
        {
            int NameOff = Offset + 20;
            WriteNode(Image, Offset, (ushort)LinkMode, (uint)NameOff, 0, Peer, LinkTarget);
            WriteName(Image, NameOff, NameBytes);
        }

        private static readonly byte[] DotName = { (byte)'.' };
        private static readonly byte[] DotDotName = { (byte)'.', (byte)'.' };

        private void WriteDirectory(byte[] Image, Node Dir, int NodeOffset, bool IsRoot,
            int ParentContentOffset, uint NodePeer)
        {
            int ContentStart;
            if (IsRoot)
            {
                ContentStart = NodeOffset;
            }
            else
            {
                int NameOff = NodeOffset + 20;
                ushort Mode = (ushort)(CromfsImage.ModeDir | (Dir.Perms & ReadOnlyMask));
                ContentStart = NameOff + Dir.NameBytes.Length + 1;
                WriteNode(Image, NodeOffset, Mode, (uint)NameOff, 0, NodePeer, (uint)ContentStart);
                WriteName(Image, NameOff, Dir.NameBytes);
            }

            int Cur = ContentStart;
            if (IsRoot)
            {
                int First = (Dir.Children.Count == 0) ? 0 : (Cur + LinkSize);
                WriteLink(Image, Cur, DotName, (uint)Cur, (uint)First);
                Cur += LinkSize;
            }
            else
            {
                int DotAt = Cur;
                int DotDotAt = DotAt + LinkSize;
                int First = (Dir.Children.Count == 0) ? 0 : (DotDotAt + DotDotSize);
                WriteLink(Image, DotAt, DotName, (uint)DotAt, (uint)DotDotAt);
                WriteLink(Image, DotDotAt, DotDotName, (uint)ParentContentOffset, (uint)First);
                Cur += LinkSize + DotDotSize;
            }

            for (int I = 0; I < Dir.Children.Count; I++)
            {
                var Child = Dir.Children[I];
                int Next = (I == Dir.Children.Count - 1) ? 0 : (int)(Cur + Child.EntrySize);
                if (Child.IsDirectory)
                {
                    WriteDirectory(Image, Child, Cur, false, ContentStart, (uint)Next);
                }
                else
                {
                    int NameOff = Cur + 20;
                    int BlocksOff = NameOff + Child.NameBytes.Length + 1;
                    ushort Mode = (ushort)(CromfsImage.ModeReg | (Child.Perms & ReadOnlyMask));
                    WriteNode(Image, Cur, Mode, (uint)NameOff, (uint)Child.Content.Length,
                        (uint)Next, (uint)BlocksOff);
                    WriteName(Image, NameOff, Child.NameBytes);
                    if (Child.Encoded.Length > 0)
                        Buffer.BlockCopy(Child.Encoded, 0, Image, BlocksOff, Child.Encoded.Length);
                }
                Cur += (int)Child.EntrySize;
            }
        }

        public byte[] GetFilesystemImage()
        {
            if (Error != null)
                throw new InvalidOperationException(Error);
            int BlockCount = 0;
            Prepare(Root, true, ref BlockCount);
            int NodeCount = Root.NodeCount;
            if (NodeCount > UInt16.MaxValue)
                throw new InvalidOperationException("CROMFS image has too many nodes (max 65535)");
            if (BlockCount > UInt16.MaxValue)
                throw new InvalidOperationException("CROMFS image has too many blocks (max 65535)");
            long Total = (long)CromfsImage.VolumeHeaderSize + Root.EntrySize;
            if ((Total > CromfsImage.MaxSize) || (Total > int.MaxValue))
                throw new InvalidOperationException("CROMFS image is too large");

            byte[] Image = new byte[Total];
            CromfsImage.WriteU32(Image, 0, CromfsImage.Magic);
            CromfsImage.WriteU16(Image, 4, (ushort)NodeCount);
            CromfsImage.WriteU16(Image, 6, (ushort)BlockCount);
            CromfsImage.WriteU32(Image, 8, CromfsImage.VolumeHeaderSize);
            CromfsImage.WriteU32(Image, 12, (uint)Total);
            CromfsImage.WriteU32(Image, 16, BlockSize);
            WriteDirectory(Image, Root, CromfsImage.VolumeHeaderSize, true, 0, 0);
            return Image;
        }
    }
}
