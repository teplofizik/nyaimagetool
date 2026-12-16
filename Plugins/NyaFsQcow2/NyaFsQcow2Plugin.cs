using System;
using System.Collections.Generic;
using NyaFs.ImageFormat;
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
        public NyaFsQcow2Plugin() : base("image.qcow2", "qcow2")
        {
        }

        public override string DisplayName => "QEMU QCOW2 virtual disk";
        public override string[] Aliases => new[] { "qcow2", "qcow", "qemu-qcow2" };
        public override string[] Extensions => new[] { ".qcow2", ".qcow" };
        public override DetectionCapabilities DetectCapabilities =>
            DetectionCapabilities.Magic | DetectionCapabilities.Extension | DetectionCapabilities.ExplicitFormat;
        public override int Priority => 100;
        public override bool SupportWrite => false;

        public override bool DetectImage(ImageData Image) => Qcow2Image.Detect(Image);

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
