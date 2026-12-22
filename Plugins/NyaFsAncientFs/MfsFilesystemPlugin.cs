using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Elements.Fs.Reader;
using NyaFs.ImageFormat.Plugins.Base;
using System;

namespace NyaFsAncientFs
{
    /// <summary>Macintosh File System (MFS, 1984) plugin (read/write).</summary>
    public class MfsFilesystemPlugin : FilesystemPlugin
    {
        public override string Description => "Macintosh File System (MFS, 1984) plugin (read/write).";

        public MfsFilesystemPlugin() : base("fs.mfs", "mfs", true, true, false)
        {
        }

        public override string DisplayName => "MFS (Macintosh)";

        public override string[] Aliases => new[] { "mfs1", "macintosh" };

        public override string[] Extensions => new[] { "mfs", "dsk", "img" };

        public override FilesystemOption[] Options => new[]
        {
            new FilesystemOption("name", FilesystemOptionType.String, "NYAMFS",
                "Volume name (up to 27 characters)")
        };

        public override bool DetectFilesystem(ImageData Image) =>
            MfsReader.IsMfs(Image.Raw);

        public override NyaFs.ImageFormat.Elements.Fs.Reader.Reader GetFilesystemReader(byte[] Data)
        {
            var Reader = new MfsReader(Data);
            return new BaseFsReader(NyaFs.ImageFormat.Types.FsType.Unknown, Reader, Reader.VolumeBytes);
        }

        public override NyaFs.ImageFormat.Elements.Fs.Writer.Writer GetFilesystemWriter(
            NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem Fs)
        {
            string Name = Fs.GetFilesystemOption("mfs", "name", "NYAMFS") ?? "NYAMFS";
            return new MfsWriter(MfsWriter.ImageSize(Fs), Name);
        }

        public override bool CheckFilesystem(NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem Fs)
        {
            string Name = Fs.GetFilesystemOption("mfs", "name", "NYAMFS") ?? "NYAMFS";
            if (System.Text.Encoding.UTF8.GetByteCount(Name) > 27)
                return false;

            return new MfsWriter(MfsWriter.ImageSize(Fs), Name).CheckFilesystem(Fs);
        }
    }
}
