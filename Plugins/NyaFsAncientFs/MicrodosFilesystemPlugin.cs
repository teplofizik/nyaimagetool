using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Elements.Fs.Reader;
using NyaFs.ImageFormat.Plugins.Base;

namespace NyaFsAncientFs
{
    /// <summary>
    /// MicroDOS block filesystem plugin (Elektronika BK-0010/0011).
    /// The same catalog layout is used by the MicroDOS family, so NORTON and
    /// MKDOS disks are readable too; NORD and the AO-DOS extended format are
    /// left to their own readers.
    /// </summary>
    public class MicrodosFilesystemPlugin : FilesystemPlugin
    {
        public override string Description =>
            "MicroDOS block filesystem plugin (Elektronika BK-0010/0011). The same catalog layout is used by the " +
            "MicroDOS family, so NORTON and MKDOS disks are readable too; NORD and the AO-DOS extended format are left " +
            "to their own readers.";

        public MicrodosFilesystemPlugin() : base("fs.microdos", "microdos", true, true, false)
        {
        }

        public override string DisplayName => "MicroDOS (BK-0010/0011)";

        public override string[] Aliases => new[] { "mdos", "micro-dos", "bk-microdos", "mkdos", "norton" };

        public override FilesystemOption[] Options => new[]
        {
            new FilesystemOption("blocks", FilesystemOptionType.Integer, "1600",
                "Volume size in 512-byte blocks when the filesystem has no size (800 KiB = 1600)"),
            new FilesystemOption("label", FilesystemOptionType.String, "NYAFS",
                "Boot-area label (up to 20 characters)"),
            new FilesystemOption("address", FilesystemOptionType.Integer, "496",
                "Load address recorded for files (0x01F0)")
        };

        public override bool DetectFilesystem(ImageData Image) =>
            MicrodosReader.IsMicrodos(Image.Materialize());

        public override Reader GetFilesystemReader(byte[] Data)
        {
            var Reader = new MicrodosReader(Data);
            return new BaseFsReader(NyaFs.ImageFormat.Types.FsType.Unknown, Reader, Reader.VolumeBytes);
        }

        public override Reader GetFilesystemReader(ImageData Data)
        {
            var Reader = new MicrodosReader(Data.Materialize());
            return new BaseFsReader(NyaFs.ImageFormat.Types.FsType.Unknown, Reader, Data.Length);
        }

        public override NyaFs.ImageFormat.Elements.Fs.Writer.Writer GetFilesystemWriter(
            NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem Fs) => new MicrodosWriter();
    }
}
