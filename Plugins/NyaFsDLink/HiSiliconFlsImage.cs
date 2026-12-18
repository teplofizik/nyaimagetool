using System;
using System.Collections.Generic;
using System.Text;

namespace NyaFsDLink
{
    /// <summary>
    /// HiSilicon camera firmware FLS container, magic "HDVS" (0x53564448).
    ///
    /// 0x94-byte header: magic, total file size, image count, block size,
    /// images size, 0x80 bytes padding. Then nImages 0xFC-byte block headers:
    /// name[32], apptype[128], blksize, imagesize, CRC32, unknown1, imageNr,
    /// unknown[72]. Image data follows the headers; each image's zlib CRC32
    /// is stored in its block header.
    /// Reference: dose.0wnz.at/ipcams/flspack.c (leecher@dose.0wnz.at).
    /// </summary>
    public sealed class HiSiliconFlsImage
    {
        public const uint Magic = 0x53564448;
        public const int HeaderSize = 0x94;
        public const int BlockHeaderSize = 0xFC;
        public const int MaxImages = 64;

        public sealed class ImageEntry
        {
            public int Index;
            public string Name;
            public string AppType;
            public uint BlockSize;
            public uint ImageSize;
            public uint Crc32;
            public uint Unknown1;
            public uint ImageNumber;
            public byte[] Data;
        }

        public readonly bool Correct;
        public readonly uint FileSize;
        public readonly uint BlockSize;
        public readonly uint ImagesSize;
        public readonly ImageEntry[] Images;

        private HiSiliconFlsImage(uint FileSize, uint BlockSize, uint ImagesSize, ImageEntry[] Images)
        {
            this.FileSize = FileSize;
            this.BlockSize = BlockSize;
            this.ImagesSize = ImagesSize;
            this.Images = Images;
            Correct = true;
        }

        public static bool Detect(byte[] Data) => TryParse(Data) != null;

        public static HiSiliconFlsImage TryParse(byte[] Data)
        {
            if ((Data == null) || (Data.Length < HeaderSize + BlockHeaderSize))
                return null;
            if (ReadLe32(Data, 0) != Magic)
                return null;

            var FileSize = ReadLe32(Data, 4);
            var Count = ReadLe32(Data, 8);
            var BlockSize = ReadLe32(Data, 12);
            var ImagesSize = ReadLe32(Data, 16);
            if ((Count == 0) || (Count > MaxImages))
                return null;
            var HeaderEnd = (ulong)HeaderSize + (ulong)Count * BlockHeaderSize;
            if ((HeaderEnd > (ulong)Data.Length) || ((ulong)FileSize > (ulong)Data.Length))
                return null;

            var Cursor = (long)HeaderEnd;
            var Entries = new List<ImageEntry>((int)Count);
            for (var I = 0; I < (int)Count; I++)
            {
                var Offset = HeaderSize + I * BlockHeaderSize;
                var Name = ReadCString(Data, Offset, 32);
                if (String.IsNullOrEmpty(Name))
                    return null;
                var AppType = ReadCString(Data, Offset + 32, 128) ?? "";
                var BlkSize = ReadLe32(Data, Offset + 160);
                var ImgSize = ReadLe32(Data, Offset + 164);
                var Crc = ReadLe32(Data, Offset + 168);
                var Unk1 = ReadLe32(Data, Offset + 172);
                var ImageNr = ReadLe32(Data, Offset + 176);
                if ((ulong)Cursor + ImgSize > (ulong)Data.Length)
                    return null;

                var Content = new byte[(int)ImgSize];
                if (ImgSize != 0)
                    Buffer.BlockCopy(Data, (int)Cursor, Content, 0, (int)ImgSize);
                if (Crc32(Content) != Crc)
                    return null;

                Entries.Add(new ImageEntry
                {
                    Index = I,
                    Name = NormalizeName(Name),
                    AppType = AppType,
                    BlockSize = BlkSize,
                    ImageSize = ImgSize,
                    Crc32 = Crc,
                    Unknown1 = Unk1,
                    ImageNumber = ImageNr,
                    Data = Content
                });
                Cursor += ImgSize;
            }

            return new HiSiliconFlsImage(FileSize, BlockSize, ImagesSize, Entries.ToArray());
        }

        private static string ReadCString(byte[] Data, int Offset, int MaxLength)
        {
            var Length = 0;
            while ((Length < MaxLength) && (Data[Offset + Length] != 0))
                Length++;
            if (Length == 0)
                return null;
            for (var I = 0; I < Length; I++)
                if ((Data[Offset + I] < 0x20) || (Data[Offset + I] > 0x7E))
                    return null;
            return Encoding.ASCII.GetString(Data, Offset, Length);
        }

        private static string NormalizeName(string Name)
        {
            var Result = Name.Replace('\\', '/').TrimStart('/').TrimEnd('/');
            return (Result.Length == 0) ? "image" : Result;
        }

        private static uint Crc32(byte[] Data)
        {
            uint Crc = 0xFFFFFFFFu;
            foreach (var B in Data)
            {
                Crc ^= B;
                for (var Bit = 0; Bit < 8; Bit++)
                    Crc = ((Crc & 1) != 0) ? ((Crc >> 1) ^ 0xEDB88320u) : (Crc >> 1);
            }
            return Crc ^ 0xFFFFFFFFu;
        }

        private static uint ReadLe32(byte[] Data, int Offset) =>
            (uint)(Data[Offset] | (Data[Offset + 1] << 8) | (Data[Offset + 2] << 16) | (Data[Offset + 3] << 24));
    }
}
