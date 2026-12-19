using NyaFs.ImageFormat;
using System;
using System.Collections.Generic;
using System.Text;

namespace NyaFsAmbarella
{
    /// <summary>
    /// Ambarella FwMod/AmbaSysFW firmware image (H22 action cameras/dashcams,
    /// e.g. AKASO Brave 8 `AmbaSysFW_*.bin`, SJCAM SJ8 Pro, Firefly X):
    ///
    /// Outer header: 32-byte name field, magic 0x8732DFE6 at 0x20, CRC32 of
    /// content [headerSize..EOF) at 0x24, zero padding and optional section
    /// table; first section header starts after the header (0x230 or 0x234,
    /// located by the first 0x90EB24A3 section magic).
    ///
    /// Each section: 256-byte `FwModPartHeader`:
    ///   0x00 u32 CRC32 of payload (standard zlib CRC32)
    ///   0x04 u32 version
    ///   0x08 u32 build stamp
    ///   0x0C u32 payload length
    ///   0x10 u32 load address
    ///   0x14 u32 flags 1
    ///   0x18 u32 magic 0xA324EB90
    ///   0x1C u32 flags 2
    /// followed by payload; the next header starts at header + 256 + length.
    /// </summary>
    public sealed class AmbaFirmwareImage
    {
        public sealed class Section
        {
            public int Index;
            public long Offset;
            public long PayloadOffset;
            public long Size;
            public uint StoredCrc;
            public uint CalculatedCrc;
            public bool CrcValid;
            public uint Version;
            public uint Stamp;
            public uint LoadAddress;
            public uint Flags1;
            public uint Flags2;
            public string Kind;
        }

        public const uint OuterMagic = 0x8732DFE6u;
        public const uint SectionMagic = 0xA324EB90u;
        public const int SectionHeaderSize = 0x100;

        public bool Correct { get; private set; }
        public long HeaderSize { get; private set; }
        public uint FileCrcStored { get; private set; }
        public uint FileCrcCalculated { get; private set; }
        public Section[] Sections { get; private set; }

        private AmbaFirmwareImage()
        {
            Correct = true;
            Sections = Array.Empty<Section>();
        }

        public static bool Detect(ImageData Image) => TryParse(Image) != null;

        public static AmbaFirmwareImage TryParse(byte[] Data) =>
            (Data == null) ? null : TryParse(new ImageData(Data));

        public static AmbaFirmwareImage TryParse(ImageData Image)
        {
            if (Image == null || Image.Length < 0x240)
                return null;

            try
            {
                var Head = Image.ReadArray(0, 0x30);
                if (Le32(Head, 0x20) != OuterMagic)
                    return null;

                uint StoredCrc = Le32(Head, 0x24);

                // Locate the first section header by its magic; outer header
                // lengths vary (0x230 SJ8 Pro, 0x234 AKASO/Brave8).
                int SearchLen = (int)Math.Min(0x1000, Image.Length);
                var Search = Image.ReadArray(0, SearchLen);
                int Marker = FindMarker(Search);
                while (Marker >= 0)
                {
                    long HeaderSize = Marker - 0x18;
                    if (HeaderSize >= 0x40 && HeaderSize <= 0x800)
                    {
                        uint CalcFileCrc = Crc32(Image, HeaderSize, Image.Length - HeaderSize);
                        if (CalcFileCrc == StoredCrc)
                        {
                            if (TryParseChain(Image, HeaderSize, out var Sections))
                                return new AmbaFirmwareImage
                                {
                                    HeaderSize = HeaderSize,
                                    FileCrcStored = StoredCrc,
                                    FileCrcCalculated = CalcFileCrc,
                                    Sections = Sections
                                };
                        }
                    }

                    int Next = FindMarker(Search, Marker + 4);
                    Marker = Next;
                }

                return null;
            }
            catch
            {
                return null;
            }
        }

