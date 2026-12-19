using NyaFs.ImageFormat;
using System;

namespace NyaFsTpLinkFw
{
    /// <summary>
    /// Classic TP-Link router firmware container with the binary "v1"/"v2"/"v3" header
    /// (0x200 bytes), used by stock Archer/TL-WR images and OpenWrt factory images.
    ///
    /// v1/v2: header + kernel (+ rootfs). v3: header + bootloader + second header at
    /// 0x20200 + kernel + rootfs. Read-only.
    ///
    /// Reference: OpenWrt firmware-utils (mktplinkfw.c / mktplinkfw2.c) and
    /// xdarklight/mktplinkfw3's header description.
    /// </summary>
    public sealed class TpLinkFirmwareImage
    {
        public const int HeaderSize = 0x200;
        public const int V3SecondHeaderOffset = 0x20200;
        public const int V3PayloadOffset = 0x20400;
        private const int MaxBootloader = 0x20000;

        private static readonly byte[] SquashFsMagic = { 0x68, 0x73, 0x71, 0x73 };   // "hsqs" (LE)
        private static readonly byte[] SquashFsMagicBe = { 0x73, 0x71, 0x73, 0x68 }; // "sqsh" (BE)
        private static readonly byte[] SquashFs3LzmaMagic = { 0x71, 0x73, 0x68, 0x73 }; // "qshs" (BE LZMA)
        private static readonly byte[] SquashFs3LzmaMagic2 = { 0x73, 0x68, 0x73, 0x71 }; // "shsq"
        private static readonly byte[] UbiMagic = System.Text.Encoding.ASCII.GetBytes("UBI#");
        private static readonly byte[] RomFsMagic = System.Text.Encoding.ASCII.GetBytes("-rom1fs-");

        public sealed class Partition
        {
            public readonly string Name;
            public readonly long Offset;
            public readonly long Size;
            public readonly string Type;
            public readonly ImageKind Kind;

            public Partition(string Name, long Offset, long Size, string Type, ImageKind Kind)
            {
                this.Name = Name;
                this.Offset = Offset;
                this.Size = Size;
                this.Type = Type;
                this.Kind = Kind;
            }
        }

        public readonly bool Correct;
        public readonly ImageData Raw;
        public readonly int Version;
        public readonly string FirmwareVersion;
        public readonly string Vendor;
        public readonly uint HwId;
        public readonly uint HwRev;
        public readonly uint RegionCode;
        public readonly byte[] Md5;
        public readonly long FwLength;
        public readonly Partition[] Partitions;

        private TpLinkFirmwareImage(ImageData Raw, int Version, string Vendor, string FirmwareVersion,
            uint HwId, uint HwRev, uint RegionCode, byte[] Md5, long FwLength, Partition[] Partitions)
        {
            this.Raw = Raw;
            this.Version = Version;
            this.Vendor = Vendor;
            this.FirmwareVersion = FirmwareVersion;
            this.HwId = HwId;
            this.HwRev = HwRev;
            this.RegionCode = RegionCode;
            this.Md5 = Md5;
            this.FwLength = FwLength;
            this.Partitions = Partitions;
            Correct = true;
        }

        public static bool Detect(ImageData Data) => TryParse(Data) != null;

        public static TpLinkFirmwareImage TryParse(ImageData Data)
        {
            if ((Data == null) || (Data.Length < HeaderSize))
                return null;

            var Version = (int)Data.ReadUInt32(0);
            if ((Version < 1) || (Version > 3))
                return null;

            var Header = Data.ReadArray(0, HeaderSize);

            switch (Version)
            {
                case 3:
                    return ParseV3(Data, Header);
                case 1:
                    return ParseV1(Data, Header);
                default:
                    return ParseV2(Data, Header);
            }
        }

