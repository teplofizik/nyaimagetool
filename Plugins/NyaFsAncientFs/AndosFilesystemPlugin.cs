using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Elements.Fs.Reader;
using NyaFs.ImageFormat.Plugins.Base;

namespace NyaFsAncientFs
{
    /// <summary>ANDOS (Elektronika BK-0010/0011) filesystem plugin.</summary>
    public class AndosFilesystemPlugin : FilesystemPlugin
    {
        public override string Description => "ANDOS (Elektronika BK-0010/0011) filesystem plugin.";

        public AndosFilesystemPlugin() : base("fs.andos", "andos", true, true, false)
        {
        }

        public override string DisplayName => "ANDOS (BK-0010/0011)";

        public override string[] Aliases => new[] { "ao-dos", "bk-andos", "bk0010", "bk-0010" };

        public override FilesystemOption[] Options => new[]
        {
            new FilesystemOption("label", FilesystemOptionType.String, "NYAFS",
                "Boot-sector volume label (up to 11 characters)"),
            new FilesystemOption("address", FilesystemOptionType.Integer, "4096",
                "Load address recorded for normal files"),
            new FilesystemOption("sys-address", FilesystemOptionType.Integer, "65535",
                "Load address recorded for .SYS files")
        };

        public override bool DetectFilesystem(ImageData Image) =>
            AndosReader.IsAndos(Image.Materialize());

        public override Reader GetFilesystemReader(byte[] Data)
        {
            var Reader = new AndosReader(Data);
            return new BaseFsReader(NyaFs.ImageFormat.Types.FsType.Unknown, Reader, Reader.VolumeBytes);
        }

        public override Reader GetFilesystemReader(ImageData Data)
        {
            var Reader = new AndosReader(Data.Materialize());
            return new BaseFsReader(NyaFs.ImageFormat.Types.FsType.Unknown, Reader, Data.Length);
        }

        public override NyaFs.ImageFormat.Elements.Fs.Writer.Writer GetFilesystemWriter(
            NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem Fs) => new AndosWriter();
    }
}
