using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Elements.Fs.Reader;
using NyaFs.ImageFormat.Plugins.Base;

namespace NyaFsAncientFs
{
    /// <summary>Amiga Smart File System SFS\0 (classic, structure version 3) plugin (read/write).</summary>
    public class AmigaSfsFilesystemPlugin : FilesystemPlugin
    {
        public override string Description =>
            "Amiga Smart File System SFS\\0 (classic) filesystem plugin (read/write): 512..32768-byte blocks, multi-level object node and extent B-trees, hash directories, soft links, Latin-1 names, comments, UID/GID/protection bits.";


        public AmigaSfsFilesystemPlugin() : base("fs.amiga-sfs", "amiga-sfs", true, true, false)
        {
        }

        public override string DisplayName => "Amiga Smart File System (SFS\\0)";
        public override string[] Aliases => new[]
        {
            "smart-sfs", "amiga-sfs", "amiga-sfs0", "sfs0", "sfs-0", "sfs-v3",
            "smartfilesystem", "smart-filesystem"
        };
        public override string[] Extensions => new[] { "sfs", "sfs0" };

        public override FilesystemOption[] Options => new[]
        {
            new FilesystemOption("name", FilesystemOptionType.String, "NYASFS0",
                "Volume label (1..107 Latin-1 characters)"),
            new FilesystemOption("blocksize", FilesystemOptionType.Enum, "512",
                "Filesystem block size in bytes (power of two, 512..32768)",
                new[] { "512", "1024", "2048", "4096", "8192", "16384", "32768" }),
            new FilesystemOption("blocks", FilesystemOptionType.Integer, "0",
                "Volume size in filesystem blocks when FsSize is not set (0 = auto, at least 4 MiB)"),
            new FilesystemOption("recycled", FilesystemOptionType.Bool, "true",
                "Create the hidden .recycled directory and enable the recycled bit"),
            new FilesystemOption("case-sensitive", FilesystemOptionType.Bool, "false",
                "Create a case-sensitive volume (root block bit 0x80)")
        };

        public override bool DetectFilesystem(ImageData Image) =>
            SfsFormat.IsSfs0(Image.Materialize());

        public override Reader GetFilesystemReader(byte[] Data)
        {
            var Reader = new SfsReader(Data, null, false);
            return new BaseFsReader(NyaFs.ImageFormat.Types.FsType.Unknown, Reader, Reader.VolumeBytes);
        }

        public override Reader GetFilesystemReader(ImageData Data)
        {
            var Reader = new SfsReader(Data.Materialize(), Data.SourceName, false);
            return new BaseFsReader(NyaFs.ImageFormat.Types.FsType.Unknown, Reader, Reader.VolumeBytes);
        }

        public override NyaFs.ImageFormat.Elements.Fs.Writer.Writer GetFilesystemWriter(
            NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem Fs) => new SfsWriter(false);

        public override bool CheckFilesystem(NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem Fs) =>
            new SfsWriter(false).CheckFilesystem(Fs);
    }
}