        private static TpLinkFirmwareImage ParseV1(ImageData Data, byte[] Header)
        {
            var Vendor = ReadString(Header, 0x04, 24);
            var FwVersion = ReadString(Header, 0x1C, 36);
            if ((Vendor == null) || (FwVersion == null) || (Vendor.Length < 3) || (FwVersion.Length < 2))
                return null;

            var HwId = ReadBe32(Header, 0x40);
            var HwRev = ReadBe32(Header, 0x44);
            var Region = ReadBe32(Header, 0x48);
            var Md5 = Slice(Header, 0x4C, 16);
            var FwLength = ReadBe32(Header, 0x7C);

            var KernelOffset = ReadBe32(Header, 0x80);
            var KernelLength = ReadBe32(Header, 0x84);
            var RootfsOffset = ReadBe32(Header, 0x88);
            var RootfsLength = ReadBe32(Header, 0x8C);
            var BootLength = ReadBe32(Header, 0x94);

            if (!ValidRange(Data, KernelOffset, KernelLength, 0x200))
                return null;
            if ((RootfsLength > 0) && !ValidRange(Data, RootfsOffset, RootfsLength, KernelOffset))
                return null;
            if ((FwLength != 0) && (FwLength < KernelOffset))
                return null;

            var Parts = new System.Collections.Generic.List<Partition>();

            // DD-WRT full-flash images wrap the firmware part in a second TP-Link v1
            // header after the bootloader area (e.g. WR1043ND: header @0x0,
            // bootloader @0x200, header @0x20200, kernel @0x20400, rootfs @0x120200).
            // The outer header carries the bootloader length and total size; the inner
            // header offsets are relative to the inner header start.
            if ((BootLength > 0) && (KernelOffset < HeaderSize + BootLength) &&
                TryFindV1SecondHeader(Data, HeaderSize + BootLength, out var SecondOffset, out var SecondHeader))
            {
                long BootOffset = HeaderSize;
                long BootSize = Math.Min(BootLength, Data.Length - BootOffset);
                var InnerKernelOffset = ReadBe32(SecondHeader, 0x80);
                var InnerKernelLength = ReadBe32(SecondHeader, 0x84);
                var InnerRootfsOffset = ReadBe32(SecondHeader, 0x88);
                var InnerRootfsLength = ReadBe32(SecondHeader, 0x8C);
                long Kernel = SecondOffset + (long)InnerKernelOffset;
                long KernelSize = InnerKernelLength;
                long Rootfs = SecondOffset + (long)InnerRootfsOffset;
                long RootfsSize = InnerRootfsLength;
                if ((BootSize > 0) &&
                    ValidRange(Data, Kernel, KernelSize, SecondOffset + HeaderSize) &&
                    ((RootfsSize == 0) || ValidRange(Data, Rootfs, RootfsSize, Kernel)))
                {
                    Parts.Add(new Partition("bootloader", BootOffset, BootSize, "bootloader", ImageKind.Unknown));
                    Parts.Add(new Partition("kernel", Kernel, KernelSize, "kernel", ImageKind.Kernel));
                    if (RootfsSize > 0)
                    {
                        ResolveRootfs(Data, Kernel + KernelSize, Rootfs, RootfsSize, out var InnerRootOffset, out var InnerRootSize);
                        Parts.Add(new Partition("rootfs", InnerRootOffset, InnerRootSize, "filesystem", ImageKind.Unknown));
                    }
                    return new TpLinkFirmwareImage(Data, 1, Vendor, FwVersion, HwId, HwRev, Region, Md5, FwLength, Parts.ToArray());
                }
            }

            // The v1 header stores only the bootloader length; the bundled bootloader (if
            // any) sits between the header and the kernel.
            if ((BootLength > 0) && (BootLength <= MaxBootloader) && (KernelOffset >= HeaderSize + BootLength))
                Parts.Add(new Partition("bootloader", HeaderSize, BootLength, "bootloader", ImageKind.Unknown));

            Parts.Add(new Partition("kernel", KernelOffset, KernelLength, "kernel", ImageKind.Kernel));

            if (RootfsLength > 0)
            {
                ResolveRootfs(Data, KernelOffset + (long)KernelLength, RootfsOffset, RootfsLength,
                    out var Rootfs, out var RootfsSize);
                Parts.Add(new Partition("rootfs", Rootfs, RootfsSize, "filesystem", ImageKind.Unknown));
            }

            return new TpLinkFirmwareImage(Data, 1, Vendor, FwVersion, HwId, HwRev, Region, Md5, FwLength, Parts.ToArray());
        }

        private static TpLinkFirmwareImage ParseV2(ImageData Data, byte[] Header) => ParseV2(Data, Header, 2);

