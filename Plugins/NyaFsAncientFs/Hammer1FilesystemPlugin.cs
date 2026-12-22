using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Elements.Fs.Reader;
using NyaFs.ImageFormat.Plugins.Base;

namespace NyaFsAncientFs
{
    /// <summary>DragonFly BSD HAMMER (HAMMER1) filesystem plugin (read/write).</summary>
    public class Hammer1FilesystemPlugin : FilesystemPlugin
    {
        public override string Description =>
            "DragonFly BSD HAMMER (HAMMER1) filesystem plugin (read/write): 16 KiB buffers and 8 MiB big-blocks, volume header with block maps and UNDO FIFO, B+tree with 4 KiB nodes and 64-byte leaf/internal elements, localized inodes/directory entries/data records, CRC32C (version 7) or CRC32, timestamps, symlinks (inline 24-byte and FIX records), devices, FIFOs, sockets and hardlinks.";

        public Hammer1FilesystemPlugin() : base("fs.hammer1", "hammer1", true, true, false)
        {
        }

        public override string DisplayName => "DragonFly BSD HAMMER (HAMMER1)";
        public override string[] Aliases => new[]
        {
            "hammer1", "hammer", "dragonfly-hammer", "dfly-hammer", "h1", "dragonfly-hammer1"
        };
        public override string[] Extensions => new[] { "hammer1" };

        public override FilesystemOption[] Options => new[]
        {
            new FilesystemOption("label", FilesystemOptionType.String, "HAMMER",
                "Volume/PFS label (UTF-8, up to 63 bytes)"),
            new FilesystemOption("size", FilesystemOptionType.Size, "0",
                "Volume size (64..512 MiB); 0 = FsSize or 64 MiB"),
            new FilesystemOption("undo", FilesystemOptionType.Size, "0",
                "UNDO FIFO size in 8 MiB units (8..1024 MiB); 0 = 8 MiB")
        };

        public override bool DetectFilesystem(ImageData Image) => Hammer1Reader.IsHammer1(Image);

        public override Reader GetFilesystemReader(byte[] Data)
        {
            var Reader = new Hammer1Reader(Data);
            return new BaseFsReader(NyaFs.ImageFormat.Types.FsType.Unknown, Reader, Reader.VolumeBytes);
        }

        public override Reader GetFilesystemReader(ImageData Data)
        {
            var Reader = new Hammer1Reader(Data);
            return new BaseFsReader(NyaFs.ImageFormat.Types.FsType.Unknown, Reader, Reader.VolumeBytes);
        }

        public override NyaFs.ImageFormat.Elements.Fs.Writer.Writer GetFilesystemWriter(
            NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem Fs) => new Hammer1Writer();

        public override bool CheckFilesystem(
            NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem Fs) =>
            new Hammer1Writer().CheckFilesystem(Fs);
    }
}
