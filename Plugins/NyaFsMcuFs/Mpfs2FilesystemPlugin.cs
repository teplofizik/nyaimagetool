using NyaFs.Filesystem.Universal;
using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Elements.Fs.Reader;
using NyaFs.ImageFormat.Plugins.Base;
using NyaFs.ImageFormat.Types;

namespace NyaFsMcuFs
{
    /// <summary>
    /// Microchip MPFS2 web-content filesystem (MLA / Harmony TCP/IP).
    /// Read-only. Format: rene-d/mpfs2 (MIT).
    /// </summary>
    public sealed class Mpfs2FilesystemPlugin : FilesystemPlugin
    {
        public Mpfs2FilesystemPlugin() : base("fs.mpfs2", "mpfs2", true, false, false)
        {
        }

        public override string DisplayName => "Microchip MPFS2";
        public override string[] Aliases => new[] { "mpfs", "mpfs2", "microchip-mpfs", "microchip-web" };

        public override bool DetectFilesystem(ImageData Image)
        {
            if ((Image == null) || (Image.Length < 8) || (Image.Length > Mpfs2Image.MaxSize))
                return false;

            var Data = Image.Materialize();
            return (Data != null) && (Mpfs2Image.TryParse(Data) != null);
        }

        public override Reader GetFilesystemReader(byte[] Data)
        {
            var Reader = new Mpfs2Reader(Data);
            return new BaseFsReader(FsType.Unknown, Reader, Reader.TotalSize);
        }
    }
}
