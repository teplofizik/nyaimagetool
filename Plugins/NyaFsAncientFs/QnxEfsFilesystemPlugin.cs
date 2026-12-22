using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Elements.Fs.Reader;
using NyaFs.ImageFormat.Plugins.Base;
using System;

namespace NyaFsAncientFs
{
    /// <summary>QNX EFS (F3S / Flash 3) filesystem plugin for raw NOR flash images and partitions.</summary>
    public class QnxEfsFilesystemPlugin : FilesystemPlugin
    {
        public override string Description =>
            "QNX EFS (F3S / Flash 3) filesystem plugin (raw NOR flash, little/big-endian, multi-partition).";

        public QnxEfsFilesystemPlugin() : base("fs.qnxefs", "qnxefs", true, true, false)
        {
        }

        public override string DisplayName => "QNX EFS (F3S)";
        public override string[] Aliases => new[] { "qnx-efs", "qnxefs", "f3s", "qnx-flash-efs" };
        public override string[] Extensions => new[] { "efs" };

        public override FilesystemOption[] Options => new[]
        {
            new FilesystemOption("unit-bytes", FilesystemOptionType.Integer, "4096",
                "EFS erase unit size in bytes (power of two, 512..16777216)"),
            new FilesystemOption("units", FilesystemOptionType.Integer, "16",
                "Total unit count when FsSize is not set"),
            new FilesystemOption("spare", FilesystemOptionType.Integer, "1",
                "Number of spare units (must be less than units)"),
            new FilesystemOption("align", FilesystemOptionType.Integer, "2",
                "Text offset alignment as a power of two (2 = 4-byte alignment)"),
            new FilesystemOption("endian", FilesystemOptionType.Enum, "little",
                "On-disk byte order: little or big",
                new[] { "little", "big" })
        };

        public override bool DetectFilesystem(ImageData Image) =>
            QnxEfsReader.IsQnxEfs(Image.Materialize(), Image.SourceName);

        public override Reader GetFilesystemReader(byte[] Data)
        {
            var Reader = new QnxEfsReader(Data);
            return new BaseFsReader(NyaFs.ImageFormat.Types.FsType.Unknown, Reader, Reader.VolumeBytes);
        }

        public override Reader GetFilesystemReader(ImageData Data)
        {
            byte[] Raw = Data.Materialize();
            var Reader = new QnxEfsReader(Raw, Data.SourceName);
            return new BaseFsReader(NyaFs.ImageFormat.Types.FsType.Unknown, Reader, Reader.VolumeBytes);
        }

        public override NyaFs.ImageFormat.Elements.Fs.Writer.Writer GetFilesystemWriter(
            NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem Fs) => new QnxEfsWriter();

        public override bool CheckFilesystem(NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem Fs) =>
            new QnxEfsWriter().CheckFilesystem(Fs);
    }
}
