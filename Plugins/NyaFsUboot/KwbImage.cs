using System;
using System.Buffers.Binary;
using System.Globalization;

namespace NyaFsUboot
{
    /// <summary>
    /// Marvell MVEBU Kirkwood/Dove/Armada boot image (U-Boot `mkimage -T kwbimage`),
    /// header version 0 and 1.
    /// </summary>
    public sealed class KwbImage
    {
        public const long MaxParseSize = 64L * 1024 * 1024;

        public readonly bool Correct;
        public readonly int Version;
        public readonly string BootMode;
        public readonly byte BlockId;
        public readonly uint BlockSize;
        public readonly long DataOffset;
        public readonly uint DataSize;
        public readonly uint SrcAddr;
        public readonly uint DestAddr;
        public readonly uint ExecAddr;
        public readonly uint HeaderSize;
        public readonly byte HeaderChecksum;
        public readonly bool HeaderChecksumValid;
        public readonly uint DataChecksum;
        public readonly bool DataChecksumValid;
        public readonly int ExtHeaders;
        public readonly int BinHeaders;
        public readonly byte FlagsOrNandEcc;
        public readonly byte Options;
        public readonly byte[] Payload;

        private KwbImage(bool Correct, int Version, string BootMode, byte BlockId,
            uint BlockSize, long DataOffset, uint DataSize, uint SrcAddr, uint DestAddr,
            uint ExecAddr, uint HeaderSize, byte HeaderChecksum, bool HeaderChecksumValid,
            uint DataChecksum, bool DataChecksumValid, int ExtHeaders, int BinHeaders,
            byte FlagsOrNandEcc, byte Options, byte[] Payload)
        {
            this.Correct = Correct;
            this.Version = Version;
            this.BootMode = BootMode;
            this.BlockId = BlockId;
            this.BlockSize = BlockSize;
            this.DataOffset = DataOffset;
            this.DataSize = DataSize;
            this.SrcAddr = SrcAddr;
            this.DestAddr = DestAddr;
            this.ExecAddr = ExecAddr;
            this.HeaderSize = HeaderSize;
            this.HeaderChecksum = HeaderChecksum;
            this.HeaderChecksumValid = HeaderChecksumValid;
            this.DataChecksum = DataChecksum;
            this.DataChecksumValid = DataChecksumValid;
            this.ExtHeaders = ExtHeaders;
            this.BinHeaders = BinHeaders;
            this.FlagsOrNandEcc = FlagsOrNandEcc;
            this.Options = Options;
            this.Payload = Payload;
        }

        public static bool IsKnownBlockId(byte Id) =>
            (Id == 0x4D) || (Id == 0x5A) || (Id == 0x8B) || (Id == 0x78) ||
            (Id == 0x9C) || (Id == 0x69) || (Id == 0xAE);

        public static string BootModeName(byte Id)
        {
            switch (Id)
            {
                case 0x4D: return "i2c";
                case 0x5A: return "spi";
                case 0x8B: return "nand";
                case 0x78: return "sata";
                case 0x9C: return "pcie";
                case 0x69: return "uart";
                case 0xAE: return "sdio";
                default: return "0x" + Id.ToString("x2", CultureInfo.InvariantCulture);
            }
        }

        public static bool LooksLike(byte[] Prefix, long TotalLength) =>
            TryParseCore(Prefix, TotalLength, false, out _);

        public static KwbImage TryParse(byte[] Data)
        {
            if (Data == null)
                return null;
            if (!TryParseCore(Data, Data.Length, true, out var Info))
                return null;
            return Info;
        }

