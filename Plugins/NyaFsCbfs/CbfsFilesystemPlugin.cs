using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Elements.Fs.Reader;
using NyaFs.ImageFormat.Plugins.Base;
using NyaFs.ImageFormat.Types;

namespace NyaFsCbfs
{
    /// <summary>coreboot CBFS filesystem. Read-only.</summary>
    public sealed class CbfsFilesystemPlugin : FilesystemPlugin
    {
        public override string Description => "coreboot CBFS filesystem. Read-only.";

        public CbfsFilesystemPlugin() : base("fs.cbfs", "cbfs", true, false, false)
        {
        }

        public override string DisplayName => "coreboot CBFS";
        public override string[] Aliases => new[] { "coreboot", "coreboot-cbfs" };

        public override bool DetectFilesystem(ImageData Image)
        {
            if ((Image == null) || (Image.Length < CbfsImage.ComponentHeaderSize))
                return false;

            return CbfsImage.Detect(Image.ReadArray(0, Image.Length));
        }

        public override Reader GetFilesystemReader(byte[] Data)
        {
            var Reader = new CbfsReader(Data);
            return new BaseFsReader(FsType.Unknown, Reader, Reader.TotalSize);
        }
    }
}