        private static bool TryParseChain(ImageData Image, long HeaderSize, out Section[] Sections)
        {
            Sections = Array.Empty<Section>();
            var Result = new List<Section>();
            long Pos = HeaderSize;

            while (Pos < Image.Length)
            {
                if (Pos + SectionHeaderSize > Image.Length)
                    return false;
                var Head = Image.ReadArray(Pos, 32);
                if (Le32(Head, 0x18) != SectionMagic)
                    return false;

                uint StoredCrc = Le32(Head, 0x00);
                uint Version = Le32(Head, 0x04);
                uint Stamp = Le32(Head, 0x08);
                uint Length = Le32(Head, 0x0C);
                uint Load = Le32(Head, 0x10);
                uint Flags1 = Le32(Head, 0x14);
                uint Flags2 = Le32(Head, 0x1C);
                if (Length == 0 || (long)Length > Image.Length - Pos - SectionHeaderSize)
                    return false;

                long PayloadOffset = Pos + SectionHeaderSize;
                uint CalcCrc = Crc32(Image, PayloadOffset, Length);
                if (CalcCrc != StoredCrc)
                    return false;

                Result.Add(new Section
                {
                    Index = Result.Count,
                    Offset = Pos,
                    PayloadOffset = PayloadOffset,
                    Size = Length,
                    StoredCrc = StoredCrc,
                    CalculatedCrc = CalcCrc,
                    CrcValid = true,
                    Version = Version,
                    Stamp = Stamp,
                    LoadAddress = Load,
                    Flags1 = Flags1,
                    Flags2 = Flags2,
                    Kind = DetectKind(Image, PayloadOffset, Length)
                });

                Pos = PayloadOffset + Length;
                if (Result.Count > 64)
                    return false;
            }

            if (Pos != Image.Length || Result.Count == 0)
                return false;
            Sections = Result.ToArray();
            return true;
        }

        private static int FindMarker(byte[] Data, int Start = 0)
        {
            for (int I = Start; I + 4 <= Data.Length; I++)
            {
                if (Data[I] == 0x90 && Data[I + 1] == 0xEB && Data[I + 2] == 0x24 && Data[I + 3] == 0xA3)
                    return I;
            }
            return -1;
        }

        private static string DetectKind(ImageData Image, long Offset, long Size)
        {
            if (Size < 4)
                return "data";
            var M = Image.ReadArray(Offset, (int)Math.Min(16, Size));
            if (M[0] == 0x8A && M[1] == 0x32 && M[2] == 0xFC && M[3] == 0x66)
                return "Ambarella ROMFS";
            if (M[0] == 0x27 && M[1] == 0x05 && M[2] == 0x19 && M[3] == 0x56)
                return "uImage";
            if (M[0] == (byte)'h' && M[1] == (byte)'s' && M[2] == (byte)'q' && M[3] == (byte)'s')
                return "SquashFS";
            if (M[0] == (byte)'s' && M[1] == (byte)'q' && M[2] == (byte)'s' && M[3] == (byte)'h')
                return "SquashFS";
            if (M[0] == 0xD0 && M[1] == 0x0D && M[2] == 0xFE && M[3] == 0xED)
                return "DTB";
            if (M[0] == 0x7F && M[1] == (byte)'E' && M[2] == (byte)'L' && M[3] == (byte)'F')
                return "ELF";
            if (M[0] == 0x1F && M[1] == 0x8B && M[2] == 0x08)
                return "gzip";
            if (M[0] == (byte)'U' && M[1] == (byte)'B' && M[2] == (byte)'I' && M[3] == (byte)'#')
                return "UBI";
            if (M[0] == 0x31 && M[1] == 0x18 && M[2] == 0x10 && M[3] == 0x06)
                return "UBIFS";
            return "data";
        }

        public static uint Crc32(ImageData Image, long Offset, long Length)
        {
            uint Crc = 0xFFFFFFFFu;
            long Pos = Offset;
            long Remaining = Length;
            var Buffer = new byte[65536];
            while (Remaining > 0)
            {
                int Chunk = (int)Math.Min(Buffer.Length, Remaining);
                var Data = Image.ReadArray(Pos, Chunk);
                for (int I = 0; I < Chunk; I++)
                    Crc = Crc32Table[(Crc ^ Data[I]) & 0xFF] ^ (Crc >> 8);
                Pos += Chunk;
                Remaining -= Chunk;
            }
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

        private static uint Le32(byte[] Data, int Offset) =>
            (uint)(Data[Offset] | (Data[Offset + 1] << 8) | (Data[Offset + 2] << 16) | (Data[Offset + 3] << 24));
    }
}
