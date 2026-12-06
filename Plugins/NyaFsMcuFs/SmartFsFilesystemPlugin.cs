using NyaFs.Filesystem.Universal;
using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Elements.Fs.Reader;
using NyaFs.ImageFormat.Plugins.Base;
using NyaFs.ImageFormat.Types;

namespace NyaFsMcuFs
{
    /// <summary>
    /// NuttX SMARTFS filesystem plugin. Read-only. Format reference:
    /// NuttX fs/smartfs and shizacat/smartfs-tools (Apache-2.0).
    /// </summary>
    public sealed class SmartFsFilesystemPlugin : FilesystemPlugin
    {
        public SmartFsFilesystemPlugin() : base("fs.smartfs", "smartfs", true, false, false)
        {
        }

        public override string DisplayName => "NuttX SMARTFS";
        public override string[] Aliases => new[] { "smartfs", "nuttx-smartfs", "smart" };

        public override bool DetectFilesystem(ImageData Image)
        {
            if ((Image == null) || (Image.Length < 1024) || (Image.Length > SmartFsImage.MaxSize))
                return false;

            var Data = Image.Materialize();
            return (Data != null) && (SmartFsImage.TryParse(Data) != null);
        }

        public override Reader GetFilesystemReader(byte[] Data)
        {
            var Reader = new SmartFsReader(Data);
            return new BaseFsReader(FsType.Unknown, Reader, Reader.TotalSize);
        }
    }
}
