using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Elements.Fs.Reader;
using NyaFs.ImageFormat.Plugins.Base;

namespace NyaFsAncientFs
{
    /// <summary>OS-9 RBF (CoCo OS-9 Level 1/2) filesystem plugin.</summary>
    public class Os9RbfFilesystemPlugin : FilesystemPlugin
    {
        public override string Description =>
            "OS-9 RBF (6809, 68k, OS-9000 big/little-endian, CoCo half-sector disks, PC boot sector and MBR partitions).";


        public Os9RbfFilesystemPlugin() : base("fs.os9", "os9", true, true, false)
        {
        }

        public override string DisplayName => "OS-9 RBF";

        public override string[] Aliases => new[] { "rbf", "os9rbf", "os-9", "coco-os9", "os9-68k", "os-9000", "os9k" };

        public override string[] Extensions => new[] { "os9" };

        public override FilesystemOption[] Options => new[]
        {
            new FilesystemOption("tracks", FilesystemOptionType.Enum, "35",
                "Tracks for new images: 35, 40 or 80", new[] { "35", "40", "80" }),
            new FilesystemOption("spt", FilesystemOptionType.Integer, "18",
                "Sectors per track"),
            new FilesystemOption("sector-size", FilesystemOptionType.Enum, "256",
                "Sector size in bytes: 256 or 512", new[] { "256", "512" }),
            new FilesystemOption("name", FilesystemOptionType.String, "NYAFS",
                "Disk name (up to 32 characters)"),
            new FilesystemOption("sas", FilesystemOptionType.Integer, "8",
                "Directory sector allocation size"),
            new FilesystemOption("fmt", FilesystemOptionType.Integer, "2",
                "DD.FMT format byte (2 = 48 tpi, double density, single sided)")
        };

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

        public override NyaFs.ImageFormat.Elements.Fs.Writer.Writer GetFilesystemWriter(
            NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem Fs) => new Os9RbfWriter();
    }
}
