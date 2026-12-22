using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Elements.Fs.Reader;
using NyaFs.ImageFormat.Plugins.Base;

namespace NyaFsAncientFs
{
    /// <summary>
    /// RT-11 filesystem plugin (PDP-11, DVK, UKNC, SM EVM).
    /// </summary>
    public class Rt11FilesystemPlugin : FilesystemPlugin
    {
        public override string Description => "RT-11 filesystem plugin (PDP-11, DVK, UKNC, SM EVM).";

        public Rt11FilesystemPlugin() : base("fs.rt11", "rt11", true, true, false)
        {
        }

        public override string DisplayName => "RT-11 (PDP-11 / DVK / UKNC)";

        public override string[] Aliases => new[] { "rt-11", "pdp11-rt11", "dvk-rt11", "uknc-rt11" };

        public override FilesystemOption[] Options => new[]
        {
            new FilesystemOption("blocks", FilesystemOptionType.Integer, "20460",
                "Volume size in 512-byte blocks when the filesystem has no size (RL02 = 20460)"),
            new FilesystemOption("segments", FilesystemOptionType.Integer, "0",
                "Directory segments to reserve (0 = automatic, at least 4)"),
            new FilesystemOption("label", FilesystemOptionType.String, "NYAFS",
                "Volume label (up to 12 characters)")
        };

        public override bool DetectFilesystem(ImageData Image) =>
            Rt11Reader.IsRt11(Image.Materialize());

        public override Reader GetFilesystemReader(byte[] Data)
        {
            var Reader = new Rt11Reader(Data);
            return new BaseFsReader(NyaFs.ImageFormat.Types.FsType.Unknown, Reader, Reader.VolumeBytes);
        }

        public override Reader GetFilesystemReader(ImageData Data)
        {
            var Reader = new Rt11Reader(Data.Materialize());
            return new BaseFsReader(NyaFs.ImageFormat.Types.FsType.Unknown, Reader, Data.Length);
        }

        public override NyaFs.ImageFormat.Elements.Fs.Writer.Writer GetFilesystemWriter(
            NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem Fs) => new Rt11Writer();
    }
}
