using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;
using NyaFs.Filesystem.Universal;

namespace NyaFsMcuFs
{
    /// <summary>
    /// RT-Thread CROMFS builder. Produces a fresh compressed ROM image with
    /// the 256-byte CROMFSMG header, raw 16-byte-aligned directory streams and
    /// per-file zlib-compressed payloads (uncompress-compatible).
    /// </summary>
    public sealed class RtCromfsBuilder : IFilesystemBuilder
    {
        private sealed class Node
        {
            public string Name;
            public byte[] NameBytes;
            public bool IsDirectory;
            public Node Parent;
            public List<Node> Children = new List<Node>();
            public byte[] Content = Array.Empty<byte>();
            public byte[] Compressed = Array.Empty<byte>();
            public int DataLen;
            public uint DirPos;
            public uint FilePos;
        }

        private readonly Node Root = new Node
        {
            Name = "",
            NameBytes = Array.Empty<byte>(),
            IsDirectory = true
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
                Error = "empty RT-Thread CROMFS name";
                return false;
            }
            if ((Name == ".") || (Name == ".."))
            {
                Error = $"invalid RT-Thread CROMFS name '{Name}'";
                return false;
            }
            if (Name.IndexOf('/') >= 0 || Name.IndexOf('\\') >= 0 || Name.IndexOf('\0') >= 0)
            {
                Error = $"invalid RT-Thread CROMFS name '{Name}'";
                return false;
            }
            byte[] Raw;
            try
            {
                Raw = new UTF8Encoding(false, true).GetBytes(Name);
            }
            catch
            {
                Error = $"invalid UTF-8 RT-Thread CROMFS name '{Name}'";
                return false;
            }
            if ((Raw.Length == 0) || (Raw.Length > RtCromfsImage.MaxNameLength))
            {
                Error = $"RT-Thread CROMFS name '{Name}' is too long (max {RtCromfsImage.MaxNameLength} UTF-8 bytes)";
                return false;
            }
            Bytes = Raw;
            return true;
        }

