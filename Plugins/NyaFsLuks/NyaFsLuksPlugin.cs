using System;
using System.Collections.Generic;
using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Plugins.Base;
using NyaFs.ImageFormat.Types;

namespace NyaFsLuks
{
    /// <summary>
    /// LUKS1 encrypted container (aes-xts-plain64). Read-only.
    ///
    /// The passphrase is resolved from the environment, the KeyStore profile
    /// `luks/&lt;uuid&gt;` or `plugins/keys/luks/&lt;uuid&gt;.key`; it is never stored
    /// in this plugin. Without a key the container is still inspected and reports
    /// its UUID/cipher, so the key can be added later.
    /// </summary>
    public class NyaFsLuksPlugin : CompositeImagePlugin
    {
        public override string Description =>
            "LUKS1 encrypted container (aes-xts-plain64). Read-only. The passphrase is resolved from the environment, " +
            "the KeyStore profile `luks/ ` or `plugins/keys/luks/ .key`; it is never stored in this plugin. Without a " +
            "key the container is still inspected and reports its UUID/cipher, so the key can be added later.";

        public NyaFsLuksPlugin() : base("image.luks", "luks")
        {
        }

        public override string DisplayName => "LUKS1 encrypted container";
        public override string[] Aliases => new[] { "luks", "luks1" };
        public override DetectionCapabilities DetectCapabilities => DetectionCapabilities.Magic;
        public override int Priority => 100;

        public override bool SupportWrite => false;

        public override bool DetectImage(ImageData Image) => Luks1Image.Detect(Image);

        public override ContainedImage[] GetImages(ImageData Image)
        {
            var Luks = Luks1Image.TryParse(Image);
            if (Luks == null)
                return Array.Empty<ContainedImage>();

            foreach (var Candidate in LuksKeyResolver.Candidates(Luks))
            {
                byte[] VolumeKey = null;
                try
                {
                    if (!Luks.TryUnlock(Candidate, out VolumeKey))
                        continue;
                }
                catch
                {
                    continue;
                }

                byte[] Data;
                try
                {
                    Data = Luks.DecryptPayload(VolumeKey);
                }
                catch
                {
                    return Array.Empty<ContainedImage>();
                }

                return new[]
                {
                    new ContainedImage(
                        "rootfs",
                        ImageKind.Unknown,
                        null,
                        0,
                        Data.Length,
                        Data,
                        CompressionType.IH_COMP_NONE,
                        null,
                        "LUKS1 decrypted payload",
                        null,
                        false,
                        true)
                };
            }

            return Array.Empty<ContainedImage>();
        }

        public override IEnumerable<KeyValuePair<string, string>> ReadOptions(ImageData Image)
        {
            var Luks = Luks1Image.TryParse(Image);
            if (Luks == null)
                yield break;

            yield return new KeyValuePair<string, string>("uuid", Luks.Uuid);
            yield return new KeyValuePair<string, string>("cipher", Luks.Cipher);
            yield return new KeyValuePair<string, string>("mode", Luks.Mode);
            yield return new KeyValuePair<string, string>("hash", Luks.Hash);
            yield return new KeyValuePair<string, string>("payload-offset", Luks.PayloadOffset.ToString());
            yield return new KeyValuePair<string, string>("key-bytes", Luks.KeyBytes.ToString());
            yield return new KeyValuePair<string, string>("keyslots", Luks.ActiveKeyslots.ToString());
            yield return new KeyValuePair<string, string>("key",
                LuksKeyResolver.Candidates(Luks).Count > 0 ? "provided" : "missing");
        }

        public override string ReadDescription(ImageData Image)
        {
            var Luks = Luks1Image.TryParse(Image);
            if (Luks == null)
                return null;

            var HasKey = LuksKeyResolver.Candidates(Luks).Count > 0;
            return "LUKS1 " + Luks.Cipher + "-" + Luks.Mode + ", UUID " + Luks.Uuid +
                (HasKey ? ", passphrase provided" : ", passphrase required");
        }
    }
}
