using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Elements.Fs.Reader;
using NyaFs.ImageFormat.Plugins.Base;

namespace NyaFsAncientFs
{
    /// <summary>OpenVMS Files-11 ODS-5 (VMS Extended File Specifications) plugin (read/write).</summary>
    public class Ods5FilesystemPlugin : FilesystemPlugin
    {
        public override string Description =>
            "OpenVMS Files-11 ODS-5 / VMS Extended File Specifications filesystem plugin (read/write): 512-byte blocks, ODS-5 home and level-5 file headers with FI5 ident records, ISO Latin-1 and UCS-2 names up to 236 bytes, case preservation, deep directories, hardlinks, symbolic links, storage/index bitmaps and contiguous format-3 extents.";

        public Ods5FilesystemPlugin() : base("fs.ods5", "ods5", true, true, false)
        {
        }

        public override string DisplayName => "OpenVMS ODS-5 (VMS EFS)";
        public override string[] Aliases => new[]
        {
            "ods5", "ods-5", "files-11-ods5", "vms-ods5", "openvms-ods5",
            "vms-efs", "openvms-efs", "efs-vms"
        };
        public override string[] Extensions => new[] { "ods5" };

        public override FilesystemOption[] Options => new[]
        {
            new FilesystemOption("name", FilesystemOptionType.String, "NYAODS5",
                "Volume label (ASCII, up to 12 characters)"),
            new FilesystemOption("blocks", FilesystemOptionType.Integer, "0",
                "Volume size in 512-byte blocks; 0 = from FsSize or automatic"),
            new FilesystemOption("maxfiles", FilesystemOptionType.Integer, "0",
                "Maximum file number/header capacity; 0 = automatic")
        };

        public override bool DetectFilesystem(ImageData Image) =>
            Ods5Reader.IsOds5(Image.Materialize());

        public override Reader GetFilesystemReader(byte[] Data)
        {
            var Reader = new Ods5Reader(Data);
            return new BaseFsReader(NyaFs.ImageFormat.Types.FsType.Unknown, Reader, Reader.VolumeBytes);
        }

        public override Reader GetFilesystemReader(ImageData Data)
        {
            var Reader = new Ods5Reader(Data.Materialize());
            return new BaseFsReader(NyaFs.ImageFormat.Types.FsType.Unknown, Reader, Reader.VolumeBytes);
        }

        public override NyaFs.ImageFormat.Elements.Fs.Writer.Writer GetFilesystemWriter(
            NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem Fs) => new Ods5Writer();

        public override bool CheckFilesystem(
            NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem Fs) =>
            new Ods5Writer().CheckFilesystem(Fs);
    }
}
