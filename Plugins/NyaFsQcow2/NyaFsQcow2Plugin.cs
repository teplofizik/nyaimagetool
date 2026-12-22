using System;
using System.Collections.Generic;
using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Composite;
using NyaFs.ImageFormat.Plugins;
using NyaFs.ImageFormat.Plugins.Base;
using NyaFs.ImageFormat.Types;

namespace NyaFsQcow2
{
    /// <summary>
    /// QEMU/KVM QCOW2 virtual disk container (read-only).
    /// Exposes the virtual disk as a lazy range view so the normal disk/
    /// partition/filesystem pipeline can inspect and extract it.
    /// </summary>
    public class NyaFsQcow2Plugin : CompositeImagePlugin
    {
        public override string Description =>
            "QEMU/KVM QCOW2 virtual disk container (read-only). Exposes the virtual disk as a lazy range view so the " +
            "normal disk/ partition/filesystem pipeline can inspect and extract it.";

        public NyaFsQcow2Plugin() : base("image.qcow2", "qcow2")
        {
        }

        public override string DisplayName => "QEMU QCOW2 virtual disk";
        public override string[] Aliases => new[] { "qcow2", "qcow", "qemu-qcow2" };
        public override string[] Extensions => new[] { ".qcow2", ".qcow" };
        public override DetectionCapabilities DetectCapabilities =>
            DetectionCapabilities.Magic | DetectionCapabilities.Extension | DetectionCapabilities.ExplicitFormat;
        public override int Priority => 100;
        public override bool SupportWrite => true;

        public override FilesystemOption[] Options => new[]
        {
            new FilesystemOption("version", FilesystemOptionType.Enum, "3",
                "QCOW2 image version (2 or 3; zstd requires 3)",
                new[] { "2", "3" }),
            new FilesystemOption("compression", FilesystemOptionType.Enum, "none",
                "Compressed clusters: none, deflate (zlib raw) or zstd",
                new[] { "none", "deflate", "zstd" }),
            new FilesystemOption("cluster-size", FilesystemOptionType.Enum, "65536",
                "QCOW2 cluster size in bytes",
                new[]
                {
                    "512", "1024", "2048", "4096", "8192", "16384", "32768", "65536",
                    "131072", "262144", "524288", "1048576", "2097152"
                })
        };

        public override bool DetectImage(ImageData Image) => Qcow2Image.Detect(Image);

        private static ImageBuildNode FindDiskNode(ImageBuildNode Node)
        {
            if (Node == null)
                return null;
            foreach (var Child in Node.Children)
            {
                if (string.Equals(Child.Name, "disk", StringComparison.OrdinalIgnoreCase))
                    return Child;
                var Found = FindDiskNode(Child);
                if (Found != null)
                    return Found;
            }
            return null;
        }

        private static byte[] GetRawDisk(BaseImageBlob Blob, PluginRegistry Plugins, out string Error)
        {
            Error = null;
            var Root = Blob?.BuildPlan?.Root;
            if (Root == null)
            {
                Error = "No raw disk build plan is loaded for QCOW2 output";
                return null;
            }
            if (string.Equals(Root.Format, "disk", StringComparison.OrdinalIgnoreCase))
            {
                if (Root.Raw == null)
                {
                    var Built = DiskImageBuilder.Build(Root, Plugins, out Error);
                    return Built;
                }
                return DiskImageWriter.Build(Blob, out Error);
            }
            var DiskNode = FindDiskNode(Root);
            if (DiskNode == null)
            {
                Error = $"Loaded image '{Root.Format}' has no disk child to write as QCOW2";
                return null;
            }
            if (DiskNode.Raw == null)
            {
                Error = "Disk image is too large to materialize for QCOW2 output";
                return null;
            }
            var ChildBlob = new BaseImageBlob { BuildPlan = new ImageBuildPlan(DiskNode) };
            var RawOut = DiskImageWriter.Build(ChildBlob, out Error);
            return RawOut;
        }

        public override byte[] Build(BaseImageBlob Blob, out string Error) =>
            Build(Blob, PluginHost.Current, out Error);

