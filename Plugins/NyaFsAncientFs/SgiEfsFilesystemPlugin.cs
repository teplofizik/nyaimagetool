using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Elements.Fs.Reader;
using NyaFs.ImageFormat.Plugins.Base;

namespace NyaFsAncientFs
{
    /// <summary>SGI IRIX EFS (Extent File System) plugin (read/write).</summary>
    public class SgiEfsFilesystemPlugin : FilesystemPlugin
    {
        public override string Description =>
            "SGI IRIX EFS (Extent File System) plugin (read/write): raw EFS partitions and SGI volume-header disk/CD images, 512-byte blocks, direct/indirect extents, inline/remote symlinks, devices, FIFO/socket.";


        public SgiEfsFilesystemPlugin() : base("fs.sgi-efs", "sgi-efs", true, true, false)
        {
        }

        public override string DisplayName => "SGI IRIX EFS";
        public override string[] Aliases => new[]
        {
            "sgi-efs", "irix-efs", "irix", "sgi", "efs-irix", "irix5-efs"
        };
        public override string[] Extensions => new[] { "efs", "sgi-efs" };

        public override FilesystemOption[] Options => new[]
        {
            new FilesystemOption("name", FilesystemOptionType.String, "NYAEFS",
                "Filesystem name stored in the superblock (up to 6 Latin-1 characters)"),
            new FilesystemOption("pack", FilesystemOptionType.String, "NOPACK",
                "Pack name stored in the superblock (up to 6 Latin-1 characters)"),
            new FilesystemOption("blocks", FilesystemOptionType.Integer, "4096",
                "Volume size in 512-byte basic blocks when FsSize is not set (default 2 MiB, grows automatically)"),
            new FilesystemOption("sectors", FilesystemOptionType.Integer, "32",
                "Geometry sectors per track stored in the superblock"),
            new FilesystemOption("heads", FilesystemOptionType.Integer, "10",
                "Geometry heads stored in the superblock")
        };

        public override bool DetectFilesystem(ImageData Image) =>
            SgiEfsReader.IsSgiEfs(Image.Materialize());

        public override Reader GetFilesystemReader(byte[] Data)
        {
            var Reader = new SgiEfsReader(Data);
            return new BaseFsReader(NyaFs.ImageFormat.Types.FsType.Unknown, Reader, Reader.VolumeBytes);
        }

        public override Reader GetFilesystemReader(ImageData Data)
        {
            var Reader = new SgiEfsReader(Data.Materialize());
            return new BaseFsReader(NyaFs.ImageFormat.Types.FsType.Unknown, Reader, Reader.VolumeBytes);
        }

        public override NyaFs.ImageFormat.Elements.Fs.Writer.Writer GetFilesystemWriter(
            NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem Fs) => new SgiEfsWriter();

        public override bool CheckFilesystem(NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem Fs) =>
            new SgiEfsWriter().CheckFilesystem(Fs);
    }
}
