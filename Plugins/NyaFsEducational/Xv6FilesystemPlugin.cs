using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Elements.Fs.Reader;
using NyaFs.ImageFormat.Plugins.Base;
using System;

namespace NyaFsEducational
{
    /// <summary>xv6 (MIT) filesystem plugin (read/write); 512 and 1024-byte blocks.</summary>
    public class Xv6FilesystemPlugin : FilesystemPlugin
    {
        public override string Description => "xv6 (MIT) filesystem plugin (read/write); 512 and 1024-byte blocks.";

        public Xv6FilesystemPlugin() : base("fs.xv6", "xv6", true, true, false)
        {
        }

        public override string DisplayName => "xv6 filesystem";

        public override string[] Aliases => new[] { "xv6-riscv", "xv6-public" };

        public override FilesystemOption[] Options => new[]
        {
            new FilesystemOption("bsize", FilesystemOptionType.Enum, "1024",
                "xv6 block size", new[] { "512", "1024" }),
            new FilesystemOption("inodes", FilesystemOptionType.Integer, "200",
                "Number of inodes (mkfs default 200)"),
            new FilesystemOption("log", FilesystemOptionType.Integer, "31",
                "Number of log blocks (30 data blocks plus the header)")
        };

        public override bool DetectFilesystem(ImageData Image) =>
            Xv6FsReader.IsXv6(Image.Raw);

        public override NyaFs.ImageFormat.Elements.Fs.Reader.Reader GetFilesystemReader(byte[] Data)
        {
            var Reader = new Xv6FsReader(Data);
            return new BaseFsReader(NyaFs.ImageFormat.Types.FsType.Unknown, Reader, Reader.VolumeBytes);
        }

        public override NyaFs.ImageFormat.Elements.Fs.Writer.Writer GetFilesystemWriter(
            NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem Fs)
        {
            int BlockSize = (int)Number(Fs, "bsize", 1024);
            int Inodes = (int)Number(Fs, "inodes", 200);
            int Log = (int)Number(Fs, "log", 31);

            return new Xv6FsWriter(Xv6FsWriter.ImageSize(Fs, BlockSize), BlockSize, Inodes, Log);
        }

        public override bool CheckFilesystem(NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem Fs)
        {
            int BlockSize = (int)Number(Fs, "bsize", 1024);
            int Inodes = (int)Number(Fs, "inodes", 200);
            int Log = (int)Number(Fs, "log", 31);

            if ((BlockSize != 512) && (BlockSize != 1024))
                return false;
            if ((Inodes < 2) || (Log < 1))
                return false;

            return new Xv6FsWriter(Xv6FsWriter.ImageSize(Fs, BlockSize),
                BlockSize, Inodes, Log).CheckFilesystem(Fs);
        }

        private static long Number(NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem Fs,
            string Name, long Default)
        {
            string Value = Fs.GetFilesystemOption("xv6", Name, null);
            long Parsed;
            if (!String.IsNullOrEmpty(Value) && Int64.TryParse(Value, out Parsed) &&
                (Parsed >= 0))
                return Parsed;

            return Default;
        }
    }
}
