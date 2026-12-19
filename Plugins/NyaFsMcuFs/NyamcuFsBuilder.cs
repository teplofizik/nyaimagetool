using System;
using System.Collections.Generic;
using System.Text;
using NyaFs.Filesystem.Universal;

namespace NyaFsMcuFs
{
    /// <summary>
    /// NyaMcuFs format-v1 builder. The format has no free space or allocation
    /// tables, so writing always produces a fresh deterministic image:
    ///   header | directory blocks (pre-order) | names | aligned file data.
    /// This matches the upstream tools/nmfs_gen.py layout (MIT).
    /// </summary>
    public sealed class NyamcuFsBuilder : IFilesystemBuilder
    {
        private sealed class Node
        {
            public string Name;
            public byte[] NameBytes;
            public bool IsDirectory;
            public byte[] Content;
            public uint Offset;
            public uint NameOffset;
            public List<Node> Children = new List<Node>();
        }

        private static readonly Encoding StrictUtf8 = new UTF8Encoding(false, true);

        private readonly int DataAlign;
        private readonly Node Root = new Node
        {
            Name = "",
            NameBytes = Array.Empty<byte>(),
            IsDirectory = true,
            Content = Array.Empty<byte>()
        };
        private string Error;
        private bool Prepared;
        private int ImageLength;

        public NyamcuFsBuilder(int DataAlign = 1)
        {
            this.DataAlign = DataAlign;
        }

        public void Directory(string Path, uint User, uint Group, uint Mode)
        {
            var Parts = Split(Path);
            if (Parts.Length == 0)
                return;

            var Parent = Root;
            foreach (var Name in Parts)
            {
                if (Error != null)
                    return;

                var Child = Find(Parent, Name);
                if (Child == null)
                {
                    if (!TryEncodeName(Name, out var NameBytes))
                        return;
                    Child = new Node
                    {
                        Name = Name,
                        NameBytes = NameBytes,
                        IsDirectory = true,
                        Content = Array.Empty<byte>()
                    };
                    Parent.Children.Add(Child);
                }
                else if (!Child.IsDirectory)
                {
                    Fail($"path '{Path}' conflicts with a file");
                    return;
                }
                Parent = Child;
            }
        }

        public void File(string Path, byte[] Content, uint User, uint Group, uint Mode)
        {
            var Parts = Split(Path);
            if (Parts.Length == 0)
            {
                Fail("NyaMcuFs does not support an empty file path");
                return;
            }

            var Parent = Root;
            for (var I = 0; I < Parts.Length - 1; I++)
            {
                if (Error != null)
                    return;

                var DirName = Parts[I];
                var Existing = Find(Parent, DirName);
                if (Existing == null)
                {
                    if (!TryEncodeName(DirName, out var DirBytes))
                        return;
                    Existing = new Node
                    {
                        Name = DirName,
                        NameBytes = DirBytes,
                        IsDirectory = true,
                        Content = Array.Empty<byte>()
                    };
                    Parent.Children.Add(Existing);
                }
                else if (!Existing.IsDirectory)
                {
                    Fail($"path '{Path}' conflicts with a file");
                    return;
                }
                Parent = Existing;
            }

            var Name = Parts[Parts.Length - 1];
            if (!TryEncodeName(Name, out var NameBytes))
                return;
            if (Find(Parent, Name) != null)
            {
                Fail($"duplicate NyaMcuFs path '{Normalize(Path)}'");
                return;
            }

            Parent.Children.Add(new Node
            {
                Name = Name,
                NameBytes = NameBytes,
                IsDirectory = false,
                Content = Content ?? Array.Empty<byte>()
            });
        }

        public void SymLink(string Path, string Target, uint User, uint Group, uint Mode) =>
            Fail("NyaMcuFs does not support symlinks");
        public void Block(string Path, uint Major, uint Minor, uint User, uint Group, uint Mode) =>
            Fail("NyaMcuFs does not support block devices");
        public void Char(string Path, uint Major, uint Minor, uint User, uint Group, uint Mode) =>
            Fail("NyaMcuFs does not support character devices");
        public void Fifo(string Path, uint User, uint Group, uint Mode) =>
            Fail("NyaMcuFs does not support fifos");
        public void Socket(string Path, uint User, uint Group, uint Mode) =>
            Fail("NyaMcuFs does not support sockets");

