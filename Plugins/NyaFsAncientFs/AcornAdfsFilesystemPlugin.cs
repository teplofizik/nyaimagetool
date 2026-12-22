using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Elements.Fs.Reader;
using NyaFs.ImageFormat.Plugins.Base;

namespace NyaFsAncientFs
{
    /// <summary>Acorn ADFS (FileCore old-map) filesystem plugin for BBC Master / Archimedes / RISC OS (.adf/.adl).</summary>
    public class AcornAdfsFilesystemPlugin : FilesystemPlugin
    {
        public override string Description =>
            "Acorn ADFS (FileCore old-map) filesystem plugin for BBC Master / Archimedes / RISC OS (.adf/.adl).";

        public AcornAdfsFilesystemPlugin() : base("fs.adfs", "adfs", true, true, false)
        {
        }

        public override string DisplayName => "Acorn ADFS (FileCore)";
        public override string[] Aliases => new[] { "acorn-adfs", "filecore", "riscos", "bbc-adfs" };
        public override string[] Extensions => new[] { "adf", "adl" };

        public override FilesystemOption[] Options => new[]
        {
            new FilesystemOption("title", FilesystemOptionType.String, "NYAFS",
                "Root directory title (up to 19 ASCII characters)"),
            new FilesystemOption("format", FilesystemOptionType.Enum, "m",
                "Disc size: s = 160K 40T SS, m = 320K 80T SS, l = 640K 80T DS (ADL, interleaved)",
                new[] { "s", "m", "l" })
        };

        public override bool DetectFilesystem(ImageData Image) =>
            AcornAdfsReader.IsAcornAdfs(Image.Materialize(), Image.SourceName);

        public override Reader GetFilesystemReader(byte[] Data)
        {
            var Reader = new AcornAdfsReader(Data);
            return new BaseFsReader(NyaFs.ImageFormat.Types.FsType.Unknown, Reader, Reader.VolumeBytes);
        }

        public override Reader GetFilesystemReader(ImageData Data)
        {
            var Reader = new AcornAdfsReader(Data.Materialize(), Data.SourceName);
            return new BaseFsReader(NyaFs.ImageFormat.Types.FsType.Unknown, Reader, Data.Length);
        }

        public override NyaFs.ImageFormat.Elements.Fs.Writer.Writer GetFilesystemWriter(
            NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem Fs) => new AcornAdfsWriter();

        public override bool CheckFilesystem(NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem Fs) =>
            new AcornAdfsWriter().CheckFilesystem(Fs);
    }
}
