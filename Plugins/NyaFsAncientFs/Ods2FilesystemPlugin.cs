using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Elements.Fs.Reader;
using NyaFs.ImageFormat.Plugins.Base;

namespace NyaFsAncientFs
{
    /// <summary>
    /// OpenVMS Files-11 ODS-2 filesystem plugin. Reads and writes fresh ODS-2
    /// volumes with 512-byte blocks, home block, INDEXF.SYS file headers,
    /// packed directory records and contiguous extent maps.
    /// </summary>
    public class Ods2FilesystemPlugin : FilesystemPlugin
    {
        public override string Description =>
            "OpenVMS Files-11 ODS-2 filesystem plugin (read/write): 512-byte blocks, home/backup home blocks, INDEXF.SYS file headers and index bitmap, storage bitmap file, packed variable-length directory records, format 0-3 retrieval pointers, protection/UIC/timestamps.";


        public Ods2FilesystemPlugin() : base("fs.ods2", "ods2", true, true, false)
        {
        }

        public override string DisplayName => "OpenVMS Files-11 ODS-2";

        public override string[] Aliases => new[]
        {
            "ods2", "files11-ods2", "files-11-ods2", "openvms", "vms", "ods-2"
        };

        public override string[] Extensions => new[] { "ods2" };

        public override FilesystemOption[] Options => new[]
        {
            new FilesystemOption("name", FilesystemOptionType.String, "NYAVMS",
                "Volume label stored in the home block (up to 12 ASCII characters)"),
            new FilesystemOption("blocks", FilesystemOptionType.Integer, "0",
                "Volume size in 512-byte blocks (0 = from FsSize or fit to content)"),
            new FilesystemOption("maxfiles", FilesystemOptionType.Integer, "0",
                "Maximum file headers in INDEXF.SYS (0 = auto, rounded to 64)")
        };

        public override bool DetectFilesystem(ImageData Image) =>
            Ods2Reader.IsOds2(Image.Materialize());

        public override Reader GetFilesystemReader(byte[] Data)
        {
            var Reader = new Ods2Reader(Data);
            return new BaseFsReader(NyaFs.ImageFormat.Types.FsType.Unknown,
                Reader, Reader.VolumeBytes);
        }

        public override Reader GetFilesystemReader(ImageData Data)
        {
            var Reader = new Ods2Reader(Data.Materialize(), Data.SourceName);
            return new BaseFsReader(NyaFs.ImageFormat.Types.FsType.Unknown,
                Reader, Reader.VolumeBytes);
        }

        public override NyaFs.ImageFormat.Elements.Fs.Writer.Writer GetFilesystemWriter(
            NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem Fs) => new Ods2Writer();

        public override bool CheckFilesystem(
            NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem Fs) =>
            new Ods2Writer().CheckFilesystem(Fs);
    }
}
