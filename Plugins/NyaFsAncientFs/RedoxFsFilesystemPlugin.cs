using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Elements.Fs.Reader;
using NyaFs.ImageFormat.Plugins.Base;

namespace NyaFsAncientFs
{
    /// <summary>Redox OS RedoxFS version 8 filesystem plugin (read/write).</summary>
    public class RedoxFsFilesystemPlugin : FilesystemPlugin
    {
        public override string Description =>
            "Redox OS RedoxFS (version 8) filesystem plugin (read/write): 4096-byte blocks, header ring, four-level object tree, SeaHash block checksums, H-tree directories, inline and 128 KiB record file storage, LZ4-compressed record reading, Unix metadata, hardlinks, and clean allocation-log writing.";


        public RedoxFsFilesystemPlugin() : base("fs.redoxfs", "redoxfs", true, true, false)
        {
        }

        public override string DisplayName => "Redox OS RedoxFS";
        public override string[] Aliases => new[]
        {
            "redoxfs", "redox", "redox-os", "redoxos", "rfs"
        };
        public override string[] Extensions => new[] { "redoxfs", "rfs" };

        public override FilesystemOption[] Options => new[]
        {
            new FilesystemOption("blocks", FilesystemOptionType.Integer, "0",
                "Volume size in 4096-byte blocks when FsSize is not set (0 = auto, at least 4 MiB)"),
            new FilesystemOption("uuid", FilesystemOptionType.String, "",
                "Volume UUID as 32 hex digits (with optional hyphens); empty = random")
        };

        public override bool DetectFilesystem(ImageData Image) =>
            RedoxFsReader.IsRedoxFs(Image.Materialize());

        public override Reader GetFilesystemReader(byte[] Data)
        {
            var Reader = new RedoxFsReader(Data);
            return new BaseFsReader(NyaFs.ImageFormat.Types.FsType.Unknown, Reader, Reader.VolumeBytes);
        }

        public override Reader GetFilesystemReader(ImageData Data)
        {
            var Reader = new RedoxFsReader(Data.Materialize());
            return new BaseFsReader(NyaFs.ImageFormat.Types.FsType.Unknown, Reader, Reader.VolumeBytes);
        }

        public override NyaFs.ImageFormat.Elements.Fs.Writer.Writer GetFilesystemWriter(
            NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem Fs) => new RedoxFsWriter();

        public override bool CheckFilesystem(
            NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem Fs) =>
            new RedoxFsWriter().CheckFilesystem(Fs);
    }
}
