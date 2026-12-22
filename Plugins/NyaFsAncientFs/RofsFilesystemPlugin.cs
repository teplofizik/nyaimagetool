using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Elements.Fs.Reader;
using NyaFs.ImageFormat.Plugins.Base;

namespace NyaFsAncientFs
{
    /// <summary>Symbian OS / EPOC ROFS filesystem plugin (read/write).</summary>
    public class RofsFilesystemPlugin : FilesystemPlugin
    {
        public override string Description =>
            "Symbian OS / EPOC ROFS read-only filesystem plugin (read/write): ROFS format 0x200 (also reads legacy ROFL entries), 48-byte image header with Symbian timestamp/version, directory tree with 16-byte TRofsDir headers, sorted offset tables, 16-byte UID/header cache in each 30-byte entry header, UTF-16LE names, 4-byte aligned files, empty files and directories.";

        public RofsFilesystemPlugin() : base("fs.rofs", "rofs", true, true, false)
        {
        }

        public override string DisplayName => "Symbian OS / EPOC ROFS";
        public override string[] Aliases => new[]
        {
            "rofs2", "symbian-rofs", "symbian", "symbian-os", "epoc", "epoc-rofs"
        };
        public override string[] Extensions => new[] { "rofs" };

        public override FilesystemOption[] Options => new[]
        {
            new FilesystemOption("maxsize", FilesystemOptionType.Size, "4194304",
                "Maximum ROFS image size (rofssize); must be at least the generated image size"),
            new FilesystemOption("version", FilesystemOptionType.String, "0.0.0",
                "ROFS image version as major.minor[.build]"),
            new FilesystemOption("time", FilesystemOptionType.String, "",
                "ROFS image timestamp (ISO-8601, UTC); empty = current time")
        };

        public override bool DetectFilesystem(ImageData Image) => RofsReader.IsRofs(Image);

        public override Reader GetFilesystemReader(byte[] Data)
        {
            var R = new RofsReader(Data);
            return new BaseFsReader(NyaFs.ImageFormat.Types.FsType.Unknown, R, R.VolumeBytes);
        }

        public override Reader GetFilesystemReader(ImageData Data)
        {
            var R = new RofsReader(Data.Materialize());
            return new BaseFsReader(NyaFs.ImageFormat.Types.FsType.Unknown, R, R.VolumeBytes);
        }

        public override NyaFs.ImageFormat.Elements.Fs.Writer.Writer GetFilesystemWriter(
            NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem Fs) => new RofsWriter();

        public override bool CheckFilesystem(
            NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem Fs) => new RofsWriter().CheckFilesystem(Fs);
    }
}
