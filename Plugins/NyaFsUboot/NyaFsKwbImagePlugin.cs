using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Plugins.Base;
using NyaFs.ImageFormat.Types;
using System;
using System.Collections.Generic;

namespace NyaFsUboot
{
    /// <summary>Marvell MVEBU Kirkwood/Dove/Armada boot image (image.kwb, read-only).</summary>
    public sealed class NyaFsKwbImagePlugin : CompositeImagePlugin
    {
        public override string Description => "Marvell MVEBU Kirkwood/Dove/Armada boot image (image.kwb, read-only).";

        public NyaFsKwbImagePlugin() : base("image.kwb", "kwb")
        {
        }

        public override string DisplayName => "Marvell MVEBU boot image";
        public override string[] Aliases => new[] { "kwb", "kwbimage", "mvebu-image", "kirkwood-boot" };
        public override string[] Extensions => new[] { ".kwb" };
        public override DetectionCapabilities DetectCapabilities => DetectionCapabilities.Magic;
        public override int Priority => 110;
        public override bool SupportWrite => false;
        public override bool PreserveUnknownChildren => true;

        private static KwbImage Parse(ImageData Image)
        {
            if ((Image == null) || !Image.CanMaterialize || (Image.Length > KwbImage.MaxParseSize))
                return null;
            try
            {
                return KwbImage.TryParse(Image.Materialize());
            }
            catch
            {
                return null;
            }
        }

        public override bool DetectImage(ImageData Image)
        {
            if ((Image == null) || (Image.Length < 0x20) || (Image.Length > KwbImage.MaxParseSize))
                return false;
            try
            {
                var Prefix = Image.ReadArray(0, (int)Math.Min(Image.Length, 0x40));
                return KwbImage.LooksLike(Prefix, Image.Length);
            }
            catch
            {
                return false;
            }
        }

        public override ContainedImage[] GetImages(ImageData Image)
        {
            var Img = Parse(Image);
            if (Img == null)
                return Array.Empty<ContainedImage>();
            return new[]
            {
                new ContainedImage("payload", ImageKind.Unknown, null, Img.DataOffset, Img.DataSize,
                    null, CompressionType.IH_COMP_NONE, null,
                    $"Marvell MVEBU payload ({Img.BootMode}, {Img.DataSize} bytes)", null,
                    false, true, Image.Window(Img.DataOffset, Img.DataSize, ""))
            };
        }

        public override IEnumerable<KeyValuePair<string, string>> ReadOptions(ImageData Image)
        {
            var Img = Parse(Image);
            if (Img == null)
                yield break;
            yield return new KeyValuePair<string, string>("version", Img.Version.ToString());
            yield return new KeyValuePair<string, string>("boot-mode", Img.BootMode);
            yield return new KeyValuePair<string, string>("block-id", $"0x{Img.BlockId:x2}");
            yield return new KeyValuePair<string, string>("header-size", Img.HeaderSize.ToString());
            yield return new KeyValuePair<string, string>("block-size", Img.BlockSize.ToString());
            yield return new KeyValuePair<string, string>("data-offset", Img.DataOffset.ToString());
            yield return new KeyValuePair<string, string>("data-size", Img.DataSize.ToString());
            yield return new KeyValuePair<string, string>("load-address", $"0x{Img.DestAddr:x8}");
            yield return new KeyValuePair<string, string>("exec-address", $"0x{Img.ExecAddr:x8}");
            yield return new KeyValuePair<string, string>("source-address", $"0x{Img.SrcAddr:x8}");
            yield return new KeyValuePair<string, string>("header-checksum-valid", Img.HeaderChecksumValid ? "true" : "false");
            yield return new KeyValuePair<string, string>("data-checksum", $"0x{Img.DataChecksum:x8}");
            yield return new KeyValuePair<string, string>("data-checksum-valid", Img.DataChecksumValid ? "true" : "false");
            if (Img.Version == 0)
            {
                yield return new KeyValuePair<string, string>("ext-headers", Img.ExtHeaders.ToString());
                yield return new KeyValuePair<string, string>("bin-headers", Img.BinHeaders.ToString());
            }
            else
            {
                yield return new KeyValuePair<string, string>("options", $"0x{Img.Options:x2}");
            }
        }

        public override string ReadDescription(ImageData Image)
        {
            var Img = Parse(Image);
            if (Img == null)
                return null;
            return $"Marvell MVEBU V{Img.Version} {Img.BootMode} image ({Img.DataSize} bytes, " +
                $"load 0x{Img.DestAddr:x8}, exec 0x{Img.ExecAddr:x8})";
        }
    }
}
