using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Elements.Fs.Reader;
using NyaFs.ImageFormat.Plugins.Base;

namespace NyaFsAncientFs
{
    /// <summary>Amiga Smart File System SFS\2 (structure version 4, AmigaOS 4 / MorphOS) plugin (read/write).</summary>
    public class AmigaSfs2FilesystemPlugin : FilesystemPlugin
    {
        public override string Description =>
            "Amiga Smart File System SFS\\2 (AmigaOS 4 / MorphOS) filesystem plugin (read/write): 48-bit file sizes, 16-byte extent leaves, version-4 root, 512..32768-byte blocks, hash directories, soft links.";


        public AmigaSfs2FilesystemPlugin() : base("fs.sfs2", "sfs2", true, true, false)
        {
        }

        public override string DisplayName => "Amiga Smart File System SFS\\2";
        public override string[] Aliases => new[]
        {
            "sfs2", "sfs-2", "amiga-sfs2", "morphos-sfs", "morphos", "sfs-v4", "smartfilesystem2"
        };
        public override string[] Extensions => new[] { "sfs2" };

        public override FilesystemOption[] Options => new[]
        {
            new FilesystemOption("name", FilesystemOptionType.String, "NYASFS2",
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
            SfsFormat.IsSfs2(Image.Materialize());

        public override Reader GetFilesystemReader(byte[] Data)
        {
            var Reader = new SfsReader(Data, null, true);
            return new BaseFsReader(NyaFs.ImageFormat.Types.FsType.Unknown, Reader, Reader.VolumeBytes);
        }

        public override Reader GetFilesystemReader(ImageData Data)
        {
            var Reader = new SfsReader(Data.Materialize(), Data.SourceName, true);
            return new BaseFsReader(NyaFs.ImageFormat.Types.FsType.Unknown, Reader, Reader.VolumeBytes);
        }

        public override NyaFs.ImageFormat.Elements.Fs.Writer.Writer GetFilesystemWriter(
            NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem Fs) => new SfsWriter(true);

        public override bool CheckFilesystem(NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem Fs) =>
            new SfsWriter(true).CheckFilesystem(Fs);
    }
}
