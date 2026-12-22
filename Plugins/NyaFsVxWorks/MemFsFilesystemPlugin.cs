using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Elements.Fs.Reader;
using NyaFs.ImageFormat.Plugins.Base;
using NyaFs.ImageFormat.Types;

namespace NyaFsVxWorks
{
    /// <summary>
    /// VxWorks MemFS ("OWFS") read-only filesystem. Used by old TP-Link VxWorks
    /// firmwares (TL-WR543G and similar).
    /// </summary>
    public sealed class MemFsFilesystemPlugin : FilesystemPlugin
    {
        public override string Description =>
            "VxWorks MemFS (\"OWFS\") read-only filesystem. Used by old TP-Link VxWorks firmwares (TL-WR543G and" +
            "similar).";

        public MemFsFilesystemPlugin() : base("fs.memfs", "memfs", true, false, false)
        {
        }

        public override string DisplayName => "VxWorks MemFS";
        public override string[] Aliases => new[] { "owfs", "ow2fs", "vxworks-memfs" };

        public override bool DetectFilesystem(ImageData Image)
        {
            if ((Image == null) || (Image.Length < MemFsImage.HeaderSize))
                return false;

            // The container plugin passes a window that starts exactly at the MemFS
            // header, so only offset 0 has to be checked.
            return MemFsImage.Detect(Image.ReadArray(0, Image.Length));
        }

        public override Reader GetFilesystemReader(byte[] Data)
        {
            var Reader = new MemFsReader(Data);
            return new BaseFsReader(FsType.Unknown, Reader, Reader.TotalSize);
        }
    }
}