        private static bool TryParseCore(byte[] Data, long TotalLength, bool IncludePayload, out KwbImage Info)
        {
            Info = null;
            if ((Data == null) || (Data.Length < 0x20) || (Data.Length > TotalLength))
                return false;
            if (IncludePayload && (Data.Length != TotalLength))
                return false;

            byte BlockId = Data[0];
            if (!IsKnownBlockId(BlockId))
                return false;
            int Version = Data[8];
            if ((Version != 0) && (Version != 1))
                return false;
            uint BlockSize = ReadU32(Data, 4);
            if ((BlockSize < 4) || ((BlockSize & 3) != 0))
                return false;
            uint DataSize = BlockSize - 4;
            uint SrcAddr = ReadU32(Data, 0x0C);
            uint DestAddr = ReadU32(Data, 0x10);
            uint ExecAddr = ReadU32(Data, 0x14);
            byte HeaderChecksum = Data[0x1F];

            uint HeaderSize;
            int ExtHeaders = 0;
            int BinHeaders = 0;
            byte FlagsOrNandEcc;
            byte Options;
            if (Version == 0)
            {
                ExtHeaders = Data[0x1E];
                BinHeaders = Data[0x1D];
                HeaderSize = (uint)(0x20 + ExtHeaders * 480 +
                    ((ExtHeaders > 1) ? ((ExtHeaders - 1) * 0x20) : 0) + BinHeaders * 0x800);
                FlagsOrNandEcc = Data[1];
                Options = 0;
            }
            else
            {
                byte Msb = Data[9];
                ushort Lsb = (ushort)(Data[0x0A] | (Data[0x0B] << 8));
                HeaderSize = ((uint)Msb << 16) | Lsb;
                FlagsOrNandEcc = Data[1];
                Options = Data[0x18];
            }
            if ((HeaderSize < 0x20) || (HeaderSize > TotalLength))
                return false;

            long DataOffset = 0;
            bool DataChecksumValid = false;
            uint DataChecksum = 0;

            if (BlockId == 0x78) // SATA: srcaddr is a sector count with a power-of-two sector size.
            {
                bool Found = false;
                for (long Sector = 512; Sector <= 0x8000; Sector *= 2)
                {
                    long Candidate = (long)SrcAddr * Sector;
                    if ((Candidate < 0x20) || ((Candidate % 4) != 0) ||
                        (Candidate > TotalLength) || (BlockSize > TotalLength - Candidate))
                        continue;
                    if (!IncludePayload)
                    {
                        Found = true;
                        DataOffset = Candidate;
                        break;
                    }
                    uint Stored = ReadU32(Data, (int)(Candidate + DataSize));
                    if (SumU32Words(Data, (int)Candidate, (int)DataSize) == Stored)
                    {
                        Found = true;
                        DataOffset = Candidate;
                        DataChecksum = Stored;
                        DataChecksumValid = true;
                        break;
                    }
                }
                if (!Found)
                    return false;
            }
            else
            {
                if ((BlockId == 0x9C) && (SrcAddr == 0xFFFFFFFF))
                    DataOffset = HeaderSize;
                else
                    DataOffset = SrcAddr;
                if ((DataOffset < 0x20) || ((DataOffset % 4) != 0) ||
                    (DataOffset > TotalLength) || (BlockSize > TotalLength - DataOffset))
                    return false;
            }

            if (!IncludePayload)
            {
                Info = new KwbImage(true, Version, BootModeName(BlockId), BlockId, BlockSize,
                    DataOffset, DataSize, SrcAddr, DestAddr, ExecAddr, HeaderSize,
                    HeaderChecksum, false, 0, false, ExtHeaders, BinHeaders,
                    FlagsOrNandEcc, Options, null);
                return true;
            }

            if (DataOffset + BlockSize > Data.Length)
                return false;
            if (!DataChecksumValid)
            {
                uint Stored = ReadU32(Data, (int)(DataOffset + DataSize));
                if (SumU32Words(Data, (int)DataOffset, (int)DataSize) != Stored)
                    return false;
                DataChecksum = Stored;
                DataChecksumValid = true;
            }

            int ChecksumSize = (Version == 0) ? 0x20 : (int)HeaderSize;
            bool HeaderOk = CheckHeaderChecksum(Data, ChecksumSize, HeaderChecksum);
            var Payload = new byte[DataSize];
            Array.Copy(Data, (int)DataOffset, Payload, 0, (int)DataSize);
            Info = new KwbImage(true, Version, BootModeName(BlockId), BlockId, BlockSize,
                DataOffset, DataSize, SrcAddr, DestAddr, ExecAddr, HeaderSize,
                HeaderChecksum, HeaderOk, DataChecksum, DataChecksumValid,
                ExtHeaders, BinHeaders, FlagsOrNandEcc, Options, Payload);
            return true;
        }

        private static bool CheckHeaderChecksum(byte[] Data, int ChecksumSize, byte Stored)
        {
            if ((ChecksumSize <= 0x1F) || (ChecksumSize > Data.Length))
                return false;
            int Sum = 0;
            for (int I = 0; I < ChecksumSize; I++)
            {
                if (I == 0x1F)
                    continue;
                Sum += Data[I];
            }
            return ((Sum & 0xFF) == Stored);
        }

        private static uint SumU32Words(byte[] Data, int Offset, int Length)
        {
            uint Sum = 0;
            for (int I = 0; I < Length; I += 4)
                Sum += ReadU32(Data, Offset + I);
            return Sum;
        }

        private static uint ReadU32(byte[] Data, int Offset) =>
            BinaryPrimitives.ReadUInt32LittleEndian(Data.AsSpan(Offset, 4));
    }
}
