using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Elements.Fs.Reader;
using NyaFs.ImageFormat.Plugins.Base;

namespace NyaFsAncientFs
{
    /// <summary>Acorn DFS (.ssd/.dsd) filesystem plugin for BBC Micro / Electron.</summary>
    public class AcornDfsFilesystemPlugin : FilesystemPlugin
    {
        public override string Description => "Acorn DFS (.ssd/.dsd) filesystem plugin for BBC Micro / Electron.";

        public AcornDfsFilesystemPlugin() : base("fs.dfs", "dfs", true, true, false)
        {
        }

        public override string DisplayName => "Acorn DFS";

        public override string[] Aliases => new[] { "acorn-dfs", "bbc", "bbc-micro", "ssd", "dsd" };

        public override string[] Extensions => new[] { "ssd", "dsd" };

        public override FilesystemOption[] Options => new[]
        {
            new FilesystemOption("title", FilesystemOptionType.String, "NYAFS",
                "Disc title (up to 12 ASCII characters)"),
            new FilesystemOption("tracks", FilesystemOptionType.Enum, "80",
                "Single-sided disc size: 40 or 80 tracks", new[] { "40", "80" })
        };

        public override bool DetectFilesystem(ImageData Image) =>
            AcornDfsReader.IsAcornDfs(Image.Materialize(), Image.SourceName);

        public override NyaFs.ImageFormat.Elements.Fs.Reader.Reader GetFilesystemReader(byte[] Data)
        {
            var Reader = new AcornDfsReader(Data);
            return new BaseFsReader(NyaFs.ImageFormat.Types.FsType.Unknown, Reader, Reader.VolumeBytes);
        }

        public override NyaFs.ImageFormat.Elements.Fs.Reader.Reader GetFilesystemReader(ImageData Data)
        {
            var Reader = new AcornDfsReader(Data.Materialize(), Data.SourceName);
            return new BaseFsReader(NyaFs.ImageFormat.Types.FsType.Unknown, Reader, Data.Length);
        }

        public override NyaFs.ImageFormat.Elements.Fs.Writer.Writer GetFilesystemWriter(
            NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem Fs) => new AcornDfsWriter();
    }
}
