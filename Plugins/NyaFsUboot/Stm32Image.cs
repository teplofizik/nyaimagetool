using NyaFs.ImageFormat;
using System;
using System.Buffers.Binary;
using System.Text;

namespace NyaFsUboot
{
    /// <summary>
    /// STMicroelectronics STM32MP boot image (U-Boot `stm32image` / `stm32imagev2`).
    /// V1 has a 0x100-byte header, V2 has a 0x200-byte header; the payload follows
    /// immediately and the checksum is the byte sum of the payload.
    /// </summary>
    public sealed class Stm32Image
    {
        public const int V1HeaderSize = 0x100;
        public const int V2HeaderSize = 0x200;

        public readonly bool Correct;
        public readonly bool ChecksumValid;
        public readonly int HeaderVersion;
        public readonly int HeaderSize;
        public readonly uint Checksum;
        public readonly uint ImageLength;
        public readonly uint LoadAddress;
        public readonly uint EntryPoint;
        public readonly uint VersionNumber;
        public readonly uint OptionFlags;
        public readonly uint EcdsaAlgorithm;
        public readonly uint BinaryType;
        public readonly uint ExtensionFlags;
        public readonly uint ExtensionHeadersLength;
        public readonly uint ExtensionHeaderType;
        public readonly uint ExtensionHeaderLength;
        public readonly byte[] Payload;

        private Stm32Image(bool Correct, bool ChecksumValid, int HeaderVersion, int HeaderSize,
            uint Checksum, uint ImageLength, uint LoadAddress, uint EntryPoint, uint VersionNumber,
            uint OptionFlags, uint EcdsaAlgorithm, uint BinaryType,
            uint ExtensionFlags, uint ExtensionHeadersLength, uint ExtensionHeaderType, uint ExtensionHeaderLength,
            byte[] Payload)
        {
            this.Correct = Correct;
            this.ChecksumValid = ChecksumValid;
            this.HeaderVersion = HeaderVersion;
            this.HeaderSize = HeaderSize;
            this.Checksum = Checksum;
            this.ImageLength = ImageLength;
            this.LoadAddress = LoadAddress;
            this.EntryPoint = EntryPoint;
            this.VersionNumber = VersionNumber;
            this.OptionFlags = OptionFlags;
            this.EcdsaAlgorithm = EcdsaAlgorithm;
            this.BinaryType = BinaryType;
            this.ExtensionFlags = ExtensionFlags;
            this.ExtensionHeadersLength = ExtensionHeadersLength;
            this.ExtensionHeaderType = ExtensionHeaderType;
            this.ExtensionHeaderLength = ExtensionHeaderLength;
            this.Payload = Payload;
        }

        public static bool Detect(byte[] Data) => TryParse(Data) != null;

        public static Stm32Image TryParse(byte[] Data)
        {
            if ((Data == null) || (Data.Length < V1HeaderSize))
                return null;
            if ((Data[0] != (byte)'S') || (Data[1] != (byte)'T') ||
                (Data[2] != (byte)'M') || (Data[3] != (byte)'2'))
                return null;

            int Version = Data[0x4A]; // header_version[2] (major)
            int HeaderSize;
            if (Version == 1)
                HeaderSize = V1HeaderSize;
            else if (Version == 2)
                HeaderSize = V2HeaderSize;
            else
                return null;
            if ((Data.Length < HeaderSize) || (Data[0x4B] != 0))
                return null;

            uint Checksum = BinaryPrimitives.ReadUInt32LittleEndian(Data.AsSpan(0x44, 4));
            uint ImageLength = BinaryPrimitives.ReadUInt32LittleEndian(Data.AsSpan(0x4C, 4));
            uint EntryPoint = BinaryPrimitives.ReadUInt32LittleEndian(Data.AsSpan(0x50, 4));
            uint Reserved1 = BinaryPrimitives.ReadUInt32LittleEndian(Data.AsSpan(0x54, 4));
            uint LoadAddress = BinaryPrimitives.ReadUInt32LittleEndian(Data.AsSpan(0x58, 4));
            uint Reserved2 = BinaryPrimitives.ReadUInt32LittleEndian(Data.AsSpan(0x5C, 4));
            uint VersionNumber = BinaryPrimitives.ReadUInt32LittleEndian(Data.AsSpan(0x60, 4));
            if ((Reserved1 != 0) || (Reserved2 != 0))
                return null;
            if ((ImageLength == 0) || ((ulong)HeaderSize + ImageLength > (ulong)Data.Length))
                return null;

            uint OptionFlags = 0;
            uint EcdsaAlgorithm = 0;
            uint BinaryType = 0;
            uint ExtensionFlags = 0;
            uint ExtensionHeadersLength = 0;
            uint ExtensionHeaderType = 0;
            uint ExtensionHeaderLength = 0;

            if (Version == 1)
            {
                OptionFlags = BinaryPrimitives.ReadUInt32LittleEndian(Data.AsSpan(0x64, 4));
                EcdsaAlgorithm = BinaryPrimitives.ReadUInt32LittleEndian(Data.AsSpan(0x68, 4));
                for (int I = 0xAC; I < 0xFF; I++)
                    if (Data[I] != 0)
                        return null;
                BinaryType = Data[0xFF];
            }
            else
            {
                ExtensionFlags = BinaryPrimitives.ReadUInt32LittleEndian(Data.AsSpan(0x64, 4));
                ExtensionHeadersLength = BinaryPrimitives.ReadUInt32LittleEndian(Data.AsSpan(0x68, 4));
                BinaryType = BinaryPrimitives.ReadUInt32LittleEndian(Data.AsSpan(0x6C, 4));
                for (int I = 0x70; I < 0x80; I++)
                    if (Data[I] != 0)
                        return null;
                ExtensionHeaderType = BinaryPrimitives.ReadUInt32LittleEndian(Data.AsSpan(0x80, 4));
                ExtensionHeaderLength = BinaryPrimitives.ReadUInt32LittleEndian(Data.AsSpan(0x84, 4));
                for (int I = 0x88; I < 0x200; I++)
                    if (Data[I] != 0)
                        return null;
            }

            var Payload = new byte[ImageLength];
            Array.Copy(Data, HeaderSize, Payload, 0, Payload.Length);
            ulong Sum = 0;
            foreach (var B in Payload)
                Sum += B;
            bool ChecksumValid = ((uint)Sum) == Checksum;

            return new Stm32Image(true, ChecksumValid, Version, HeaderSize, Checksum,
                ImageLength, LoadAddress, EntryPoint, VersionNumber,
                OptionFlags, EcdsaAlgorithm, BinaryType,
                ExtensionFlags, ExtensionHeadersLength, ExtensionHeaderType, ExtensionHeaderLength,
                Payload);
        }
    }
}
