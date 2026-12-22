using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Elements.Fs.Reader;
using NyaFs.ImageFormat.Plugins.Base;

namespace NyaFsAncientFs
{
    /// <summary>
    /// AtheOS / Syllable AFS filesystem plugin. Reads and writes fresh AFS
    /// volumes (journaled filesystem, B+tree directories, 1024-byte blocks).
    /// </summary>
    public class AfsFilesystemPlugin : FilesystemPlugin
    {
        public override string Description =>
            "AtheOS / Syllable AFS filesystem plugin (read/write): 1024-byte blocks, superblock magic AFS1 at byte 1024, allocation bitmaps, journal replay, B+tree directories, direct/indirect/double-indirect streams, SmallData/attribute-directory xattrs, symlinks and FIFO.";

        public AfsFilesystemPlugin() : base("fs.afs", "afs", true, true, false)
        {
        }

        public override string DisplayName => "AtheOS / Syllable AFS";

        public override string[] Aliases => new[]
        {
            "afs", "atheos-afs", "syllable-afs", "atheos", "syllable"
        };

        public override string[] Extensions => new[] { "afs" };

        public override FilesystemOption[] Options => new[]
        {
            new FilesystemOption("name", FilesystemOptionType.String, "NYAAFS",
                "Volume label stored in the superblock (up to 31 UTF-8 bytes)"),
            new FilesystemOption("blocks", FilesystemOptionType.Integer, "4096",
                "Volume size in 1024-byte blocks when FsSize is not set (minimum 3000, grows automatically)")
        };

        public override bool DetectFilesystem(ImageData Image) =>
            AfsReader.IsAfs(Image.Materialize());

        public override Reader GetFilesystemReader(byte[] Data)
        {
            var Reader = new AfsReader(Data);
            return new BaseFsReader(NyaFs.ImageFormat.Types.FsType.Unknown,
                Reader, Reader.VolumeBytes);
        }

        public override Reader GetFilesystemReader(ImageData Data)
        {
            var Reader = new AfsReader(Data.Materialize(), Data.SourceName);
            return new BaseFsReader(NyaFs.ImageFormat.Types.FsType.Unknown,
                Reader, Reader.VolumeBytes);
        }

        public override NyaFs.ImageFormat.Elements.Fs.Writer.Writer GetFilesystemWriter(
            NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem Fs) => new AfsWriter();

        public override bool CheckFilesystem(
            NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem Fs) =>
            new AfsWriter().CheckFilesystem(Fs);
    }
}