        private void Fail(string Message) => Error = Error ?? Message;

        private static string Normalize(string Path)
        {
            if (string.IsNullOrEmpty(Path))
                return "";
            Path = Path.Replace('\\', '/');
            while (Path.StartsWith("./", StringComparison.Ordinal))
                Path = Path.Substring(2);
            while (Path.Contains("//"))
                Path = Path.Replace("//", "/");
            return Path.Trim('/');
        }

        private static string[] Split(string Path)
        {
            if (string.IsNullOrEmpty(Path))
                return Array.Empty<string>();

            Path = Path.Replace('\\', '/');
            var Parts = new List<string>();
            foreach (var Part in Path.Split('/'))
            {
                if ((Part.Length == 0) || (Part == "."))
                    continue;
                if (Part == "..")
                {
                    if (Parts.Count > 0)
                        Parts.RemoveAt(Parts.Count - 1);
                    continue;
                }
                Parts.Add(Part);
            }
            return Parts.ToArray();
        }

        private static Node Find(Node Parent, string Name)
        {
            foreach (var Child in Parent.Children)
                if (Child.Name == Name)
                    return Child;
            return null;
        }

        private bool TryEncodeName(string Name, out byte[] Bytes)
        {
            Bytes = null;
            if (string.IsNullOrEmpty(Name))
            {
                Fail("NyaMcuFs entry name may not be empty");
                return false;
            }
            if ((Name == ".") || (Name == ".."))
            {
                Fail($"'{Name}' is reserved in NyaMcuFs");
                return false;
            }
            if (Name.IndexOf('/') >= 0)
            {
                Fail($"NyaMcuFs name '{Name}' contains '/'");
                return false;
            }
            if (Name.IndexOf('\0') >= 0)
            {
                Fail($"NyaMcuFs name '{Name}' contains NUL");
                return false;
            }

            try
            {
                Bytes = StrictUtf8.GetBytes(Name);
            }
            catch (EncoderFallbackException)
            {
                Fail($"NyaMcuFs name '{Name}' is not valid Unicode");
                return false;
            }

            if ((Bytes.Length == 0) || (Bytes.Length > NyamcuFsImage.MaxNameLength))
            {
                Fail($"NyaMcuFs name '{Name}' is too long (max {NyamcuFsImage.MaxNameLength} UTF-8 bytes)");
                return false;
            }
            return true;
        }

        internal bool TryValidate(out string Message)
        {
            try
            {
                Prepare();
                Message = null;
                return true;
            }
            catch (InvalidOperationException Ex)
            {
                Message = Ex.Message;
                return false;
            }
        }

        private void Prepare()
        {
            if (Prepared)
                return;
            if (Error != null)
                throw new InvalidOperationException(Error);
            if ((DataAlign < 1) || (DataAlign > 65536) || ((DataAlign & (DataAlign - 1)) != 0))
                throw new InvalidOperationException("NyaMcuFs data alignment must be a power of two from 1 to 65536");

            SortDirectory(Root);
            if (Error != null)
                throw new InvalidOperationException(Error);

            var Directories = new List<Node>();
            CollectDirectories(Root, Directories);

            long Cursor = NyamcuFsImage.HeaderSize;
            foreach (var Dir in Directories)
            {
                Dir.Offset = (uint)Cursor;
                Cursor += NyamcuFsImage.DirHeaderSize + (long)Dir.Children.Count * NyamcuFsImage.EntrySize;
                if (Cursor > UInt32.MaxValue)
                    throw new InvalidOperationException("NyaMcuFs image exceeds the 4 GiB format limit");
            }

            foreach (var Dir in Directories)
            {
                foreach (var Child in Dir.Children)
                {
                    Child.NameOffset = (uint)Cursor;
                    Cursor += Child.NameBytes.Length + 1;
                    if (Cursor > UInt32.MaxValue)
                        throw new InvalidOperationException("NyaMcuFs image exceeds the 4 GiB format limit");
                }
            }

            foreach (var Dir in Directories)
            {
                foreach (var Child in Dir.Children)
                {
                    if (Child.IsDirectory)
                        continue;

                    Cursor = AlignUp(Cursor, DataAlign);
                    Child.Offset = (uint)Cursor;
                    Cursor += Child.Content.Length;
                    if (Cursor > UInt32.MaxValue)
                        throw new InvalidOperationException("NyaMcuFs image exceeds the 4 GiB format limit");
                }
            }

            if (Cursor > Int32.MaxValue)
                throw new InvalidOperationException(
                    $"NyaMcuFs image is {Cursor} bytes; this build supports up to {Int32.MaxValue} bytes");
            ImageLength = (int)Cursor;
            Prepared = true;
        }

