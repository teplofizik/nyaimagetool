using NyaFs.ImageFormat;
using System;
using System.Collections.Generic;
using System.Text;

namespace NyaFsTotolink
{
    /// <summary>
    /// Totolink router `.web` firmware container (e.g. N600R Realtek).
    ///
    /// Two observed shapes:
    ///  - "userdata" wrapper: u32 LE 0x400, 32 ASCII MD5 hex, product string
    ///    "USERDATABIN-&lt;board&gt;" at 0x2C, followed by flash/web payload;
    ///  - bare "COMPDS\0" transition package.
    ///
    /// Inside, the Realtek cr6c/cs6c kernel header is followed by a SquashFS
    /// 4.0 rootfs; bytes_used determines the rootfs end and anything after
    /// it is the config trailer.
    /// Read-only.
    /// </summary>
    public sealed class TotolinkFirmwareImage
    {
        private static readonly byte[] EnC = Encoding.ASCII.GetBytes("cr6c");
        private static readonly byte[] Cs6c = Encoding.ASCII.GetBytes("cs6c");
        private static readonly byte[] Sqsh = Encoding.ASCII.GetBytes("hsqs");
        private static readonly byte[] UserData = Encoding.ASCII.GetBytes("USERDATABIN-");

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
        public readonly string Variant;
        public readonly string Product;
        public readonly string Md5;
        public readonly Partition[] Partitions;

        private TotolinkFirmwareImage(string Variant, string Product, string Md5, Partition[] Partitions)
        {
            this.Variant = Variant;
            this.Product = Product;
            this.Md5 = Md5;
            this.Partitions = Partitions;
            Correct = true;
        }

        public const int MaxImageSize = 64 * 1024 * 1024;

        public static bool Detect(ImageData Data) => TryParse(Data) != null;

        public static TotolinkFirmwareImage TryParse(ImageData Data)
        {
            if ((Data == null) || (Data.Length < 0x100) || (Data.Length > MaxImageSize))
                return null;

            var Raw = Data.ReadArray(0, (int)Data.Length);
            var Head = Raw;

            string Variant;
            string Product = null;
            string Md5 = null;

            if (ReadLe32(Head, 0) == 0x400 && Match(Head, 0x2C, UserData))
            {
                Variant = "userdata";
                var Builder = new StringBuilder();
                for (var I = 0x2C; (I < Head.Length) && (Head[I] != 0); I++)
                {
                    if ((Head[I] < 0x20) || (Head[I] > 0x7E))
                        return null;
                    Builder.Append((char)Head[I]);
                }
                Product = Builder.ToString();
                var Hex = new StringBuilder();
                for (var I = 4; I < 36; I++)
                {
                    var C = (char)Head[I];
                    if (!Uri.IsHexDigit(C))
                        return null;
                    Hex.Append(C);
                }
                Md5 = Hex.ToString();
            }
            else if (Match(Head, 0, Encoding.ASCII.GetBytes("COMPDS\0")))
            {
                Variant = "compds";
            }
            else
            {
                return null;
            }

            long RootOffset = -1;
            long RootSize = 0;
            for (var I = 0x100; I + 96 <= Raw.Length; I++)
            {
                if (!Match(Raw, I, Sqsh))
                    continue;
                var BlockSize = ReadLe32(Raw, I + 12);
                var Major = ReadLe16(Raw, I + 28);
                var Minor = ReadLe16(Raw, I + 30);
                var Used = ReadLe32(Raw, I + 40);
                if ((Major != 4) || (Minor != 0))
                    continue;
                if ((BlockSize < 4096) || (BlockSize > 1048576) || ((BlockSize & (BlockSize - 1)) != 0))
                    continue;
                if ((Used == 0) || ((long)I + Used > Raw.Length))
                    continue;
                RootOffset = I;
                RootSize = Used;
                break;
            }
            if (RootOffset < 0)
                return null;

            long KernelOffset = -1;
            for (var I = (int)RootOffset - 16; I >= 0; I--)
            {
                if (!Match(Raw, I, EnC) && !Match(Raw, I, Cs6c))
                    continue;
                if (I + 16 > RootOffset)
                    continue;
                var ImageLength = ReadBe32(Raw, I + 12);
                if (ImageLength == 0)
                    continue;
                var DeclaredEnd = (long)I + 16 + ImageLength;
                if ((DeclaredEnd > RootOffset) || (RootOffset - DeclaredEnd > 0x100))
                    continue;
                KernelOffset = I;
                break;
            }
            if (KernelOffset < 0)
                return null;

            var Parts = new List<Partition>
            {
                new Partition("kernel", KernelOffset, RootOffset - KernelOffset,
                    ImageKind.Kernel, "Totolink Realtek cr6c/cs6c kernel"),
                new Partition("rootfs", RootOffset, RootSize, ImageKind.Unknown,
                    "Totolink SquashFS rootfs")
            };

            var TrailOffset = RootOffset + RootSize;
            if ((TrailOffset < Raw.Length) && (Raw.Length - TrailOffset <= 0x10000))
            {
                Parts.Add(new Partition("config", TrailOffset, Raw.Length - TrailOffset,
                    ImageKind.Unknown, "Totolink config trailer"));
            }

            return new TotolinkFirmwareImage(Variant, Product, Md5, Parts.ToArray());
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

        private static ushort ReadLe16(byte[] Data, int Offset) => (ushort)(Data[Offset] | (Data[Offset + 1] << 8));
        private static uint ReadLe32(byte[] Data, int Offset) =>
            (uint)(Data[Offset] | (Data[Offset + 1] << 8) | (Data[Offset + 2] << 16) | (Data[Offset + 3] << 24));
        private static uint ReadBe32(byte[] Data, int Offset) =>
            ((uint)Data[Offset] << 24) | ((uint)Data[Offset + 1] << 16) | ((uint)Data[Offset + 2] << 8) | Data[Offset + 3];
    }
}
