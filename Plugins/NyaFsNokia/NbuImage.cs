using System;
using System.Collections.Generic;
using System.Text;

namespace NyaFsNokia
{
    /// <summary>
    /// Nokia NBU backup container. The binary form is a small TOC:
    ///
    ///   0x14  u64 offset of the metadata block
    ///   metadata + 0x14: FILETIME (high dword first), five UTF-16 strings
    ///                    (IMEI, model, name, firmware, language), 0x14 bytes,
    ///                    u32 section count
    ///   entries: 16-byte GUID, u64 section offset, u64 section length
    ///
    /// Section contents are opaque; the plugin exposes every section as a lazy
    /// child. Text NBU files (UTF-16LE IRMC/VMSG message backups, as produced by
    /// some Nokia phones) are also accepted and exposed as messages.txt.
    /// Read-only.
    /// </summary>
    public sealed class NbuImage
    {
        public const long MaxSize = 1024L * 1024 * 1024;

        public sealed class Section
        {
            public int Index;
            public byte[] Guid;
            public string Name;
            public long Offset;
            public long Size;
        }

        public readonly byte[] Raw;
        public readonly bool IsText;
        public readonly string Text;
        public readonly DateTime BackupTime;
        public readonly string Imei;
        public readonly string Model;
        public readonly string PhoneName;
        public readonly string Firmware;
        public readonly string Language;
        public readonly Section[] Sections;

        private NbuImage(byte[] Raw, bool IsText, string Text, DateTime BackupTime,
            string Imei, string Model, string PhoneName, string Firmware, string Language,
            Section[] Sections)
        {
            this.Raw = Raw;
            this.IsText = IsText;
            this.Text = Text;
            this.BackupTime = BackupTime;
            this.Imei = Imei;
            this.Model = Model;
            this.PhoneName = PhoneName;
            this.Firmware = Firmware;
            this.Language = Language;
            this.Sections = Sections;
        }

        public static bool Detect(byte[] Data) => TryParse(Data) != null;

        public static NbuImage TryParse(byte[] Data)
        {
            if ((Data == null) || (Data.Length < 2) || (Data.Length > MaxSize))
                return null;

            var Text = TryParseText(Data);
            if (Text != null)
                return new NbuImage(Data, true, Text, DateTime.MinValue, null, null, null, null, null,
                    Array.Empty<Section>());

            return TryParseBinary(Data);
        }

        private static string TryParseText(byte[] Data)
        {
            if ((Data.Length < 4) || (Data[0] != (byte)'B') || (Data[1] != 0))
                return null;

            try
            {
                var Text = Encoding.Unicode.GetString(Data);
                if (Text.StartsWith("BEGIN:VMSG", StringComparison.Ordinal))
                    return Text;
            }
            catch
            {
            }

            return null;
        }

