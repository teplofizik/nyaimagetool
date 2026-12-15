using System;
using System.Collections.Generic;
using System.Text;

namespace NyaFsVxWorks
{
    /// <summary>
    /// VxWorks MemFS ("OWFS") container: 32-byte "OWOW..." magic, version and file
    /// count (big-endian), then 0x4C-byte entries: name[0x40], size, offset, reserved.
    /// File offsets are relative to the start of the MemFS header.
    /// </summary>
    public sealed class MemFsImage
    {
        public const int MagicSize = 32;
        public const int HeaderSize = 0x28;
        public const int EntrySize = 0x4C;

        public sealed class File
        {
            public readonly string Path;
            public readonly long Offset;
            public readonly long Size;

            public File(string Path, long Offset, long Size)
            {
                this.Path = Path;
                this.Offset = Offset;
                this.Size = Size;
            }
        }

        public readonly byte[] Data;
        public readonly long Base;
        public readonly int Version;
        public readonly File[] Files;
        public readonly long TotalSize;

        private MemFsImage(byte[] Data, long Base, int Version, File[] Files, long TotalSize)
        {
            this.Data = Data;
            this.Base = Base;
            this.Version = Version;
            this.Files = Files;
            this.TotalSize = TotalSize;
        }

        public static bool Detect(byte[] Data) => TryParse(Data) != null;

        public static MemFsImage TryParse(byte[] Data) => TryParse(Data, 0, (Data != null) ? Data.Length : 0);

        public static MemFsImage TryParse(byte[] Data, long Base, long Length)
        {
            if ((Data == null) || (Base < 0) || (Length < HeaderSize) || (Base + Length > Data.Length))
                return null;

            if (!IsMagic(Data, Base))
                return null;

            var Version = (int)ReadBe32(Data, Base + 0x20);

            // Two known layouts: [version][count] or [version][count][flags].
            if (TryLayout(Data, Base, Length, Version, 0x24, HeaderSize, out var Image))
                return Image;
            if (TryLayout(Data, Base, Length, Version, 0x24, HeaderSize + 4, out Image))
                return Image;

            return null;
        }

        private static bool TryLayout(byte[] Data, long Base, long Length, int Version,
            int CountOffset, int EntriesOffset, out MemFsImage Image)
        {
            Image = null;

            if ((Version < 1) || (Version > 3))
                return false;

            var Count = (int)ReadBe32(Data, Base + CountOffset);
            if ((Count <= 0) || (Count > 4096))
                return false;

            var EntriesEnd = EntriesOffset + (long)Count * EntrySize;
            if (EntriesEnd > Length)
                return false;

            var Files = new List<File>(Count);
            long End = EntriesEnd;

            for (var I = 0; I < Count; I++)
            {
                var Entry = Base + EntriesOffset + I * EntrySize;
                var Name = ReadName(Data, Entry);
                if (Name == null)
                    return false;

                var Size = ReadBe32(Data, Entry + 0x40);
                var Offset = ReadBe32(Data, Entry + 0x44);

                if ((Offset < EntriesEnd) || ((long)Offset + Size > Length))
                    return false;

                Files.Add(new File(Name, Base + Offset, Size));
                End = Math.Max(End, (long)Offset + Size);
            }

            Image = new MemFsImage(Data, Base, Version, Files.ToArray(), End);
            return true;
        }

        /// <summary>Locate a valid MemFS inside a decompressed application image.</summary>
        public static MemFsImage TryFind(byte[] Data, out long Offset)
        {
            Offset = -1;
            if (Data == null)
                return null;

            for (var I = 0; I + HeaderSize <= Data.Length; I++)
            {
                if (!IsMagic(Data, I))
                    continue;

                var Image = TryParse(Data, I, Data.Length - I);
                if (Image == null)
                    continue;

                Offset = I;
                return Image;
            }

            return null;
        }

        public byte[] Read(string Path)
        {
            var Normalized = Normalize(Path);
            foreach (var File in Files)
            {
                if (File.Path == Normalized)
                    return Slice(File.Offset, File.Size);
            }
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

        private byte[] Slice(long Offset, long Size)
        {
            if ((Offset < 0) || (Size < 0) || (Offset + Size > Data.Length))
                return null;

            var Res = new byte[Size];
            Buffer.BlockCopy(Data, (int)Offset, Res, 0, (int)Size);
            return Res;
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

        private static string ReadName(byte[] Data, long Offset)
        {
            var End = Offset;
            var Limit = Offset + 0x40;
            while ((End < Limit) && (Data[End] != 0))
            {
                var B = Data[End];
                if ((B < 0x20) || (B > 0x7E))
                    return null;
                End++;
            }

            if (End == Offset)
                return null;

            var Name = Encoding.ASCII.GetString(Data, (int)Offset, (int)(End - Offset));
            var Normalized = Normalize(Name);
            if ((Normalized == "/") || Normalized.Contains(".."))
                return null;

            return Normalized;
        }

        private static bool IsMagic(byte[] Data, long Offset)
        {
            if (Offset + MagicSize > Data.Length)
                return false;

            for (var I = 0; I < MagicSize; I += 2)
                if ((Data[Offset + I] != (byte)'O') || (Data[Offset + I + 1] != (byte)'W'))
                    return false;

            return true;
        }

        private static uint ReadBe32(byte[] Data, long Offset) =>
            (uint)((Data[Offset] << 24) | (Data[Offset + 1] << 16) | (Data[Offset + 2] << 8) | Data[Offset + 3]);
    }
}
