using System;
using System.Collections.Generic;
using System.Text;

namespace NyaFsTeegris
{
    /// <summary>
    /// Samsung TEEGRIS "TZAR" archive (`startup.tzar`, TEE userspace libs and TAs).
    ///
    /// Layout (little-endian):
    ///   u32 magic       == 0x4154A57F (bytes 7F A5 54 41)
    ///   u32 flags       (0x01000000 in the Exynos9820 sample)
    ///   u32 total_size  (whole archive size, incl. header)
    ///   u32 file_count
    ///   file_count × {
    ///     i32 name_len, i32 data_len, char name[name_len] (NUL-terminated), raw data
    ///   }
    ///
    /// Names are slash-separated paths ("bin/arm/libscrypto.so"), sometimes with a
    /// leading '/' or GUID-like names ("bin/00000007-0007-..."). There are no
    /// timestamps, modes or symlinks: flat byte ranges, in order.
    ///
    /// Reference: astarasikov `unpack_startup_tzar.py` (Exynos9820 TEEGRIS);
    /// real sample `drivers/misc/tzdev/startup.tzar` from Samsung kernel trees.
    /// </summary>
    public sealed class TzarImage
    {
        public const uint Magic = 0x4154A57F;
        public const int HeaderSize = 16;
        public const int MaxFiles = 4096;
        public const long MaxSize = 256L * 1024 * 1024;

        public sealed class Entry
        {
            public string Name;
            public string Path;
            public long Offset;
            public int Length;
        }

        private sealed class Directory
        {
            public string Path;
            public readonly Dictionary<string, Entry> Files = new Dictionary<string, Entry>(StringComparer.Ordinal);
            public readonly Dictionary<string, Directory> Dirs = new Dictionary<string, Directory>(StringComparer.Ordinal);
        }

        public readonly byte[] Raw;
        public readonly uint Flags;
        public readonly uint TotalSize;
        public readonly Entry[] Files;

        private readonly Directory Root = new Directory { Path = "" };

        private TzarImage(byte[] Raw, uint Flags, uint TotalSize, Entry[] Files)
        {
            this.Raw = Raw;
            this.Flags = Flags;
            this.TotalSize = TotalSize;
            this.Files = Files;

            foreach (var File in Files)
                Insert(File);
        }

        public static bool Detect(byte[] Data) => TryParse(Data) != null;

        public static TzarImage TryParse(byte[] Data)
        {
            if ((Data == null) || (Data.Length < HeaderSize) || (Data.Length > MaxSize))
                return null;

            var MagicValue = ReadU32(Data, 0);
            if (MagicValue != Magic)
                return null;

            var Flags = ReadU32(Data, 4);
            var TotalSize = ReadU32(Data, 8);
            var Count = ReadU32(Data, 12);

            if ((Count == 0) || (Count > MaxFiles))
                return null;
            if ((TotalSize < HeaderSize) || (TotalSize > Data.Length))
                return null;

            var Files = new List<Entry>();
            long Position = HeaderSize;

            for (var I = 0; I < Count; I++)
            {
                if (Position + 8 > TotalSize)
                    return null;

                var NameLength = (int)ReadU32(Data, (int)Position);
                var DataLength = (int)ReadU32(Data, (int)(Position + 4));
                Position += 8;

                if ((NameLength <= 0) || (NameLength > 4096) || (DataLength < 0))
                    return null;
                if (Position + NameLength + DataLength > TotalSize)
                    return null;

                var Name = Encoding.UTF8.GetString(Data, (int)Position, NameLength);
                var Zero = Name.IndexOf('\0');
                if (Zero >= 0)
                    Name = Name.Substring(0, Zero);

                var Path = Normalize(Name);
                if (Path.Length == 0)
                    return null;

                Position += NameLength;
                Files.Add(new Entry { Name = Name, Path = Path, Offset = Position, Length = DataLength });
                Position += DataLength;
            }

            // The entries must consume the archive exactly (trailing bytes would
            // mean a wrong offset or a different revision of the format).
            if (Position != TotalSize)
                return null;

            return new TzarImage(Data, Flags, TotalSize, Files.ToArray());
        }

        private void Insert(Entry File)
        {
            var Parts = File.Path.Split('/');
            var Current = Root;

            for (var I = 0; I < Parts.Length - 1; I++)
            {
                var Part = Parts[I];
                if (!Current.Dirs.TryGetValue(Part, out var Next))
                {
                    Next = new Directory { Path = (Current.Path.Length == 0) ? Part : Current.Path + "/" + Part };
                    Current.Dirs.Add(Part, Next);
                }
                Current = Next;
            }

            var Leaf = Parts[Parts.Length - 1];
            if (!Current.Files.ContainsKey(Leaf))
                Current.Files.Add(Leaf, File);
        }

        /// <summary>Entry by filesystem path ("/bin/arm/libc++.so"), or null.</summary>
        public Entry Find(string Path)
        {
            var Parts = Normalize(Path).Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries);
            var Current = Root;

            for (var I = 0; I < Parts.Length; I++)
            {
                var Last = (I == Parts.Length - 1);

                if (Last && Current.Files.TryGetValue(Parts[I], out var File))
                    return File;

                if (!Current.Dirs.TryGetValue(Parts[I], out var Next))
                    return null;

                Current = Next;
            }

            return null;
        }

        public bool IsDirectory(string Path)
        {
            var Parts = Normalize(Path).Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries);
            var Current = Root;

            foreach (var Part in Parts)
            {
                if (!Current.Dirs.TryGetValue(Part, out var Next))
                    return false;
                Current = Next;
            }

            return true;
        }

        /// <summary>Immediate children of a directory, files first then subdirectories.</summary>
        public Entry[] List(string Path)
        {
            var Parts = Normalize(Path).Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries);
            var Current = Root;

            foreach (var Part in Parts)
            {
                if (!Current.Dirs.TryGetValue(Part, out var Next))
                    return Array.Empty<Entry>();
                Current = Next;
            }

            var Result = new List<Entry>(Current.Files.Values);
            foreach (var Dir in Current.Dirs.Values)
                Result.Add(new Entry { Path = Dir.Path, Name = Dir.Path.Substring(Dir.Path.LastIndexOf('/') + 1), Offset = -1, Length = 0 });

            return Result.ToArray();
        }

        public byte[] ReadFile(string Path)
        {
            var File = Find(Path);
            if (File == null)
                return null;

            var Result = new byte[File.Length];
            Buffer.BlockCopy(Raw, (int)File.Offset, Result, 0, File.Length);
            return Result;
        }

        public static string Normalize(string Path)
        {
            if (string.IsNullOrEmpty(Path))
                return "";

            var Builder = new StringBuilder(Path.Length);
            foreach (var Symbol in Path)
            {
                if ((Symbol == '\\') || (Symbol == '/'))
                {
                    if ((Builder.Length == 0) || (Builder[Builder.Length - 1] != '/'))
                        Builder.Append('/');
                }
                else
                {
                    Builder.Append(Symbol);
                }
            }

            var Value = Builder.ToString().Trim('/');
            return Value;
        }

        private static uint ReadU32(byte[] Data, int Offset) =>
            (uint)(Data[Offset] | (Data[Offset + 1] << 8) | (Data[Offset + 2] << 16) | (Data[Offset + 3] << 24));
    }
}
