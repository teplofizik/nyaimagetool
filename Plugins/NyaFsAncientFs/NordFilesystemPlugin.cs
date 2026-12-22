using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Elements.Fs.Reader;
using NyaFs.ImageFormat.Plugins.Base;

namespace NyaFsAncientFs
{
    /// <summary>NORD (Elektronika BK-0010/0011) filesystem plugin.</summary>
    public class NordFilesystemPlugin : FilesystemPlugin
    {
        public override string Description => "NORD (Elektronika BK-0010/0011) filesystem plugin.";

        public NordFilesystemPlugin() : base("fs.nord", "nord", true, true, false)
        {
        }

        public override string DisplayName => "NORD (BK-0010/0011)";

        public override string[] Aliases => new[] { "nord-bk", "bk-nord", "nord-os" };

        public override int Priority => 110;

        public override FilesystemOption[] Options => new[]
        {
            new FilesystemOption("blocks", FilesystemOptionType.Integer, "1600",
                "Image size in 512-byte blocks when the filesystem has no size (800 KiB = 1600)"),
            new FilesystemOption("label", FilesystemOptionType.String, "NORD v3.5",
                "Header label; it must start with 'NORD ', and byte 6='3' selects the 3.5 end marker"),
            new FilesystemOption("address", FilesystemOptionType.Integer, "512",
                "Load address recorded for files (0x0200)")
        };

        public override bool DetectFilesystem(ImageData Image) =>
            NordReader.IsNord(Image.Materialize());

        public override Reader GetFilesystemReader(byte[] Data)
        {
            var Reader = new NordReader(Data);
            return new BaseFsReader(NyaFs.ImageFormat.Types.FsType.Unknown, Reader, Reader.VolumeBytes);
        }

        public override Reader GetFilesystemReader(ImageData Data)
        {
            var Reader = new NordReader(Data.Materialize());
            return new BaseFsReader(NyaFs.ImageFormat.Types.FsType.Unknown, Reader, Data.Length);
        }

        public override NyaFs.ImageFormat.Elements.Fs.Writer.Writer GetFilesystemWriter(
            NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem Fs) => new NordWriter();
    }
}
