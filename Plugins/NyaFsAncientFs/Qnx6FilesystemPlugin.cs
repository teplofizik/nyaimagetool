using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Elements.Fs.Reader;
using NyaFs.ImageFormat.Plugins.Base;
using System;

namespace NyaFsAncientFs
{
    /// <summary>QNX6 (Power-Safe / qnx6fs) filesystem plugin for QNX Neutrino images.</summary>
    public class Qnx6FilesystemPlugin : FilesystemPlugin
    {
        public override string Description =>
            "QNX6 (Power-Safe / qnx6fs) filesystem plugin (QNX Neutrino, standard and MMI images).";

        public Qnx6FilesystemPlugin() : base("fs.qnx6", "qnx6", true, true, false)
        {
        }

        public override string DisplayName => "QNX6 (Power-Safe)";
        public override string[] Aliases => new[] { "qnx6fs", "qnx-6", "power-safe", "qnx-neutrino" };
        public override string[] Extensions => new[] { "qnx6" };

        public override FilesystemOption[] Options => new[]
        {
            new FilesystemOption("blocksize", FilesystemOptionType.Enum, "1024",
                "Filesystem block size: 512, 1024, 2048 or 4096 bytes",
                new[] { "512", "1024", "2048", "4096" }),
            new FilesystemOption("blocks", FilesystemOptionType.Integer, "1024",
                "Data block count when FsSize is not set (image size = 16 KiB header + blocks * blocksize)"),
            new FilesystemOption("inodes", FilesystemOptionType.Integer, "64",
                "Minimum inode table entry count (grows automatically when needed)"),
            new FilesystemOption("endian", FilesystemOptionType.Enum, "little",
                "On-disk byte order: little or big",
                new[] { "little", "big" })
        };

        public override bool DetectFilesystem(ImageData Image) =>
            Qnx6Reader.IsQnx6(Image.Materialize(), Image.SourceName);

        public override Reader GetFilesystemReader(byte[] Data)
        {
            var Reader = new Qnx6Reader(Data);
            return new BaseFsReader(NyaFs.ImageFormat.Types.FsType.Unknown, Reader, Reader.VolumeBytes);
        }

        public override Reader GetFilesystemReader(ImageData Data)
        {
            byte[] Raw = Data.Materialize();
            var Reader = new Qnx6Reader(Raw, Data.SourceName);
            return new BaseFsReader(NyaFs.ImageFormat.Types.FsType.Unknown, Reader, Raw.Length);
        }

        public override NyaFs.ImageFormat.Elements.Fs.Writer.Writer GetFilesystemWriter(
            NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem Fs) => new Qnx6Writer();

        public override bool CheckFilesystem(NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem Fs) =>
            new Qnx6Writer().CheckFilesystem(Fs);
    }
}
