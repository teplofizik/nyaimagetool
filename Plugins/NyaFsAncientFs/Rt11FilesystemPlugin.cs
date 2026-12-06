using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Elements.Fs.Reader;
using NyaFs.ImageFormat.Plugins.Base;

namespace NyaFsAncientFs
{
    /// <summary>
    /// Read-only RT-11 filesystem plugin (PDP-11, DVK, UKNC, SM EVM).
    /// </summary>
    public class Rt11FilesystemPlugin : FilesystemPlugin
    {
        public Rt11FilesystemPlugin() : base("fs.rt11", "rt11", true, false, false)
        {
        }

        public override string DisplayName => "RT-11 (PDP-11 / DVK / UKNC)";

        public override string[] Aliases => new[] { "rt-11", "pdp11-rt11", "dvk-rt11", "uknc-rt11" };

        public override bool DetectFilesystem(ImageData Image) =>
            Rt11Reader.IsRt11(Image.Raw);

        public override Reader GetFilesystemReader(byte[] Data)
        {
            var Reader = new Rt11Reader(Data);
            return new BaseFsReader(NyaFs.ImageFormat.Types.FsType.Unknown, Reader, Reader.VolumeBytes);
        }
    }
}
