using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Elements.Fs.Reader;
using NyaFs.ImageFormat.Plugins.Base;
using NyaFs.ImageFormat.Types;

namespace NyaFsMcuFs
{
    /// <summary>
    /// NyaMcuFs (NyaMcuFs format version 1) read-only filesystem plugin.
    /// Reference: https://github.com/teplofizik/nyamcufs (MIT).
    /// </summary>
    public sealed class NyamcuFsFilesystemPlugin : FilesystemPlugin
    {
        public NyamcuFsFilesystemPlugin() : base("fs.nyamcufs", "nyamcufs", true, false, false)
        {
        }

        public override string DisplayName => "NyaMcuFs (MCU ROM filesystem)";
        public override string[] Aliases => new[] { "nyamcufs", "nyamcu", "nyamcu-fs", "nmfs" };

        public override bool DetectFilesystem(ImageData Image)
        {
            if ((Image == null) || (Image.Length < NyamcuFsImage.HeaderSize))
                return false;

            var Data = Image.Materialize();
            return (Data != null) && (NyamcuFsImage.TryParse(Data) != null);
        }

        public override Reader GetFilesystemReader(byte[] Data)
        {
            var Reader = new NyamcuFsReader(Data);
            return new BaseFsReader(FsType.Unknown, Reader, Reader.TotalSize);
        }
    }
}
