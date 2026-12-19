using NyaFs.ImageFormat;
using System;
using System.Collections.Generic;
using System.Text;

namespace NyaFsActions
{
    /// <summary>
    /// Actions Semiconductor LFI firmware filesystem.
    ///
    /// Two header variants are seen in the wild:
    ///   magic "55 AA F0 0F" (newer, documented by atj2157 lfi_tool.py):
    ///     +0x04 version string, +0x10 directory sum32, +0x1FE header sum16
    ///   magic "55 AA F2 0F" (older Micca photo frames):
    ///     +0x04 version string, +0x18 marker, +0x1C directory sum32
    ///
    /// Both have a directory of 32-byte entries at +0x200 (up to 240 entries):
    ///   name[11] (8.3, space padded), +0x10 offset in 512-byte sectors from
    ///   the LFI start, +0x14 length, +0x1C sum32 of the file data.
    /// Checksums are plain sums of little-endian 16/32-bit words.
    /// </summary>
    public sealed class ActionsLfiImage
    {
        public sealed class FileEntry
        {
            public int Index;
            public string Name;
            public uint OffsetSectors;
            public long Offset;
            public long Size;
            public uint StoredChecksum;
            public uint CalculatedChecksum;
            public bool ChecksumValid;
        }

        public bool Correct { get; private set; }
        public string Version { get; private set; }
        public string Variant { get; private set; }
        public bool DirectoryChecksumValid { get; private set; }
        public bool HeadChecksumValid { get; private set; }
        public uint StoredDirectoryChecksum { get; private set; }
        public uint CalculatedDirectoryChecksum { get; private set; }
        public FileEntry[] Files { get; private set; }

        private ActionsLfiImage()
        {
            Correct = true;
            Version = "";
            Variant = "";
            Files = Array.Empty<FileEntry>();
        }

        public static bool Detect(ImageData Image) => TryParse(Image) != null;

        public static ActionsLfiImage TryParse(byte[] Data) =>
            (Data == null) ? null : TryParse(new ImageData(Data));

        public static ActionsLfiImage TryParse(ImageData Image)
        {
            if (Image == null || Image.Length < 0x2000)
                return null;

            try
            {
                var Magic = Image.ReadArray(0, 4);
                bool NewVariant;
                if (Magic[0] == 0x55 && Magic[1] == 0xAA && Magic[2] == 0xF0 && Magic[3] == 0x0F)
                    NewVariant = true;
                else if (Magic[0] == 0x55 && Magic[1] == 0xAA && Magic[2] == 0xF2 && Magic[3] == 0x0F)
                    NewVariant = false;
                else
                    return null;

                string Version;
                if (NewVariant)
                {
                    Version = ActionsSum.ReadCString(Image, 4, 12);
                }
                else
                {
                    Version = ActionsSum.ReadCString(Image, 4, 20);
                }

                if (String.IsNullOrEmpty(Version))
                    return null;
                foreach (var Ch in Version)
                    if (Ch < 0x20 || Ch > 0x7E)
                        return null;

                uint CalculatedDir = ActionsSum.Sum32(Image, 0x200, 0x1E00);
                uint StoredDir = NewVariant ? Image.ReadUInt32(0x10) : Image.ReadUInt32(0x1C);
                if (StoredDir != CalculatedDir)
                    return null;

                bool HeadValid = NewVariant
                    ? (Image.ReadUInt16(0x1FE) == ActionsSum.Sum16(Image, 0, 0x1FE))
                    : true;

                var Files = new List<FileEntry>();
                var UsedNames = new HashSet<string>(StringComparer.Ordinal);
                for (int I = 0; I < 240; I++)
                {
                    long Pos = 0x200 + I * 0x20;
                    var Raw = Image.ReadArray(Pos, 0x20);
                    if (Raw[0] == 0)
                        break;

                    string Name = DecodeName(Raw);
                    if (String.IsNullOrEmpty(Name) || !UsedNames.Add(Name))
                        return null;

                    uint OffsetSectors = Le32(Raw, 0x10);
                    uint Length = Le32(Raw, 0x14);
                    uint StoredSum = Le32(Raw, 0x1C);
                    long AbsOffset = (long)OffsetSectors * 512;
                    if ((Length & 3u) != 0)
                        return null;
                    if (Length > 0 && (AbsOffset < 0x2000 || AbsOffset + Length > Image.Length))
                        return null;
                    if (AbsOffset > Image.Length)
                        return null;

                    uint Calculated = Length == 0 ? 0u : ActionsSum.Sum32(Image, AbsOffset, Length);
                    bool FileSumOk = Calculated == StoredSum;

                    Files.Add(new FileEntry
                    {
                        Index = I,
                        Name = Name,
                        OffsetSectors = OffsetSectors,
                        Offset = AbsOffset,
                        Size = Length,
                        StoredChecksum = StoredSum,
                        CalculatedChecksum = Calculated,
                        ChecksumValid = FileSumOk
                    });

                    if (!FileSumOk)
                        return null;
                }

                if (Files.Count == 0)
                    return null;

                return new ActionsLfiImage
                {
                    Version = Version,
                    Variant = NewVariant ? "f0" : "f2",
                    DirectoryChecksumValid = true,
                    HeadChecksumValid = HeadValid,
                    StoredDirectoryChecksum = StoredDir,
                    CalculatedDirectoryChecksum = CalculatedDir,
                    Files = Files.ToArray()
                };
            }
            catch
            {
                return null;
            }
        }

        private static string DecodeName(byte[] Raw)
        {
            int BaseLen = 8;
            while (BaseLen > 0 && (Raw[BaseLen - 1] == 0x20 || Raw[BaseLen - 1] == 0))
                BaseLen--;
            int ExtLen = 3;
            while (ExtLen > 0 && (Raw[8 + ExtLen - 1] == 0x20 || Raw[8 + ExtLen - 1] == 0))
                ExtLen--;

            string BaseName = Encoding.ASCII.GetString(Raw, 0, BaseLen);
            string Ext = Encoding.ASCII.GetString(Raw, 8, ExtLen);
            string Name = Ext.Length > 0 ? BaseName + "." + Ext : BaseName;
            foreach (var Ch in Name)
                if (Ch < 0x20 || Ch > 0x7E || Ch == '/' || Ch == '\\')
                    return null;
            return Name;
        }

        private static uint Le32(byte[] Data, int Offset) =>
            (uint)(Data[Offset] | (Data[Offset + 1] << 8) | (Data[Offset + 2] << 16) | (Data[Offset + 3] << 24));
    }
}
