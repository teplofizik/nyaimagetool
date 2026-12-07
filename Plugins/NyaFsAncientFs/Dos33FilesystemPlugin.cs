using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Elements.Fs.Reader;
using NyaFs.ImageFormat.Plugins.Base;

namespace NyaFsAncientFs
{
    /// <summary>Read-only Apple DOS 3.3 (.dsk/.do, and ProDOS-ordered .po) filesystem plugin.</summary>
    public class Dos33FilesystemPlugin : FilesystemPlugin
    {
        public Dos33FilesystemPlugin() : base("fs.dos33", "dos33", true, false, false)
        {
        }

        public override string DisplayName => "Apple DOS 3.3";

        public override string[] Aliases => new[] { "dos-3.3", "a2dos", "apple2-dos", "dos33" };

        public override string[] Extensions => new[] { "dsk", "do", "po" };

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
    }
}
