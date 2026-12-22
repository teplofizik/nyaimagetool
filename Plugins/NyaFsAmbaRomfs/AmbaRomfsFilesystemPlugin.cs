using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Elements.Fs.Reader;
using NyaFs.ImageFormat.Plugins.Base;
using NyaFs.ImageFormat.Types;

namespace NyaFsAmbaRomfs
{
    /// <summary>
    /// Ambarella ROMFS reader (flat config/data files used by A7/A9 firmware).
    /// </summary>
    public sealed class AmbaRomfsFilesystemPlugin : FilesystemPlugin
    {
        public override string Description => "Ambarella ROMFS reader (flat config/data files used by A7/A9 firmware).";

        public AmbaRomfsFilesystemPlugin() : base("fs.ambarella-romfs", "ambarella-romfs", true, false, false)
        {
        }

        public override string DisplayName => "Ambarella ROMFS";
        public override string[] Aliases => new[] { "amba-romfs", "ambaroms" };

        public override bool DetectFilesystem(ImageData Image)
        {
            if ((Image == null) || (Image.Length < AmbaRomfsImage.HeaderSize))
                return false;

            return AmbaRomfsImage.Detect(Image.ReadArray(0, Image.Length));
        }

        public override Reader GetFilesystemReader(byte[] Data)
        {
            var Reader = new AmbaRomfsReader(Data);
            return new BaseFsReader(FsType.Unknown, Reader, Reader.TotalSize);
        }
    }
}
