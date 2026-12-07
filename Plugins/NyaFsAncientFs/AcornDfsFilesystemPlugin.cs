using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Elements.Fs.Reader;
using NyaFs.ImageFormat.Plugins.Base;

namespace NyaFsAncientFs
{
    /// <summary>Read-only Acorn DFS (.ssd/.dsd) filesystem plugin for BBC Micro / Electron.</summary>
    public class AcornDfsFilesystemPlugin : FilesystemPlugin
    {
        public AcornDfsFilesystemPlugin() : base("fs.dfs", "dfs", true, false, false)
        {
        }

        public override string DisplayName => "Acorn DFS";

        public override string[] Aliases => new[] { "acorn-dfs", "bbc", "bbc-micro", "ssd", "dsd" };

        public override string[] Extensions => new[] { "ssd", "dsd" };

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
    }
}
