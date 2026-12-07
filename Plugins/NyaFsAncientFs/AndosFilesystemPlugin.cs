using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Elements.Fs.Reader;
using NyaFs.ImageFormat.Plugins.Base;

namespace NyaFsAncientFs
{
    /// <summary>Read-only ANDOS (Elektronika BK-0010/0011) filesystem plugin.</summary>
    public class AndosFilesystemPlugin : FilesystemPlugin
    {
        public AndosFilesystemPlugin() : base("fs.andos", "andos", true, false, false)
        {
        }

        public override string DisplayName => "ANDOS (BK-0010/0011)";

        public override string[] Aliases => new[] { "ao-dos", "bk-andos", "bk0010", "bk-0010" };

        public override bool DetectFilesystem(ImageData Image) =>
            AndosReader.IsAndos(Image.Raw);

        public override Reader GetFilesystemReader(byte[] Data)
        {
            var Reader = new AndosReader(Data);
            return new BaseFsReader(NyaFs.ImageFormat.Types.FsType.Unknown, Reader, Reader.VolumeBytes);
        }
    }
}
