using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Elements.Fs.Reader;
using NyaFs.ImageFormat.Plugins.Base;

namespace NyaFsAncientFs
{
    /// <summary>Apple DOS 3.3 filesystem plugin (.dsk/.do).</summary>
    public class Dos33FilesystemPlugin : FilesystemPlugin
    {
        public override string Description => "Apple DOS 3.3 filesystem plugin (.dsk/.do).";

        public Dos33FilesystemPlugin() : base("fs.dos33", "dos33", true, true, false)
        {
        }

        public override string DisplayName => "Apple DOS 3.3";

        public override string[] Aliases => new[] { "dos-3.3", "a2dos", "apple2-dos", "dos33" };

        public override string[] Extensions => new[] { "dsk", "do", "po" };

        public override FilesystemOption[] Options => new[]
        {
            new FilesystemOption("volume", FilesystemOptionType.Integer, "254",
                "DOS volume number (1-254)"),
            new FilesystemOption("type", FilesystemOptionType.Enum, "B",
                "DOS file type for written files", new[] { "T", "I", "A", "B", "S", "R" }),
            new FilesystemOption("tracks", FilesystemOptionType.Enum, "35",
                "Image size: 35 or 40 tracks", new[] { "35", "40" })
        };

        public override bool DetectFilesystem(ImageData Image) =>
            Dos33Reader.IsDos33(Image.Materialize(), Image.SourceName);

        public override NyaFs.ImageFormat.Elements.Fs.Reader.Reader GetFilesystemReader(byte[] Data)
        {
            var Reader = new Dos33Reader(Data);
            return new BaseFsReader(NyaFs.ImageFormat.Types.FsType.Unknown, Reader, Reader.VolumeBytes);
        }

        public override NyaFs.ImageFormat.Elements.Fs.Reader.Reader GetFilesystemReader(ImageData Data)
        {
            var Reader = new Dos33Reader(Data.Materialize(), Data.SourceName);
            return new BaseFsReader(NyaFs.ImageFormat.Types.FsType.Unknown, Reader, Data.Length);
        }

        public override NyaFs.ImageFormat.Elements.Fs.Writer.Writer GetFilesystemWriter(
            NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem Fs) => new Dos33Writer();
    }
}