        public override byte[] Build(BaseImageBlob Blob, PluginRegistry Plugins, out string Error)
        {
            Error = null;
            var Raw = GetRawDisk(Blob, Plugins, out Error);
            if (Raw == null)
                return null;
            int ClusterBits = 16;
            var VersionText = (Blob.GetContainerOption("qcow2", "version", "3") ?? "3").Trim();
            if ((VersionText != "2") && (VersionText != "3"))
            {
                Error = $"Invalid qcow2.version '{VersionText}' (expected 2 or 3)";
                return null;
            }
            int Version = VersionText == "2" ? 2 : 3;
            var ClusterText = Blob.GetContainerOption("qcow2", "cluster-size", "65536");
            if (!Int32.TryParse(ClusterText, out int ClusterSize) ||
                (ClusterSize < 512) || (ClusterSize > 2097152) ||
                ((ClusterSize & (ClusterSize - 1)) != 0))
            {
                Error = $"Invalid qcow2.cluster-size '{ClusterText}'";
                return null;
            }
            ClusterBits = 0;
            while ((1 << ClusterBits) < ClusterSize)
                ClusterBits++;
            var CompressionText = (Blob.GetContainerOption("qcow2", "compression", "none") ?? "none").Trim().ToLowerInvariant();
            int Compression = 0;
            if (CompressionText == "deflate")
                Compression = 1;
            else if (CompressionText == "zstd")
                Compression = 2;
            else if (CompressionText != "none")
            {
                Error = $"Invalid qcow2.compression '{CompressionText}' (expected none, deflate or zstd)";
                return null;
            }
            if ((Version == 2) && (CompressionText == "zstd"))
            {
                Error = "qcow2.compression zstd requires qcow2.version 3";
                return null;
            }
            return Qcow2Writer.Write(Raw, Version, ClusterBits, Compression, out Error);
        }

        public override ContainedImage[] GetImages(ImageData Image)
        {
            var Qcow = Qcow2Image.TryParse(Image);
            if ((Qcow == null) || !Qcow.Readable)
                return Array.Empty<ContainedImage>();

            var Store = new Qcow2DiskStore(Qcow);
            var Disk = new ImageData(Store, 0, Qcow.VirtualSize, "disk.img");
            return new[]
            {
                new ContainedImage("disk", ImageKind.Unknown, null, 0, Qcow.VirtualSize,
                    null, CompressionType.IH_COMP_NONE, null, "QCOW2 virtual disk",
                    null, false, true, Disk)
            };
        }

        public override IEnumerable<KeyValuePair<string, string>> ReadOptions(ImageData Image)
        {
            var Qcow = Qcow2Image.TryParse(Image);
            if (Qcow == null)
                yield break;

            yield return new KeyValuePair<string, string>("version", Qcow.Version.ToString());
            yield return new KeyValuePair<string, string>("cluster-size", Qcow.ClusterSize.ToString());
            yield return new KeyValuePair<string, string>("virtual-size", Qcow.VirtualSize.ToString());
            yield return new KeyValuePair<string, string>("compression-type",
                (Qcow.CompressionType == 1) ? "zstd" : "deflate");
            if (Qcow.ExtendedL2)
                yield return new KeyValuePair<string, string>("extended-l2", "true");
            if (Qcow.SnapshotCount > 0)
                yield return new KeyValuePair<string, string>("snapshots", Qcow.SnapshotCount.ToString());
            if (!String.IsNullOrEmpty(Qcow.BackingFile))
                yield return new KeyValuePair<string, string>("backing-file", Qcow.BackingFile);
            if (Qcow.CryptMethod != 0)
                yield return new KeyValuePair<string, string>("encryption",
                    (Qcow.CryptMethod == 1) ? "aes" : ((Qcow.CryptMethod == 2) ? "luks" : Qcow.CryptMethod.ToString()));
            if (Qcow.Dirty)
                yield return new KeyValuePair<string, string>("dirty", "true");
            yield return new KeyValuePair<string, string>("readable", Qcow.Readable ? "true" : "false");
            if (!Qcow.Readable && !String.IsNullOrEmpty(Qcow.UnsupportedReason))
                yield return new KeyValuePair<string, string>("unsupported", Qcow.UnsupportedReason);
        }

        public override string ReadDescription(ImageData Image)
        {
            var Qcow = Qcow2Image.TryParse(Image);
            if (Qcow == null)
                return null;

            string Text = $"QCOW2 v{Qcow.Version} virtual disk, {Qcow.VirtualSize} bytes, " +
                $"cluster {Qcow.ClusterSize}, compression {(Qcow.CompressionType == 1 ? "zstd" : "deflate")}";
            if (Qcow.SnapshotCount > 0)
                Text += $", {Qcow.SnapshotCount} snapshot(s)";
            if (!String.IsNullOrEmpty(Qcow.BackingFile))
                Text += $", backing file '{Qcow.BackingFile}'";
            if (Qcow.CryptMethod != 0)
                Text += $", encryption={(Qcow.CryptMethod == 1 ? "aes" : (Qcow.CryptMethod == 2 ? "luks" : Qcow.CryptMethod.ToString()))}";
            if (Qcow.Dirty)
                Text += ", dirty";
            if (!Qcow.Readable)
                Text += " (not readable: " + (Qcow.UnsupportedReason ?? "unsupported") + ")";
            return Text;
        }
    }
}
