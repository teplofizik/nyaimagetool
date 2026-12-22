using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Plugins.Base;
using NyaFs.ImageFormat.Types;
using System;
using System.Collections.Generic;

namespace NyaFsDLink
{
    /// <summary>
    /// D-Link "encrpted_img" firmware (DIR-X1560/X1870/X4860/X5460): fixed
    /// AES-256-CBC over 128 KiB blocks, decrypted payload is a UBI volume.
    /// Read-only.
    /// </summary>
    public sealed class NyaFsEncryptedImgPlugin : CompositeImagePlugin
    {
        public override string Description =>
            "D-Link \"encrpted_img\" firmware (DIR-X1560/X1870/X4860/X5460): fixed AES-256-CBC over 128 KiB blocks," +
            "decrypted payload is a UBI volume. Read-only.";

        public NyaFsEncryptedImgPlugin() : base("image.dlink-encrpted", "dlink-encrpted")
        {
        }

        public override string DisplayName => "D-Link encrpted_img firmware";
        public override string[] Aliases => new[] { "dlink-encrpted", "encrpted_img", "encrpted-img", "dlink-x" };
        public override DetectionCapabilities DetectCapabilities => DetectionCapabilities.Magic;
        public override int Priority => 120;

        public override bool SupportWrite => false;
        public override bool PreserveUnknownChildren => true;

        private readonly object CacheLock = new object();
        private byte[] CacheRaw;
        private ImageData CacheSource;
        private long CacheOffset;
        private long CacheLength;
        private DLinkEncryptedImg CacheImage;

        private DLinkEncryptedImg Parse(ImageData Image, bool Decrypt)
        {
            if (Image == null)
                return null;

            lock (CacheLock)
            {
                var Raw = Image.RawOrNull;
                var Same = (Raw != null)
                    ? (ReferenceEquals(CacheRaw, Raw) && (CacheOffset == Image.Offset) && (CacheLength == Image.Length))
                    : ReferenceEquals(CacheSource, Image);
                if (Same && ((CacheImage == null) || !Decrypt || (CacheImage.Decrypted != null)))
                    return CacheImage;

                DLinkEncryptedImg Parsed;
                try
                {
                    Parsed = DLinkEncryptedImg.TryParse(Image.ReadArray(0, Image.Length), Decrypt);
                }
                catch
                {
                    Parsed = null;
                }

                CacheRaw = Raw;
                CacheSource = (Raw == null) ? Image : null;
                CacheOffset = Image.Offset;
                CacheLength = Image.Length;
                CacheImage = Parsed;

                return Parsed;
            }
        }

        public override bool DetectImage(ImageData Image) => Parse(Image, false) != null;

        public override ContainedImage[] GetImages(ImageData Image)
        {
            var Firmware = Parse(Image, true);
            if ((Firmware == null) || (Firmware.Decrypted == null))
                return Array.Empty<ContainedImage>();

            return new[]
            {
                new ContainedImage("ubi", ImageKind.Unknown, null, 0,
                    Firmware.Decrypted.Length, Firmware.Decrypted,
                    CompressionType.IH_COMP_NONE, null,
                    "D-Link encrpted_img decrypted payload (UBI)")
            };
        }

        public override IEnumerable<KeyValuePair<string, string>> ReadOptions(ImageData Image)
        {
            var Firmware = Parse(Image, false);
            if (Firmware == null)
                yield break;

            yield return new KeyValuePair<string, string>("cipher", $"0x{DLinkEncryptedImg.CipherOffset:x}+0x{Firmware.CipherLength:x}");
            yield return new KeyValuePair<string, string>("blocks", Firmware.BlockCount.ToString());
            yield return new KeyValuePair<string, string>("block-size", DLinkEncryptedImg.BlockSize.ToString());
            yield return new KeyValuePair<string, string>("cipher-alg", "AES-256-CBC");
        }

        public override string ReadDescription(ImageData Image)
        {
            var Firmware = Parse(Image, false);
            if (Firmware == null)
                return null;

            return $"D-Link encrpted_img (AES-256-CBC, {Firmware.BlockCount} blocks of " +
                $"{DLinkEncryptedImg.BlockSize}, UBI payload)";
        }
    }
}
