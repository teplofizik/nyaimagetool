using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Elements.Fs.Reader;
using NyaFs.ImageFormat.Plugins.Base;

namespace NyaFsAncientFs
{
    /// <summary>
    /// Xbox FATX filesystem plugin. Reads and writes FATX volumes with a
    /// 4 KiB superblock, FAT16/FAT32 tables, 64-byte directory entries and
    /// UTF-8 file names.
    /// </summary>
    public class FatxFilesystemPlugin : FilesystemPlugin
    {
        public override string Description =>
            "Xbox FATX filesystem plugin (read/write): 4 KiB FATX superblock, FAT16/FAT32 table, contiguous cluster chains, 64-byte directory entries with 42-byte UTF-8 names, read-only attribute and FATX timestamps (epoch 2000, 2-second resolution).";


        public FatxFilesystemPlugin() : base("fs.fatx", "fatx", true, true, false)
        {
        }

        public override string DisplayName => "Xbox FATX";

        public override string[] Aliases => new[]
        {
            "fatx", "xbox-fatx", "xbox", "fatx-xbox"
        };

        public override string[] Extensions => new[] { "fatx" };

        public override FilesystemOption[] Options => new[]
        {
            new FilesystemOption("sector", FilesystemOptionType.Integer, "512",
                "Logical sector size: 512 or 4096 bytes"),
            new FilesystemOption("cluster", FilesystemOptionType.Integer, "4096",
                "Cluster size in bytes (sector * sectors-per-cluster, 1..1024 sectors)"),
            new FilesystemOption("sectors", FilesystemOptionType.Integer, "0",
                "Volume size in sectors (0 = from FsSize or fit to content)")
        };

        public override bool DetectFilesystem(ImageData Image) =>
            FatxReader.IsFatx(Image.Materialize());

        public override Reader GetFilesystemReader(byte[] Data)
        {
            var Reader = new FatxReader(Data);
            return new BaseFsReader(NyaFs.ImageFormat.Types.FsType.Unknown,
                Reader, Reader.VolumeBytes);
        }

        public override Reader GetFilesystemReader(ImageData Data)
        {
            var Reader = new FatxReader(Data.Materialize(), Data.SourceName);
            return new BaseFsReader(NyaFs.ImageFormat.Types.FsType.Unknown,
                Reader, Reader.VolumeBytes);
        }

        public override NyaFs.ImageFormat.Elements.Fs.Writer.Writer GetFilesystemWriter(
            NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem Fs) => new FatxWriter();

        public override bool CheckFilesystem(
            NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem Fs) =>
            new FatxWriter().CheckFilesystem(Fs);
    }
}
