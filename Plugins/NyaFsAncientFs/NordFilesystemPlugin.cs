using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Elements.Fs.Reader;
using NyaFs.ImageFormat.Plugins.Base;

namespace NyaFsAncientFs
{
    /// <summary>Read-only NORD (Elektronika BK-0010/0011) filesystem plugin.</summary>
    public class NordFilesystemPlugin : FilesystemPlugin
    {
        public NordFilesystemPlugin() : base("fs.nord", "nord", true, false, false)
        {
        }

        public override string DisplayName => "NORD (BK-0010/0011)";

        public override string[] Aliases => new[] { "nord-bk", "bk-nord", "nord-os" };

        public override int Priority => 110;

        public override bool DetectFilesystem(ImageData Image) =>
            NordReader.IsNord(Image.Raw);

        public override Reader GetFilesystemReader(byte[] Data)
        {
            var Reader = new NordReader(Data);
            return new BaseFsReader(NyaFs.ImageFormat.Types.FsType.Unknown, Reader, Reader.VolumeBytes);
        }
    }
}
