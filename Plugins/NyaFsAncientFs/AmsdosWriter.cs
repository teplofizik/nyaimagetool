using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Types;
using NyaFs.ImageFormat.Elements.Fs;
using NyaFs.ImageFormat.Elements.Fs.Writer;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace NyaFsAncientFs
{
    /// <summary>
    /// Builds a fresh Amstrad CPC AMSDOS Extended DSK image (40 tracks,
    /// 1 side, 9 sectors of 512 bytes, 1 KiB blocks). The default "data"
    /// format has 180 blocks and sector IDs 0xC1..0xC9; the "system" format
    /// has two reserved tracks, 171 blocks and IDs 0x41..0x49. Root files only;
    /// names are stored as uppercase 8.3. A valid AMSDOS header is generated
    /// when the item carries <c>user.amsdos.type</c> (with optional
    /// <c>user.amsdos.load</c>/<c>user.amsdos.exec</c>), otherwise raw records
    /// are padded with 0x1A to 128-byte boundaries.
    /// </summary>
    public sealed class AmsdosWriter : Writer
    {
        private const int TrackBlockSize = 256 +
            AmsdosFormat.SectorsPerTrack * AmsdosFormat.SectorSize;
        private const int ImageSize = 256 + AmsdosFormat.Tracks * TrackBlockSize;
        private const int MaxEntries = AmsdosFormat.DirectoryEntries;

        private static readonly int[] DataSectorIds =
            { 0xC1, 0xC6, 0xC2, 0xC7, 0xC3, 0xC8, 0xC4, 0xC9, 0xC5 };
        private static readonly int[] SystemSectorIds =
            { 0x41, 0x46, 0x42, 0x47, 0x43, 0x48, 0x44, 0x49, 0x45 };

        private sealed class PlannedFile
        {
            public string Field;
            public bool ReadOnly;
            public bool Hidden;
            public byte[] Payload;
            public int Records;
            public int Extents;
        }

        private sealed class Plan
        {
            public AmsdosFormat Format;
            public readonly List<PlannedFile> Files = new List<PlannedFile>();
            public int Entries;
            public int Blocks;
        }

        private byte[] FsData;

        public override bool HasRawStreamData => FsData != null;
        public override byte[] RawStream => FsData;

        public override bool CheckFilesystem(LinuxFilesystem Fs) => TryPlan(Fs, out _);

        private static bool TryPlan(LinuxFilesystem Fs, out Plan Result)
        {
            Result = null;
            if ((Fs == null) || (Fs.Fs?.Root == null))
                return false;

            string FormatName = Fs.GetFilesystemOption("amsdos", "format", "data");
            var Format = AmsdosFormat.ByName(FormatName);
            if (Format == null)
                return false;

            var P = new Plan { Format = Format };
            var Fields = new HashSet<string>(StringComparer.Ordinal);

            foreach (var Item in Fs.Fs.Root.Items)
            {
                if (Item.ItemType != FilesystemItemType.File)
                    return false;
                if (!(Item is NyaFs.Filesystem.Universal.Items.File File))
                    return false;

                byte[] Content = File.Content ?? Array.Empty<byte>();
                if (Content.Length == 0)
                    return false;

                if (!EncodeName(Item.ShortFilename, out string BaseName, out string Extension))
                    return false;

                string Field = BaseName.PadRight(8) + Extension.PadRight(3);
                if (!Fields.Add(Field))
                    return false;

                bool Hidden = false;
                if (TryGetXattrString(Item.Xattrs, "user.amsdos.hidden", out string HiddenText))
                    Hidden = (HiddenText == "1") ||
                        string.Equals(HiddenText, "true", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(HiddenText, "yes", StringComparison.OrdinalIgnoreCase);

                byte[] Payload;
                if (TryGetXattrString(Item.Xattrs, "user.amsdos.type", out string TypeText))
                {
                    if (!TryParseValue(TypeText, 0xFF, out int Type))
                        return false;

                    int LoadAddress = 0;
                    int ExecAddress = 0;
                    if (TryGetXattrString(Item.Xattrs, "user.amsdos.load", out string LoadText) &&
                        !TryParseValue(LoadText, 0xFFFF, out LoadAddress))
                        return false;
                    if (TryGetXattrString(Item.Xattrs, "user.amsdos.exec", out string ExecText) &&
                        !TryParseValue(ExecText, 0xFFFF, out ExecAddress))
                        return false;

                    byte[] Header = AmsdosHeader.Build(Field, Type, LoadAddress,
                        ExecAddress, Content.Length);
                    Payload = new byte[Header.Length + Content.Length];
                    Array.Copy(Header, 0, Payload, 0, Header.Length);
                    Array.Copy(Content, 0, Payload, Header.Length, Content.Length);
                }
                else
                {
                    int Padded = ((Content.Length + AmsdosFormat.RecordSize - 1) /
                        AmsdosFormat.RecordSize) * AmsdosFormat.RecordSize;
                    Payload = new byte[Padded];
                    Array.Fill(Payload, (byte)0x1A);
                    Array.Copy(Content, 0, Payload, 0, Content.Length);
                }

                int Records = (Payload.Length + AmsdosFormat.RecordSize - 1) /
                    AmsdosFormat.RecordSize;
                int Blocks = (Payload.Length + AmsdosFormat.BlockSize - 1) /
                    AmsdosFormat.BlockSize;
                int Extents = (Records + 127) / 128;
                if ((Records <= 0) || (Extents <= 0))
                    return false;

                P.Files.Add(new PlannedFile
                {
                    Field = Field,
                    ReadOnly = (Item.Mode & 0x92) == 0,
                    Hidden = Hidden,
                    Payload = Payload,
                    Records = Records,
                    Extents = Extents
                });
                P.Entries += Extents;
                P.Blocks += Blocks;
                if ((P.Entries > MaxEntries) ||
                    (AmsdosFormat.DirectoryBlocks + P.Blocks > Format.Blocks))
                    return false;
            }

            Result = P;
            return true;
        }

        public override void WriteFs(LinuxFilesystem Fs)
        {
            if (!TryPlan(Fs, out var Plan))
                throw new InvalidOperationException(
                    "AMSDOS supports root files only, 8.3 names, non-empty files and a 180 KiB (DATA) / 171 KiB (SYSTEM) volume");

            var Format = Plan.Format;
            var Volume = new byte[Format.Blocks * AmsdosFormat.BlockSize];
            Array.Fill(Volume, (byte)0xE5);
            var Directory = new byte[MaxEntries * 32];
            Array.Fill(Directory, (byte)0xE5);

            int Entry = 0;
            int NextBlock = AmsdosFormat.DirectoryBlocks;
            foreach (var File in Plan.Files)
            {
                for (int Extent = 0; Extent < File.Extents; Extent++)
                {
                    int RecordsHere = Math.Min(128, File.Records - Extent * 128);
                    int BlocksHere = (RecordsHere + 7) / 8;
                    int Off = Entry * 32;

                    Directory[Off] = 0;
                    for (int I = 0; I < 11; I++)
                        Directory[Off + 1 + I] = (byte)File.Field[I];
                    if (File.ReadOnly)
                        Directory[Off + 9] |= 0x80;
                    if (File.Hidden)
                        Directory[Off + 10] |= 0x80;

                    Directory[Off + 12] = (byte)(Extent & 0x1F);
                    Directory[Off + 13] = 0;
                    Directory[Off + 14] = (byte)((Extent >> 5) & 0x3F);
                    Directory[Off + 15] = (byte)RecordsHere;

                    for (int B = 0; B < BlocksHere; B++)
                    {
                        int Block = NextBlock + B;
                        Directory[Off + 16 + B] = (byte)Block;

                        int PayloadBlock = Extent * 16 + B;
                        int Src = PayloadBlock * AmsdosFormat.BlockSize;
                        int Dst = Block * AmsdosFormat.BlockSize;
                        Array.Clear(Volume, Dst, AmsdosFormat.BlockSize);
                        if (Src < File.Payload.Length)
                        {
                            int Count = Math.Min(AmsdosFormat.BlockSize,
                                File.Payload.Length - Src);
                            Array.Copy(File.Payload, Src, Volume, Dst, Count);
                        }
                    }

                    NextBlock += BlocksHere;
                    Entry++;
                }
            }

            Array.Copy(Directory, 0, Volume, 0, Directory.Length);

            int[] Ids = (Format == AmsdosFormat.System) ? SystemSectorIds : DataSectorIds;
            int Gap3 = (Format == AmsdosFormat.System) ? 0x2A : 0x52;
            var Image = new byte[ImageSize];
            WriteAscii(Image, 0, CpcDskImage.ExtendedMagic);
            WriteAscii(Image, 0x22, "NyaImageTool");
            Image[0x30] = (byte)AmsdosFormat.Tracks;
            Image[0x31] = (byte)AmsdosFormat.Sides;
            for (int Track = 0; Track < AmsdosFormat.Tracks; Track++)
                Image[0x34 + Track] = (byte)(TrackBlockSize / 256);

            for (int Track = 0; Track < AmsdosFormat.Tracks; Track++)
            {
                int TrackOff = 256 + Track * TrackBlockSize;
                WriteAscii(Image, TrackOff, CpcDskImage.TrackMagic);
                Image[TrackOff + 0x10] = (byte)Track;
                Image[TrackOff + 0x11] = 0;
                Image[TrackOff + 0x12] = 0;
                Image[TrackOff + 0x13] = 0;
                Image[TrackOff + 0x14] = 2; // 512-byte sectors
                Image[TrackOff + 0x15] = (byte)AmsdosFormat.SectorsPerTrack;
                Image[TrackOff + 0x16] = (byte)Gap3;
                Image[TrackOff + 0x17] = 0xE5;

                int VolumeTrack = Track - Format.ReservedTracks;
                for (int I = 0; I < AmsdosFormat.SectorsPerTrack; I++)
                {
                    int Record = TrackOff + 0x18 + I * 8;
                    int Id = Ids[I];
                    Image[Record] = (byte)Track;
                    Image[Record + 1] = 0;
                    Image[Record + 2] = (byte)Id;
                    Image[Record + 3] = 2;
                    Image[Record + 4] = 0;
                    Image[Record + 5] = 0;
                    Image[Record + 6] = (byte)(AmsdosFormat.SectorSize & 0xFF);
                    Image[Record + 7] = (byte)(AmsdosFormat.SectorSize >> 8);

                    int DataOff = TrackOff + 0x100 + I * AmsdosFormat.SectorSize;
                    if (VolumeTrack < 0)
                    {
                        Array.Fill(Image, (byte)0xE5, DataOff, AmsdosFormat.SectorSize);
                        continue;
                    }

                    int LogicalSector = VolumeTrack * AmsdosFormat.SectorsPerTrack +
                        (Id - Format.FirstSectorId);
                    int Src = LogicalSector * AmsdosFormat.SectorSize;
                    if ((Src >= 0) && (Src + AmsdosFormat.SectorSize <= Volume.Length))
                        Array.Copy(Volume, Src, Image, DataOff, AmsdosFormat.SectorSize);
                    else
                        Array.Fill(Image, (byte)0xE5, DataOff, AmsdosFormat.SectorSize);
                }
            }

            FsData = Image;
        }

        private static void WriteAscii(byte[] Data, int Offset, string Text)
        {
            for (int I = 0; I < Text.Length; I++)
                Data[Offset + I] = (byte)Text[I];
        }

        private static bool EncodeName(string Name, out string BaseName, out string Extension)
        {
            BaseName = "";
            Extension = "";
            if (string.IsNullOrEmpty(Name))
                return false;

            int Slash = Name.LastIndexOfAny(new[] { '/', '\\' });
            if (Slash >= 0)
                Name = Name.Substring(Slash + 1);

            string BasePart = Name;
            string ExtPart = "";
            int Dot = Name.LastIndexOf('.');
            if (Dot >= 0)
            {
                BasePart = Name.Substring(0, Dot);
                ExtPart = Name.Substring(Dot + 1);
            }
            if ((BasePart.Length == 0) || (BasePart.Length > 8) || (ExtPart.Length > 3))
                return false;

            var B = new StringBuilder(8);
            foreach (char C in BasePart)
            {
                char U = char.ToUpperInvariant(C);
                B.Append(IsAllowed(U) ? U : '_');
            }
            var E = new StringBuilder(3);
            foreach (char C in ExtPart)
            {
                char U = char.ToUpperInvariant(C);
                E.Append(IsAllowed(U) ? U : '_');
            }

            BaseName = B.ToString();
            Extension = E.ToString();
            return BaseName.Length > 0;
        }

        private static bool IsAllowed(char C) =>
            ((C >= 'A') && (C <= 'Z')) ||
            ((C >= '0') && (C <= '9')) ||
            (C == '_') || (C == '-') || (C == '$');

        private static bool TryGetXattrString(Dictionary<string, byte[]> Xattrs,
            string Name, out string Value)
        {
            Value = null;
            if ((Xattrs == null) || !Xattrs.TryGetValue(Name, out byte[] Bytes) ||
                (Bytes == null))
                return false;
            Value = Encoding.Latin1.GetString(Bytes).Trim();
            return true;
        }

        private static bool TryParseValue(string Text, int Max, out int Value)
        {
            Value = 0;
            if (string.IsNullOrWhiteSpace(Text))
                return false;
            string Trimmed = Text.Trim();
            bool Hex = Trimmed.StartsWith("0x", StringComparison.OrdinalIgnoreCase);
            if (Hex)
            {
                Trimmed = Trimmed.Substring(2);
                if ((Trimmed.Length == 0) ||
                    !int.TryParse(Trimmed, NumberStyles.HexNumber,
                        CultureInfo.InvariantCulture, out Value))
                    return false;
            }
            else if (!int.TryParse(Trimmed, NumberStyles.Integer,
                CultureInfo.InvariantCulture, out Value))
            {
                return false;
            }
            return (Value >= 0) && (Value <= Max);
        }
    }
}
