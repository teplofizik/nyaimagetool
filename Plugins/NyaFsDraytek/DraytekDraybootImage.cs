using NyaFs.ImageFormat;
using System;
using System.Collections.Generic;
using System.Text;

namespace NyaFsDraytek
{
    /// <summary>
    /// DrayTek "DrayBoot" firmware container (Vigor 2860/2862 and relatives),
    /// as built by OpenWrt firmware-utils/draytek-drayboot.c.
    ///
    ///   0x000  u32 BE total image length (including the trailing checksum)
    ///   0x008  "rDkmfaaryTedecz" signature
    ///   0x100  payload (U-Boot and optionally padded kernel/rootfs)
    ///   end-4  u32 BE one's complement of the 32-bit word sum before it
    ///
    /// Read-only.
    /// </summary>
    public sealed class DraytekDraybootImage
    {
        public const int HeaderSize = 0x100;
        public const int SignatureOffset = 0x08;
        public const int MaxImageSize = 0x2000000;
        private static readonly byte[] Signature = Encoding.ASCII.GetBytes("rDkmfaaryTedecz");

        public sealed class Partition
        {
            public readonly string Name;
            public readonly long Offset;
            public readonly long Size;
            public readonly ImageKind Kind;
            public readonly string Description;

            public Partition(string Name, long Offset, long Size, ImageKind Kind, string Description)
            {
                this.Name = Name;
                this.Offset = Offset;
                this.Size = Size;
                this.Kind = Kind;
                this.Description = Description;
            }
        }

        public readonly bool Correct;
        public readonly long ImageSize;
        public readonly bool ChecksumValid;
        public readonly uint StoredChecksum;
        public readonly uint CalculatedChecksum;
        public readonly byte[] Payload;
        public readonly Partition[] Partitions;

        private DraytekDraybootImage(long ImageSize, bool ChecksumValid, uint StoredChecksum,
            uint CalculatedChecksum, byte[] Payload, Partition[] Partitions)
        {
            this.ImageSize = ImageSize;
            this.ChecksumValid = ChecksumValid;
            this.StoredChecksum = StoredChecksum;
            this.CalculatedChecksum = CalculatedChecksum;
            this.Payload = Payload;
            this.Partitions = Partitions;
            Correct = true;
        }

        public static bool Detect(ImageData Data) => TryParse(Data) != null;

        public static DraytekDraybootImage TryParse(ImageData Data)
        {
            if ((Data == null) || (Data.Length < HeaderSize + 4) || (Data.Length > MaxImageSize))
                return null;

            var Head = Data.ReadArray(0, HeaderSize);
            if (ReadBe32(Head, 0) != Data.Length)
                return null;
            for (var I = 0; I < Signature.Length; I++)
                if (Head[SignatureOffset + I] != Signature[I])
                    return null;

            var PayloadLen = (int)(Data.Length - HeaderSize - 4);
            if ((PayloadLen < 0) || ((PayloadLen & 3) != 0))
                return null;

            var Tail = Data.ReadArray(Data.Length - 4, 4);
            var Stored = ReadBe32(Tail, 0);
            uint Sum = 0;
            var Words = Data.ReadArray(0, (int)Data.Length - 4);
            for (var I = 0; I + 4 <= Words.Length; I += 4)
                Sum += ReadBe32(Words, I);
            var Calculated = ~Sum;
            if (Stored != Calculated)
                return null;

            var Payload = Data.ReadArray(HeaderSize, PayloadLen);
            var Parts = BuildPartitions(Payload);
            return new DraytekDraybootImage(Data.Length, true, Stored, Calculated, Payload, Parts);
        }

        private static Partition[] BuildPartitions(byte[] Payload)
        {
            var Result = new List<Partition>();
            var Kernel = FindUImage(Payload);
            var Rootfs = FindSquashFs(Payload, (Kernel >= 0) ? Kernel + 64 : 0);

            if (Kernel >= 0)
            {
                var End = (Rootfs > Kernel) ? Rootfs : Payload.Length;
                Result.Add(new Partition("kernel", Kernel, End - Kernel, ImageKind.Kernel,
                    "DrayBoot payload uImage"));
                if (Rootfs > Kernel)
                    Result.Add(new Partition("rootfs", Rootfs, Payload.Length - Rootfs, ImageKind.Unknown,
                        "DrayBoot payload SquashFS rootfs"));
                return Result.ToArray();
            }

            if (Rootfs > 0)
            {
                Result.Add(new Partition("payload", 0, Rootfs, ImageKind.Unknown,
                    "DrayBoot payload before rootfs"));
                Result.Add(new Partition("rootfs", Rootfs, Payload.Length - Rootfs, ImageKind.Unknown,
                    "DrayBoot payload SquashFS rootfs"));
                return Result.ToArray();
            }

            Result.Add(new Partition("payload", 0, Payload.Length, ImageKind.Unknown,
                "DrayBoot payload"));
            return Result.ToArray();
        }

        private static int FindUImage(byte[] Data)
        {
            for (var I = 0; I + 64 <= Data.Length; I += 4)
            {
                if ((Data[I] == 0x27) && (Data[I + 1] == 0x05) &&
                    (Data[I + 2] == 0x19) && (Data[I + 3] == 0x56))
                {
                    var Size = ReadBe32(Data, I + 12);
                    if ((Size > 0) && (I + 64L + Size <= Data.Length))
                        return I;
                }
            }
            return -1;
        }

        private static int FindSquashFs(byte[] Data, int Start)
        {
            for (var I = Math.Max(0, Start); I + 4 <= Data.Length; I++)
            {
                if ((Data[I] == (byte)'h' && Data[I + 1] == (byte)'s' && Data[I + 2] == (byte)'q' && Data[I + 3] == (byte)'s') ||
                    (Data[I] == (byte)'s' && Data[I + 1] == (byte)'q' && Data[I + 2] == (byte)'s' && Data[I + 3] == (byte)'h') ||
                    (Data[I] == (byte)'q' && Data[I + 1] == (byte)'s' && Data[I + 2] == (byte)'h' && Data[I + 3] == (byte)'s') ||
                    (Data[I] == (byte)'s' && Data[I + 1] == (byte)'h' && Data[I + 2] == (byte)'s' && Data[I + 3] == (byte)'q'))
                    return I;
            }
            return -1;
        }

        private static uint ReadBe32(byte[] Data, int Offset) =>
            ((uint)Data[Offset] << 24) | ((uint)Data[Offset + 1] << 16) |
            ((uint)Data[Offset + 2] << 8) | Data[Offset + 3];
    }
}
