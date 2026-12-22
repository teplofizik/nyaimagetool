using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Elements.Fs.Reader;
using NyaFs.ImageFormat.Plugins.Base;

namespace NyaFsAncientFs
{
    /// <summary>Tandy Color Computer Disk BASIC (.dsk) plugin.</summary>
    public class CocoDosFilesystemPlugin : FilesystemPlugin
    {
        public override string Description => "Tandy Color Computer Disk BASIC (.dsk) plugin.";

        public CocoDosFilesystemPlugin() : base("fs.cocodos", "cocodos", true, true, false)
        {
        }

        public override string DisplayName => "Tandy CoCo Disk BASIC";

        public override string[] Aliases => new[] { "coco", "decb", "rsdos" };

        public override string[] Extensions => new[] { "dsk" };

        public override FilesystemOption[] Options => new[]
        {
            new FilesystemOption("tracks", FilesystemOptionType.Enum, "35",
                "Image geometry for new images: 35 or 40 tracks", new[] { "35", "40" })
        };

        public override bool DetectFilesystem(ImageData Image) =>
            CocoDosReader.TryDetect(Image.Materialize(), Image.SourceName);

        public override NyaFs.ImageFormat.Elements.Fs.Reader.Reader GetFilesystemReader(byte[] Data)
        {
            var Reader = new CocoDosReader(Data);
            return new BaseFsReader(NyaFs.ImageFormat.Types.FsType.Unknown, Reader, Reader.VolumeBytes);
        }

        public override NyaFs.ImageFormat.Elements.Fs.Reader.Reader GetFilesystemReader(ImageData Data)
        {
            var Reader = new CocoDosReader(Data.Materialize());
            return new BaseFsReader(NyaFs.ImageFormat.Types.FsType.Unknown, Reader, Data.Length);
        }

        public override NyaFs.ImageFormat.Elements.Fs.Writer.Writer GetFilesystemWriter(
            NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem Fs) => new CocoDosWriter();
    }
}
