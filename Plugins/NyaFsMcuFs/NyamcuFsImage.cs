using System;
using System.Collections.Generic;
using System.Text;

namespace NyaFsMcuFs
{
    /// <summary>
    /// NyaMcuFs (NyaMcuFs format version 1) read-only image parser.
    /// Reference: https://github.com/teplofizik/nyamcufs (MIT).
    ///
    /// Little-endian layout:
    ///   24-byte header: "NMFS", version (1), header_size (>=24), image_size,
    ///     root_dir_offset, flags (0), reserved (0).
    ///   directory block at an absolute offset: entry_count, reserved (0),
    ///     then 16-byte entries { name_offset, data_offset, size, type,
    ///     reserved[3] }, sorted strictly by raw name bytes. Type 1 = file,
    ///     2 = directory (size must be 0). Names are NUL-terminated UTF-8 byte
    ///     strings (1..255 bytes, no '/', not '.' or '..').
    /// No permissions, timestamps, links or special files.
    /// </summary>
    public sealed class NyamcuFsImage
    {
        public const uint Magic = 0x53464D4Eu; // bytes 'N','M','F','S'
        public const int FormatVersion = 1;
        public const int HeaderSize = 24;
        public const int DirHeaderSize = 8;
        public const int EntrySize = 16;
        public const int MaxNameLength = 255;

        private const byte TypeFile = 1;
        private const byte TypeDirectory = 2;

        public sealed class Node
        {
            public string Name;
            public string Path;
            public bool IsDirectory;
            public uint DataOffset;
            public uint Size;
            public Node[] Children;
        }

        public readonly byte[] Data;
        public readonly int Version;
        public readonly int HeaderSizeField;
        public readonly uint ImageSize;
        public readonly uint RootDirectoryOffset;
        public readonly uint Flags;
        public readonly Node Root;
        public readonly Node[] Files;
        public readonly Node[] Directories;

        private readonly Dictionary<string, Node> Lookup;

        private NyamcuFsImage(byte[] Data, int Version, int HeaderSizeField, uint ImageSize,
            uint RootDirectoryOffset, uint Flags, Node Root, Node[] Files, Node[] Directories,
            Dictionary<string, Node> Lookup)
        {
            this.Data = Data;
            this.Version = Version;
            this.HeaderSizeField = HeaderSizeField;
            this.ImageSize = ImageSize;
            this.RootDirectoryOffset = RootDirectoryOffset;
            this.Flags = Flags;
            this.Root = Root;
            this.Files = Files;
            this.Directories = Directories;
            this.Lookup = Lookup;
        }

        public int NumFiles => Files.Length;
        public int NumDirectories => Directories.Length;
        public long TotalSize => ImageSize;

        public static bool Detect(byte[] Data) => TryParse(Data) != null;

        public static NyamcuFsImage TryParse(byte[] Data)
        {
            if ((Data == null) || (Data.Length < HeaderSize))
                return null;

            if (ReadU32(Data, 0) != Magic)
                return null;

            var Version = ReadU16(Data, 4);
            var HeaderSizeField = ReadU16(Data, 6);
            if ((Version != FormatVersion) || (HeaderSizeField < HeaderSize) || (HeaderSizeField > Data.Length))
                return null;

            var ImageSize = ReadU32(Data, 8);
            var RootOffset = ReadU32(Data, 12);
            var Flags = ReadU32(Data, 16);
            var Reserved = ReadU32(Data, 20);
            if ((Flags != 0) || (Reserved != 0))
                return null;

            if ((ImageSize < (uint)HeaderSizeField) || ((ulong)ImageSize > (ulong)Data.Length))
                return null;

            if ((RootOffset < (uint)HeaderSizeField) || ((ulong)RootOffset + DirHeaderSize > (ulong)ImageSize))
                return null;

            var Limit = (int)ImageSize;
            var Visited = new HashSet<uint>();
            var Files = new List<Node>();
            var Directories = new List<Node>();
            var Lookup = new Dictionary<string, Node>(StringComparer.Ordinal);
            var Root = new Node
            {
                Name = "",
                Path = "",
                IsDirectory = true,
                DataOffset = RootOffset,
                Size = 0
            };
            Lookup[""] = Root;

            Visited.Add(RootOffset);
            var Pending = new Stack<Node>();
            Pending.Push(Root);

            while (Pending.Count > 0)
            {
                var Dir = Pending.Pop();
                var Offset = Dir.DataOffset;
                if ((Offset < (uint)HeaderSizeField) || ((ulong)Offset + DirHeaderSize > (ulong)ImageSize))
                    return null;

                var Count = ReadU32(Data, (int)Offset);
                if (ReadU32(Data, (int)Offset + 4) != 0)
                    return null;

                if ((ulong)Count * EntrySize > (ulong)ImageSize - (ulong)Offset - DirHeaderSize)
                    return null;
                if (Count > Int32.MaxValue)
                    return null;

                var CountInt = (int)Count;
                var Children = new Node[CountInt];
                uint PrevNameOffset = 0;
                var PrevNameLength = -1;

                for (var I = 0; I < CountInt; I++)
                {
                    var Entry = (int)Offset + DirHeaderSize + I * EntrySize;
                    var NameOffset = ReadU32(Data, Entry);
                    var DataOffset = ReadU32(Data, Entry + 4);
                    var Size = ReadU32(Data, Entry + 8);
                    var Type = Data[Entry + 12];
                    if ((Data[Entry + 13] != 0) || (Data[Entry + 14] != 0) || (Data[Entry + 15] != 0))
                        return null;
                    if ((Type != TypeFile) && (Type != TypeDirectory))
                        return null;

                    if (!TryReadName(Data, HeaderSizeField, ImageSize, NameOffset, out var NameLength))
                        return null;
                    if ((PrevNameLength >= 0) && (CompareNames(Data, PrevNameOffset, PrevNameLength, NameOffset, NameLength) >= 0))
                        return null;
                    PrevNameOffset = NameOffset;
                    PrevNameLength = NameLength;

                    var Name = Encoding.UTF8.GetString(Data, (int)NameOffset, NameLength);
                    var Path = (Dir.Path.Length == 0) ? Name : Dir.Path + "/" + Name;
                    var Child = new Node
                    {
                        Name = Name,
                        Path = Path,
                        IsDirectory = Type == TypeDirectory,
                        DataOffset = DataOffset,
                        Size = Size,
                        Children = Array.Empty<Node>()
                    };

                    if (Type == TypeDirectory)
                    {
                        if (Size != 0)
                            return null;
                        if ((DataOffset < (uint)HeaderSizeField) || ((ulong)DataOffset + DirHeaderSize > (ulong)ImageSize))
                            return null;
                        if (!Visited.Add(DataOffset))
                            return null;
                        Directories.Add(Child);
                        Pending.Push(Child);
                    }
                    else
                    {
                        if ((DataOffset < (uint)HeaderSizeField) || ((ulong)DataOffset > (ulong)ImageSize))
                            return null;
                        if ((ulong)Size > (ulong)ImageSize - DataOffset)
                            return null;
                        Files.Add(Child);
                    }

                    if (Lookup.ContainsKey(Path))
                        return null;
                    Lookup[Path] = Child;
                    Children[I] = Child;
                }

                Dir.Children = Children;
            }

            Files.Sort((A, B) => StringComparer.Ordinal.Compare(A.Path, B.Path));
            Directories.Sort((A, B) => StringComparer.Ordinal.Compare(A.Path, B.Path));
            return new NyamcuFsImage(Data, Version, HeaderSizeField, ImageSize, RootOffset,
                Flags, Root, Files.ToArray(), Directories.ToArray(), Lookup);
        }

