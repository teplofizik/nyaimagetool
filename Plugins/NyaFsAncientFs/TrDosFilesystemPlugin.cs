using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Elements.Fs.Reader;
using NyaFs.ImageFormat.Plugins.Base;

namespace NyaFsAncientFs
{
    /// <summary>TR-DOS (ZX Spectrum) filesystem plugin.</summary>
    public class TrDosFilesystemPlugin : FilesystemPlugin
    {
        public override string Description => "TR-DOS (ZX Spectrum) filesystem plugin.";

        public TrDosFilesystemPlugin() : base("fs.trdos", "trdos", true, true, false)
        {
        }

        public override string DisplayName => "TR-DOS (ZX Spectrum)";

        public override string[] Aliases => new[] { "tr-dos", "trd", "zx-spectrum", "zx" };

        public override string[] Extensions => new[] { "trd" };

        public override FilesystemOption[] Options => new[]
        {
            new FilesystemOption("type", FilesystemOptionType.Enum, "22",
                "Disk type: 22 = 80 tracks/2 sides, 23 = 40/2, 24 = 80/1, 25 = 40/1",
                new[] { "22", "23", "24", "25" }),
            new FilesystemOption("label", FilesystemOptionType.String, "NYAFS",
                "Disk label (up to 8 characters)"),
            new FilesystemOption("ext", FilesystemOptionType.String, "B",
                "Extension used for names without one"),
            new FilesystemOption("address", FilesystemOptionType.Integer, "32768",
                "Start address recorded for C/unknown files")
        };

        public override bool DetectFilesystem(ImageData Image) =>
            TrDosReader.IsTrDos(Image.Materialize());

        public override Reader GetFilesystemReader(byte[] Data)
        {
            var Reader = new TrDosReader(Data);
            return new BaseFsReader(NyaFs.ImageFormat.Types.FsType.Unknown, Reader, Reader.VolumeBytes);
        }

        public override Reader GetFilesystemReader(ImageData Data)
        {
            var Reader = new TrDosReader(Data.Materialize());
            return new BaseFsReader(NyaFs.ImageFormat.Types.FsType.Unknown, Reader, Data.Length);
        }

        public override NyaFs.ImageFormat.Elements.Fs.Writer.Writer GetFilesystemWriter(
            NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem Fs) => new TrDosWriter();
    }
}
