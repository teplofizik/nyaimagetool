using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Elements.Fs.Reader;
using NyaFs.ImageFormat.Plugins.Base;

namespace NyaFsAncientFs
{
    /// <summary>Read-only OS-9 RBF filesystem plugin (CoCo OS-9 Level 1/2).</summary>
    public class Os9RbfFilesystemPlugin : FilesystemPlugin
    {
        public Os9RbfFilesystemPlugin() : base("fs.os9", "os9", true, false, false)
        {
        }

        public override string DisplayName => "OS-9 RBF";

        public override string[] Aliases => new[] { "rbf", "os9rbf", "os-9", "coco-os9" };

        public override string[] Extensions => new[] { "os9" };

        public override bool DetectFilesystem(ImageData Image) =>
            Os9RbfReader.IsOs9Rbf(Image.Materialize(), Image.SourceName);

        public override NyaFs.ImageFormat.Elements.Fs.Reader.Reader GetFilesystemReader(byte[] Data)
        {
            var Reader = new Os9RbfReader(Data);
            return new BaseFsReader(NyaFs.ImageFormat.Types.FsType.Unknown, Reader, Reader.VolumeBytes);
        }

        public override NyaFs.ImageFormat.Elements.Fs.Reader.Reader GetFilesystemReader(ImageData Data)
        {
            var Reader = new Os9RbfReader(Data.Materialize(), Data.SourceName);
            return new BaseFsReader(NyaFs.ImageFormat.Types.FsType.Unknown, Reader, Data.Length);
        }
    }
}
