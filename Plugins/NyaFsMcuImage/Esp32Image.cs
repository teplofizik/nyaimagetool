using NyaFs.ImageFormat;
using System;
using System.Collections.Generic;
using System.Security.Cryptography;

namespace NyaFsMcuImage
{
    /// <summary>
    /// Espressif ESP32 application image (magic 0xE9, 24-byte extended header,
    /// 8-byte segment headers, checksum byte and optional SHA-256).
    /// Validated against InkTavla ESP32-S3 e-ink calendar firmware.
    /// Layout reference: ESP-IDF image_format / esptool.
    /// </summary>
    public sealed class Esp32Image
    {
        public sealed class Segment
        {
            public int Index;
            public long Offset;
            public long Size;
            public uint LoadAddress;
        }

        public bool Correct { get; private set; }
        public long ImageOffset { get; private set; }
        public long ImageEnd { get; private set; }
        public int TotalLength => (int)(ImageEnd - ImageOffset);
        public byte SegmentCount { get; private set; }
        public byte SpiMode { get; private set; }
        public byte SpiSize { get; private set; }
        public byte SpiFreq { get; private set; }
        public uint EntryAddress { get; private set; }
        public byte WpPin { get; private set; }
        public ushort ChipId { get; private set; }
        public ushort MinChipRevFull { get; private set; }
        public ushort MaxChipRevFull { get; private set; }
        public bool HashAppended { get; private set; }
        public byte Checksum { get; private set; }
        public bool ChecksumValid { get; private set; }
        public bool HashValid { get; private set; }
        public byte[] Sha256 { get; private set; }
        public Segment[] Segments { get; private set; }

        private Esp32Image()
        {
            Correct = true;
            Sha256 = Array.Empty<byte>();
            Segments = Array.Empty<Segment>();
        }

        public static bool Detect(byte[] Data) => TryParse(Data) != null;

        public static Esp32Image TryParse(byte[] Data)
        {
            if (Data == null)
                return null;
            return TryParse(new ImageData(Data), 0, out _);
        }

        public static Esp32Image TryParse(ImageData Image) =>
            TryParse(Image, 0, out _);

        public static Esp32Image TryParse(ImageData Image, long Offset, out long EndOffset)
        {
            EndOffset = Offset;
            if (Image == null || Offset < 0 || Offset + 24 > Image.Length)
                return null;

            try
            {
                byte[] Head = Image.ReadArray(Offset, 24);
                if (Head[0] != 0xE9)
                    return null;
                int Count = Head[1];
                if (Count == 0 || Count > 16)
                    return null;
                if (Head[2] > 3)
                    return null;
                byte SpeedSize = Head[3];
                byte Size = (byte)(SpeedSize >> 4);
                byte Freq = (byte)(SpeedSize & 0x0F);
                if (Size > 6 || Freq > 0x0F)
                    return null;
                if (Head[23] > 1)
                    return null;

                var Result = new Esp32Image
                {
                    ImageOffset = Offset,
                    SegmentCount = (byte)Count,
                    SpiMode = Head[2],
                    SpiSize = Size,
                    SpiFreq = Freq,
                    EntryAddress = Le32(Head, 4),
                    WpPin = Head[8],
                    ChipId = Le16(Head, 12),
                    MinChipRevFull = Le16(Head, 15),
                    MaxChipRevFull = Le16(Head, 17),
                    HashAppended = Head[23] == 1
                };
                ushort Chip = Le16(Head, 12);
                if (Chip > 0x0100)
                    return null;

                var Segments = new List<Segment>();
                var Xor = (byte)0xEF;
                long Pos = Offset + 24;
                for (var I = 0; I < Count; I++)
                {
                    if (Pos + 8 > Image.Length)
                        return null;
                    byte[] SegHead = Image.ReadArray(Pos, 8);
                    uint Load = Le32(SegHead, 0);
                    uint Len = Le32(SegHead, 4);
                    Pos += 8;
                    if (Len == 0 || Len > Int32.MaxValue || Pos + Len > Image.Length)
                        return null;

                    var Data = Image.ReadArray(Pos, Len);
                    foreach (var B in Data)
                        Xor ^= B;

                    Segments.Add(new Segment
                    {
                        Index = I,
                        Offset = Pos,
                        Size = Len,
                        LoadAddress = Load
                    });
                    Pos += Len;
                    long Pad = (4 - (Pos & 3)) & 3;
                    if (Pos + Pad > Image.Length)
                        return null;
                    Pos += Pad;
                }

                if (Result.HashAppended)
                {
                    long HashStart = (Pos + 16) & ~15L;
                    if (HashStart <= Pos || HashStart + 32 > Image.Length)
                        return null;
                    if (HashStart - 1 > Pos)
                    {
                        byte[] Padding = Image.ReadArray(Pos, (int)(HashStart - 1 - Pos));
                        foreach (var B in Padding)
                            if (B != 0)
                                return null;
                    }
                    byte StoredChecksum = Image.ReadArray(HashStart - 1, 1)[0];
                    Result.Checksum = StoredChecksum;
                    Result.ChecksumValid = StoredChecksum == Xor;
                    if (!Result.ChecksumValid)
                        return null;

                    byte[] StoredHash = Image.ReadArray(HashStart, 32);
                    byte[] PayloadToHash = Image.ReadArray(Offset, (int)(HashStart - Offset));
                    byte[] CalcHash = SHA256.HashData(PayloadToHash);
                    Result.HashValid = true;
                    for (var I = 0; I < 32; I++)
                    {
                        if (CalcHash[I] != StoredHash[I])
                        {
                            Result.HashValid = false;
                            break;
                        }
                    }
                    if (!Result.HashValid)
                        return null;
                    Result.Sha256 = StoredHash;
                    EndOffset = HashStart + 32;
                }
                else
                {
                    if (Pos >= Image.Length)
                        return null;
                    byte StoredChecksum = Image.ReadArray(Pos, 1)[0];
                    Result.Checksum = StoredChecksum;
                    Result.ChecksumValid = StoredChecksum == Xor;
                    if (!Result.ChecksumValid)
                        return null;
                    EndOffset = Pos + 1;
                }

                Result.Segments = Segments.ToArray();
                Result.ImageEnd = EndOffset;
                return Result;
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// Find the next valid ESP32 image at a 4 KiB-aligned flash offset
        /// after <paramref name="StartSearch"/> (merged bootloader + app dumps).
        /// </summary>
        public static Esp32Image FindNext(ImageData Image, long StartSearch)
        {
            if (Image == null)
                return null;
            long Start = (StartSearch + 0xFFF) & ~0xFFFL;
            for (long Off = Start; Off + 24 <= Image.Length; Off += 0x1000)
            {
                if (Image.ReadArray(Off, 1)[0] != 0xE9)
                    continue;
                var Found = TryParse(Image, Off, out _);
                if (Found != null)
                    return Found;
            }
            return null;
        }

        private static ushort Le16(byte[] Data, int Offset) =>
            (ushort)(Data[Offset] | (Data[Offset + 1] << 8));

        private static uint Le32(byte[] Data, int Offset) =>
            (uint)(Data[Offset] | (Data[Offset + 1] << 8) | (Data[Offset + 2] << 16) | (Data[Offset + 3] << 24));
    }
}
