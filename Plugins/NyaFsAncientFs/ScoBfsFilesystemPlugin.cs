using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Elements.Fs.Reader;
using NyaFs.ImageFormat.Plugins.Base;

namespace NyaFsAncientFs
{
    /// <summary>SCO UnixWare / OpenServer BFS filesystem plugin (read/write).</summary>
    public class ScoBfsFilesystemPlugin : FilesystemPlugin
    {
        public ScoBfsFilesystemPlugin() : base("fs.sco-bfs", "sco-bfs", true, true, false)
        {
        }

        public override string DisplayName => "SCO UnixWare / OpenServer BFS";
        public override string[] Aliases => new[]
        {
            "sco-bfs", "sco", "sco-unixware-bfs", "unixware-bfs", "openserver-bfs"
        };
        public override string[] Extensions => new[] { "bfs" };

        public override FilesystemOption[] Options => new[]
        {
            new FilesystemOption("blocks", FilesystemOptionType.Integer, "0",
                "Total 512-byte blocks (0 = FsSize/512 or auto-fit)"),
            new FilesystemOption("inodes", FilesystemOptionType.Integer, "0",
                "Inode count 1..512 (0 = mkfs.bfs formula: 8*(blocks/800), clamped 48..512)"),
            new FilesystemOption("fsname", FilesystemOptionType.String, "      ",
                "Filesystem name, 1..6 bytes (default six spaces)"),
            new FilesystemOption("volume", FilesystemOptionType.String, "      ",
                "Volume name, 1..6 bytes (default six spaces)")
        };

        public override bool DetectFilesystem(ImageData Image) => ScoBfsReader.IsScoBfs(Image);

        public override Reader GetFilesystemReader(byte[] Data)
        {
            var R = new ScoBfsReader(Data);
            return new BaseFsReader(NyaFs.ImageFormat.Types.FsType.Unknown, R, R.VolumeBytes);
        }

        public override Reader GetFilesystemReader(ImageData Data)
        {
            var R = new ScoBfsReader(Data.Materialize());
            return new BaseFsReader(NyaFs.ImageFormat.Types.FsType.Unknown, R, R.VolumeBytes);
        }

        public override NyaFs.ImageFormat.Elements.Fs.Writer.Writer GetFilesystemWriter(
            NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem Fs) => new ScoBfsWriter();

        public override bool CheckFilesystem(
            NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem Fs) => new ScoBfsWriter().CheckFilesystem(Fs);
    }
}
