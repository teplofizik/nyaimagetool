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
        public readonly bool HasCrc;
        public readonly uint StoredCrc;
        public readonly bool CrcValid;

        public AmbaRomfsFile(string Name, int Offset, int Length, bool HasCrc = false, uint StoredCrc = 0, bool CrcValid = true)
        {
            this.Name = Name;
            this.Offset = Offset;
            this.Length = Length;
            this.HasCrc = HasCrc;
            this.StoredCrc = StoredCrc;
            this.CrcValid = CrcValid;
        }
    }

    /// <summary>
    /// Ambarella ROMFS (flat vendor config/DSP files). Two on-disk layouts exist:
    ///
    /// 1. Legacy A7/A9 (`layout=legacy`): a 2048-byte header with
    ///    `file_count` at +0 and magic 0x66FC328A at +4, 128-byte entries
    ///    (`name[116]`, offset, length, magic 0x2387AB76).
    /// 2. H22/SJ8/Brave8 (`layout=h22`): magic 0x66FC328A at +0, `file_count`
    ///    at +4, 76-byte entries (`name[64]`, length, offset, crc32), entry area
    ///    padded to 6144 bytes, files padded to 2048.
    /// Offsets in both layouts are absolute within the ROMFS blob.
    /// </summary>
    public sealed class AmbaRomfsImage
    {
        public const int HeaderSize = 2048;
        public const int EntrySize = 128;
        public const int NameSize = 116;

        public const int H22EntrySize = 76;
        public const int H22NameSize = 64;

        public const int Sj10EntrySize = 268;
        public const int Sj10NameSize = 256;

        public const int Padding = 2048;
        public const uint HeaderMagic = 0x66FC328A;
        public const uint EntryMagic = 0x2387AB76;

        public readonly bool Correct;
        public readonly byte[] Raw;
        public readonly string Layout;
        public readonly uint FileCount;
        public readonly AmbaRomfsFile[] Files = Array.Empty<AmbaRomfsFile>();

        private AmbaRomfsImage(byte[] Raw, string Layout, uint FileCount, AmbaRomfsFile[] Files)
        {
            this.Raw = Raw;
            this.Layout = Layout;
            this.FileCount = FileCount;
            this.Files = Files;
            Correct = true;
        }

        public static AmbaRomfsImage TryParse(byte[] Data)
        {
            if (Data == null)
                return null;
            if (Data.Length >= 8 && ReadLe32(Data, 0) == HeaderMagic)
            {
                return ParseH22(Data, H22NameSize, "h22")
                    ?? ParseH22(Data, Sj10NameSize, "sj10");
            }
            if (Data.Length < HeaderSize)
                return null;
            if (ReadLe32(Data, 4) != HeaderMagic)
                return null;
            return ParseLegacy(Data);
        }

        private static AmbaRomfsImage ParseLegacy(byte[] Data)
        {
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

                var Name = ReadName(Data, Base, NameSize);
                var Offset = ReadLe32(Data, Base + NameSize);
                var Length = ReadLe32(Data, Base + NameSize + 4);
                if ((Name.Length == 0) || (Offset > (uint)Data.Length) ||
                    (Length > (uint)Data.Length) || ((ulong)Offset + Length > (ulong)Data.Length))
                    continue;

                Files.Add(new AmbaRomfsFile(Name, (int)Offset, (int)Length));
            }

            return new AmbaRomfsImage(Data, "legacy", Count, Files.ToArray());
        }

        private static AmbaRomfsImage ParseH22(byte[] Data, int NameLen, string Layout)
        {
            int EntrySize = NameLen + 12;
            if (Data.Length < 8 + EntrySize)
                return null;
            var Count = ReadLe32(Data, 4);
            if (Count == 0 || Count > 0x10000u)
                return null;
            if ((ulong)8 + (ulong)Count * (ulong)EntrySize > (ulong)Data.Length)
                return null;

            var Files = new List<AmbaRomfsFile>();
            for (uint I = 0; I < Count; I++)
            {
                var Base = 8 + (int)I * EntrySize;
                var Name = ReadName(Data, Base, NameLen);
                var Length = ReadLe32(Data, Base + NameLen);
                var Offset = ReadLe32(Data, Base + NameLen + 4);
                var Crc = ReadLe32(Data, Base + NameLen + 8);
                if ((Name.Length == 0) || (Offset < 8 + Count * (uint)EntrySize) ||
                    (Offset > (uint)Data.Length) || (Length > (uint)Data.Length) ||
                    ((ulong)Offset + Length > (ulong)Data.Length))
                    return null;
                foreach (var Ch in Name)
                    if (Ch < 0x20 || Ch > 0x7E)
                        return null;

                var Valid = Crc32(Data, (int)Offset, (int)Length) == Crc;
                Files.Add(new AmbaRomfsFile(Name, (int)Offset, (int)Length, true, Crc, Valid));
            }

            return new AmbaRomfsImage(Data, Layout, Count, Files.ToArray());
        }

        private static bool DetectH22(byte[] Data, int NameLen)
        {
            int EntrySize = NameLen + 12;
            if (Data.Length < 8 + EntrySize || ReadLe32(Data, 0) != HeaderMagic)
                return false;
            var Count = ReadLe32(Data, 4);
            if (Count == 0 || Count > 0x10000u ||
                (ulong)8 + (ulong)Count * (ulong)EntrySize > (ulong)Data.Length)
                return false;
            var Name = ReadName(Data, 8, NameLen);
            var Length = ReadLe32(Data, 8 + NameLen);
            var Offset = ReadLe32(Data, 8 + NameLen + 4);
            return Name.Length > 0 && Offset >= 8 + Count * (uint)EntrySize &&
                   Offset <= (uint)Data.Length && Length <= (uint)Data.Length &&
                   (ulong)Offset + Length <= (ulong)Data.Length;
        }

        public static bool Detect(byte[] Data)
        {
            if (Data == null)
                return false;

            if (Data.Length >= 8 && ReadLe32(Data, 0) == HeaderMagic)
                return DetectH22(Data, H22NameSize) || DetectH22(Data, Sj10NameSize);

            // Legacy layout: count at +0, magic at +4.
            if (Data.Length < HeaderSize + EntrySize)
                return false;
            if (ReadLe32(Data, 4) != HeaderMagic)
                return false;

            var LegacyCount = ReadLe32(Data, 0);
            if (LegacyCount > (uint)((Data.Length - HeaderSize) / EntrySize))
                return false;

            return (LegacyCount == 0) || (ReadLe32(Data, HeaderSize + NameSize + 8) == EntryMagic);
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

        private static string ReadName(byte[] Data, int Offset, int MaxLength)
        {
            var Length = 0;
            while ((Length < MaxLength) && (Data[Offset + Length] != 0))
                Length++;
            return Encoding.UTF8.GetString(Data, Offset, Length);
        }

        public static uint Crc32(byte[] Data, int Offset, int Length)
        {
            uint Crc = 0xFFFFFFFFu;
            for (int I = 0; I < Length; I++)
                Crc = Crc32Table[(Crc ^ Data[Offset + I]) & 0xFF] ^ (Crc >> 8);
            return Crc ^ 0xFFFFFFFFu;
        }

        private static readonly uint[] Crc32Table = BuildCrc32Table();

        private static uint[] BuildCrc32Table()
        {
            var Table = new uint[256];
            for (uint I = 0; I < 256; I++)
            {
                uint C = I;
                for (int J = 0; J < 8; J++)
                    C = (C & 1) != 0 ? (0xEDB88320u ^ (C >> 1)) : (C >> 1);
                Table[I] = C;
            }
            return Table;
        }

        private static uint ReadLe32(byte[] Data, int Offset) =>
            (uint)(Data[Offset] | (Data[Offset + 1] << 8) | (Data[Offset + 2] << 16) | (Data[Offset + 3] << 24));
    }
}
