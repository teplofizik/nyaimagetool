using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Elements.Fs.Reader;
using NyaFs.ImageFormat.Plugins.Base;

namespace NyaFsEducational
{
    /// <summary>ucore Simple FS filesystem plugin (read/write).</summary>
    public class SfsFilesystemPlugin : FilesystemPlugin
    {
        public override string Description => "ucore Simple FS filesystem plugin (read/write).";

        public SfsFilesystemPlugin() : base("fs.sfs", "sfs", true, true, false)
        {
        }

        public override string DisplayName => "ucore Simple FS";

        public override string[] Aliases => new[] { "ucore", "ucore-sfs", "simple-fs" };

        public override FilesystemOption[] Options => new[]
        {
            new FilesystemOption("info", FilesystemOptionType.String, "simple file system",
                "Volume information string (up to 31 characters)")
        };

        public override bool DetectFilesystem(ImageData Image) =>
            SfsReader.IsSfs(Image.Raw);

        public override NyaFs.ImageFormat.Elements.Fs.Reader.Reader GetFilesystemReader(byte[] Data)
        {
            var Reader = new SfsReader(Data);
            return new BaseFsReader(NyaFs.ImageFormat.Types.FsType.Unknown, Reader, Reader.VolumeBytes);
        }

        public override NyaFs.ImageFormat.Elements.Fs.Writer.Writer GetFilesystemWriter(
            NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem Fs)
        {
            string Info = Fs.GetFilesystemOption("sfs", "info", "simple file system");
            return new SfsWriter(SfsWriter.ImageSize(Fs), Info);
        }

        public override bool CheckFilesystem(NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem Fs)
        {
            string Info = Fs.GetFilesystemOption("sfs", "info", "simple file system") ??
                "simple file system";
            if (System.Text.Encoding.UTF8.GetByteCount(Info) > 31)
                return false;

            return new SfsWriter(SfsWriter.ImageSize(Fs), Info).CheckFilesystem(Fs);
        }
    }
}
