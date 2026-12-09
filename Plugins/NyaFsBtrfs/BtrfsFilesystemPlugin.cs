using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Elements.Fs.Reader;
using NyaFs.ImageFormat.Plugins.Base;
using System;

namespace NyaFsBtrfs
{
    /// <summary>Btrfs filesystem plugin (read/write; the writer builds a fresh image).</summary>
    public class BtrfsFilesystemPlugin : FilesystemPlugin
    {
        public BtrfsFilesystemPlugin() : base("fs.btrfs", "btrfs", true, true, false)
        {
        }

        public override string DisplayName => "Btrfs";

        public override string[] Aliases => new[] { "btrfs" };

        public override FilesystemOption[] Options => new[]
        {
            new FilesystemOption("label", FilesystemOptionType.String, "",
                "Volume label (up to 255 bytes)"),
            new FilesystemOption("nodesize", FilesystemOptionType.Integer, "4096",
                "Tree block size (the writer supports 4096)")
        };

        public override bool DetectFilesystem(ImageData Image)
        {
            if ((Image == null) || (Image.Length < 0x10048))
                return false;

            long Size = Math.Min(Image.Length, 0x11000);
            var Head = Image.ReadArray(0, Size);
            return BtrfsReader.IsBtrfs(Head);
        }

        public override Reader GetFilesystemReader(byte[] Data) =>
            new BaseFsReader(NyaFs.ImageFormat.Types.FsType.Unknown, new BtrfsReader(Data),
                Data.LongLength);

        public override NyaFs.ImageFormat.Elements.Fs.Writer.Writer GetFilesystemWriter(
            NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem Fs)
        {
            return new BtrfsWriter(BtrfsWriter.ImageSize(Fs), GetLabel(Fs),
                GetNodeSize(Fs));
        }

        public override bool CheckFilesystem(NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem Fs)
        {
            string Label = GetLabel(Fs);
            if (System.Text.Encoding.UTF8.GetByteCount(Label) > 255)
            {
                NyaFs.Log.Error(0, "Btrfs label is longer than 255 bytes");
                return false;
            }

            int NodeSize = GetNodeSize(Fs);
            if (NodeSize != 4096)
            {
                NyaFs.Log.Error(0,
                    "Btrfs writer uses mixed block groups and supports nodesize 4096 only");
                return false;
            }

            return new BtrfsWriter(BtrfsWriter.ImageSize(Fs), Label, NodeSize)
                .CheckFilesystem(Fs);
        }

        private static string GetLabel(NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem Fs) =>
            Fs.GetFilesystemOption("btrfs", "label", "") ?? "";

        private static int GetNodeSize(NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem Fs)
        {
            string Value = Fs.GetFilesystemOption("btrfs", "nodesize", "4096");
            return Int32.TryParse(Value, out int Result) ? Result : 4096;
        }
    }
}
