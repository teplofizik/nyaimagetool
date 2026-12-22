using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Elements.Fs.Reader;
using NyaFs.ImageFormat.Plugins.Base;

namespace NyaFsAncientFs
{
    /// <summary>
    /// RSX-11M Files-11 ODS-1 filesystem plugin. Reads and writes fresh
    /// ODS-1 volumes with 512-byte blocks, home block, index bitmap,
    /// RADIX-50 directories and 4-byte retrieval pointers.
    /// </summary>
    public class Ods1FilesystemPlugin : FilesystemPlugin
    {
        public override string Description =>
            "RSX-11M Files-11 ODS-1 filesystem plugin (read/write): 512-byte blocks, home block at LBN 1, index bitmap and direct file headers, UFAT sizes, RADIX-50 names and directories, 1+3 retrieval pointers, storage bitmap file.";


        public Ods1FilesystemPlugin() : base("fs.ods1", "ods1", true, true, false)
        {
        }

        public override string DisplayName => "RSX-11M Files-11 ODS-1";

        public override string[] Aliases => new[]
        {
            "ods1", "files11-ods1", "files-11-ods1", "rsx-11m", "rsx11m",
            "rsx11", "ods-1"
        };

        public override string[] Extensions => new[] { "ods1" };

        public override FilesystemOption[] Options => new[]
        {
            new FilesystemOption("name", FilesystemOptionType.String, "NYAVMS",
                "Volume label stored in the home block (1-12 printable ASCII characters)"),
            new FilesystemOption("blocks", FilesystemOptionType.Integer, "0",
                "Volume size in 512-byte blocks (0 = from FsSize or fit to content)"),
            new FilesystemOption("maxfiles", FilesystemOptionType.Integer, "0",
                "Maximum file headers (0 = auto rounded to 16, minimum 32)")
        };

        public override bool DetectFilesystem(ImageData Image) =>
            Ods1Reader.IsOds1(Image.Materialize());

        public override Reader GetFilesystemReader(byte[] Data)
        {
            var Reader = new Ods1Reader(Data);
            return new BaseFsReader(NyaFs.ImageFormat.Types.FsType.Unknown,
                Reader, Reader.VolumeBytes);
        }

        public override Reader GetFilesystemReader(ImageData Data)
        {
            var Reader = new Ods1Reader(Data.Materialize(), Data.SourceName);
            return new BaseFsReader(NyaFs.ImageFormat.Types.FsType.Unknown,
                Reader, Reader.VolumeBytes);
        }

        public override NyaFs.ImageFormat.Elements.Fs.Writer.Writer GetFilesystemWriter(
            NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem Fs) => new Ods1Writer();

        public override bool CheckFilesystem(
            NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem Fs) =>
            new Ods1Writer().CheckFilesystem(Fs);
    }
}
