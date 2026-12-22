using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Elements.Fs.Reader;
using NyaFs.ImageFormat.Plugins.Base;

namespace NyaFsAncientFs
{
    /// <summary>
    /// Plan 9 Fossil filesystem plugin. Reads and writes fresh Fossil volumes:
    /// header at 128 KiB, superblock, 14-byte block labels, local BtData/BtDir
    /// blocks, 40-byte entries, MetaBlock directories and version-9 DirEntry
    /// records.
    /// </summary>
    public class FossilFilesystemPlugin : FilesystemPlugin
    {
        public override string Description =>
            "Plan 9 Fossil filesystem plugin (read/write): header at 128 KiB, superblock, 14-byte block labels, local Venti-style entries and pointer trees, MetaBlock directories with DirEntry records, root wrapper streams.";

        public FossilFilesystemPlugin() : base("fs.fossil", "fossil", true, true, false)
        {
        }

        public override string DisplayName => "Plan 9 Fossil";

        public override string[] Aliases => new[]
        {
            "fossil", "plan9-fossil", "p9-fossil", "plan9", "venti-fossil"
        };

        public override string[] Extensions => new[] { "fossil" };

        public override FilesystemOption[] Options => new[]
        {
            new FilesystemOption("blocksize", FilesystemOptionType.Integer, "8192",
                "Fossil block size in bytes (512..57344, multiple of 512; default 8192)"),
            new FilesystemOption("blocks", FilesystemOptionType.Integer, "0",
                "Total volume blocks (0 = derive from FsSize, else grow from the content)"),
            new FilesystemOption("label", FilesystemOptionType.String, "vfs",
                "Superblock label (up to 127 UTF-8 bytes)")
        };

        public override bool DetectFilesystem(ImageData Image) =>
            FossilReader.IsFossil(Image.Materialize());

        public override Reader GetFilesystemReader(byte[] Data)
        {
            var Reader = new FossilReader(Data);
            return new BaseFsReader(NyaFs.ImageFormat.Types.FsType.Unknown,
                Reader, Reader.VolumeBytes);
        }

        public override Reader GetFilesystemReader(ImageData Data)
        {
            var Reader = new FossilReader(Data.Materialize(), Data.SourceName);
            return new BaseFsReader(NyaFs.ImageFormat.Types.FsType.Unknown,
                Reader, Reader.VolumeBytes);
        }

        public override NyaFs.ImageFormat.Elements.Fs.Writer.Writer GetFilesystemWriter(
            NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem Fs) => new FossilWriter();

        public override bool CheckFilesystem(
            NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem Fs) =>
            new FossilWriter().CheckFilesystem(Fs);
    }
}
