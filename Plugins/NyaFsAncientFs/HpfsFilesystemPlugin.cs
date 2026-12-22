using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Elements.Fs.Reader;
using NyaFs.ImageFormat.Plugins.Base;
using System;

namespace NyaFsAncientFs
{
    /// <summary>OS/2 HPFS filesystem plugin (read/write).</summary>
    public class HpfsFilesystemPlugin : FilesystemPlugin
    {
        public override string Description =>
            "OS/2 HPFS filesystem plugin (boot/super/spare blocks, bitmaps, FNODE/ALSEC extent trees, directory B-trees, EAs and POSIX metadata).";

        public HpfsFilesystemPlugin() : base("fs.hpfs", "hpfs", true, true, false)
        {
        }

        public override string DisplayName => "OS/2 HPFS";
        public override string[] Aliases => new[] { "os2-hpfs", "os2hpfs", "ibm-hpfs", "hpfs2" };
        public override string[] Extensions => new[] { "hpfs" };

        public override FilesystemOption[] Options => new[]
        {
            new FilesystemOption("label", FilesystemOptionType.String, "NYAHPFS",
                "Volume label (up to 11 ASCII characters)"),
            new FilesystemOption("blocks", FilesystemOptionType.Integer, "32768",
                "Volume size in 512-byte sectors when FsSize is not set (default 16 MiB, grows automatically for larger trees)")
        };

        public override bool DetectFilesystem(ImageData Image) =>
            HpfsReader.IsHpfs(Image.Materialize());

        public override Reader GetFilesystemReader(byte[] Data)
        {
            var Reader = new HpfsReader(Data);
            return new BaseFsReader(NyaFs.ImageFormat.Types.FsType.Unknown, Reader, Reader.VolumeBytes);
        }

        public override Reader GetFilesystemReader(ImageData Data)
        {
            byte[] Raw = Data.Materialize();
            var Reader = new HpfsReader(Raw, Data.SourceName);
            return new BaseFsReader(NyaFs.ImageFormat.Types.FsType.Unknown, Reader, Raw.Length);
        }

        public override NyaFs.ImageFormat.Elements.Fs.Writer.Writer GetFilesystemWriter(
            NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem Fs) => new HpfsWriter();

        public override bool CheckFilesystem(NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem Fs) =>
            new HpfsWriter().CheckFilesystem(Fs);
    }
}
