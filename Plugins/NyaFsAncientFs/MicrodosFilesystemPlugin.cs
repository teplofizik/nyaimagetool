using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Elements.Fs.Reader;
using NyaFs.ImageFormat.Plugins.Base;

namespace NyaFsAncientFs
{
    /// <summary>
    /// Read-only MicroDOS block filesystem plugin (Elektronika BK-0010/0011).
    /// The same catalog layout is used by the MicroDOS family, so NORTON and
    /// MKDOS disks are readable too; NORD and the AO-DOS extended format are
    /// left to their own readers.
    /// </summary>
    public class MicrodosFilesystemPlugin : FilesystemPlugin
    {
        public MicrodosFilesystemPlugin() : base("fs.microdos", "microdos", true, false, false)
        {
        }

        public override string DisplayName => "MicroDOS (BK-0010/0011)";

        public override string[] Aliases => new[] { "mdos", "micro-dos", "bk-microdos", "mkdos", "norton" };

        public override bool DetectFilesystem(ImageData Image) =>
            MicrodosReader.IsMicrodos(Image.Raw);

        public override Reader GetFilesystemReader(byte[] Data)
        {
            var Reader = new MicrodosReader(Data);
            return new BaseFsReader(NyaFs.ImageFormat.Types.FsType.Unknown, Reader, Reader.VolumeBytes);
        }
    }
}
