using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Plugins.Base;
using System;
using System.Collections.Generic;
using System.Text;

namespace NyaFsAvb
{
    /// <summary>Android Verified Boot 2.0 vbmeta image. Read-only metadata container.</summary>
    public sealed class NyaFsAvbPlugin : CompositeImagePlugin
    {
        public override string Description => "Android Verified Boot 2.0 vbmeta image. Read-only metadata container.";

        public NyaFsAvbPlugin() : base("image.avb", "avb")
        {
        }

        public override string DisplayName => "Android Verified Boot (vbmeta)";
        public override string[] Aliases => new[] { "avb", "vbmeta", "android-vbmeta" };
        public override string[] Extensions => new[] { "avb" };
        public override DetectionCapabilities DetectCapabilities => DetectionCapabilities.Magic;
        public override int Priority => 100;

        public override bool SupportWrite => false;
        public override bool PreserveUnknownChildren => true;

        private readonly object CacheLock = new object();
        private byte[] CacheRaw;
        private ImageData CacheSource;
        private long CacheOffset;
        private long CacheLength;
        private AvbImage CacheImage;

        private AvbImage Parse(ImageData Image)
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

                AvbImage Parsed = null;
                try
                {
                    Parsed = AvbImage.TryParse(Image.ReadArray(0, Image.Length));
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

        public override IEnumerable<KeyValuePair<string, string>> ReadOptions(ImageData Image)
        {
            var Img = Parse(Image);
            if (Img == null)
                yield break;

            yield return new KeyValuePair<string, string>("version", Img.RequiredVersionMajor + "." + Img.RequiredVersionMinor);
            yield return new KeyValuePair<string, string>("algorithm", Img.AlgorithmName);
            yield return new KeyValuePair<string, string>("authentication-size", Img.AuthenticationSize.ToString());
            yield return new KeyValuePair<string, string>("auxiliary-size", Img.AuxiliarySize.ToString());
            yield return new KeyValuePair<string, string>("rollback-index", Img.RollbackIndex.ToString());
            yield return new KeyValuePair<string, string>("rollback-index-location", Img.RollbackIndexLocation.ToString());
            yield return new KeyValuePair<string, string>("flags", Img.FlagsDescription);
            yield return new KeyValuePair<string, string>("release", Img.ReleaseString);
            yield return new KeyValuePair<string, string>("hash", Img.Hash.Length + " bytes");
            yield return new KeyValuePair<string, string>("signature", Img.Signature.Length + " bytes");
            yield return new KeyValuePair<string, string>("public-key", Img.PublicKey.Length + " bytes");

            var Properties = 0;
            var Hashes = 0;
            var Hashtrees = 0;
            var Chains = 0;
            var Cmdlines = 0;
            var Unknown = 0;
            foreach (var Descriptor in Img.Descriptors)
            {
                switch (Descriptor.Tag)
                {
                    case AvbImage.DescriptorTag.Property: Properties++; break;
                    case AvbImage.DescriptorTag.Hash: Hashes++; break;
                    case AvbImage.DescriptorTag.Hashtree: Hashtrees++; break;
                    case AvbImage.DescriptorTag.ChainPartition: Chains++; break;
                    case AvbImage.DescriptorTag.KernelCmdline: Cmdlines++; break;
                    default: Unknown++; break;
                }
            }

            var Counts = new List<string>();
            if (Chains > 0) Counts.Add(Chains + " chain");
            if (Properties > 0) Counts.Add(Properties + " property");
            if (Hashes > 0) Counts.Add(Hashes + " hash");
            if (Hashtrees > 0) Counts.Add(Hashtrees + " hashtree");
            if (Cmdlines > 0) Counts.Add(Cmdlines + " cmdline");
            if (Unknown > 0) Counts.Add(Unknown + " unknown");
            yield return new KeyValuePair<string, string>("descriptors",
                Img.Descriptors.Length + (Counts.Count > 0 ? " (" + String.Join(", ", Counts) + ")" : ""));

            foreach (var Descriptor in Img.Descriptors)
            {
                switch (Descriptor.Tag)
                {
                    case AvbImage.DescriptorTag.Property:
                        var Property = (AvbImage.PropertyDescriptor)Descriptor;
                        yield return new KeyValuePair<string, string>("property/" + Property.Key,
                            AvbImage.Sanitize(Property.Value));
                        break;

                    case AvbImage.DescriptorTag.Hash:
                        var Hash = (AvbImage.HashDescriptor)Descriptor;
                        yield return new KeyValuePair<string, string>("hash/" + Hash.PartitionName,
                            Hash.ImageSize + " bytes, " + Hash.HashAlgorithm +
                            ", flags 0x" + Hash.Flags.ToString("x") +
                            ", digest " + ToHex(Hash.Digest));
                        break;

                    case AvbImage.DescriptorTag.Hashtree:
                        var Tree = (AvbImage.HashtreeDescriptor)Descriptor;
                        yield return new KeyValuePair<string, string>("hashtree/" + Tree.PartitionName,
                            Tree.ImageSize + " bytes, tree " + Tree.TreeSize + "@" + Tree.TreeOffset +
                            ", blocks " + Tree.DataBlockSize + "/" + Tree.HashBlockSize +
                            ", flags 0x" + Tree.Flags.ToString("x") +
                            ", digest " + ToHex(Tree.Digest));
                        break;

                    case AvbImage.DescriptorTag.ChainPartition:
                        var Chain = (AvbImage.ChainPartitionDescriptor)Descriptor;
                        yield return new KeyValuePair<string, string>("chain/" + Chain.PartitionName,
                            "rollback-index-location " + Chain.RollbackIndexLocation +
                            ", public key " + Chain.PublicKey.Length + " bytes");
                        break;

                    case AvbImage.DescriptorTag.KernelCmdline:
                        var Cmdline = (AvbImage.KernelCmdlineDescriptor)Descriptor;
                        yield return new KeyValuePair<string, string>("cmdline",
                            "flags 0x" + Cmdline.Flags.ToString("x") + ", " + Cmdline.CommandLine);
                        break;

                    default:
                        yield return new KeyValuePair<string, string>(
                            "descriptor/" + Descriptor.RawTag, Descriptor.Body.Length + " bytes");
                        break;
                }
            }
        }

        public override string ReadDescription(ImageData Image)
        {
            var Img = Parse(Image);
            if (Img == null)
                return null;

            return "Android Verified Boot vbmeta v" + Img.RequiredVersionMajor + "." + Img.RequiredVersionMinor +
                " (" + Img.AlgorithmName + ", " + Img.Descriptors.Length + " descriptors)";
        }

        private static string ToHex(byte[] Data)
        {
            if ((Data == null) || (Data.Length == 0))
                return "";

            var Text = new StringBuilder(Data.Length * 2);
            foreach (var B in Data)
                Text.Append(B.ToString("x2"));
            return Text.ToString();
        }
    }
}