        private static string Normalize(string Path) => RtCromfsImage.NormalizePath(Path);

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
                    Error = $"RT-Thread CROMFS path component '{Part}' is not a directory";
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
                Fail(DirError);
        }

        public void File(string Path, byte[] Content, uint User, uint Group, uint Mode)
        {
            if (Error != null)
                return;
            string[] Parts = Split(Path);
            if (Parts.Length == 0)
            {
                Fail("RT-Thread CROMFS file path is empty");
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
                Fail($"duplicate RT-Thread CROMFS path '{Normalize(Path)}'");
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
            Fail("RT-Thread CROMFS does not support symlinks");
        public void Block(string Path, uint Major, uint Minor, uint User, uint Group, uint Mode) =>
            Fail("RT-Thread CROMFS does not support block devices");
        public void Char(string Path, uint Major, uint Minor, uint User, uint Group, uint Mode) =>
            Fail("RT-Thread CROMFS does not support character devices");
        public void Fifo(string Path, uint User, uint Group, uint Mode) =>
            Fail("RT-Thread CROMFS does not support fifos");
        public void Socket(string Path, uint User, uint Group, uint Mode) =>
            Fail("RT-Thread CROMFS does not support sockets");

        private static int CompareBytes(byte[] A, byte[] B)
        {
            int Len = Math.Min(A.Length, B.Length);
            for (int I = 0; I < Len; I++)
                if (A[I] != B[I])
                    return A[I] < B[I] ? -1 : 1;
            return A.Length.CompareTo(B.Length);
        }

        private static byte[] Compress(byte[] Content)
        {
            using var Output = new MemoryStream();
            using (var Z = new ZLibStream(Output, CompressionLevel.Optimal, true))
                Z.Write(Content, 0, Content.Length);
            return Output.ToArray();
        }

        private void SortTree(Node Dir)
        {
            Dir.Children.Sort((A, B) => CompareBytes(A.NameBytes, B.NameBytes));
            foreach (var C in Dir.Children)
                if (C.IsDirectory)
                    SortTree(C);
        }

        private static void ComputeDirLengths(Node Dir)
        {
            int Len = 0;
            foreach (var C in Dir.Children)
            {
                Len += RtCromfsImage.DirentHeaderSize +
                       RtCromfsImage.Align16(C.NameBytes.Length);
                if (C.IsDirectory)
                    ComputeDirLengths(C);
            }
            Dir.DataLen = Len;
        }

        private static void Collect(Node Dir, List<Node> Dirs, List<Node> Files)
        {
            Dirs.Add(Dir);
            foreach (var C in Dir.Children)
            {
                if (C.IsDirectory)
                    Collect(C, Dirs, Files);
                else
                    Files.Add(C);
            }
        }

        private static long Align16(long Value) => (Value + 15) & ~15L;

        public byte[] GetFilesystemImage()
        {
            if (Error != null)
                throw new InvalidOperationException(Error);
            SortTree(Root);
            ComputeDirLengths(Root);
            var Dirs = new List<Node>();
            var Files = new List<Node>();
            Collect(Root, Dirs, Files);

            foreach (var F in Files)
            {
                if (F.Content.Length > RtCromfsImage.MaxSize)
                    throw new InvalidOperationException("RT-Thread CROMFS file is too large");
                F.Compressed = Compress(F.Content);
            }

            long Pos = RtCromfsImage.HeaderSize;
            for (int I = 0; I < Dirs.Count; I++)
            {
                var D = Dirs[I];
                D.DirPos = (uint)Pos;
                Pos += D.DataLen;
                if ((D.DataLen == 0) && (I + 1 < Dirs.Count))
                    Pos += RtCromfsImage.AlignSize;
                if (Pos > RtCromfsImage.MaxSize)
                    throw new InvalidOperationException("RT-Thread CROMFS image is too large");
            }
            foreach (var F in Files)
            {
                Pos = Align16(Pos);
                if (Pos > RtCromfsImage.MaxSize)
                    throw new InvalidOperationException("RT-Thread CROMFS image is too large");
                F.FilePos = (uint)Pos;
                Pos += F.Compressed.Length;
                if (Pos > RtCromfsImage.MaxSize)
                    throw new InvalidOperationException("RT-Thread CROMFS image is too large");
            }
            long Total = Pos;
            if ((Total > RtCromfsImage.MaxSize) || (Total > UInt32.MaxValue) ||
                (Total > Int32.MaxValue))
                throw new InvalidOperationException("RT-Thread CROMFS image is too large");

            byte[] Raw = new byte[(int)Total];
            foreach (var D in Dirs)
            {
                int Off = (int)D.DirPos;
                foreach (var C in D.Children)
                {
                    uint NameLen = (uint)C.NameBytes.Length;
                    uint FileSize = C.IsDirectory ? (uint)C.DataLen : (uint)C.Compressed.Length;
                    uint OriginSize = C.IsDirectory ? (uint)C.DataLen : (uint)C.Content.Length;
                    uint PartPos = C.IsDirectory ? C.DirPos : C.FilePos;
                    RtCromfsImage.WriteU16(Raw, Off, (ushort)(C.IsDirectory ? 1 : 0));
                    RtCromfsImage.WriteU16(Raw, Off + 2, (ushort)NameLen);
                    RtCromfsImage.WriteU32(Raw, Off + 4, FileSize);
                    RtCromfsImage.WriteU32(Raw, Off + 8, OriginSize);
                    RtCromfsImage.WriteU32(Raw, Off + 12, PartPos);
                    Buffer.BlockCopy(C.NameBytes, 0, Raw, Off + RtCromfsImage.DirentHeaderSize,
                        C.NameBytes.Length);
                    Off += RtCromfsImage.DirentHeaderSize +
                           RtCromfsImage.Align16(C.NameBytes.Length);
                }
            }
            foreach (var F in Files)
            {
                if (F.Compressed.Length > 0)
                    Buffer.BlockCopy(F.Compressed, 0, Raw, (int)F.FilePos, F.Compressed.Length);
            }
            Buffer.BlockCopy(RtCromfsImage.Magic, 0, Raw, 0, RtCromfsImage.Magic.Length);
            RtCromfsImage.WriteU32(Raw, 8, RtCromfsImage.WriterVersion);
            RtCromfsImage.WriteU32(Raw, 12, 0);
            RtCromfsImage.WriteU32(Raw, 16, (uint)Total);
            RtCromfsImage.WriteU32(Raw, 20, Root.DirPos);
            RtCromfsImage.WriteU32(Raw, 24, (uint)Root.DataLen);
            return Raw;
        }
    }
}
