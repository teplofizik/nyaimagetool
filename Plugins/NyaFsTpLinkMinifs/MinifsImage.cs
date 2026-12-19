using NyaFs.ImageFormat;
using System;
using System.Collections.Generic;
using System.Text;

namespace NyaFsTpLinkMinifs
{
    /// <summary>
    /// TP-Link / Mercusys / Mercury MiniFS (read-only). Header:
    /// "MINIFS" + 10 zero bytes, version (1/2/3), file count, largest file size.
    ///
    /// v1: inodes { path[80], blob length, blob offset } followed by LZMA blobs.
    /// v2: files area with { path MD5, data length, data offset,
    ///     uncompressed length, compression } records; paths are not stored.
    /// v3: name table, inodes { dir offset, name offset, blob index, file
    ///     offset, file length }, LZMA blob metadata (8/12-byte records) and
    ///     LZMA blobs containing concatenated files.
    /// </summary>
    public sealed class MinifsImage
    {
        public const int MagicSize = 16;
        public const int HeaderSize = 0x1C;

        public sealed class File
        {
            public readonly string Path;
            public readonly byte[] Data;

            public File(string Path, byte[] Data)
            {
                this.Path = Path;
                this.Data = Data;
            }
        }

        public readonly bool Correct;
        public readonly byte[] Raw;
        public readonly int Version;
        public readonly int NumFiles;
        public readonly File[] Files;

        private MinifsImage(byte[] Raw, int Version, int NumFiles, File[] Files)
        {
            this.Raw = Raw;
            this.Version = Version;
            this.NumFiles = NumFiles;
            this.Files = Files;
            Correct = true;
        }

        public static bool Detect(byte[] Data) => TryParse(Data) != null;

        public static MinifsImage TryParse(byte[] Data)
        {
            if ((Data == null) || (Data.Length < HeaderSize))
                return null;

            for (var I = 0; I < MagicSize; I++)
            {
                var Expected = (I < 6) ? (byte)"MINIFS"[I] : (byte)0;
                if (Data[I] != Expected)
                    return null;
            }

            var Version = (int)ReadBe32(Data, 0x10);
            var NumFiles = (int)ReadBe32(Data, 0x14);
            if ((Version < 1) || (Version > 3) || (NumFiles <= 0) || (NumFiles > 65535))
                return null;

            var Files = Version switch
            {
                1 => ParseV1(Data, NumFiles),
                2 => ParseV2(Data, NumFiles),
                _ => ParseV3(Data, NumFiles)
            };

            return (Files == null) ? null : new MinifsImage(Data, Version, NumFiles, Files);
        }

        private static File[] ParseV1(byte[] Data, int NumFiles)
        {
            const int InodeSize = 80 + 4 + 4;
            var InodeStart = HeaderSize;
            var BlobsStart = InodeStart + NumFiles * InodeSize;
            if ((BlobsStart > Data.Length) || (BlobsStart < HeaderSize))
                return null;

            var Files = new List<File>(NumFiles);
            var PreviousEnd = 0L;

            for (var I = 0; I < NumFiles; I++)
            {
                var Entry = InodeStart + I * InodeSize;
                var Path = ReadString(Data, Entry, 80);
                if (Path == null)
                    return null;

                var BlobLength = ReadBe32(Data, Entry + 80);
                var BlobOffset = ReadBe32(Data, Entry + 84);
                if ((BlobOffset < PreviousEnd) || (BlobOffset + BlobLength > Data.Length - BlobsStart))
                    return null;

                if (!TryDecompress(Data, BlobsStart + (int)BlobOffset, (int)BlobLength, out var Content))
                    return null;

                Files.Add(new File(Normalize(Path), Content));
                PreviousEnd = (long)BlobOffset + BlobLength;
            }

            return Files.ToArray();
        }

