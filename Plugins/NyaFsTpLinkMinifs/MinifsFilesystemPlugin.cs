using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Elements.Fs.Reader;
using NyaFs.ImageFormat.Plugins.Base;
using NyaFs.ImageFormat.Types;

namespace NyaFsTpLinkMinifs
{
    /// <summary>
    /// TP-Link / Mercusys / Mercury MiniFS (read-only). Used inside RTOS firmware
    /// such as Archer C6 v4, RE450, TL-WA850RE and Mercusys MW301R/MW325R.
    /// </summary>
    public sealed class MinifsFilesystemPlugin : FilesystemPlugin
    {
        public override string Description =>
            "TP-Link / Mercusys / Mercury MiniFS (read-only). Used inside RTOS firmware such as Archer C6 v4, RE450, " +
            "TL-WA850RE and Mercusys MW301R/MW325R.";

        public MinifsFilesystemPlugin() : base("fs.minifs", "minifs", true, false, false)
        {
        }

        public override string DisplayName => "TP-Link MiniFS";
        public override string[] Aliases => new[] { "tplink-minifs", "mercusys-minifs", "mercury-minifs" };

        public override bool DetectFilesystem(ImageData Image)
        {
            if ((Image == null) || (Image.Length < MinifsImage.HeaderSize))
                return false;

            return MinifsImage.Detect(Image.ReadArray(0, Image.Length));
        }

        public override Reader GetFilesystemReader(byte[] Data)
        {
            var Reader = new MinifsReader(Data);
            return new BaseFsReader(FsType.Unknown, Reader, Reader.TotalSize);
        }
    }
}
