using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Elements.Fs.Reader;
using NyaFs.ImageFormat.Plugins.Base;
using System;

namespace NyaFsAncientFs
{
    /// <summary>QNX4 filesystem plugin for QNX 4.x disk and floppy images.</summary>
    public class Qnx4FilesystemPlugin : FilesystemPlugin
    {
        public override string Description =>
            "QNX4 filesystem plugin (QNX 4.x, 512-byte blocks, extents and .inodes).";

        public Qnx4FilesystemPlugin() : base("fs.qnx4", "qnx4", true, true, false)
        {
        }

        public override string DisplayName => "QNX4 filesystem";
        public override string[] Aliases => new[] { "qnx4fs", "qnx-4", "qnx" };
        public override string[] Extensions => new[] { "qnx4" };

        public override FilesystemOption[] Options => new[]
        {
            new FilesystemOption("blocks", FilesystemOptionType.Integer, "2048",
                "Volume size in 512-byte blocks when FsSize is not set"),
            new FilesystemOption("inode-blocks", FilesystemOptionType.Integer, "16",
                "Minimum size of the /.inodes file in 512-byte blocks"),
            new FilesystemOption("extent-blocks", FilesystemOptionType.Integer, "0",
                "Maximum blocks per file extent (0 = contiguous; >0 exercises IamXblk chains)")
        };

        public override bool DetectFilesystem(ImageData Image) =>
            Qnx4Reader.IsQnx4(Image.Materialize(), Image.SourceName);

        public override Reader GetFilesystemReader(byte[] Data)
        {
            var Reader = new Qnx4Reader(Data);
            return new BaseFsReader(NyaFs.ImageFormat.Types.FsType.Unknown, Reader, Reader.VolumeBytes);
        }

        public override Reader GetFilesystemReader(ImageData Data)
        {
            byte[] Raw = Data.Materialize();
            var Reader = new Qnx4Reader(Raw, Data.SourceName);
            return new BaseFsReader(NyaFs.ImageFormat.Types.FsType.Unknown, Reader, Raw.Length);
        }

        public override NyaFs.ImageFormat.Elements.Fs.Writer.Writer GetFilesystemWriter(
            NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem Fs) => new Qnx4Writer();

        public override bool CheckFilesystem(NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem Fs) =>
            new Qnx4Writer().CheckFilesystem(Fs);
    }
}
