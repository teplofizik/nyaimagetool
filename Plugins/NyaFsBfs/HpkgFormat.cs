using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace NyaFsBfs
{
    /// <summary>
    /// Shared Haiku package (.hpkg) constants, attribute encoding and attribute
    /// tree parser/serializer. Format version 2.1 (big-endian header/values).
    /// </summary>
    internal static class HpkgFormat
    {
        public const int HeaderSize = 80;
        public const ushort FormatVersion = 2;
        public const ushort FormatMinorVersion = 1;
        public const int ChunkSize = 64 * 1024;
        public const int MaxInlineData = 8;

        public const byte TypeInt = 1;
        public const byte TypeUInt = 2;
        public const byte TypeString = 3;
        public const byte TypeRaw = 4;

        public const byte EncodingInt8 = 0;
        public const byte EncodingInt16 = 1;
        public const byte EncodingInt32 = 2;
        public const byte EncodingInt64 = 3;

        public const byte EncodingStringInline = 0;
        public const byte EncodingStringTable = 1;

        public const byte EncodingRawInline = 0;
        public const byte EncodingRawHeap = 1;

        public const byte FileTypeFile = 0;
        public const byte FileTypeDirectory = 1;
        public const byte FileTypeSymlink = 2;

        public const int CompressionNone = 0;
        public const int CompressionZlib = 1;
        public const int CompressionZstd = 2;

        // Section 0 (package attributes) / section 2 (TOC) attribute IDs.
        public const int AttrDirectoryEntry = 0;
        public const int AttrFileType = 1;
        public const int AttrFilePermissions = 2;
        public const int AttrFileUser = 3;
        public const int AttrFileGroup = 4;
        public const int AttrFileATime = 5;
        public const int AttrFileMTime = 6;
        public const int AttrFileCrTime = 7;
        public const int AttrFileATimeNanos = 8;
        public const int AttrFileMTimeNanos = 9;
        public const int AttrFileCrTimeNanos = 10;
        public const int AttrFileAttribute = 11;
        public const int AttrFileAttributeType = 12;
        public const int AttrData = 13;
        public const int AttrSymlinkPath = 14;

        public const int AttrPackageName = 15;
        public const int AttrPackageSummary = 16;
        public const int AttrPackageDescription = 17;
        public const int AttrPackageVendor = 18;
        public const int AttrPackagePackager = 19;
        public const int AttrPackageFlags = 20;
        public const int AttrPackageArchitecture = 21;
        public const int AttrPackageVersionMajor = 22;
        public const int AttrPackageVersionMinor = 23;
        public const int AttrPackageVersionMicro = 24;
        public const int AttrPackageVersionRevision = 25;
        public const int AttrPackageCopyright = 26;
        public const int AttrPackageLicense = 27;
        public const int AttrPackageProvides = 28;
        public const int AttrPackageVersionPreRelease = 36;
        public const int AttrPackageInstallPath = 40;

        public static readonly byte[] Magic = { (byte)'h', (byte)'p', (byte)'k', (byte)'g' };

        public sealed class RawRef
        {
            public bool IsHeap;
            public ulong Offset;
            public ulong Size;
            public byte[] Inline;

            public static RawRef FromInline(byte[] Value)
            {
                var Copy = new byte[Value?.Length ?? 0];
                if ((Value != null) && (Value.Length > 0))
                    Buffer.BlockCopy(Value, 0, Copy, 0, Value.Length);
                return new RawRef { IsHeap = false, Size = (ulong)Copy.Length, Inline = Copy };
            }

            public static RawRef FromHeap(ulong Offset, ulong Size) =>
                new RawRef { IsHeap = true, Offset = Offset, Size = Size };
        }

        public sealed class AttrNode
        {
            public int Id;
            public byte Type;
            public byte Encoding;
            public long IntValue;
            public ulong UIntValue;
            public string StringValue;
            public RawRef Raw;
            public List<AttrNode> Children = new List<AttrNode>();

            public AttrNode FindChild(int Id)
            {
                foreach (var Child in Children)
                    if (Child.Id == Id)
                        return Child;
                return null;
            }

            public AttrNode FindDescendant(int Id)
            {
                foreach (var Child in Children)
                {
                    if (Child.Id == Id)
                        return Child;
                    var Found = Child.FindDescendant(Id);
                    if (Found != null)
                        return Found;
                }
                return null;
            }
        }

        public static string DecodeString(byte[] Buffer, int Offset, int Length) =>
            Encoding.UTF8.GetString(Buffer, Offset, Length);

        public static ulong ReadLeb128(byte[] Buffer, ref int Pos, int End)
        {
            ulong Result = 0;
            int Shift = 0;
            while (true)
            {
                if (Pos >= End)
                    throw new InvalidDataException("HPKG: truncated LEB128");
                byte Byte = Buffer[Pos++];
                Result |= (ulong)(Byte & 0x7F) << Shift;
                if ((Byte & 0x80) == 0)
                    break;
                Shift += 7;
                if (Shift > 63)
                    throw new InvalidDataException("HPKG: LEB128 overflow");
            }
            return Result;
        }

        public static void WriteLeb128(Stream Output, ulong Value)
        {
            do
            {
                byte Byte = (byte)(Value & 0x7F);
                Value >>= 7;
                if (Value != 0)
                    Byte |= 0x80;
                Output.WriteByte(Byte);
            }
            while (Value != 0);
        }

        private static void ParseSectionStrings(byte[] Section, ulong StringsLength, ulong StringsCount,
            out List<string> Strings, out int TreeOffset)
        {
            if ((StringsLength > (ulong)Section.Length) || (StringsCount > (ulong)Section.Length))
                throw new InvalidDataException("HPKG: invalid strings table bounds");
            Strings = new List<string>();
            int Length = (int)StringsLength;
            int Pos = 0;
            for (ulong I = 0; I < StringsCount; I++)
            {
                int Start = Pos;
                while ((Pos < Length) && (Section[Pos] != 0))
                    Pos++;
                if (Pos >= Length)
                    throw new InvalidDataException("HPKG: unterminated string in table");
                Strings.Add(DecodeString(Section, Start, Pos - Start));
                Pos++;
            }
            if ((StringsCount > 0) || (Length > 0))
            {
                // The strings table terminates with an empty string (a single NUL).
                if ((Length == 1) && (StringsCount == 0))
                {
                    if (Section[0] != 0)
                        throw new InvalidDataException("HPKG: invalid empty strings table");
                }
                else
                {
                    if ((Pos + 1 != Length) || (Section[Pos] != 0))
                        throw new InvalidDataException("HPKG: strings table terminator mismatch");
                }
            }
            TreeOffset = Length;
        }

        public static List<AttrNode> ParseAttributeSection(byte[] Section, ulong StringsLength, ulong StringsCount)
        {
            if (Section == null)
                throw new ArgumentNullException(nameof(Section));
            ParseSectionStrings(Section, StringsLength, StringsCount, out var Strings, out int Pos);
            var Root = new List<AttrNode>();
            var Stack = new Stack<List<AttrNode>>();
            Stack.Push(Root);
            int End = Section.Length;

            while (true)
            {
                ulong Tag64 = ReadLeb128(Section, ref Pos, End);
                if (Tag64 == 0)
                {
                    if (Stack.Count == 1)
                        break;
                    Stack.Pop();
                    continue;
                }
                if (Tag64 > 0xFFFF)
                    throw new InvalidDataException("HPKG: attribute tag too large");
                ulong X = Tag64 - 1;
                int Encoding = (int)((X >> 11) & 3);
                bool HasChildren = ((X >> 10) & 1) != 0;
                int Type = (int)((X >> 7) & 7);
                int Id = (int)(X & 0x7F);
                var Node = new AttrNode { Id = Id, Type = (byte)Type, Encoding = (byte)Encoding };
                ReadAttributeValue(Section, ref Pos, End, Node, Strings);
                Stack.Peek().Add(Node);
                if (HasChildren)
                {
                    var Children = new List<AttrNode>();
                    Node.Children = Children;
                    if (Stack.Count > 64)
                        throw new InvalidDataException("HPKG: attribute tree too deep");
                    Stack.Push(Children);
                }
            }

            // Tolerate zero padding after the root terminator, but no other data.
            while (Pos < End)
            {
                if (Section[Pos++] != 0)
                    throw new InvalidDataException("HPKG: excess bytes after attribute tree");
            }
            return Root;
        }

        private static void ReadAttributeValue(byte[] Section, ref int Pos, int End, AttrNode Node, List<string> Strings)
        {
            switch (Node.Type)
            {
                case TypeInt:
                case TypeUInt:
                {
                    int Size;
                    switch (Node.Encoding)
                    {
                        case EncodingInt8: Size = 1; break;
                        case EncodingInt16: Size = 2; break;
                        case EncodingInt32: Size = 4; break;
                        case EncodingInt64: Size = 8; break;
                        default: throw new InvalidDataException("HPKG: invalid integer encoding");
                    }
                    if (Pos + Size > End)
                        throw new InvalidDataException("HPKG: truncated integer attribute");
                    ReadOnlySpan<byte> Span = Section.AsSpan(Pos, Size);
                    if (Node.Type == TypeInt)
                    {
                        switch (Size)
                        {
                            case 1: Node.IntValue = (sbyte)Span[0]; break;
                            case 2: Node.IntValue = BinaryPrimitives.ReadInt16BigEndian(Span); break;
                            case 4: Node.IntValue = BinaryPrimitives.ReadInt32BigEndian(Span); break;
                            default: Node.IntValue = BinaryPrimitives.ReadInt64BigEndian(Span); break;
                        }
                    }
                    else
                    {
                        switch (Size)
                        {
                            case 1: Node.UIntValue = Span[0]; break;
                            case 2: Node.UIntValue = BinaryPrimitives.ReadUInt16BigEndian(Span); break;
                            case 4: Node.UIntValue = BinaryPrimitives.ReadUInt32BigEndian(Span); break;
                            default: Node.UIntValue = BinaryPrimitives.ReadUInt64BigEndian(Span); break;
                        }
                    }
                    Pos += Size;
                    break;
                }
                case TypeString:
                {
                    if (Node.Encoding == EncodingStringInline)
                    {
                        int Start = Pos;
                        while ((Pos < End) && (Section[Pos] != 0))
                            Pos++;
                        if (Pos >= End)
                            throw new InvalidDataException("HPKG: unterminated inline string");
                        Node.StringValue = DecodeString(Section, Start, Pos - Start);
                        Pos++;
                    }
                    else if (Node.Encoding == EncodingStringTable)
                    {
                        ulong Index = ReadLeb128(Section, ref Pos, End);
                        if (Index >= (ulong)Strings.Count)
                            throw new InvalidDataException("HPKG: string index out of range");
                        Node.StringValue = Strings[(int)Index];
                    }
                    else
                        throw new InvalidDataException("HPKG: invalid string encoding");
                    break;
                }
                case TypeRaw:
                {
                    ulong Size = ReadLeb128(Section, ref Pos, End);
                    if (Node.Encoding == EncodingRawInline)
                    {
                        if (Size > MaxInlineData)
                            throw new InvalidDataException("HPKG: inline raw data too long");
                        if ((ulong)(End - Pos) < Size)
                            throw new InvalidDataException("HPKG: truncated inline raw data");
                        var Value = new byte[(int)Size];
                        if (Size > 0)
                            Buffer.BlockCopy(Section, Pos, Value, 0, (int)Size);
                        Pos += (int)Size;
                        Node.Raw = RawRef.FromInline(Value);
                    }
                    else if (Node.Encoding == EncodingRawHeap)
                    {
                        ulong Offset = ReadLeb128(Section, ref Pos, End);
                        Node.Raw = RawRef.FromHeap(Offset, Size);
                    }
                    else
                        throw new InvalidDataException("HPKG: invalid raw encoding");
                    break;
                }
                default:
                    throw new InvalidDataException("HPKG: invalid attribute type");
            }
        }

        public static AttrNode MakeUInt(int Id, ulong Value)
        {
            byte Encoding = EncodingInt8;
            if (Value > 0xFFFFFFFFUL)
                Encoding = EncodingInt64;
            else if (Value > 0xFFFFUL)
                Encoding = EncodingInt32;
            else if (Value > 0xFFUL)
                Encoding = EncodingInt16;
            return new AttrNode { Id = Id, Type = TypeUInt, Encoding = Encoding, UIntValue = Value };
        }

        public static AttrNode MakeString(int Id, string Value) =>
            new AttrNode { Id = Id, Type = TypeString, StringValue = Value ?? "" };

        public static AttrNode MakeRaw(int Id, RawRef Value) =>
            new AttrNode
            {
                Id = Id,
                Type = TypeRaw,
                Encoding = (Value.IsHeap ? EncodingRawHeap : EncodingRawInline),
                Raw = Value
            };

        public static byte[] BuildAttributeSection(List<AttrNode> Root, out uint StringsLength, out uint StringsCount)
        {
            var Usage = new Dictionary<string, int>(StringComparer.Ordinal);
            CountStrings(Root, Usage);

            var TableStrings = new List<string>();
            foreach (var Pair in Usage)
                if ((Pair.Value >= 2) && (Pair.Key.Length > 0))
                    TableStrings.Add(Pair.Key);
            TableStrings.Sort(StringComparer.Ordinal);

            var Indices = new Dictionary<string, int>(StringComparer.Ordinal);
            var Strings = new MemoryStream();
            int Index = 0;
            foreach (var S in TableStrings)
            {
                Indices[S] = Index++;
                var Bytes = Encoding.UTF8.GetBytes(S);
                Strings.Write(Bytes, 0, Bytes.Length);
                Strings.WriteByte(0);
            }
            Strings.WriteByte(0);
            StringsLength = (uint)Strings.Length;
            StringsCount = (uint)TableStrings.Count;

            var Body = new MemoryStream();
            foreach (var Node in Root)
                WriteAttrNode(Body, Node, Indices);
            WriteLeb128(Body, 0);

            var Result = new byte[Strings.Length + Body.Length];
            Buffer.BlockCopy(Strings.ToArray(), 0, Result, 0, (int)Strings.Length);
            Buffer.BlockCopy(Body.ToArray(), 0, Result, (int)Strings.Length, (int)Body.Length);
            return Result;
        }

        private static void CountStrings(List<AttrNode> Nodes, Dictionary<string, int> Usage)
        {
            foreach (var Node in Nodes)
            {
                if ((Node.Type == TypeString) && (Node.StringValue != null))
                {
                    if (Node.StringValue.IndexOf('\0') >= 0)
                        throw new InvalidOperationException("HPKG: string contains NUL");
                    Usage.TryGetValue(Node.StringValue, out int Count);
                    Usage[Node.StringValue] = Count + 1;
                }
                CountStrings(Node.Children, Usage);
            }
        }

        private static void WriteAttrNode(Stream Output, AttrNode Node, Dictionary<string, int> StringTable)
        {
            bool UseTable = false;
            int StringIndex = 0;
            if (Node.Type == TypeString)
                UseTable = (Node.StringValue != null) && (Node.StringValue.Length > 0) &&
                    StringTable.TryGetValue(Node.StringValue, out StringIndex);

            byte Encoding;
            bool HasChildren = Node.Children.Count > 0;
            if (Node.Type == TypeUInt || Node.Type == TypeInt)
            {
                Encoding = Node.Encoding;
            }
            else if (Node.Type == TypeString)
                Encoding = UseTable ? EncodingStringTable : EncodingStringInline;
            else if (Node.Type == TypeRaw)
            {
                if (Node.Raw == null)
                    Node.Raw = RawRef.FromInline(Array.Empty<byte>());
                Encoding = Node.Raw.IsHeap ? EncodingRawHeap : EncodingRawInline;
                if (!Node.Raw.IsHeap && (Node.Raw.Size > MaxInlineData))
                    throw new InvalidOperationException("HPKG: inline raw data too large");
            }
            else
                throw new InvalidOperationException("HPKG: invalid attribute type");

            ulong Tag = (((ulong)Encoding << 11) | ((HasChildren ? 1UL : 0UL) << 10) |
                         ((ulong)Node.Type << 7) | (uint)Node.Id) + 1;
            WriteLeb128(Output, Tag);

            switch (Node.Type)
            {
                case TypeInt:
                case TypeUInt:
                {
                    int Size = 1 << Node.Encoding;
                    Span<byte> Buffer = stackalloc byte[8];
                    if (Node.Type == TypeInt)
                    {
                        long Value = Node.IntValue;
                        if (Size == 1 && (Value < sbyte.MinValue || Value > sbyte.MaxValue)) throw new InvalidOperationException("HPKG: int8 overflow");
                        if (Size == 2 && (Value < short.MinValue || Value > short.MaxValue)) throw new InvalidOperationException("HPKG: int16 overflow");
                        if (Size == 4 && (Value < int.MinValue || Value > int.MaxValue)) throw new InvalidOperationException("HPKG: int32 overflow");
                        if (Size == 1) Buffer[0] = (byte)(sbyte)Value;
                        else if (Size == 2) BinaryPrimitives.WriteInt16BigEndian(Buffer, (short)Value);
                        else if (Size == 4) BinaryPrimitives.WriteInt32BigEndian(Buffer, (int)Value);
                        else BinaryPrimitives.WriteInt64BigEndian(Buffer, Value);
                    }
                    else
                    {
                        ulong Value = Node.UIntValue;
                        if (Size == 1 && Value > byte.MaxValue) throw new InvalidOperationException("HPKG: uint8 overflow");
                        if (Size == 2 && Value > ushort.MaxValue) throw new InvalidOperationException("HPKG: uint16 overflow");
                        if (Size == 4 && Value > uint.MaxValue) throw new InvalidOperationException("HPKG: uint32 overflow");
                        if (Size == 1) Buffer[0] = (byte)Value;
                        else if (Size == 2) BinaryPrimitives.WriteUInt16BigEndian(Buffer, (ushort)Value);
                        else if (Size == 4) BinaryPrimitives.WriteUInt32BigEndian(Buffer, (uint)Value);
                        else BinaryPrimitives.WriteUInt64BigEndian(Buffer, Value);
                    }
                    Output.Write(Buffer.Slice(0, Size));
                    break;
                }
                case TypeString:
                {
                    if ((Node.StringValue != null) && (Node.StringValue.IndexOf('\0') >= 0))
                        throw new InvalidOperationException("HPKG: string contains NUL");
                    if (UseTable)
                        WriteLeb128(Output, (ulong)StringIndex);
                    else
                    {
                        var Bytes = System.Text.Encoding.UTF8.GetBytes(Node.StringValue ?? "");
                        Output.Write(Bytes, 0, Bytes.Length);
                        Output.WriteByte(0);
                    }
                    break;
                }
                case TypeRaw:
                {
                    WriteLeb128(Output, Node.Raw.Size);
                    if (Node.Raw.IsHeap)
                        WriteLeb128(Output, Node.Raw.Offset);
                    else
                    {
                        byte[] Bytes = Node.Raw.Inline ?? Array.Empty<byte>();
                        if ((ulong)Bytes.Length != Node.Raw.Size)
                            throw new InvalidOperationException("HPKG: raw inline size mismatch");
                        Output.Write(Bytes, 0, Bytes.Length);
                    }
                    break;
                }
            }

            if (HasChildren)
            {
                foreach (var Child in Node.Children)
                    WriteAttrNode(Output, Child, StringTable);
                WriteLeb128(Output, 0);
            }
        }
    }
}
