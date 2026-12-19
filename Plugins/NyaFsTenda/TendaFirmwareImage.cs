using NyaFs.ImageFormat;
using System;
using System.Collections.Generic;
using System.Text;

namespace NyaFsTenda
{
    /// <summary>
    /// Tenda router firmware containers.
    ///
    ///  - uImage-header + TRX payload (Broadcom models such as AC15):
    ///    standard legacy uImage header (magic 0x27051956, valid CRCs) whose
    ///    payload starts with a Broadcom TRX ("HDR0") header at 0x40.
    ///  - Realtek "cr6c" / "cs6c" kernel container:
    ///    16-byte big-endian header (magic, load address, flash offset,
    ///    image/payload length) followed by the compressed kernel and a
    ///    SquashFS 4.0 rootfs.
    ///  - The same cr6c/cs6c container wrapped in a 64-byte Tenda "trx2"
    ///    uImage-style header (AC10 webupgrade image).
    ///
    /// Read-only. Rootfs data is located by validating a SquashFS 4.0
    /// superblock; bytes_used determines the exact filesystem size.
    /// </summary>
    public sealed class TendaFirmwareImage
    {
        public const uint UImageMagic = 0x27051956;
        public const int HeaderSize = 0x40;

        private static readonly byte[] TrxMagic = Encoding.ASCII.GetBytes("HDR0");
        private static readonly byte[] Cr6cMagic = Encoding.ASCII.GetBytes("cr6c");
        private static readonly byte[] Cs6cMagic = Encoding.ASCII.GetBytes("cs6c");
        private static readonly byte[] SqshLe = Encoding.ASCII.GetBytes("hsqs");
        private static readonly byte[] SqshBe = Encoding.ASCII.GetBytes("sqsh");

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
        public readonly string Container;
        public readonly uint LoadAddress;
        public readonly uint FlashOffset;
        public readonly uint ImageLength;
        public readonly uint TrxLength;
        public readonly Partition[] Partitions;

        private TendaFirmwareImage(string Container, uint LoadAddress, uint FlashOffset,
            uint ImageLength, uint TrxLength, Partition[] Partitions)
        {
            this.Container = Container;
            this.LoadAddress = LoadAddress;
            this.FlashOffset = FlashOffset;
            this.ImageLength = ImageLength;
            this.TrxLength = TrxLength;
            this.Partitions = Partitions;
            Correct = true;
        }

        public static bool Detect(ImageData Data) => TryParse(Data) != null;

        public static TendaFirmwareImage TryParse(ImageData Data)
        {
            if ((Data == null) || (Data.Length < 0x50))
                return null;

            var Head = Data.ReadArray(0, 16);

            if (ReadBe32(Head, 0) == UImageMagic)
            {
                if (Data.Length < HeaderSize + 16)
                    return null;
                var PayloadSize = ReadBe32(Head, 12);
                if ((PayloadSize == 0) || (HeaderSize + (long)PayloadSize > Data.Length))
                    return null;
                var Payload = Data.ReadArray(HeaderSize, 16);
                if (Match(Payload, 0, TrxMagic))
                    return ParseTrx(Data, HeaderSize, (long)PayloadSize, "uimage-trx");
                if (Match(Payload, 0, Cr6cMagic))
                    return ParseKernel(Data, HeaderSize, (long)PayloadSize, "uimage-cr6c");
                if (Match(Payload, 0, Cs6cMagic))
                    return ParseKernel(Data, HeaderSize, (long)PayloadSize, "uimage-cs6c");
                return null;
            }

            if (Match(Head, 0, Cr6cMagic))
                return ParseKernel(Data, 0, Data.Length, "cr6c");
            if (Match(Head, 0, Cs6cMagic))
                return ParseKernel(Data, 0, Data.Length, "cs6c");
            return null;
        }

        private static TendaFirmwareImage ParseTrx(ImageData Data, int Offset, long Length, string Container)
        {
            if ((Offset < 0) || (Offset + 28 > Data.Length) || !MatchAt(Data, Offset, TrxMagic))
                return null;

            var Header = Data.ReadArray(Offset, 28);
            var TrxLength = ReadLe32(Header, 4);
            if ((TrxLength < 28) || (Offset + (long)TrxLength > Data.Length))
                return null;
            var End = (long)Offset + TrxLength;

            var Offsets = new List<long>();
            for (var I = 0; I < 3; I++)
            {
                var Value = ReadLe32(Header, 16 + I * 4);
                if (Value == 0)
                    continue;
                if ((Value >= TrxLength) || (Value < 28))
                    return null;
                if (!Offsets.Contains(Value))
                    Offsets.Add(Value);
            }
            if (Offsets.Count == 0)
                return null;
            Offsets.Sort();

            var Parts = new List<Partition>();
            var KernelIndex = 0;
            for (var I = 0; I < Offsets.Count; I++)
            {
                var Start = (long)Offset + Offsets[I];
                var Next = (I + 1 < Offsets.Count) ? (long)Offset + Offsets[I + 1] : End;
                if (Next <= Start)
                    continue;

                if (MatchAt(Data, Start, SqshLe) || MatchAt(Data, Start, SqshBe))
                {
                    var Used = ReadSquashFsSize(Data, Start);
                    if (Used > 0 && Start + Used <= End)
                        Next = Start + Used;
                    Parts.Add(new Partition("rootfs", Start, Next - Start, ImageKind.Unknown,
                        "Tenda TRX rootfs SquashFS"));
                }
                else
                {
                    var Name = (KernelIndex++ == 0) ? "kernel" : $"part{KernelIndex}";
                    Parts.Add(new Partition(Name, Start, Next - Start, ImageKind.Kernel,
                        $"Tenda TRX {Name}"));
                }
            }

            if (Parts.Count == 0)
                return null;
            return new TendaFirmwareImage(Container, 0, 0, 0, TrxLength, Parts.ToArray());
        }

