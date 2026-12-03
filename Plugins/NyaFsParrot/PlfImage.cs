using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;

namespace NyaFsParrot
{
    /// <summary>
    /// Parrot PLF firmware (`PLF!`), used by AR.Drone / Bebop / SkyController.
    ///
    /// Little-endian header (56 bytes in the Bebop 2 sample):
    ///   char magic[4] = "PLF!"
    ///   u32 header_version, header_size, entry_header_size
    ///   u32 unk[5], u32 version_major/minor/revision, u32 unk, u32 file_size
    ///
    /// Then entries: u32 type, u32 size, u32 crc32, u32 unk, u32 uncompressed_size,
    /// `size` bytes of payload, padded to 4 bytes.
    ///
    /// Type 0x09 entries are filesystem elements:
    ///   - uncompressed_size == 0: name (NUL), u32 flags, u32 unk2, u32 unk3, data
    ///     (or a NUL-terminated target for symlinks);
    ///   - uncompressed_size &gt; 0: gzip(payload) = name (NUL) + flags + unk2 + unk3 + data.
    ///   flags &gt;&gt; 12: 4 = directory, 8 = file, 0xA = symlink; low 12 bits = mode.
    /// Other types are partition blobs (0x00 raw, 0x03 gzip, 0x07 boot, 0x0B config,
    /// 0x0C install); they are exposed as `part_*` files in the root.
    ///
    /// Reference: InfectedPacket/vulture (`plf.bt`, `vulture.py`), MIT.
    /// </summary>
    public sealed class PlfImage
    {
        public const uint Magic = 0x21464C50; // "PLF!"
        public const int MaxEntries = 20000;
        public const long MaxSize = 512L * 1024 * 1024;

        public sealed class Node
        {
            public string Path;
            public string Name;
            public bool IsDirectory;
            public bool IsLink;
            public string Target;
            public uint Mode;
            public long Offset;      // raw payload offset for partitions
            public int RawLength;
            public bool Compressed;
            public byte[] Data;      // decompressed content (files) / raw bytes (partitions)
            public readonly Dictionary<string, Node> Children = new Dictionary<string, Node>(StringComparer.Ordinal);
        }

        public readonly uint HeaderVersion;
        public readonly uint VersionMajor;
        public readonly uint VersionMinor;
        public readonly uint VersionRevision;
        public readonly Node Root = new Node { Path = "", Name = "", IsDirectory = true };
        public int EntryCount;
        public readonly byte[] Raw;

        private PlfImage(byte[] Raw, uint HeaderVersion, uint Major, uint Minor, uint Revision, int EntryCount)
        {
            this.Raw = Raw;
            this.HeaderVersion = HeaderVersion;
            this.VersionMajor = Major;
            this.VersionMinor = Minor;
            this.VersionRevision = Revision;
            this.EntryCount = EntryCount;
        }

        /// <summary>Header-only check (used for detection on a prefix).</summary>
        public static bool DetectHeader(byte[] Prefix, long TotalLength)
        {
            if ((Prefix == null) || (Prefix.Length < 56) || (TotalLength < 56) || (TotalLength > MaxSize))
                return false;
            if (ReadU32(Prefix, 0) != Magic)
                return false;

            var HeaderSize = ReadU32(Prefix, 8);
            var EntryHeaderSize = ReadU32(Prefix, 12);
            var FileSize = ReadU32(Prefix, 52);

            return (HeaderSize >= 56) && (HeaderSize <= TotalLength) &&
                (EntryHeaderSize >= 20) && (EntryHeaderSize <= 256) &&
                (FileSize >= HeaderSize) && (FileSize <= TotalLength);
        }

        public static bool Detect(byte[] Data) => TryParse(Data) != null;

        public static PlfImage TryParse(byte[] Data)
        {
            if ((Data == null) || (Data.Length < 56) || (Data.Length > MaxSize))
                return null;
            if (ReadU32(Data, 0) != Magic)
                return null;

            var HeaderVersion = ReadU32(Data, 4);
            var HeaderSize = ReadU32(Data, 8);
            var EntryHeaderSize = ReadU32(Data, 12);
            var FileSize = ReadU32(Data, 52);

            if ((HeaderSize < 56) || (HeaderSize > Data.Length) || (EntryHeaderSize < 20) || (EntryHeaderSize > 256))
                return null;
            if ((FileSize < HeaderSize) || (FileSize > Data.Length))
                return null;

            var Major = ReadU32(Data, 36);
            var Minor = ReadU32(Data, 40);
            var Revision = ReadU32(Data, 44);

            var Image = new PlfImage(Data, HeaderVersion, Major, Minor, Revision, 0);
            var Position = (int)HeaderSize;
            var Count = 0;

            while ((Position + EntryHeaderSize <= FileSize) && (Count < MaxEntries))
            {
                var Type = ReadU32(Data, Position);
                var Size = ReadU32(Data, Position + 4);
                var Uncompressed = ReadU32(Data, Position + 16);
                var Payload = (long)Position + EntryHeaderSize;

                if ((Size > Int32.MaxValue) || (Payload + Size > FileSize))
                    return null;

                var Block = new byte[Size];
                Buffer.BlockCopy(Data, (int)Payload, Block, 0, (int)Size);

                if (Type == 0x09)
                    Image.AddElement(Block, Uncompressed);
                else
                    Image.AddPartition(Type, Count, Block);

                Position = (int)(Payload + Size);
                Position = (Position + 3) & ~3;
                Count++;
            }

            if ((Count == 0) || (Image.Root.Children.Count == 0))
                return null;

            Image.EntryCount = Count;
            return Image;
        }