        private static TpLinkFirmwareImage ParseV2(ImageData Data, byte[] Header, int Version)
        {
            var FwVersion = ReadString(Header, 0x04, 48);
            if ((FwVersion == null) || (FwVersion.Length < 2))
                return null;

            var HwId = ReadBe32(Header, 0x34);
            var HwRev = ReadBe32(Header, 0x38);
            var HwVerAdd = ReadBe32(Header, 0x3C);
            var Md5 = Slice(Header, 0x40, 16);
            var FwLength = ReadBe32(Header, 0x70);

            var KernelOffset = ReadBe32(Header, 0x74);
            var KernelLength = ReadBe32(Header, 0x78);
            var RootfsOffset = ReadBe32(Header, 0x7C);
            var RootfsLength = ReadBe32(Header, 0x80);
            var BootLength = ReadBe32(Header, 0x88);

            if (!ValidRange(Data, KernelOffset, KernelLength, HeaderSize))
                return null;
            if ((RootfsLength > 0) && !ValidRange(Data, RootfsOffset, RootfsLength, KernelOffset))
                return null;
            if ((FwLength != 0) && (FwLength < KernelOffset))
                return null;

            var Parts = new System.Collections.Generic.List<Partition>();

            if ((BootLength > 0) && (BootLength <= MaxBootloader) && (KernelOffset >= HeaderSize + BootLength))
                Parts.Add(new Partition("bootloader", HeaderSize, BootLength, "bootloader", ImageKind.Unknown));

            Parts.Add(new Partition("kernel", KernelOffset, KernelLength, "kernel", ImageKind.Kernel));

            if (RootfsLength > 0)
            {
                ResolveRootfs(Data, KernelOffset + (long)KernelLength, RootfsOffset, RootfsLength,
                    out var Rootfs, out var RootfsSize);
                Parts.Add(new Partition("rootfs", Rootfs, RootfsSize, "filesystem", ImageKind.Unknown));
            }

            return new TpLinkFirmwareImage(Data, Version, null, FwVersion, HwId, HwRev, HwVerAdd, Md5, FwLength, Parts.ToArray());
        }

        private static TpLinkFirmwareImage ParseV3(ImageData Data, byte[] Header)
        {
            if (Data.Length < V3PayloadOffset)
                return ParseV2(Data, Header, 3);

            var SecondHeader = Data.ReadArray(V3SecondHeaderOffset, HeaderSize);
            if ((int)ReadLe32(SecondHeader, 0) != 3)
                return ParseV2(Data, Header, 3);

            var FwVersion = ReadString(Header, 0x04, 48);
            if ((FwVersion == null) || (FwVersion.Length < 2))
                return null;

            var HwId = ReadBe32(Header, 0x34);
            var HwRev = ReadBe32(Header, 0x38);
            var HwVerAdd = ReadBe32(Header, 0x3C);
            var Md5 = Slice(Header, 0x40, 16);
            var FwLength = ReadBe32(Header, 0x70);
            var BootLength = ReadBe32(Header, 0x88);

            var KernelOffset = ReadBe32(SecondHeader, 0x74);
            var KernelLength = ReadBe32(SecondHeader, 0x78);
            var RootfsOffset = ReadBe32(SecondHeader, 0x7C);
            var RootfsLength = ReadBe32(SecondHeader, 0x80);

            // The second header's offsets are relative to 0x20200 (kernel at 0x20400),
            // but tolerate images that store absolute offsets.
            var Kernel = V3SecondHeaderOffset + (long)KernelOffset;
            if (!ValidRange(Data, Kernel, KernelLength, V3PayloadOffset))
            {
                Kernel = KernelOffset;
                if (!ValidRange(Data, Kernel, KernelLength, V3PayloadOffset))
                    return null;
            }

            long Rootfs = 0;
            if (RootfsLength > 0)
            {
                Rootfs = V3SecondHeaderOffset + (long)RootfsOffset;
                if (!ValidRange(Data, Rootfs, RootfsLength, Kernel))
                {
                    Rootfs = RootfsOffset;
                    if (!ValidRange(Data, Rootfs, RootfsLength, Kernel))
                        return null;
                }
            }

            if ((FwLength != 0) && (FwLength < Kernel))
                return null;

            var Parts = new System.Collections.Generic.List<Partition>();

            var Boot = Math.Min((long)BootLength, Math.Min(MaxBootloader, Data.Length - HeaderSize));
            if (Boot > 0)
                Parts.Add(new Partition("bootloader", HeaderSize, Boot, "bootloader", ImageKind.Unknown));

            Parts.Add(new Partition("kernel", Kernel, KernelLength, "kernel", ImageKind.Kernel));

            if (RootfsLength > 0)
            {
                ResolveRootfs(Data, Kernel + (long)KernelLength, Rootfs, RootfsLength,
                    out var RootOffset, out var RootSize);
                Parts.Add(new Partition("rootfs", RootOffset, RootSize, "filesystem", ImageKind.Unknown));
            }

            return new TpLinkFirmwareImage(Data, 3, null, FwVersion, HwId, HwRev, HwVerAdd, Md5, FwLength, Parts.ToArray());
        }

