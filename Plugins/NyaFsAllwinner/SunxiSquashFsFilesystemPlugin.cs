using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Elements.Fs.Reader;
using NyaFs.ImageFormat.Plugins.Base;
using NyaFs.ImageFormat.Types;

namespace NyaFsAllwinner
{
    /// <summary>
    /// SquashFS with the Allwinner/Tina "shuffled" superblock (the inode-count dword
    /// is at 0x1C instead of 0x04). Detected with a higher priority than the core
    /// `fs.squashfs` plugin; standard images fall through to the core plugin.
    /// </summary>
    public sealed class SunxiSquashFsFilesystemPlugin : FilesystemPlugin
    {
        public override string Description =>
            "SquashFS with the Allwinner/Tina \"shuffled\" superblock (the inode-count dword is at 0x1C instead of" +
            "0x04). Detected with a higher priority than the core `fs.squashfs` plugin; standard images fall through" +
            "to the core plugin.";

        public SunxiSquashFsFilesystemPlugin()
            : base("fs.squashfs-allwinner", "squashfs-allwinner", true, false, true)
        {
        }

        public override string DisplayName => "SquashFS (Allwinner shuffled superblock)";
        public override string[] Aliases => new[] { "sunxi-squashfs", "squashfs-sunxi" };
        public override FsType FsType => FsType.SquashFs;
        public override int Priority => 150;

        public override bool DetectFilesystem(ImageData Image)
        {
            if ((Image == null) || (Image.Length < SunxiSquashFs.SuperblockSize))
                return false;
            if (Image.ReadUInt32(0) != SunxiSquashFs.Magic)
                return false;

            var Superblock = Image.ReadArray(0, SunxiSquashFs.SuperblockSize);
            if (SunxiSquashFs.IsStandard(Superblock))
                return false;

            return SunxiSquashFs.IsShuffled(Superblock);
        }

        public override Reader GetFilesystemReader(byte[] Data)
        {
            SunxiSquashFs.TryFix(Data);
            return new SquashFsReader(Data);
        }
    }
}
