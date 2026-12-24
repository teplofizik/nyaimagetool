using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Elements.Fs.Reader;
using NyaFs.ImageFormat.Plugins.Base;

namespace NyaFsAncientFs
{
    /// <summary>Read-only AdvFS (Tru64 / Digital UNIX) filesystem plugin.</summary>
    public class AdvfsFilesystemPlugin : FilesystemPlugin
    {
        public override string Description =>
            "Read-only Tru64 / Digital UNIX AdvFS (ODS v3/v4, single-volume domains, filesets, BMT/RBMT, extents, frags, clones, sparse holes, inline symlinks).";

        public AdvfsFilesystemPlugin() : base("fs.advfs", "advfs", true, false, false)
        {
        }

        public override string DisplayName => "AdvFS";
        public override string[] Aliases => new[] { "advfs", "tru64", "tru64-advfs", "digital-unix-advfs", "osf-advfs" };
        public override string[] Extensions => new[] { "vdisk", "advfs" };

        public override bool DetectFilesystem(ImageData Image) =>
            AdvfsReader.IsAdvfs(Image.Materialize());

        public override NyaFs.ImageFormat.Elements.Fs.Reader.Reader GetFilesystemReader(byte[] Data)
        {
            var Reader = new AdvfsReader(Data);
            return new BaseFsReader(NyaFs.ImageFormat.Types.FsType.Unknown, Reader, Reader.VolumeBytes);
        }

        public override NyaFs.ImageFormat.Elements.Fs.Reader.Reader GetFilesystemReader(ImageData Data)
        {
            byte[] Raw = Data.Materialize();
            var Reader = new AdvfsReader(Raw, Data.SourceName);
            return new BaseFsReader(NyaFs.ImageFormat.Types.FsType.Unknown, Reader, Reader.VolumeBytes);
        }
    }
}
