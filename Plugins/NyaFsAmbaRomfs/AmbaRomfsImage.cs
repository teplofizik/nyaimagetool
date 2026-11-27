using System;
using System.Collections.Generic;
using System.Text;

namespace NyaFsAmbaRomfs
{
    public sealed class AmbaRomfsFile
    {
        public readonly string Name;
        public readonly int Offset;
        public readonly int Length;

        public AmbaRomfsFile(string Name, int Offset, int Length)
        {
            this.Name = Name;
            this.Offset = Offset;
            this.Length = Length;
        }
    }

    /// <summary>
    /// Ambarella ROMFS (used by A7/A9 firmware `rom_fw`-like partitions). Flat
    /// filesystem: a 2048-byte header (`file_count`, magic 0x66FC328A), an array of
    /// 128-byte entries (name[116], offset, length, magic 0x2387AB76), then data.
    /// Every file and the entry area are padded to 2048 bytes.
    /// </summary>
    public sealed class AmbaRomfsImage
    {
        public const int HeaderSize = 2048;
        public const int EntrySize = 128;
        public const int NameSize = 116;
        public const int Padding = 2048;
        public const uint HeaderMagic = 0x66FC328A;
        public const uint EntryMagic = 0x2387AB76;

        public readonly bool Correct;
        public readonly byte[] Raw;
        public readonly uint FileCount;
        public readonly AmbaRomfsFile[] Files = Array.Empty<AmbaRomfsFile>();

        private AmbaRomfsImage(byte[] Raw, uint FileCount, AmbaRomfsFile[] Files)
        {
            this.Raw = Raw;
            this.FileCount = FileCount;
            this.Files = Files;
            Correct = true;
        }

        public static AmbaRomfsImage TryParse(byte[] Data)
        {
            if ((Data == null) || (Data.Length < HeaderSize))
                return null;
            if (ReadLe32(Data, 4) != HeaderMagic)
                return null;

            var Count = ReadLe32(Data, 0);
            if (Count > (uint)((Data.Length - HeaderSize) / EntrySize))
                return null;
            if ((Count > 0) && (ReadLe32(Data, HeaderSize + NameSize + 8) != EntryMagic))
                return null;

            var Files = new List<AmbaRomfsFile>();
            for (uint I = 0; I < Count; I++)
            {
                var Base = HeaderSize + (int)I * EntrySize;
                if (ReadLe32(Data, Base + NameSize + 8) != EntryMagic)
                    continue;

                var Name = ReadName(Data, Base);
                var Offset = ReadLe32(Data, Base + NameSize);
                var Length = ReadLe32(Data, Base + NameSize + 4);
                if ((Name.Length == 0) || (Offset > (uint)Data.Length) ||
                    (Length > (uint)Data.Length) || ((ulong)Offset + Length > (ulong)Data.Length))
                    continue;

                Files.Add(new AmbaRomfsFile(Name, (int)Offset, (int)Length));
            }

            return new AmbaRomfsImage(Data, Count, Files.ToArray());
        }

        public static bool Detect(byte[] Data)
        {
            if ((Data == null) || (Data.Length < HeaderSize + EntrySize))
                return false;
            if (ReadLe32(Data, 4) != HeaderMagic)
                return false;

            var Count = ReadLe32(Data, 0);
            if (Count > (uint)((Data.Length - HeaderSize) / EntrySize))
                return false;

            return (Count == 0) || (ReadLe32(Data, HeaderSize + NameSize + 8) == EntryMagic);
        }

        public AmbaRomfsFile Find(string Name)
        {
            var Normalized = Normalize(Name);
            foreach (var File in Files)
                if (string.Equals(File.Name, Normalized, StringComparison.Ordinal))
                    return File;
            return null;
        }

        public byte[] ReadFile(string Name)
        {
            var File = Find(Name);
            if (File == null)
                return null;

            var Result = new byte[File.Length];
            Buffer.BlockCopy(Raw, File.Offset, Result, 0, File.Length);
            return Result;
        }

        public static string Normalize(string Path)
        {
            if (string.IsNullOrEmpty(Path) || (Path == "/"))
                return "";

            Path = Path.Replace('\\', '/');
            return Path.TrimStart('/');
        }

        private static string ReadName(byte[] Data, int Offset)
        {
            var Length = 0;
            while ((Length < NameSize) && (Data[Offset + Length] != 0))
                Length++;
            return Encoding.UTF8.GetString(Data, Offset, Length);
        }

        private static uint ReadLe32(byte[] Data, int Offset) =>
            (uint)(Data[Offset] | (Data[Offset + 1] << 8) | (Data[Offset + 2] << 16) | (Data[Offset + 3] << 24));
    }
}
