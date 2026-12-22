using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Elements.Fs.Reader;
using NyaFs.ImageFormat.Plugins.Base;
using System;

namespace NyaFsAncientFs
{
    /// <summary>Amiga PFS3 / PFS2 (Professional File System) plugin (read/write).</summary>
    public class Pfs3FilesystemPlugin : FilesystemPlugin
    {
        public override string Description =>
            "Amiga PFS3/PFS2 (Professional File System) plugin (PFS\\1/PFS\\2/AFS/muAF/muPF, 1-4K reserved blocks, anode chains, soft/hard links, UID/GID, long names).";


        public Pfs3FilesystemPlugin() : base("fs.pfs3", "pfs3", true, true, false)
        {
        }

        public override string DisplayName => "Amiga PFS3/PFS2";
        public override string[] Aliases => new[] { "pfs", "pfs2", "pfs-3", "amiga-pfs", "professional-file-system" };
        public override string[] Extensions => new[] { "pfs", "pfs3" };

        public override FilesystemOption[] Options => new[]
        {
            new FilesystemOption("name", FilesystemOptionType.String, "NYAPFS3",
                "Volume name (up to 30 Latin-1 characters)"),
            new FilesystemOption("type", FilesystemOptionType.Enum, "pfs1",
                "Filesystem disk type to write: pfs1 (PFS\\1), pfs2 (PFS\\2 extended), afs, muaf, mupfs",
                new[] { "pfs1", "pfs2", "afs", "muaf", "mupfs" }),
            new FilesystemOption("reserved-blksize", FilesystemOptionType.Enum, "1024",
                "Reserved metadata block size: 1024, 2048 or 4096 bytes (data sectors stay 512 bytes)",
                new[] { "1024", "2048", "4096" }),
            new FilesystemOption("blocks", FilesystemOptionType.Integer, "16384",
                "Volume size in 512-byte sectors when FsSize is not set (default 8 MiB, grows automatically for larger trees)")
        };

        public override bool DetectFilesystem(ImageData Image) =>
            Pfs3Reader.IsPfs3(Image.Materialize());

        public override Reader GetFilesystemReader(byte[] Data)
        {
            var Reader = new Pfs3Reader(Data);
            return new BaseFsReader(NyaFs.ImageFormat.Types.FsType.Unknown, Reader, Reader.VolumeBytes);
        }

        public override Reader GetFilesystemReader(ImageData Data)
        {
            byte[] Raw = Data.Materialize();
            var Reader = new Pfs3Reader(Raw, Data.SourceName);
            return new BaseFsReader(NyaFs.ImageFormat.Types.FsType.Unknown, Reader, Reader.VolumeBytes);
        }

        public override NyaFs.ImageFormat.Elements.Fs.Writer.Writer GetFilesystemWriter(
            NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem Fs) => new Pfs3Writer();

        public override bool CheckFilesystem(NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem Fs) =>
            new Pfs3Writer().CheckFilesystem(Fs);
    }
}