        public byte[] Read(string Path)
        {
            var Node = Find(Path);
            if ((Node == null) || Node.IsDirectory)
                return null;

            var Result = new byte[(int)Node.Size];
            if (Node.Size != 0)
                Buffer.BlockCopy(Data, (int)Node.DataOffset, Result, 0, (int)Node.Size);
            return Result;
        }

        public Node Find(string Path) =>
            Lookup.TryGetValue(Normalize(Path), out var Node) ? Node : null;

        public static string Normalize(string Path)
        {
            if (String.IsNullOrEmpty(Path))
                return "";

            Path = Path.Replace('\\', '/');
            var Parts = Path.Split('/');
            var Stack = new List<string>();
            foreach (var Part in Parts)
            {
                if ((Part.Length == 0) || (Part == "."))
                    continue;
                if (Part == "..")
                {
                    if (Stack.Count > 0)
                        Stack.RemoveAt(Stack.Count - 1);
                    continue;
                }
                Stack.Add(Part);
            }
            return String.Join("/", Stack);
        }

        private static bool TryReadName(byte[] Data, int HeaderSizeField, uint ImageSize,
            uint NameOffset, out int Length)
        {
            Length = 0;
            if ((NameOffset < (uint)HeaderSizeField) || (NameOffset >= ImageSize))
                return false;

            var Terminated = false;
            var Candidate = 0;
            while (Candidate <= MaxNameLength)
            {
                if ((ulong)NameOffset + (ulong)Candidate >= ImageSize)
                    break;
                var C = Data[(int)NameOffset + Candidate];
                if (C == 0)
                {
                    Terminated = true;
                    break;
                }
                if (C == (byte)'/')
                    return false;
                Candidate++;
            }

            if (!Terminated || (Candidate == 0) || (Candidate > MaxNameLength))
                return false;

            if (((Candidate == 1) && (Data[(int)NameOffset] == (byte)'.')) ||
                ((Candidate == 2) && (Data[(int)NameOffset] == (byte)'.') && (Data[(int)NameOffset + 1] == (byte)'.')))
                return false;

            Length = Candidate;
            return true;
        }

        private static int CompareNames(byte[] Data, uint OffsetA, int LengthA, uint OffsetB, int LengthB)
        {
            var Min = Math.Min(LengthA, LengthB);
            for (var I = 0; I < Min; I++)
            {
                var A = Data[(int)OffsetA + I];
                var B = Data[(int)OffsetB + I];
                if (A != B)
                    return A.CompareTo(B);
            }
            return LengthA.CompareTo(LengthB);
        }

        private static ushort ReadU16(byte[] Data, int Offset) =>
            (ushort)(Data[Offset] | (Data[Offset + 1] << 8));

        private static uint ReadU32(byte[] Data, int Offset) =>
            (uint)(Data[Offset] | (Data[Offset + 1] << 8) | (Data[Offset + 2] << 16) | (Data[Offset + 3] << 24));
    }
}
