using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Elements.Fs.Reader;
using NyaFs.ImageFormat.Plugins.Base;

namespace NyaFsAncientFs
{
    /// <summary>DragonFly BSD HAMMER2 filesystem plugin (read/write).</summary>
    public class Hammer2FilesystemPlugin : FilesystemPlugin
    {
        public override string Description =>
            "DragonFly BSD HAMMER2 filesystem plugin (read/write): 64 KiB topology blocks, four 2 GiB volume zones with CRC32C-checked volume headers, super-root with PFS roots, XXHASH64-checked blockrefs and inodes, 1 KiB inodes, embedded direct data, compressed/uncompressed data extents (LZ4/zlib), indirect block trees, inline and long directory entries, symlinks, devices, FIFOs, sockets and hardlinks.";

        public Hammer2FilesystemPlugin() : base("fs.hammer2", "hammer2", true, true, false)
        {
        }

        public override string DisplayName => "DragonFly HAMMER2";
        public override string[] Aliases => new[]
        {
            "hammer2", "h2", "dragonfly-hammer2", "dfly-hammer2", "dfly-h2"
        };
        public override string[] Extensions => new[] { "hammer2" };

        public override FilesystemOption[] Options => new[]
        {
            new FilesystemOption("label", FilesystemOptionType.String, "DATA",
                "PFS label (UTF-8, up to 255 bytes)"),
            new FilesystemOption("size", FilesystemOptionType.Size, "0",
                "Volume size in bytes (at least 8 GiB, multiple of 8 MiB); 0 = FsSize or 8 GiB")
        };

        public override bool DetectFilesystem(ImageData Image) => Hammer2Reader.IsHammer2(Image);

        public override Reader GetFilesystemReader(byte[] Data)
        {
            var Reader = new Hammer2Reader(Data);
            return new BaseFsReader(NyaFs.ImageFormat.Types.FsType.Unknown, Reader, Reader.VolumeBytes);
        }

        public override Reader GetFilesystemReader(ImageData Data)
        {
            var Reader = new Hammer2Reader(Data);
            return new BaseFsReader(NyaFs.ImageFormat.Types.FsType.Unknown, Reader, Reader.VolumeBytes);
        }

        public override NyaFs.ImageFormat.Elements.Fs.Writer.Writer GetFilesystemWriter(
            NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem Fs) => new Hammer2Writer();

        public override bool CheckFilesystem(
            NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem Fs) =>
            new Hammer2Writer().CheckFilesystem(Fs);
    }
}
