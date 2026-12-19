using System;
using System.Collections.Generic;
using System.Text;

namespace NyaFsDLink
{
    /// <summary>
    /// Smtsec HiSilicon camera firmware FLS container (for example SIP-E200STA).
    ///
    /// 64-byte header: magic 0x12345678, unk1=0x10, unk2=1, block size,
    /// image count, total file size, unk3=1, padding[8], magic2=0x12345678;
    /// then nImage 256-byte entries { filename[128], size, offset,
    /// padding[30] }; section data; 64-byte footer (same magic pair).
    /// Reference: dose.0wnz.at/ipcams/smtpack.c (leecher@dose.0wnz.at).
    /// </summary>
    public sealed class SmtsecFlsImage
    {
        public const uint Magic = 0x12345678;
        public const int HeaderSize = 64;
        public const int EntrySize = 256;
        public const int FooterSize = 64;
        public const int MaxImages = 4096;

        public sealed class FileEntry
        {
            public int Index;
            public string Name;
            public uint Size;
            public uint Offset;
            public byte[] Data;
        }

        public readonly bool Correct;
        public readonly uint Unknown1;
        public readonly uint Unknown2;
        public readonly uint BlockSize;
        public readonly int NumImages;
        public readonly uint FileSize;
        public readonly uint Unknown3;
        public readonly FileEntry[] Files;

        private SmtsecFlsImage(uint Unknown1, uint Unknown2, uint BlockSize,
            uint FileSize, uint Unknown3, FileEntry[] Files)
        {
            this.Unknown1 = Unknown1;
            this.Unknown2 = Unknown2;
            this.BlockSize = BlockSize;
            this.NumImages = Files.Length;
            this.FileSize = FileSize;
            this.Unknown3 = Unknown3;
            this.Files = Files;
            Correct = true;
        }

        public static bool Detect(byte[] Data) => TryParse(Data) != null;

        public static SmtsecFlsImage TryParse(byte[] Data)
        {
            if ((Data == null) || (Data.Length < HeaderSize + EntrySize + FooterSize))
                return null;
            if ((ReadLe32(Data, 0) != Magic) || (ReadLe32(Data, 0x3C) != Magic))
                return null;

            var Unknown1 = ReadLe32(Data, 4);
            var Unknown2 = ReadLe32(Data, 8);
            var BlockSize = ReadLe32(Data, 12);
            var Count = ReadLe32(Data, 16);
            var FileSize = ReadLe32(Data, 20);
            var Unknown3 = ReadLe32(Data, 24);
            if ((Count == 0) || (Count > MaxImages))
                return null;
            var HeaderEnd = (ulong)HeaderSize + (ulong)Count * EntrySize;
            if ((HeaderEnd > (ulong)Data.Length) || (FileSize > (ulong)Data.Length))
                return null;

            var FooterOffset = Data.Length - FooterSize;
            if ((ReadLe32(Data, FooterOffset) != Magic) ||
                (ReadLe32(Data, FooterOffset + FooterSize - 4) != Magic))
                return null;

            var Files = new List<FileEntry>((int)Count);
            for (var I = 0; I < (int)Count; I++)
            {
                var EntryOffset = HeaderSize + I * EntrySize;
                var Name = ReadCString(Data, EntryOffset, 128);
                if (String.IsNullOrEmpty(Name))
                    return null;
                var Size = ReadLe32(Data, EntryOffset + 128);
                var Offset = ReadLe32(Data, EntryOffset + 132);
                if (((ulong)Offset < HeaderEnd) || ((ulong)Offset + Size > (ulong)FooterOffset))
                    return null;

                var Content = new byte[(int)Size];
                if (Size != 0)
                    Buffer.BlockCopy(Data, (int)Offset, Content, 0, (int)Size);
                Files.Add(new FileEntry
                {
                    Index = I,
                    Name = NormalizeName(Name),
                    Size = Size,
                    Offset = Offset,
                    Data = Content
                });
            }

            return new SmtsecFlsImage(Unknown1, Unknown2, BlockSize, FileSize, Unknown3, Files.ToArray());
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
            return (Result.Length == 0) ? "file" : Result;
        }

        private static uint ReadLe32(byte[] Data, int Offset) =>
            (uint)(Data[Offset] | (Data[Offset + 1] << 8) | (Data[Offset + 2] << 16) | (Data[Offset + 3] << 24));
    }
}