        private static File[] ParseV2(byte[] Data, int NumFiles)
        {
            if (HeaderSize + 4 > Data.Length)
                return null;

            var LenFilesArea = ReadBe32(Data, HeaderSize);
            var FilesArea = HeaderSize + 4L;
            if ((FilesArea + LenFilesArea > Data.Length) || (LenFilesArea < 0))
                return null;

            var Files = new List<File>(NumFiles);
            var Cursor = FilesArea;

            for (var I = 0; I < NumFiles; I++)
            {
                if (Cursor + 32 > FilesArea + LenFilesArea)
                    return null;

                var Position = (int)Cursor;
                var Md5 = Slice(Data, Position, 16);
                var DataLength = ReadBe32(Data, Position + 16);
                var DataOffset = ReadBe32(Data, Position + 20);
                var UncompressedLength = ReadBe32(Data, Position + 24);
                var Compression = ReadBe32(Data, Position + 28);

                var Start = FilesArea + DataOffset;
                if ((Start < Cursor + 32) || (Start + DataLength > FilesArea + LenFilesArea))
                    return null;

                byte[] Content;
                if (Compression == 0)
                {
                    if (!TryDecompress(Data, (int)Start, (int)DataLength, out Content))
                        return null;
                }
                else if (Compression == 2)
                {
                    Content = Slice(Data, (int)Start, (int)DataLength);
                }
                else if (Compression == 4)
                {
                    // 4 = lzma_2014 (not a MiniFS format version). No public sample
                    // has been located yet: accept a standard LZMA-alone stream and,
                    // as a fallback, a raw LZMA1 stream using the v2 default
                    // properties (lc=0/3, lp=0, pb=2) and the record's output size.
                    if (!TryDecompressLzma2014(Data, (int)Start, (int)DataLength, UncompressedLength, out Content))
                        return null;
                }
                else
                {
                    return null;
                }

                if ((UncompressedLength != 0) && (Content.Length != UncompressedLength))
                {
                    // Some tools leave the field zero; reject only explicit mismatches.
                    if (Content.Length < UncompressedLength)
                        return null;
                    Array.Resize(ref Content, (int)UncompressedLength);
                }

                Files.Add(new File("file_" + I + "_" + Convert.ToHexString(Md5).ToLowerInvariant() + ".bin", Content));
                Cursor = Start + DataLength;
            }

            return Files.ToArray();
        }

        private static File[] ParseV3(byte[] Data, int NumFiles)
        {
            var Position = HeaderSize;
            if (Position + 4 > Data.Length)
                return null;

            var NameTableLength = ReadBe32(Data, Position);
            Position += 4;
            if ((Position + NameTableLength > Data.Length) || (NameTableLength == 0))
                return null;

            var NameTableOffset = Position;
            var NameTable = Slice(Data, NameTableOffset, (int)NameTableLength);
            Position += (int)NameTableLength;

            var InodeStart = Position;
            var Inodes = new Inode[NumFiles];
            long MaxBlob = -1;

            for (var I = 0; I < NumFiles; I++)
            {
                if (Position + 20 > Data.Length)
                    return null;

                var Inode = new Inode
                {
                    DirOffset = ReadBe32(Data, Position),
                    NameOffset = ReadBe32(Data, Position + 4),
                    Blob = ReadBe32(Data, Position + 8),
                    FileOffset = ReadBe32(Data, Position + 12),
                    FileLength = ReadBe32(Data, Position + 16)
                };
                Position += 20;
                Inodes[I] = Inode;
                MaxBlob = Math.Max(MaxBlob, Inode.Blob);
            }

            var NumBlobs = MaxBlob + 1;
            if ((NumBlobs <= 0) || (NumBlobs > NumFiles + 1024))
                return null;

            var BlobCount = (int)NumBlobs;

            var MetaStart = Position;
            if (MetaStart + 8 * BlobCount > Data.Length)
                return null;

            var FirstOffset = ReadBe32(Data, MetaStart);
            var Probe = MetaStart + 8L * BlobCount + FirstOffset;
            var EightByte = (Probe + 13 <= Data.Length) && (ReadLe64(Data, (int)Probe + 5) == 0xFFFF_FFFF_FFFF_FFFFUL);
            var RecordSize = EightByte ? 8 : 12;

            var BlobsStart = MetaStart + RecordSize * BlobCount;
            if (BlobsStart > Data.Length)
                return null;

            var Blobs = new byte[BlobCount][];
            for (var I = 0; I < BlobCount; I++)
            {
                var Meta = MetaStart + I * RecordSize;
                if (Meta + RecordSize > Data.Length)
                    return null;

                var Offset = ReadBe32(Data, Meta);
                var Length = ReadBe32(Data, Meta + 4);
                if ((Offset + Length > Data.Length - BlobsStart) || (Length == 0))
                    return null;

                if (!TryDecompress(Data, (int)(BlobsStart + Offset), (int)Length, out Blobs[I]))
                    return null;
            }

            var Files = new List<File>(NumFiles);
            foreach (var Inode in Inodes)
            {
                if (Inode.Blob >= BlobCount)
                    return null;

                var Directory = ReadString(NameTable, Inode.DirOffset);
                var Name = ReadString(NameTable, Inode.NameOffset);
                if ((Directory == null) || (Name == null))
                    return null;

                var Blob = Blobs[Inode.Blob];
                if ((Inode.FileOffset + Inode.FileLength > Blob.Length))
                    return null;

                var Content = new byte[Inode.FileLength];
                Buffer.BlockCopy(Blob, (int)Inode.FileOffset, Content, 0, (int)Inode.FileLength);

                var Path = String.IsNullOrEmpty(Directory) ? Name : Directory.TrimEnd('/') + "/" + Name;
                Files.Add(new File(Normalize(Path), Content));
            }

            return Files.ToArray();
        }

