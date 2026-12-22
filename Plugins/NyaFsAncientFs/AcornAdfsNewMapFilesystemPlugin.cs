using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Elements.Fs.Reader;
using NyaFs.ImageFormat.Plugins.Base;

namespace NyaFsAncientFs
{
    /// <summary>
    /// RISC OS ADFS FileCore new-map (E+ / big map with long-filename big
    /// directories) filesystem plugin.
    /// </summary>
    public class AcornAdfsNewMapFilesystemPlugin : FilesystemPlugin
    {
        public override string Description =>
            "RISC OS ADFS FileCore new-map (E+/big map) filesystem plugin with long-filename big directories (SBPr/oven), zoned allocation maps with zone/cross checks, indirect disc addresses, load/exec/access attributes.";


        public AcornAdfsNewMapFilesystemPlugin() :
            base("fs.adfs-newmap", "adfs-newmap", true, true, false)
        {
        }

        public override string DisplayName => "Acorn ADFS new-map (FileCore E+)";

        public override string[] Aliases => new[]
        {
            "adfs-newmap", "adfs-new", "adfs-eplus", "adfs-e",
            "filecore-newmap", "filecore-eplus", "riscos4", "eplus"
        };

        public override string[] Extensions => new[] { "adf", "adl" };

        public override FilesystemOption[] Options => new[]
        {
            new FilesystemOption("name", FilesystemOptionType.String, "NYAFS",
                "Disc name stored in the new-map disc record (up to 10 ASCII characters)"),
            new FilesystemOption("sector", FilesystemOptionType.Integer, "512",
                "Logical sector size in bytes (512, 1024, 2048 or 4096)"),
            new FilesystemOption("sectors", FilesystemOptionType.Integer, "0",
                "Volume size in logical sectors (0 = from FsSize or auto-fit)")
        };

        public override bool DetectFilesystem(ImageData Image) =>
            AcornAdfsNewMapReader.IsAcornAdfsNewMap(Image.Materialize(),
                Image.SourceName);

        public override Reader GetFilesystemReader(byte[] Data)
        {
            var Reader = new AcornAdfsNewMapReader(Data);
            return new BaseFsReader(NyaFs.ImageFormat.Types.FsType.Unknown,
                Reader, Reader.VolumeBytes);
        }

        public override Reader GetFilesystemReader(ImageData Data)
        {
            var Reader = new AcornAdfsNewMapReader(Data.Materialize(),
                Data.SourceName);
            return new BaseFsReader(NyaFs.ImageFormat.Types.FsType.Unknown,
                Reader, Reader.VolumeBytes);
        }

        public override NyaFs.ImageFormat.Elements.Fs.Writer.Writer GetFilesystemWriter(
            NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem Fs) =>
            new AcornAdfsNewMapWriter();

        public override bool CheckFilesystem(
            NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem Fs) =>
            new AcornAdfsNewMapWriter().CheckFilesystem(Fs);
    }
}