        private static NbuImage TryParseBinary(byte[] Data)
        {
            if (Data.Length < 0x20)
                return null;

            var Meta = ReadU64(Data, 0x14);
            if (Meta > (ulong)(Data.Length - 0x20))
                return null;

            var Pos = (long)Meta + 0x14;
            if (Pos + 8 > Data.Length)
                return null;

            var FileTime = ((long)ReadU32(Data, (int)Pos) << 32) | ReadU32(Data, (int)Pos + 4);
            Pos += 8;

            DateTime Time;
            try { Time = DateTime.FromFileTimeUtc(FileTime).ToLocalTime(); }
            catch { Time = DateTime.MinValue; }

            var Imei = ReadUtf16(Data, ref Pos);
            var Model = ReadUtf16(Data, ref Pos);
            var Name = ReadUtf16(Data, ref Pos);
            var Firmware = ReadUtf16(Data, ref Pos);
            var Language = ReadUtf16(Data, ref Pos);
            if ((Imei == null) || (Model == null) || (Name == null) || (Firmware == null) || (Language == null))
                return null;

            Pos += 0x14;
            if (Pos + 4 > Data.Length)
                return null;

            var Count = ReadU32(Data, (int)Pos);
            Pos += 4;
            if ((Count == 0) || (Count > 4096))
                return null;

            var Sections = new List<Section>();
            for (var I = 0; I < Count; I++)
            {
                if (Pos + 32 > Data.Length)
                    return null;

                var Guid = new byte[16];
                Buffer.BlockCopy(Data, (int)Pos, Guid, 0, 16);
                Pos += 16;

                var Offset = ReadU64(Data, (int)Pos);
                Pos += 8;
                var Size = ReadU64(Data, (int)Pos);
                Pos += 8;

                if (Offset >= (ulong)Data.Length)
                    return null;
                if (Size > (ulong)Data.Length)
                    Size = 0;

                Sections.Add(new Section
                {
                    Index = I,
                    Guid = Guid,
                    Name = SectionName(Guid),
                    Offset = (long)Offset,
                    Size = (long)Size
                });
            }

            // Some writers store zero/oversized section lengths; fall back to
            // the next TOC offset (or EOF) in that case.
            for (var I = 0; I < Sections.Count; I++)
            {
                var S = Sections[I];
                if ((S.Size > 0) && (S.Offset + S.Size <= Data.Length))
                    continue;

                var End = (long)Data.Length;
                foreach (var Other in Sections)
                    if ((Other.Offset > S.Offset) && (Other.Offset < End))
                        End = Other.Offset;

                S.Size = Math.Max(0, End - S.Offset);
            }

            return new NbuImage(Data, false, null, Time, Imei, Model, Name, Firmware, Language,
                Sections.ToArray());
        }

        private static string ReadUtf16(byte[] Data, ref long Pos)
        {
            if (Pos + 2 > Data.Length)
                return null;

            var Length = (int)ReadU16(Data, (int)Pos);
            Pos += 2;
            if ((Length < 0) || (Pos + Length * 2L > Data.Length))
                return null;

            var Value = Encoding.Unicode.GetString(Data, (int)Pos, Length * 2).TrimEnd('\0');
            Pos += Length * 2L;
            return Value;
        }

        private static string SectionName(byte[] Guid)
        {
            var Key = BitConverter.ToString(Guid).Replace("-", "");
            switch (Key)
            {
                case "08294B2B0E89174B977317C24C1ADBC8": return "Internal files";
                case "EFD42ED0A35138479DD7305C7AF068D3": return "Contacts";
                case "1F0E5865A19F3C499E230E25EB240FE1": return "Groups";
                case "16CDF8E8235E5A4EB735DDDFF1481222": return "Calendar";
                case "5C62973BDCA75441A1C3059DE3246808": return "Memos";
                case "617AEFD1AABEA1499D9D155ABB4CEB8E": return "Messages";                case "471DD465EFE332408C7764CAA383AA33": return "MMS";
                case "7F77905631F957498D96EE445DBEBC5A": return "Bookmarks";
                case "60C2CB9C7E7324418D902EC0D9B0B68C": return "Settings/Contacts";
                case "2DEDC72957682245AED4EB210296A1EE": return "Settings/Calendar";
                case "0ADF7794F782BC48ABA37891DBDBD0CF": return "Settings/Messages";
                case "790047C66ECE7A4481FB307CD956AB10": return "Settings/Basic";
                case "77A4236A99BA9A4BAB16D57B760F16D9": return "Settings/Bookmarks";
                case "2DF5686B1F4B224A92831B06C3C39A35": return "Settings/Advanced";
                case "AD3A1BEC9771B742A56754E2D319F489": return "Memorycard files";
                case "0E3D5F65AF227848939ECD59A45DF129": return "Files";
                case "2391969F60338543A5DE578E1070FA97": return "Settings/Backup";
                default: return "unknown";
            }
        }

        private static ushort ReadU16(byte[] Data, int Offset) =>
            (ushort)(Data[Offset] | (Data[Offset + 1] << 8));

        private static uint ReadU32(byte[] Data, int Offset) =>
            (uint)(Data[Offset] | (Data[Offset + 1] << 8) | (Data[Offset + 2] << 16) | (Data[Offset + 3] << 24));

        private static ulong ReadU64(byte[] Data, int Offset) =>
            ReadU32(Data, Offset) | ((ulong)ReadU32(Data, Offset + 4) << 32);
    }
}
