using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Elements.Fs.Reader;
using NyaFs.ImageFormat.Plugins.Base;
using System;

namespace NyaFsAncientFs
{
    /// <summary>QNX ETFS (Embedded Transaction File System) plugin for raw flash images.</summary>
    public class QnxEtfsFilesystemPlugin : FilesystemPlugin
    {
        public override string Description =>
            "QNX ETFS (Embedded Transaction File System) flash filesystem plugin (transaction replay, .filetable).";

        public QnxEtfsFilesystemPlugin() : base("fs.qnxetfs", "qnxetfs", true, true, false)
        {
        }

        public override string DisplayName => "QNX ETFS";
        public override string[] Aliases => new[] { "qnx-etfs", "qnxetfs", "etfs" };
        public override string[] Extensions => new[] { "etfs" };

        public override FilesystemOption[] Options => new[]
        {
            new FilesystemOption("page-size", FilesystemOptionType.Enum, "1024",
                "Flash data page size in bytes (transaction record adds 16 bytes)",
                new[] { "512", "1024", "2048", "4096", "8192", "16384" }),
            new FilesystemOption("pages", FilesystemOptionType.Integer, "256",
                "Total page count when FsSize is not set")
        };

        public override bool DetectFilesystem(ImageData Image) =>
            QnxEtfsReader.IsQnxEtfs(Image.Materialize(), Image.SourceName);

        public override Reader GetFilesystemReader(byte[] Data)
        {
            var Reader = new QnxEtfsReader(Data);
            return new BaseFsReader(NyaFs.ImageFormat.Types.FsType.Unknown, Reader, Reader.VolumeBytes);
        }

        public override Reader GetFilesystemReader(ImageData Data)
        {
            byte[] Raw = Data.Materialize();
            var Reader = new QnxEtfsReader(Raw, Data.SourceName);
            return new BaseFsReader(NyaFs.ImageFormat.Types.FsType.Unknown, Reader, Raw.Length);
        }

        public override NyaFs.ImageFormat.Elements.Fs.Writer.Writer GetFilesystemWriter(
            NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem Fs) => new QnxEtfsWriter();

        public override bool CheckFilesystem(NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem Fs) =>
            new QnxEtfsWriter().CheckFilesystem(Fs);
    }
}