        private sealed class Inode
        {
            public uint DirOffset;
            public uint NameOffset;
            public uint Blob;
            public uint FileOffset;
            public uint FileLength;
        }

        public byte[] Read(string Path)
        {
            var Normalized = Normalize(Path);
            foreach (var File in Files)
                if (File.Path == Normalized)
                    return File.Data;
            return null;
        }

        public bool Exists(string Path)
        {
            var Normalized = Normalize(Path);
            foreach (var File in Files)
                if (File.Path == Normalized)
                    return true;
            return false;
        }

        public string[] Directories(string Path)
        {
            var Prefix = Normalize(Path);
            var Result = new List<string>();
            var Seen = new HashSet<string>(StringComparer.Ordinal);

            foreach (var File in Files)
            {
                var Rel = RelativeTo(File.Path, Prefix);
                if (Rel == null)
                    continue;

                var Slash = Rel.IndexOf('/');
                if (Slash < 0)
                    continue;

                var Name = Rel.Substring(0, Slash);
                var Full = (Prefix == "/") ? "/" + Name : Prefix + "/" + Name;
                if (Seen.Add(Full))
                    Result.Add(Full);
            }

            return Result.ToArray();
        }

        public File[] DirectFiles(string Path)
        {
            var Prefix = Normalize(Path);
            var Result = new List<File>();

            foreach (var File in Files)
            {
                var Rel = RelativeTo(File.Path, Prefix);
                if ((Rel != null) && (Rel.IndexOf('/') < 0))
                    Result.Add(File);
            }

            return Result.ToArray();
        }

        private static string RelativeTo(string Path, string Prefix)
        {
            if (Prefix == "/")
                return Path.TrimStart('/');

            if (!Path.StartsWith(Prefix + "/", StringComparison.Ordinal))
                return null;

            return Path.Substring(Prefix.Length + 1);
        }

        public static string Normalize(string Path)
        {
            if (String.IsNullOrEmpty(Path) || (Path == ".") || (Path == "/"))
                return "/";

            var Parts = Path.Replace('\\', '/').Split('/');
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

            return (Stack.Count == 0) ? "/" : "/" + String.Join("/", Stack);
        }

