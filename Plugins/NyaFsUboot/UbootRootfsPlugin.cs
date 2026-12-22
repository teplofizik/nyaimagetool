using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Plugins.Base;
using NyaFs.ImageFormat.Types;
using System;
using System.Collections.Generic;
using System.Text;

namespace NyaFsUboot
{
    /// <summary>
    /// Generic legacy uImage with a trailing SquashFS rootfs (for example
    /// D-Link/OpenWrt factory images built as plain uImage + rootfs). Kept at a
    /// low priority so vendor-specific containers win when present; lower than
    /// vendor plugins but above the core single-payload legacy reader. Read-only.
    /// </summary>
    public sealed class UbootRootfsPlugin : CompositeImagePlugin
    {
        public override string Description =>
            "Generic legacy uImage with a trailing SquashFS rootfs (for example D-Link/OpenWrt factory images built as " +
            "plain uImage + rootfs). Kept at a low priority so vendor-specific containers win when present; lower than " +
            "vendor plugins but above the core single-payload legacy reader. Read-only.";

        public UbootRootfsPlugin() : base("image.uimage-rootfs", "uimage-rootfs")
        {
        }

        public override string DisplayName => "uImage with trailing rootfs";
        public override string[] Aliases => new[] { "uimage-squashfs", "uimage-rootfs", "uboot-rootfs", "uimg-rootfs" };
        public override DetectionCapabilities DetectCapabilities => DetectionCapabilities.Magic;
        public override int Priority => 10;

        public override bool SupportWrite => false;
        public override bool PreserveUnknownChildren => true;

        private sealed class Parsed
        {
            public int KernelSize;
            public int RootfsOffset;
            public int RootfsSize;
        }

        private static Parsed TryParse(ImageData Image)
        {
            if ((Image == null) || (Image.Length < 0x80) || (Image.Length > int.MaxValue))
                return null;

            var Head = Image.ReadArray(0, 64);
            if (ReadBe32(Head, 0) != 0x27051956)
                return null;

            var Type = Head[0x1E];
            if ((Type == 0) || (Type >= 32))
                return null;

            var PayloadSize = ReadBe32(Head, 12);
            var KernelEnd = 64L + PayloadSize;
            if ((PayloadSize == 0) || (KernelEnd > Image.Length))
                return null;

            var Rootfs = FindSquashFs(Image, (int)KernelEnd);
            if ((Rootfs <= 0) || (Rootfs >= Image.Length))
                return null;

            return new Parsed
            {
                KernelSize = Rootfs,
                RootfsOffset = Rootfs,
                RootfsSize = (int)(Image.Length - Rootfs)
            };
        }

        private static int FindSquashFs(ImageData Image, int Start)
        {
            var Chunk = new byte[64 * 1024];
            long Pos = Start;
            long Carry = 0;
            while (Pos < Image.Length)
            {
                var Count = (int)Math.Min(Chunk.Length, Image.Length - Pos);
                var Block = Image.ReadArray(Pos, Count);
                var Combined = new byte[Carry + Count];
                if (Carry > 0)
                    Buffer.BlockCopy(Chunk, (int)(Chunk.Length - Carry), Combined, 0, (int)Carry);
                Buffer.BlockCopy(Block, 0, Combined, (int)Carry, Count);
                for (var I = 0; I + 4 <= Combined.Length; I++)
                {
                    if (!IsSquashMagic(Combined, I))
                        continue;
                    var Absolute = Pos - Carry + I;
                    if (Absolute < Start)
                        continue;
                    if (LooksLikeSquashSuperblock(Image, (int)Absolute))
                        return (int)Absolute;
                }
                Carry = Math.Min(3, Combined.Length);
                Buffer.BlockCopy(Combined, Combined.Length - (int)Carry, Chunk, Chunk.Length - (int)Carry, (int)Carry);
                Pos += Count;
            }
            return -1;
        }

        private static bool LooksLikeSquashSuperblock(ImageData Image, int Offset)
        {
            if ((Offset < 0) || (Offset + 0x60 > Image.Length))
                return false;
            var B = Image.ReadArray(Offset, 0x60);
            if (!IsSquashMagic(B, 0))
                return false;
            var BigEndian = (B[0] == (byte)'s' && B[1] == (byte)'q');
            var BlockSize = BigEndian ? ReadBe32(B, 12) : ReadLe32(B, 12);
            if ((BlockSize < 4096) || (BlockSize > 1048576) || ((BlockSize & (BlockSize - 1)) != 0))
                return false;
            return true;
        }

        private static bool IsSquashMagic(byte[] Data, int Offset)
        {
            if ((Data == null) || (Offset < 0) || (Offset + 4 > Data.Length))
                return false;
            return (Data[Offset] == (byte)'h' && Data[Offset + 1] == (byte)'s' &&
                    Data[Offset + 2] == (byte)'q' && Data[Offset + 3] == (byte)'s') ||
                   (Data[Offset] == (byte)'s' && Data[Offset + 1] == (byte)'q' &&
                    Data[Offset + 2] == (byte)'s' && Data[Offset + 3] == (byte)'h') ||
                   (Data[Offset] == (byte)'q' && Data[Offset + 1] == (byte)'s' &&
                    Data[Offset + 2] == (byte)'h' && Data[Offset + 3] == (byte)'s') ||
                   (Data[Offset] == (byte)'s' && Data[Offset + 1] == (byte)'h' &&
                    Data[Offset + 2] == (byte)'s' && Data[Offset + 3] == (byte)'q');
        }

        public override bool DetectImage(ImageData Image) => TryParse(Image) != null;

        public override ContainedImage[] GetImages(ImageData Image)
        {
            var Parsed = TryParse(Image);
            if (Parsed == null)
                return Array.Empty<ContainedImage>();

            var Result = new List<ContainedImage>
            {
                new ContainedImage("kernel", ImageKind.Kernel, null,
                    0, Parsed.KernelSize, null,
                    CompressionType.IH_COMP_NONE, null, "legacy uImage kernel", null,
                    false, false, Image.Window(0, Parsed.KernelSize)),
                new ContainedImage("rootfs", ImageKind.Unknown, null,
                    Parsed.RootfsOffset, Parsed.RootfsSize, null,
                    CompressionType.IH_COMP_NONE, null, "trailing SquashFS rootfs", null,
                    false, false, Image.Window(Parsed.RootfsOffset, Parsed.RootfsSize))
            };
            return Result.ToArray();
        }

        public override IEnumerable<KeyValuePair<string, string>> ReadOptions(ImageData Image)
        {
            var Parsed = TryParse(Image);
            if (Parsed == null)
                yield break;
            yield return new KeyValuePair<string, string>("kernel", $"0x0+0x{Parsed.KernelSize:x}");
            yield return new KeyValuePair<string, string>("rootfs", $"0x{Parsed.RootfsOffset:x}+0x{Parsed.RootfsSize:x}");
        }

        public override string ReadDescription(ImageData Image)
        {
            var Parsed = TryParse(Image);
            return (Parsed == null) ? null : $"uImage + rootfs @0x{Parsed.RootfsOffset:x}";
        }

        private static uint ReadBe32(byte[] Data, int Offset) =>
            ((uint)Data[Offset] << 24) | ((uint)Data[Offset + 1] << 16) |
            ((uint)Data[Offset + 2] << 8) | Data[Offset + 3];

        private static uint ReadLe32(byte[] Data, int Offset) =>
            (uint)(Data[Offset] | (Data[Offset + 1] << 8) |
            (Data[Offset + 2] << 16) | (Data[Offset + 3] << 24));
    }
}
