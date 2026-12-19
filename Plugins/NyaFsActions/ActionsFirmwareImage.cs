using NyaFs.ImageFormat;
using System;
using System.Collections.Generic;
using System.Text;

namespace NyaFsActions
{
    /// <summary>
    /// Actions Semiconductor "ActionsFirmware" EZTool package (used by Micca
    /// digital photo frames, e.g. M1003Z / M1503ZM `AMAMUPUP.bin`):
    ///
    ///   0x00  "ActionsFirmware\0" (16 bytes)
    ///   0x10  "EZToolVer:vX.YZ\0" (16 bytes)
    ///   0x20  "CHECKSUM\0" + zero padding (16 bytes)
    ///   0x30  u32 table offset (0x40), u32 data size (file length - 0x40),
    ///         u32 reserved, u32 sum32 of bytes [0x40, EOF)
    ///   0x40  section table: 32-byte records `name[16]`, u32 offset, u32 size,
    ///         u32 extra/actual FIRM size, u32 flags, terminated by an empty name
    ///
    /// The FIRM section is an Actions LFI filesystem.
    /// </summary>
    public sealed class ActionsFirmwareImage
    {
        public sealed class Section
        {
            public int Index;
            public string Name;
            public long Offset;
            public long Size;
            public uint Extra1;
            public uint Extra2;
            public string Description;
        }

        public bool Correct { get; private set; }
        public string EzToolVersion { get; private set; }
        public long TableOffset { get; private set; }
        public long DataSize { get; private set; }
        public uint StoredChecksum { get; private set; }
        public uint CalculatedChecksum { get; private set; }
        public bool ChecksumValid { get; private set; }
        public Section[] Sections { get; private set; }

        private ActionsFirmwareImage()
        {
            Correct = true;
            EzToolVersion = "";
            Sections = Array.Empty<Section>();
        }

        public static bool Detect(ImageData Image) => TryParse(Image) != null;

        public static ActionsFirmwareImage TryParse(byte[] Data) =>
            (Data == null) ? null : TryParse(new ImageData(Data));

        public static ActionsFirmwareImage TryParse(ImageData Image)
        {
            if (Image == null || Image.Length < 0x80)
                return null;

            try
            {
                var Head = Image.ReadArray(0, 0x40);
                if (!Match(Head, 0, "ActionsFirmware\0"))
                    return null;
                if (!Match(Head, 0x10, "EZToolVer:"))
                    return null;
                if (!Match(Head, 0x20, "CHECKSUM"))
                    return null;

                string Version = ReadCString(Head, 0x10, 16);
                if (!Version.StartsWith("EZToolVer:", StringComparison.Ordinal))
                    return null;
                Version = Version.Substring("EZToolVer:".Length).Trim();
                if (Version.Length == 0)
                    return null;

                uint TableOffset = Le32(Head, 0x30);
                uint DataSize = Le32(Head, 0x34);
                uint StoredChecksum = Le32(Head, 0x3C);
                if (TableOffset < 0x40 || TableOffset > 0x1000 || TableOffset >= Image.Length)
                    return null;
                if ((long)TableOffset + DataSize != Image.Length)
                    return null;
                if ((DataSize & 3u) != 0)
                    return null;

                uint Calculated = ActionsSum.Sum32(Image, TableOffset, DataSize);
                if (Calculated != StoredChecksum)
                    return null;

                var Sections = new List<Section>();
                var Used = new HashSet<string>(StringComparer.Ordinal);
                long Pos = TableOffset;
                for (int I = 0; I < 64 && Pos + 0x20 <= Image.Length; I++, Pos += 0x20)
                {
                    var Raw = Image.ReadArray(Pos, 0x20);
                    if (Raw[0] == 0)
                        break;

                    int NameEnd = 0;
                    while (NameEnd < 16 && Raw[NameEnd] != 0)
                        NameEnd++;
                    if (NameEnd == 0 || NameEnd == 16)
                        return null;

                    string Name = Encoding.ASCII.GetString(Raw, 0, NameEnd);
                    foreach (var Ch in Name)
                        if (Ch < 0x20 || Ch > 0x7E || Ch == '/' || Ch == '\\')
                            return null;

                    uint Offset = Le32(Raw, 0x10);
                    uint Field2 = Le32(Raw, 0x14);
                    uint Field3 = Le32(Raw, 0x18);
                    uint Field4 = Le32(Raw, 0x1C);

                    long Size = Field2;
                    if (Name == "FIRM" && Field3 > 0 && (long)Offset + Field3 <= Image.Length)
                        Size = Field3;
                    else if ((long)Offset + Size > Image.Length && Field3 > 0 &&
                             (long)Offset + Field3 <= Image.Length)
                        Size = Field3;

                    if (Offset < Pos + 0x20 || Size <= 0 || Offset + Size > Image.Length)
                        return null;

                    Sections.Add(new Section
                    {
                        Index = Sections.Count,
                        Name = Name,
                        Offset = Offset,
                        Size = Size,
                        Extra1 = Field2,
                        Extra2 = Field3,
                        Description = $"Actions EZTool section {Name} ({Size} bytes @0x{Offset:x})"
                    });
                }

                if (Sections.Count == 0)
                    return null;

                var Result = new ActionsFirmwareImage
                {
                    EzToolVersion = Version,
                    TableOffset = TableOffset,
                    DataSize = DataSize,
                    StoredChecksum = StoredChecksum,
                    CalculatedChecksum = Calculated,
                    ChecksumValid = true,
                    Sections = Sections.ToArray()
                };
                return Result;
            }
            catch
            {
                return null;
            }
        }

        private static string ReadCString(byte[] Data, int Offset, int Max)
        {
            int End = Offset;
            int Limit = Math.Min(Data.Length, Offset + Max);
            while (End < Limit && Data[End] != 0)
                End++;
            return Encoding.ASCII.GetString(Data, Offset, End - Offset);
        }

        private static bool Match(byte[] Data, int Offset, string Text)
        {
            if (Offset < 0 || Offset + Text.Length > Data.Length)
                return false;
            for (int I = 0; I < Text.Length; I++)
                if (Data[Offset + I] != (byte)Text[I])
                    return false;
            return true;
        }

        private static uint Le32(byte[] Data, int Offset) =>
            (uint)(Data[Offset] | (Data[Offset + 1] << 8) | (Data[Offset + 2] << 16) | (Data[Offset + 3] << 24));
    }
}