        private void SortDirectory(Node Dir)
        {
            Dir.Children.Sort((A, B) => CompareBytes(A.NameBytes, B.NameBytes));
            for (var I = 1; I < Dir.Children.Count; I++)
            {
                if (CompareBytes(Dir.Children[I - 1].NameBytes, Dir.Children[I].NameBytes) == 0)
                {
                    Fail($"duplicate NyaMcuFs name '{Dir.Children[I].Name}' in directory '{Dir.Name}'");
                    return;
                }
            }
            foreach (var Child in Dir.Children)
                if (Child.IsDirectory)
                    SortDirectory(Child);
        }

        private static void CollectDirectories(Node Dir, List<Node> Output)
        {
            Output.Add(Dir);
            foreach (var Child in Dir.Children)
                if (Child.IsDirectory)
                    CollectDirectories(Child, Output);
        }

        private static int CompareBytes(byte[] A, byte[] B)
        {
            var Min = Math.Min(A.Length, B.Length);
            for (var I = 0; I < Min; I++)
                if (A[I] != B[I])
                    return A[I].CompareTo(B[I]);
            return A.Length.CompareTo(B.Length);
        }

        private static long AlignUp(long Value, int Alignment)
        {
            if (Alignment <= 1)
                return Value;
            return (Value + Alignment - 1) & ~((long)Alignment - 1);
        }

        public byte[] GetFilesystemImage()
        {
            Prepare();

            var Directories = new List<Node>();
            CollectDirectories(Root, Directories);

            var Total = ImageLength;
            var Image = new byte[Total];
            WriteU32(Image, 0, NyamcuFsImage.Magic);
            WriteU16(Image, 4, (ushort)NyamcuFsImage.FormatVersion);
            WriteU16(Image, 6, (ushort)NyamcuFsImage.HeaderSize);
            WriteU32(Image, 8, (uint)Total);
            WriteU32(Image, 12, Root.Offset);
            WriteU32(Image, 16, 0);
            WriteU32(Image, 20, 0);

            foreach (var Dir in Directories)
            {
                var Offset = (int)Dir.Offset;
                WriteU32(Image, Offset, (uint)Dir.Children.Count);
                WriteU32(Image, Offset + 4, 0);
                var Position = Offset + NyamcuFsImage.DirHeaderSize;
                foreach (var Child in Dir.Children)
                {
                    WriteU32(Image, Position, Child.NameOffset);
                    WriteU32(Image, Position + 4, Child.Offset);
                    WriteU32(Image, Position + 8, Child.IsDirectory ? 0u : (uint)Child.Content.Length);
                    Image[Position + 12] = (byte)(Child.IsDirectory ? 2 : 1);
                    Position += NyamcuFsImage.EntrySize;
                }
            }

            foreach (var Dir in Directories)
            {
                foreach (var Child in Dir.Children)
                {
                    var NameOffset = (int)Child.NameOffset;
                    Buffer.BlockCopy(Child.NameBytes, 0, Image, NameOffset, Child.NameBytes.Length);
                    Image[NameOffset + Child.NameBytes.Length] = 0;
                    if (!Child.IsDirectory && (Child.Content.Length > 0))
                        Buffer.BlockCopy(Child.Content, 0, Image, (int)Child.Offset, Child.Content.Length);
                }
            }

            return Image;
        }

        private static void WriteU16(byte[] Data, int Offset, ushort Value)
        {
            Data[Offset] = (byte)Value;
            Data[Offset + 1] = (byte)(Value >> 8);
        }

        private static void WriteU32(byte[] Data, int Offset, uint Value)
        {
            Data[Offset] = (byte)Value;
            Data[Offset + 1] = (byte)(Value >> 8);
            Data[Offset + 2] = (byte)(Value >> 16);
            Data[Offset + 3] = (byte)(Value >> 24);
        }
    }
}
