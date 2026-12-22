using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Elements.Fs.Reader;
using NyaFs.ImageFormat.Plugins.Base;

namespace NyaFsEducational
{
    /// <summary>OS/161 SFS filesystem plugin (read/write).</summary>
    public class Sfs161FilesystemPlugin : FilesystemPlugin
    {
        public override string Description => "OS/161 SFS filesystem plugin (read/write).";

        public Sfs161FilesystemPlugin() : base("fs.sfs161", "sfs161", true, true, false)
        {
        }

        public override string DisplayName => "OS/161 Simple FS";

        public override string[] Aliases => new[] { "os161", "os161-sfs", "harvard-sfs" };

        public override FilesystemOption[] Options => new[]
        {
            new FilesystemOption("name", FilesystemOptionType.String, "os161",
                "Volume name (up to 31 characters)")
        };

        public override bool DetectFilesystem(ImageData Image) =>
            Sfs161Reader.IsSfs161(Image.Raw);

        public override NyaFs.ImageFormat.Elements.Fs.Reader.Reader GetFilesystemReader(byte[] Data)
        {
            var Reader = new Sfs161Reader(Data);
            return new BaseFsReader(NyaFs.ImageFormat.Types.FsType.Unknown, Reader, Reader.VolumeBytes);
        }

        public override NyaFs.ImageFormat.Elements.Fs.Writer.Writer GetFilesystemWriter(
            NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem Fs)
        {
            string Name = Fs.GetFilesystemOption("sfs161", "name", "os161");
            return new Sfs161Writer(Sfs161Writer.ImageSize(Fs), Name);
        }

        public override bool CheckFilesystem(NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem Fs)
        {
            string Name = Fs.GetFilesystemOption("sfs161", "name", "os161") ?? "os161";
            if (System.Text.Encoding.UTF8.GetByteCount(Name) > 31)
                return false;

            return new Sfs161Writer(Sfs161Writer.ImageSize(Fs), Name).CheckFilesystem(Fs);
        }
    }
}