        private static bool TryDecompressLzma2014(byte[] Data, int Offset, int Length, uint UncompressedLength, out byte[] Content)
        {
            Content = null;

            // Standard LZMA-alone stream (13-byte properties/size header), like v1/v3
            // and v2 compression 0 streams. Validate the header first so a raw stream
            // is not misread as an enormous declared output size.
            if ((Length >= 13) && IsPlausibleLzmaAloneHeader(Data, Offset, UncompressedLength))
            {
                if (TryDecompress(Data, Offset, Length, out Content))
                    return true;
                Content = null;
            }

            if ((UncompressedLength == 0) || (UncompressedLength > 0x20000000u))
                return false;

            // Raw LZMA1 fallback: synthesize an LZMA-alone header with an 8 MiB
            // dictionary and the known output length. MiniFS v2 "lzma" streams use
            // 0x5A (lc=0, lp=0, pb=2); v3 streams use 0x5D (lc=3, lp=0, pb=2).
            foreach (var Properties in new byte[] { 0x5A, 0x5D })
            {
                var Stream = new byte[13 + Length];
                Stream[0] = Properties;
                Stream[3] = 0x80; // dictionary size 0x00800000 (LE at offset 1)
                var Size = (ulong)UncompressedLength;
                for (var I = 0; I < 8; I++)
                    Stream[5 + I] = (byte)(Size >> (8 * I));
                Buffer.BlockCopy(Data, Offset, Stream, 13, Length);

                if (TryDecompress(Stream, 0, Stream.Length, out Content))
                    return true;
                Content = null;
            }

            return false;
        }

        private static bool IsPlausibleLzmaAloneHeader(byte[] Data, int Offset, uint UncompressedLength)
        {
            if ((Offset < 0) || (Offset + 13 > Data.Length))
                return false;

            if (Data[Offset] > 224)
                return false;

            var Dictionary = (uint)(Data[Offset + 1] | (Data[Offset + 2] << 8) | (Data[Offset + 3] << 16) | (Data[Offset + 4] << 24));
            if ((Dictionary < 4096) || (Dictionary > 0x40000000u))
                return false;

            var Size = ReadLe64(Data, Offset + 5);
            if ((Size == 0xFFFF_FFFF_FFFF_FFFFUL) || (Size == 0))
                return true;

            if (Size > 0x20000000UL)
                return false;

            return (UncompressedLength == 0) || (Size == UncompressedLength) || (Size <= 0x20000000UL);
        }

        private static bool TryDecompress(byte[] Data, int Offset, int Length, out byte[] Content)
        {
            Content = null;
            if ((Offset < 0) || (Length <= 0) || (Offset + Length > Data.Length))
                return false;

            try
            {
                var Blob = new byte[Length];
                Buffer.BlockCopy(Data, Offset, Blob, 0, Length);
                Content = NyaFs.ImageFormat.Compressors.Lzma.Decompress(Blob);
                return Content != null;
            }
            catch
            {
                return false;
            }
        }

        private static string ReadString(byte[] Data, long Offset)
        {
            if ((Offset < 0) || (Offset >= Data.Length))
                return null;

            var End = (int)Offset;
            while ((End < Data.Length) && (Data[End] != 0))
                End++;

            if (End == Offset)
                return "";

            for (var I = (int)Offset; I < End; I++)
                if ((Data[I] < 0x20) || (Data[I] > 0x7E))
                    return null;

            return Encoding.ASCII.GetString(Data, (int)Offset, End - (int)Offset);
        }

        private static string ReadString(byte[] Data, int Offset, int MaxLength)
        {
            if ((Offset < 0) || (Offset >= Data.Length))
                return null;

            var Limit = Math.Min(Offset + MaxLength, Data.Length);
            var End = Offset;
            while ((End < Limit) && (Data[End] != 0))
                End++;

            if (End == Offset)
                return null;

            for (var I = Offset; I < End; I++)
                if ((Data[I] < 0x20) || (Data[I] > 0x7E))
                    return null;

            return Encoding.ASCII.GetString(Data, Offset, End - Offset);
        }

        private static byte[] Slice(byte[] Data, int Offset, int Length)
        {
            var Result = new byte[Length];
            Buffer.BlockCopy(Data, Offset, Result, 0, Length);
            return Result;
        }

        private static uint ReadBe32(byte[] Data, long Offset) =>
            (uint)((Data[Offset] << 24) | (Data[Offset + 1] << 16) | (Data[Offset + 2] << 8) | Data[Offset + 3]);

        private static ulong ReadLe64(byte[] Data, int Offset)
        {
            ulong Value = 0;
            for (var I = 0; I < 8; I++)
                Value |= (ulong)Data[Offset + I] << (8 * I);
            return Value;
        }
    }
}