        /// <summary>
        /// Some vendor builds keep the flash-layout rootfs offset in the header while the
        /// rootfs is actually stored right after the kernel (WR740N), and others store a
        /// bootloader/second header shape that does not match the version field (Padavan).
        /// Fall back to scanning for a real SquashFS 4 superblock when the declared offset
        /// does not hold a filesystem.
        /// </summary>
        private static void ResolveRootfs(ImageData Data, long KernelEnd, long DeclaredOffset, long DeclaredLength,
            out long Offset, out long Size)
        {
            Offset = DeclaredOffset;
            Size = Clip(Data, DeclaredOffset, DeclaredLength);

            if (LooksLikeFilesystem(Data, DeclaredOffset))
                return;

            if (TryFindSquashFs(Data, Math.Max(HeaderSize, KernelEnd), out var Found, out var FoundSize))
            {
                Offset = Found;
                Size = FoundSize;
            }
        }

        private static bool TryFindV1SecondHeader(ImageData Data, long Start, out long Offset, out byte[] Header)
        {
            Offset = -1;
            Header = null;
            long Pos = (Start + HeaderSize - 1) & ~(long)(HeaderSize - 1);
            long Limit = Math.Min(Data.Length - HeaderSize, Start + (1L << 20));
            for (; Pos <= Limit; Pos += HeaderSize)
            {
                var H = Data.ReadArray(Pos, HeaderSize);
                if (ReadLe32(H, 0) != 1)
                    continue;
                var Vendor = ReadString(H, 0x04, 24);
                var FwVersion = ReadString(H, 0x1C, 36);
                if ((Vendor == null) || (FwVersion == null) || (Vendor.Length < 3) || (FwVersion.Length < 2))
                    continue;
                var FwLength = ReadBe32(H, 0x7C);
                if ((FwLength < HeaderSize) || (Pos + (long)FwLength != Data.Length))
                    continue;
                var KernelOffset = ReadBe32(H, 0x80);
                var KernelLength = ReadBe32(H, 0x84);
                var RootfsOffset = ReadBe32(H, 0x88);
                var RootfsLength = ReadBe32(H, 0x8C);
                if ((KernelLength == 0) || (KernelOffset < HeaderSize) ||
                    (Pos + (long)KernelOffset + KernelLength > Data.Length))
                    continue;
                if ((RootfsLength > 0) &&
                    (Pos + (long)RootfsOffset + RootfsLength > Data.Length))
                    continue;
                Offset = Pos;
                Header = H;
                return true;
            }
            return false;
        }

        private static bool LooksLikeFilesystem(ImageData Data, long Offset)
        {
            if ((Offset < 0) || (Offset + 4 > Data.Length))
                return false;

            var M = Data.ReadArray(Offset, 4);

            if (IsMagic(M, 0, SquashFsMagic) || IsMagic(M, 0, SquashFsMagicBe) ||
                IsMagic(M, 0, SquashFs3LzmaMagic) || IsMagic(M, 0, SquashFs3LzmaMagic2))
                return true;
            if (IsMagic(M, 0, UbiMagic) || IsMagic(M, 0, RomFsMagic))
                return true;

            // JFFS2 (both endiannesses), CramFS (LE/BE).
            if (((M[0] == 0x85) && (M[1] == 0x19)) || ((M[0] == 0x19) && (M[1] == 0x85)))
                return true;
            if (((M[0] == 0x45) && (M[1] == 0x3D) && (M[2] == 0xCD) && (M[3] == 0x28)) ||
                ((M[0] == 0x28) && (M[1] == 0xCD) && (M[2] == 0x3D) && (M[3] == 0x45)))
                return true;

            // ext2/3/4 superblock magic at +0x438.
            if (Offset + 0x43A <= Data.Length)
            {
                var Ext = Data.ReadArray(Offset + 0x438, 2);
                if ((Ext[0] == 0x53) && (Ext[1] == 0xEF))
                    return true;
            }

            return false;
        }

