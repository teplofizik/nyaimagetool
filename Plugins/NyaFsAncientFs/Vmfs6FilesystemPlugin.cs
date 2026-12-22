using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Elements.Fs.Reader;
using NyaFs.ImageFormat.Plugins.Base;

namespace NyaFsAncientFs
{
    /// <summary>VMware VMFS6 (VMFS 6.82, LVM6) filesystem plugin (read-only).</summary>
    public class Vmfs6FilesystemPlugin : FilesystemPlugin
    {
        public override string Description =>
            "VMware VMFS6 (format 6.82, LVM6) read-only filesystem plugin: GPT VMFS partition or bare partition, single-device LVM6 extents, filesystem descriptor, .fdc/.sbc/.pbc/.pb2 resource files, resident/sub-block/file-block/large-file-block/pointer-block maps (including second pointer blocks), to-be-zeroed zeros, directories, UTF-8 names and symlinks.";

        public Vmfs6FilesystemPlugin() : base("fs.vmfs6", "vmfs6", true, false, false)
        {
        }

        public override string DisplayName => "VMware VMFS6";
        public override string[] Aliases => new[]
        {
            "vmfs6", "vmware-vmfs6", "vmfs-6", "esxi-vmfs6"
        };
        public override string[] Extensions => new[] { "vmfs6" };

        public override bool DetectFilesystem(ImageData Image) => Vmfs6Reader.IsVmfs6(Image);

        public override Reader GetFilesystemReader(byte[] Data)
        {
            var R = new Vmfs6Reader(Data);
            return new BaseFsReader(NyaFs.ImageFormat.Types.FsType.Unknown, R, R.VolumeBytes);
        }

        public override Reader GetFilesystemReader(ImageData Data)
        {
            var R = new Vmfs6Reader(Data);
            return new BaseFsReader(NyaFs.ImageFormat.Types.FsType.Unknown, R, R.VolumeBytes);
        }
    }
}
