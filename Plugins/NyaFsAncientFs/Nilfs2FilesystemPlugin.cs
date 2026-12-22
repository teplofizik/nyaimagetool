using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Elements.Fs.Reader;
using NyaFs.ImageFormat.Plugins.Base;

namespace NyaFsAncientFs
{
    /// <summary>NILFS2 (Linux log-structured filesystem, revision 2) plugin (read/write).</summary>
    public class Nilfs2FilesystemPlugin : FilesystemPlugin
    {
        public override string Description =>
            "NILFS2 (Linux log-structured filesystem, on-disk revision 2) filesystem plugin (read/write): 1..64 KiB blocks, primary/secondary superblocks, segment summaries and super roots, DAT indirect block translation, direct and B-tree inode maps, checkpoint/ifile/segment-usage metadata, POSIX metadata, symlinks, devices, FIFOs, sockets and hardlinks.";

        public Nilfs2FilesystemPlugin() : base("fs.nilfs2", "nilfs2", true, true, false)
        {
        }

        public override string DisplayName => "NILFS2";
        public override string[] Aliases => new[]
        {
            "nilfs2", "nilfs-2", "linux-nilfs2"
        };
        public override string[] Extensions => new[] { "nilfs2" };

        public override FilesystemOption[] Options => new[]
        {
            new FilesystemOption("block-size", FilesystemOptionType.Integer, "4096",
                "Block size in bytes: 1024, 2048 or 4096"),
            new FilesystemOption("blocks-per-segment", FilesystemOptionType.Integer, "0",
                "Blocks per segment (power of two >= 16); 0 = automatic"),
            new FilesystemOption("label", FilesystemOptionType.String, "",
                "Volume label (UTF-8, up to 80 bytes)"),
            new FilesystemOption("uuid", FilesystemOptionType.String, "",
                "Volume UUID as 32 hex digits (with optional hyphens); empty = random")
        };

        public override bool DetectFilesystem(ImageData Image) =>
            Nilfs2Reader.IsNilfs2(Image.Materialize());

        public override Reader GetFilesystemReader(byte[] Data)
        {
            var Reader = new Nilfs2Reader(Data);
            return new BaseFsReader(NyaFs.ImageFormat.Types.FsType.Unknown, Reader, Reader.VolumeBytes);
        }

        public override Reader GetFilesystemReader(ImageData Data)
        {
            var Reader = new Nilfs2Reader(Data.Materialize());
            return new BaseFsReader(NyaFs.ImageFormat.Types.FsType.Unknown, Reader, Reader.VolumeBytes);
        }

        public override NyaFs.ImageFormat.Elements.Fs.Writer.Writer GetFilesystemWriter(
            NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem Fs) => new Nilfs2Writer();

        public override bool CheckFilesystem(
            NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem Fs) =>
            new Nilfs2Writer().CheckFilesystem(Fs);
    }
}
