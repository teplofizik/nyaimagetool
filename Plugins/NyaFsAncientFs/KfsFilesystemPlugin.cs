using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Elements.Fs.Reader;
using NyaFs.ImageFormat.Plugins.Base;

namespace NyaFsAncientFs
{
    /// <summary>
    /// Plan 9 kfs (old local disk file system) plugin. Reads and writes fresh
    /// kfs volumes with 512..16384-byte blocks, Tdir/Tfile/Tind1/Tind2 tags,
    /// 88-byte Dentry directories and an on-disk free list.
    /// </summary>
    public class KfsFilesystemPlugin : FilesystemPlugin
    {
        public override string Description =>
            "Plan 9 kfs filesystem plugin (read/write): 'kfs wren device' header, block 1 Superb with free-list chain, block 2 root Dentry, 88-byte Dentry records, Tdir/Tfile/Tind1/Tind2 tags, 512..16384-byte blocks, direct plus single/double indirect streams.";

        public KfsFilesystemPlugin() : base("fs.kfs", "kfs", true, true, false)
        {
        }

        public override string DisplayName => "Plan 9 kfs";

        public override string[] Aliases => new[]
        {
            "kfs", "plan9-kfs", "plan9", "p9-kfs"
        };

        public override string[] Extensions => new[] { "kfs" };

        public override FilesystemOption[] Options => new[]
        {
            new FilesystemOption("bufsize", FilesystemOptionType.Integer, "4096",
                "kfs block size in bytes (512..16384, multiple of 512; the value is written into block 0 and used as RBUFSIZE)"),
            new FilesystemOption("blocks", FilesystemOptionType.Integer, "0",
                "Volume size in blocks (0 = derive from FsSize, else from content plus slack)")
        };

        public override bool DetectFilesystem(ImageData Image) =>
            KfsReader.IsKfs(Image.Materialize());

        public override Reader GetFilesystemReader(byte[] Data)
        {
            var Reader = new KfsReader(Data);
            return new BaseFsReader(NyaFs.ImageFormat.Types.FsType.Unknown,
                Reader, Reader.VolumeBytes);
        }

        public override Reader GetFilesystemReader(ImageData Data)
        {
            var Reader = new KfsReader(Data.Materialize(), Data.SourceName);
            return new BaseFsReader(NyaFs.ImageFormat.Types.FsType.Unknown,
                Reader, Reader.VolumeBytes);
        }

        public override NyaFs.ImageFormat.Elements.Fs.Writer.Writer GetFilesystemWriter(
            NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem Fs) => new KfsWriter();

        public override bool CheckFilesystem(
            NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem Fs) =>
            new KfsWriter().CheckFilesystem(Fs);
    }
}