        private void AddElement(byte[] Block, uint Uncompressed)
        {
            byte[] Content = Block;
            if (Uncompressed > 0)
            {
                try
                {
                    using (var Input = new MemoryStream(Block, false))
                    using (var Gzip = new GZipStream(Input, CompressionMode.Decompress))
                    using (var Output = new MemoryStream((int)Uncompressed))
                    {
                        Gzip.CopyTo(Output);
                        Content = Output.ToArray();
                    }
                }
                catch
                {
                    return;
                }
            }

            var Zero = Array.IndexOf(Content, (byte)0);
            if (Zero <= 0)
                return;

            var Name = Encoding.UTF8.GetString(Content, 0, Zero);
            if ((Content.Length < Zero + 13) || (Name.Length == 0))
                return;

            var Flags = ReadU32(Content, Zero + 1);
            var Kind = (Flags >> 12) & 0xF;
            var Mode = Flags & 0xFFF;
            var DataStart = Zero + 13;

            var Node = new Node
            {
                Name = Name.TrimStart('/'),
                Mode = (Mode == 0) ? 0x1A4u : Mode,
            };

            if (Kind == 4)
            {
                Node.IsDirectory = true;
            }
            else if (Kind == 0xA)
            {
                var TargetEnd = Array.IndexOf(Content, (byte)0, DataStart);
                if (TargetEnd < 0)
                    TargetEnd = Content.Length;
                Node.IsLink = true;
                Node.Target = Encoding.UTF8.GetString(Content, DataStart, TargetEnd - DataStart);
            }
            else if (Kind == 8)
            {
                var Length = Content.Length - DataStart;
                if (Length < 0)
                    return;
                Node.Data = new byte[Length];
                Buffer.BlockCopy(Content, DataStart, Node.Data, 0, Length);
            }
            else
            {
                return;
            }

            Insert(Node);
        }

        private void AddPartition(uint Type, int Index, byte[] Block)
        {
            string Name;
            switch (Type)
            {
                case 0x00: Name = "part_raw"; break;
                case 0x03: Name = "part_partitions"; break;
                case 0x07: Name = "part_boot"; break;
                case 0x0B: Name = "part_config"; break;
                case 0x0C: Name = "part_install"; break;
                default: Name = $"part_entry{Index}_type{Type:x2}"; break;
            }

            Insert(new Node
            {
                Name = Name,
                Mode = 0x1A4u,
                Data = Block,
            });
        }

        private void Insert(Node Node)
        {
            var Parts = Node.Name.Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries);
            var Current = Root;

            for (var I = 0; I < Parts.Length; I++)
            {
                var Last = (I == Parts.Length - 1);
                if (!Current.Children.TryGetValue(Parts[I], out var Next))
                {
                    Next = new Node
                    {
                        Name = Parts[I],
                        IsDirectory = !Last || Node.IsDirectory,
                        Path = (Current.Path.Length == 0) ? Parts[I] : Current.Path + "/" + Parts[I],
                        Mode = 0x1EDu,
                    };
                    if (Last && !Node.IsDirectory)
                    {
                        Next.IsDirectory = false;
                        Next.IsLink = Node.IsLink;
                        Next.Target = Node.Target;
                        Next.Data = Node.Data;
                        Next.Mode = Node.Mode;
                    }
                    Current.Children[Parts[I]] = Next;
                }
                else if (Last && !Node.IsDirectory)
                {
                    Next.IsDirectory = false;
                    Next.IsLink = Node.IsLink;
                    Next.Target = Node.Target;
                    Next.Data = Node.Data;
                    Next.Mode = Node.Mode;
                }
                Current = Next;
            }
        }

        /// <summary>Node by path ("etc/passwd"), or null.</summary>
        public Node Find(string Path)
        {
            var Parts = (Path ?? "").Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries);
            var Current = Root;
            foreach (var Part in Parts)
            {
                if (!Current.Children.TryGetValue(Part, out var Next))
                    return null;
                Current = Next;
            }
            return Current;
        }

        private static uint ReadU32(byte[] Data, int Offset) =>
            (uint)(Data[Offset] | (Data[Offset + 1] << 8) | (Data[Offset + 2] << 16) | (Data[Offset + 3] << 24));
    }
}
