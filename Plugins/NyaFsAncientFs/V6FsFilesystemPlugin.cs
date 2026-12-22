using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Elements.Fs.Reader;
using NyaFs.ImageFormat.Plugins.Base;
using System;

namespace NyaFsAncientFs
{
    /// <summary>UNIX V6 (PDP-11) filesystem plugin (read/write).</summary>
    public class V6FsFilesystemPlugin : FilesystemPlugin
    {
        public override string Description => "UNIX V6 (PDP-11) filesystem plugin (read/write).";

        public V6FsFilesystemPlugin() : base("fs.v6", "v6", true, true, false)
        {
        }

        public override string DisplayName => "UNIX V6 (PDP-11)";

        public override string[] Aliases => new[] { "unix6", "v6fs", "pdp11" };

        public override string[] Extensions => new[] { "rx50", "v6" };

        public override FilesystemOption[] Options => new[]
        {
            new FilesystemOption("inodes", FilesystemOptionType.Integer, null,
                "Number of inodes (0 uses the number of files)")
        };

        public override bool DetectFilesystem(ImageData Image) =>
            V6FsReader.IsV6(Image.Raw);

        public override NyaFs.ImageFormat.Elements.Fs.Reader.Reader GetFilesystemReader(byte[] Data)
        {
            var Reader = new V6FsReader(Data);
            return new BaseFsReader(NyaFs.ImageFormat.Types.FsType.Unknown, Reader, Reader.VolumeBytes);
        }

        public override NyaFs.ImageFormat.Elements.Fs.Writer.Writer GetFilesystemWriter(
            NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem Fs)
        {
            long Size = V6FsWriter.ImageSize(Fs);
            long Inodes = 0;
            string Value = Fs.GetFilesystemOption("v6", "inodes", null);
            if (!String.IsNullOrEmpty(Value))
                Int64.TryParse(Value, out Inodes);

            return new V6FsWriter(Size, Inodes);
        }

        public override bool CheckFilesystem(NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem Fs)
        {
            long Inodes = 0;
            string Value = Fs.GetFilesystemOption("v6", "inodes", null);
            if (!String.IsNullOrEmpty(Value))
                Int64.TryParse(Value, out Inodes);

            return new V6FsWriter(V6FsWriter.ImageSize(Fs), Inodes).CheckFilesystem(Fs);
        }
    }
}
