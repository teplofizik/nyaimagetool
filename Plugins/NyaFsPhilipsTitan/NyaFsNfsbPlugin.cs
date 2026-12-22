using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Plugins.Base;
using NyaFs.ImageFormat.Types;
using System;
using System.Collections.Generic;

namespace NyaFsPhilipsTitan
{
    /// <summary>
    /// Novatek NFSB secure-filesystem wrapper (Philips Titan OS). The 0x1000-byte
    /// header is dropped and the inner SquashFS (usually 4.0 LZO) is exposed as a
    /// lazy child. The dm-verity/RSA layer is not verified or rebuilt (read-only).
    /// </summary>
    public class NyaFsNfsbPlugin : CompositeImagePlugin
    {
        public override string Description =>
            "Novatek NFSB secure-filesystem wrapper (Philips Titan OS). The 0x1000-byte header is dropped and the " +
            "inner SquashFS (usually 4.0 LZO) is exposed as a lazy child. The dm-verity/RSA layer is not verified or " +
            "rebuilt (read-only).";

        public NyaFsNfsbPlugin() : base("image.nfsb", "nfsb")
        {
        }

        public override string DisplayName => "Novatek NFSB secure filesystem";
        public override string[] Aliases => new[] { "novatek-nfsb" };
        public override DetectionCapabilities DetectCapabilities => DetectionCapabilities.Magic;
        public override int Priority => 100;

        public override bool SupportWrite => false;
        public override bool PreserveUnknownChildren => true;

        public override bool DetectImage(ImageData Image) => NfsbImage.Detect(Image);

        public override ContainedImage[] GetImages(ImageData Image)
        {
            var Firmware = NfsbImage.TryParse(Image);
            if (Firmware == null)
                return Array.Empty<ContainedImage>();

            var ContentView = Image.Window(Firmware.Start, Firmware.DataLength, "filesystem.sqsh");
            byte[] Content = null;
            try
            {
                if (Firmware.DataLength <= Int32.MaxValue)
                    Content = ContentView.ReadArray(0, ContentView.Length);
            }
            catch
            {
                Content = null;
            }

            return new[]
            {
                new ContainedImage("filesystem.sqsh", ImageKind.Unknown, null,
                    Firmware.Start, Firmware.DataLength, Content,
                    CompressionType.IH_COMP_NONE, null,
                    "NFSB data (" + Firmware.Algorithm + " dm-verity)", null,
                    false, false, (Content == null) ? ContentView : null)
            };
        }

        public override IEnumerable<KeyValuePair<string, string>> ReadOptions(ImageData Image)
        {
            var Firmware = NfsbImage.TryParse(Image);
            if (Firmware == null)
                yield break;

            yield return new KeyValuePair<string, string>("version", Firmware.Version.ToString());
            yield return new KeyValuePair<string, string>("verity-version", Firmware.VerityVersion.ToString());
            yield return new KeyValuePair<string, string>("algorithm", Firmware.Algorithm);
            yield return new KeyValuePair<string, string>("start", "0x" + Firmware.Start.ToString("x"));
            yield return new KeyValuePair<string, string>("data-length", Firmware.DataLength.ToString());
            yield return new KeyValuePair<string, string>("data-blocks", Firmware.DataBlocks.ToString());
            yield return new KeyValuePair<string, string>("data-block-size", Firmware.DataBlockSize.ToString());
            yield return new KeyValuePair<string, string>("hash-block-size", Firmware.HashBlockSize.ToString());
            if (Firmware.SaltHex.Length > 0)
                yield return new KeyValuePair<string, string>("salt", Firmware.SaltHex);
            if (Firmware.DigestHex.Length > 0)
                yield return new KeyValuePair<string, string>("root-digest", Firmware.DigestHex);
        }

        public override string ReadDescription(ImageData Image)
        {
            var Firmware = NfsbImage.TryParse(Image);
            if (Firmware == null)
                return null;

            return "Novatek NFSB secure filesystem (" + Firmware.Algorithm + "), " +
                Firmware.DataLength + " bytes";
        }
    }
}
