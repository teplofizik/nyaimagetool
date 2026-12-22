using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Elements.Fs.Reader;
using NyaFs.ImageFormat.Plugins.Base;
using System;

namespace NyaFsEducational
{
    /// <summary>rCore easy-fs filesystem plugin (read/write).</summary>
    public class EfsFilesystemPlugin : FilesystemPlugin
    {
        public override string Description => "rCore easy-fs filesystem plugin (read/write).";

        public EfsFilesystemPlugin() : base("fs.efs", "efs", true, true, false)
        {
        }

        public override string DisplayName => "easy-fs (rCore)";

        public override string[] Aliases => new[] { "easy-fs", "easyfs", "rcore" };

        public override FilesystemOption[] Options => new[]
        {
            new FilesystemOption("inode-bitmap", FilesystemOptionType.Integer, "1",
                "Number of inode bitmap blocks (1 block = 4096 inodes)")
        };

        public override bool DetectFilesystem(ImageData Image) =>
            EfsReader.IsEfs(Image.Raw);

        public override NyaFs.ImageFormat.Elements.Fs.Reader.Reader GetFilesystemReader(byte[] Data)
        {
            var Reader = new EfsReader(Data);
            return new BaseFsReader(NyaFs.ImageFormat.Types.FsType.Unknown, Reader, Reader.VolumeBytes);
        }

        public override NyaFs.ImageFormat.Elements.Fs.Writer.Writer GetFilesystemWriter(
            NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem Fs)
        {
            int MapBlocks = (int)Number(Fs, 1);
            return new EfsWriter(EfsWriter.ImageSize(Fs), MapBlocks);
        }

        public override bool CheckFilesystem(NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem Fs)
        {
            int MapBlocks = (int)Number(Fs, 1);
            if (MapBlocks < 1)
                return false;

            return new EfsWriter(EfsWriter.ImageSize(Fs), MapBlocks).CheckFilesystem(Fs);
        }

        private static long Number(NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem Fs,
            long Default)
        {
            string Value = Fs.GetFilesystemOption("efs", "inode-bitmap", null);
            long Parsed;
            if (!String.IsNullOrEmpty(Value) && Int64.TryParse(Value, out Parsed) &&
                (Parsed >= 0))
                return Parsed;

            return Default;
        }
    }
}
