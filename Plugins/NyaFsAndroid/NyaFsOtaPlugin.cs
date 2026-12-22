using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Plugins.Base;
using NyaFs.ImageFormat.Types;
using System;
using System.Collections.Generic;

namespace NyaFsAndroid
{
    /// <summary>Android A/B OTA payload (CrAU / update_engine). Read-only.</summary>
    public sealed class NyaFsOtaPlugin : CompositeImagePlugin
    {
        public override string Description => "Android A/B OTA payload (CrAU / update_engine). Read-only.";

        public NyaFsOtaPlugin() : base("image.android-ota", "android-ota")
        {
        }

        public override string DisplayName => "Android OTA payload (CrAU)";
        public override string[] Aliases => new[] { "android-ota", "android-update", "ota", "payload", "cru" };
        public override DetectionCapabilities DetectCapabilities => DetectionCapabilities.Magic;
        public override int Priority => 105;

        public override bool SupportWrite => false;
        public override bool PreserveUnknownChildren => true;

        private readonly object CacheLock = new object();
        private byte[] CacheRaw;
        private ImageData CacheSource;
        private long CacheOffset;
        private long CacheLength;
        private AndroidOtaImage CacheImage;

        private AndroidOtaImage Parse(ImageData Image)
        {
            if (Image == null)
                return null;

            lock (CacheLock)
            {
                var Raw = Image.RawOrNull;
                var Same = (Raw != null)
                    ? (ReferenceEquals(CacheRaw, Raw) && (CacheOffset == Image.Offset) && (CacheLength == Image.Length))
                    : ReferenceEquals(CacheSource, Image);
                if (Same)
                    return CacheImage;

                AndroidOtaImage Parsed = null;
                try
                {
                    Parsed = AndroidOtaImage.TryParse(Image.ReadArray(0, Image.Length));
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

        public override bool DetectImage(ImageData Image) => Parse(Image) != null;

        public override ContainedImage[] GetImages(ImageData Image)
        {
            var Ota = Parse(Image);
            if (Ota == null)
                return Array.Empty<ContainedImage>();

            var Result = new List<ContainedImage>();
            foreach (var Partition in Ota.Partitions)
            {
                if (!Partition.Extractable)
                    continue;

                var Content = Ota.Extract(Partition, out var Error);
                if ((Content == null) || (Content.Length == 0))
                    continue;

                var Description = "OTA partition, " + Partition.Operations.Length + " ops" +
                    (String.IsNullOrEmpty(Partition.FilesystemType) ? "" : ", " + Partition.FilesystemType);
                Result.Add(new ContainedImage(Partition.Name, ImageKind.Unknown, null,
                    -1, Content.Length, Content, CompressionType.IH_COMP_NONE, null, Description));
            }
            return Result.ToArray();
        }

        public override IEnumerable<KeyValuePair<string, string>> ReadOptions(ImageData Image)
        {
            var Ota = Parse(Image);
            if (Ota == null)
                yield break;

            yield return new KeyValuePair<string, string>("version", Ota.Version.ToString());
            yield return new KeyValuePair<string, string>("manifest-size", Ota.ManifestSize.ToString());
            yield return new KeyValuePair<string, string>("metadata-signature-size", Ota.MetadataSignatureSize.ToString());
            yield return new KeyValuePair<string, string>("block-size", Ota.BlockSize.ToString());
            yield return new KeyValuePair<string, string>("minor-version", Ota.MinorVersion.ToString());
            yield return new KeyValuePair<string, string>("partial-update", Ota.PartialUpdate ? "yes" : "no");
            yield return new KeyValuePair<string, string>("data-start", Ota.DataStart.ToString());
            if (!String.IsNullOrEmpty(Ota.SecurityPatchLevel))
                yield return new KeyValuePair<string, string>("security-patch", Ota.SecurityPatchLevel);

            var Supported = 0;
            foreach (var Partition in Ota.Partitions)
            {
                var Types = new List<string>();
                foreach (var Operation in Partition.Operations)
                    Types.Add(Operation.TypeName);

                var Text = Partition.Size + " bytes, " + Partition.Operations.Length + " ops";
                if (Types.Count > 0)
                    Text += " (" + String.Join(", ", Types) + ")";
                if (!Partition.SelfContained)
                    Text += ", delta (source required)";
                else if (Partition.Size > AndroidOtaImage.MaxExtractBytes)
                    Text += ", too large to materialize";
                else
                    Supported++;

                yield return new KeyValuePair<string, string>("partition/" + Partition.Name, Text);
            }

            yield return new KeyValuePair<string, string>("extractable-partitions", Supported.ToString());
        }

        public override string ReadDescription(ImageData Image)
        {
            var Ota = Parse(Image);
            if (Ota == null)
                return null;

            return "Android OTA payload v" + Ota.Version + " (" + Ota.Partitions.Length + " partitions)";
        }
    }
}
