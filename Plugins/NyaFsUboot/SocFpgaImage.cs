using System;
using System.Buffers.Binary;

namespace NyaFsUboot
{
    /// <summary>
    /// Altera/Intel SoCFPGA preloader image (U-Boot `mkimage -T socfpgaimage` /
    /// `socfpgaimage_v1`): header at offset 0x40 with `AS01` validation word,
    /// LSB-first fields, header byte checksum and a trailing MSB-first CRC32.
    /// </summary>
    public sealed class SocFpgaImage
    {
        public const int HeaderOffset = 0x40;
        public const uint ValidationWord = 0x31305341;

        public readonly bool Correct;
        public readonly int Version;
        public readonly byte Flags;
        public readonly int HeaderSize;
        public readonly uint ProgramLength;
        public readonly uint EntryOffset;
        public readonly ushort HeaderChecksum;
        public readonly bool HeaderChecksumValid;
        public readonly uint Crc;
        public readonly bool CrcValid;
        public readonly byte[] Payload;

        private SocFpgaImage(bool Correct, int Version, byte Flags, int HeaderSize,
            uint ProgramLength, uint EntryOffset, ushort HeaderChecksum, bool HeaderChecksumValid,
            uint Crc, bool CrcValid, byte[] Payload)
        {
            this.Correct = Correct;
            this.Version = Version;
            this.Flags = Flags;
            this.HeaderSize = HeaderSize;
            this.ProgramLength = ProgramLength;
            this.EntryOffset = EntryOffset;
            this.HeaderChecksum = HeaderChecksum;
            this.HeaderChecksumValid = HeaderChecksumValid;
            this.Crc = Crc;
            this.CrcValid = CrcValid;
            this.Payload = Payload;
        }

        internal static readonly uint[] CrcTable = BuildCrcTable();

        private static uint[] BuildCrcTable()
        {
            var Table = new uint[256];
            for (uint I = 0; I < 256; I++)
            {
                uint Mask = I << 24;
                for (int J = 0; J < 8; J++)
                {
                    if ((Mask & 0x80000000u) != 0)
                        Mask = (Mask << 1) ^ 0x04C11DB7u;
                    else
                        Mask <<= 1;
                }
                Table[I] = Mask;
            }
            return Table;
        }

        public static uint Crc32Msb(byte[] Data, int Offset, int Length)
        {
            uint Crc = 0xFFFFFFFFu;
            for (int I = 0; I < Length; I++)
                Crc = (Crc << 8) ^ CrcTable[((Crc >> 24) ^ Data[Offset + I]) & 0xFF];
            return ~Crc;
        }

        internal static ushort ComputeHeaderChecksum(byte[] Data, int HeaderStart, int HeaderSize)
        {
            int Sum = 0;
            int Count = HeaderSize - 3;
            for (int I = 0; I < Count; I++)
                Sum += Data[HeaderStart + I];
            return (ushort)(Sum & 0xFFFF);
        }

        public static bool LooksLike(byte[] Prefix, long TotalLength)
        {
            if ((Prefix == null) || (Prefix.Length < HeaderOffset + 12) || (TotalLength < HeaderOffset + 12))
                return false;
            uint Validation = BinaryPrimitives.ReadUInt32LittleEndian(Prefix.AsSpan(HeaderOffset, 4));
            if (Validation != ValidationWord)
                return false;
            int Version = Prefix[HeaderOffset + 4];
            if (Version == 0)
            {
                ushort LengthU32 = BinaryPrimitives.ReadUInt16LittleEndian(Prefix.AsSpan(HeaderOffset + 6, 2));
                long ProgramLength = (long)LengthU32 * 4;
                return (ProgramLength >= HeaderOffset + 12 + 4) && (ProgramLength <= TotalLength);
            }
            if (Version == 1)
            {
                uint ProgramLength = BinaryPrimitives.ReadUInt32LittleEndian(Prefix.AsSpan(HeaderOffset + 8, 4));
                return (ProgramLength >= HeaderOffset + 20 + 4) && (ProgramLength <= TotalLength);
            }
            return false;
        }

        public static SocFpgaImage TryParse(byte[] Data)
        {
            if ((Data == null) || !LooksLike(Data, Data.Length))
                return null;
            int HeaderStart = HeaderOffset;
            int Version = Data[HeaderStart + 4];
            byte Flags = Data[HeaderStart + 5];
            int HeaderSize;
            uint ProgramLength;
            uint EntryOffset = 0;
            ushort StoredChecksum;
            if (Version == 0)
            {
                ushort LengthU32 = BinaryPrimitives.ReadUInt16LittleEndian(Data.AsSpan(HeaderStart + 6, 2));
                ProgramLength = (uint)LengthU32 * 4;
                StoredChecksum = BinaryPrimitives.ReadUInt16LittleEndian(Data.AsSpan(HeaderStart + 10, 2));
                HeaderSize = 12;
            }
            else
            {
                HeaderSize = BinaryPrimitives.ReadUInt16LittleEndian(Data.AsSpan(HeaderStart + 6, 2));
                ProgramLength = BinaryPrimitives.ReadUInt32LittleEndian(Data.AsSpan(HeaderStart + 8, 4));
                EntryOffset = BinaryPrimitives.ReadUInt32LittleEndian(Data.AsSpan(HeaderStart + 12, 4));
                StoredChecksum = BinaryPrimitives.ReadUInt16LittleEndian(Data.AsSpan(HeaderStart + 18, 2));
                if ((HeaderSize < 20) || (HeaderSize > 64))
                    return null;
            }
            if ((ProgramLength > Data.Length) || (ProgramLength < (uint)(HeaderOffset + HeaderSize + 4)))
                return null;
            ushort ExpectedChecksum = ComputeHeaderChecksum(Data, HeaderStart, HeaderSize);
            bool HeaderOk = ExpectedChecksum == StoredChecksum;
            int CrcOffset = (int)ProgramLength - 4;
            uint StoredCrc = BinaryPrimitives.ReadUInt32LittleEndian(Data.AsSpan(CrcOffset, 4));
            uint ExpectedCrc = Crc32Msb(Data, 0, CrcOffset);
            bool CrcOk = ExpectedCrc == StoredCrc;
            var Payload = new byte[CrcOffset];
            Array.Copy(Data, 0, Payload, 0, CrcOffset);
            return new SocFpgaImage(true, Version, Flags, HeaderSize, ProgramLength,
                EntryOffset, StoredChecksum, HeaderOk, StoredCrc, CrcOk, Payload);
        }
    }
}