        private static bool TryFindSquashFs(ImageData Data, long Start, out long Offset, out long Size)
        {
            Offset = -1;
            Size = 0;

            Start = (Start + 3) & ~3L;
            if (Start >= Data.Length)
                return false;

            const int Chunk = 1 << 20;
            var Pos = Start;
            while (Pos + 4 <= Data.Length)
            {
                var Buffer = Data.ReadArray(Pos, Math.Min(Chunk, Data.Length - Pos));
                for (var I = 0; I + 4 <= Buffer.Length; I += 4)
                {
                    var Le = IsMagic(Buffer, I, SquashFsMagic);
                    if (!Le && !IsMagic(Buffer, I, SquashFsMagicBe))
                        continue;

                    var Abs = Pos + I;
                    if (Abs + 0x60 > Data.Length)
                        continue;

                    var Super = Data.ReadArray(Abs, 0x60);
                    var Major = Le ? ReadLe16(Super, 0x1C) : ReadBe16(Super, 0x1C);
                    var BlockLog = Le ? ReadLe16(Super, 0x16) : ReadBe16(Super, 0x16);
                    if ((Major != 4) || (BlockLog < 12) || (BlockLog > 20))
                        continue;

                    var Used = Le ? ReadLe64(Super, 0x28) : ReadBe64(Super, 0x28);
                    var Remaining = Data.Length - Abs;
                    Offset = Abs;
                    Size = (Used > 0) ? (long)Math.Min(Used, (ulong)Remaining) : Remaining;
                    return true;
                }

                Pos += Buffer.Length;
            }

            return false;
        }

        private static bool IsMagic(byte[] Data, int Offset, byte[] Magic)
        {
            if (Offset + Magic.Length > Data.Length)
                return false;
            for (var I = 0; I < Magic.Length; I++)
                if (Data[Offset + I] != Magic[I])
                    return false;
            return true;
        }

        private static bool ValidRange(ImageData Data, long Offset, long Length, long MinOffset)
        {
            if ((Length <= 0) || (Offset < MinOffset) || (Offset >= Data.Length))
                return false;

            // Truncated images are tolerated; the payload is clipped later.
            return Offset + Math.Min(Length, 0x400) <= Data.Length;
        }

        private static long Clip(ImageData Data, long Offset, long Length) =>
            Math.Min(Length, Data.Length - Offset);

        private static string ReadString(byte[] Data, int Offset, int Length)
        {
            var End = Offset;
            var Limit = Offset + Length;
            while ((End < Limit) && (Data[End] != 0))
            {
                var B = Data[End];
                if ((B < 0x20) || (B > 0x7E))
                    return null;
                End++;
            }

            return (End == Offset) ? null : System.Text.Encoding.ASCII.GetString(Data, Offset, End - Offset);
        }

        private static byte[] Slice(byte[] Data, int Offset, int Length)
        {
            var Res = new byte[Length];
            Buffer.BlockCopy(Data, Offset, Res, 0, Length);
            return Res;
        }

        private static uint ReadLe32(byte[] Data, int Offset) =>
            (uint)(Data[Offset] | (Data[Offset + 1] << 8) | (Data[Offset + 2] << 16) | (Data[Offset + 3] << 24));

        private static uint ReadBe32(byte[] Data, int Offset) =>
            (uint)((Data[Offset] << 24) | (Data[Offset + 1] << 16) | (Data[Offset + 2] << 8) | Data[Offset + 3]);

        private static ushort ReadLe16(byte[] Data, int Offset) =>
            (ushort)(Data[Offset] | (Data[Offset + 1] << 8));

        private static ushort ReadBe16(byte[] Data, int Offset) =>
            (ushort)((Data[Offset] << 8) | Data[Offset + 1]);

        private static ulong ReadLe64(byte[] Data, int Offset) =>
            ReadLe32(Data, Offset) | ((ulong)ReadLe32(Data, Offset + 4) << 32);

        private static ulong ReadBe64(byte[] Data, int Offset) =>
            ((ulong)ReadBe32(Data, Offset) << 32) | ReadBe32(Data, Offset + 4);
    }
}
