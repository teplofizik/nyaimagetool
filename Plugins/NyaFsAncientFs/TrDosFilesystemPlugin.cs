using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Elements.Fs.Reader;
using NyaFs.ImageFormat.Plugins.Base;

namespace NyaFsAncientFs
{
    /// <summary>Read-only TR-DOS (ZX Spectrum) filesystem plugin.</summary>
    public class TrDosFilesystemPlugin : FilesystemPlugin
    {
        public TrDosFilesystemPlugin() : base("fs.trdos", "trdos", true, false, false)
        {
        }

        public override string DisplayName => "TR-DOS (ZX Spectrum)";

        public override string[] Aliases => new[] { "tr-dos", "trd", "zx-spectrum", "zx" };

        public override bool DetectFilesystem(ImageData Image) =>
            TrDosReader.IsTrDos(Image.Raw);

        public override Reader GetFilesystemReader(byte[] Data)
        {
            var Reader = new TrDosReader(Data);
            return new BaseFsReader(NyaFs.ImageFormat.Types.FsType.Unknown, Reader, Reader.VolumeBytes);
        }
    }
}