        private static TendaFirmwareImage ParseKernel(ImageData Data, int Offset, long Length, string Container)
        {
            if ((Offset < 0) || (Offset + 16 > Data.Length) || (Length < 16))
                return null;

            var Header = Data.ReadArray(Offset, 16);
            byte[] Magic;
            if (Match(Header, 0, Cr6cMagic))
                Magic = Cr6cMagic;
            else if (Match(Header, 0, Cs6cMagic))
                Magic = Cs6cMagic;
            else
                return null;

            var LoadAddress = ReadBe32(Header, 4);
            var FlashOffset = ReadBe32(Header, 8);
            var ImageLength = ReadBe32(Header, 12);
            if ((ImageLength == 0) || (ImageLength > int.MaxValue))
                return null;

            var Limit = (int)Math.Min(Data.Length, Offset + Length);
            long RootOffset = -1;
            long RootSize = 0;
            var Scan = Data.ReadArray(Offset, Limit - Offset);
            for (var I = 16; I + 96 <= Scan.Length; I++)
            {
                if (!Match(Scan, I, SqshLe) && !Match(Scan, I, SqshBe))
                    continue;
                var Used = ReadSquashFsSize(Data, Offset + I);
                if (Used <= 0)
                    continue;
                if (Offset + I + Used > Limit)
                    continue;
                RootOffset = Offset + I;
                RootSize = Used;
                break;
            }
            if (RootOffset <= Offset)
                return null;

            var KernelSize = RootOffset - Offset;
            var Parts = new Partition[]
            {
                new Partition("kernel", Offset, KernelSize, ImageKind.Kernel,
                    $"Tenda {Encoding.ASCII.GetString(Magic)} kernel"),
                new Partition("rootfs", RootOffset, RootSize, ImageKind.Unknown,
                    "Tenda SquashFS rootfs")
            };

            return new TendaFirmwareImage(Container, LoadAddress, FlashOffset, ImageLength, 0, Parts);
        }

        private static long ReadSquashFsSize(ImageData Data, long Offset)
        {
            if ((Offset < 0) || (Offset + 96 > Data.Length))
                return -1;
            var B = Data.ReadArray(Offset, 96);
            var Little = Match(B, 0, SqshLe);
            var Big = Match(B, 0, SqshBe);
            if (!Little && !Big)
                return -1;
            var BlockSize = Little ? ReadLe32(B, 12) : ReadBe32(B, 12);
            var Major = Little ? ReadLe16(B, 28) : ReadBe16(B, 28);
            var Minor = Little ? ReadLe16(B, 30) : ReadBe16(B, 30);
            var Used = Little ? ReadLe32(B, 40) : (ulong)ReadBe32(B, 40);
            if ((Major != 4) || (Minor != 0))
                return -1;
            if ((BlockSize < 4096) || (BlockSize > 1048576) || ((BlockSize & (BlockSize - 1)) != 0))
                return -1;
            if ((Used == 0) || (Used > (ulong)(Data.Length - Offset)))
                return -1;
            return (long)Used;
        }

        private static bool Match(byte[] Data, int Offset, byte[] Needle)
        {
            if ((Data == null) || (Offset < 0) || (Offset + Needle.Length > Data.Length))
                return false;
            for (var I = 0; I < Needle.Length; I++)
                if (Data[Offset + I] != Needle[I])
                    return false;
            return true;
        }

        private static bool MatchAt(ImageData Data, long Offset, byte[] Needle)
        {
            if ((Data == null) || (Offset < 0) || (Offset + Needle.Length > Data.Length))
                return false;
            var B = Data.ReadArray(Offset, Needle.Length);
            return Match(B, 0, Needle);
        }

        private static ushort ReadBe16(byte[] Data, int Offset) => (ushort)((Data[Offset] << 8) | Data[Offset + 1]);
        private static ushort ReadLe16(byte[] Data, int Offset) => (ushort)(Data[Offset] | (Data[Offset + 1] << 8));
        private static uint ReadBe32(byte[] Data, int Offset) =>
            ((uint)Data[Offset] << 24) | ((uint)Data[Offset + 1] << 16) | ((uint)Data[Offset + 2] << 8) | Data[Offset + 3];
        private static uint ReadLe32(byte[] Data, int Offset) =>
            (uint)(Data[Offset] | (Data[Offset + 1] << 8) | (Data[Offset + 2] << 16) | (Data[Offset + 3] << 24));
    }
}
