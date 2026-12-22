using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Plugins.Base;
using NyaFs.ImageFormat.Types;
using System;
using System.Collections.Generic;

namespace NyaFsUboot
{
    /// <summary>Altera/Intel SoCFPGA preloader image (image.socfpga, read-only).</summary>
    public sealed class NyaFsSocFpgaImagePlugin : CompositeImagePlugin
    {
        public override string Description => "Altera/Intel SoCFPGA preloader image (image.socfpga, read-only).";

        public NyaFsSocFpgaImagePlugin() : base("image.socfpga", "socfpga")
        {
        }

        public override string DisplayName => "Altera/Intel SoCFPGA preloader image";
        public override string[] Aliases => new[] { "socfpga", "socfpgaimage", "socfpgaimage_v1", "altera-socfpga" };
        public override string[] Extensions => new[] { ".sfp" };
        public override DetectionCapabilities DetectCapabilities => DetectionCapabilities.Magic;
        public override int Priority => 110;
        public override bool SupportWrite => false;
        public override bool PreserveUnknownChildren => true;

        private static SocFpgaImage Parse(ImageData Image)
        {
            if ((Image == null) || !Image.CanMaterialize || (Image.Length > 4L * 1024 * 1024))
                return null;
            try
            {
                return SocFpgaImage.TryParse(Image.Materialize());
            }
            catch
            {
                return null;
            }
        }

        public override bool DetectImage(ImageData Image)
        {
            if ((Image == null) || (Image.Length < 0x60) || (Image.Length > 4L * 1024 * 1024))
                return false;
            try
            {
                var Prefix = Image.ReadArray(0, (int)Math.Min(Image.Length, 0x60));
                return SocFpgaImage.LooksLike(Prefix, Image.Length);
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
                new ContainedImage("payload", ImageKind.Unknown, null, 0, Img.Payload.Length,
                    null, CompressionType.IH_COMP_NONE, null,
                    $"SoCFPGA V{Img.Version} image payload (header at 0x40, CRC excluded)", null,
                    false, true, Image.Window(0, Img.Payload.Length, ""))
            };
        }

        public override IEnumerable<KeyValuePair<string, string>> ReadOptions(ImageData Image)
        {
            var Img = Parse(Image);
            if (Img == null)
                yield break;
            yield return new KeyValuePair<string, string>("version", Img.Version.ToString());
            yield return new KeyValuePair<string, string>("flags", $"0x{Img.Flags:x2}");
            yield return new KeyValuePair<string, string>("header-size", Img.HeaderSize.ToString());
            yield return new KeyValuePair<string, string>("program-length", Img.ProgramLength.ToString());
            if (Img.Version == 1)
                yield return new KeyValuePair<string, string>("entry-offset", $"0x{Img.EntryOffset:x8}");
            yield return new KeyValuePair<string, string>("header-checksum", $"0x{Img.HeaderChecksum:x}");
            yield return new KeyValuePair<string, string>("header-checksum-valid", Img.HeaderChecksumValid ? "true" : "false");
            yield return new KeyValuePair<string, string>("crc", $"0x{Img.Crc:x8}");
            yield return new KeyValuePair<string, string>("crc-valid", Img.CrcValid ? "true" : "false");
        }

        public override string ReadDescription(ImageData Image)
        {
            var Img = Parse(Image);
            if (Img == null)
                return null;
            string Kind = (Img.Version == 1) ? "Arria10" : "CycloneV/ArriaV";
            return $"SoCFPGA {Kind} image ({Img.ProgramLength} bytes, " +
                $"CRC {(Img.CrcValid ? "ok" : "bad")}, checksum {(Img.HeaderChecksumValid ? "ok" : "bad")})";
        }
    }
}
