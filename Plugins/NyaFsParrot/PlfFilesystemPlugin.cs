using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Types;
using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Elements.Fs.Reader;
using NyaFs.ImageFormat.Plugins.Base;
using NyaFs.ImageFormat.Types;
using System;

namespace NyaFsParrot
{
    /// <summary>
    /// Parrot PLF firmware as a read-only filesystem: the 0x09 entries form the
    /// `/etc`, `/boot` ... tree (files, directories, symlinks) and the partition
    /// blobs are exposed as `part_*` files in the root.
    /// </summary>
    public sealed class PlfFilesystemPlugin : FilesystemPlugin
    {
        public override string Description =>
            "Parrot PLF firmware as a read-only filesystem: the 0x09 entries form the `/etc`, `/boot` ... tree (files, " +
            "directories, symlinks) and the partition blobs are exposed as `part_*` files in the root.";

        public PlfFilesystemPlugin() : base("fs.plf", "plf", true, false, false)
        {
        }

        public override string DisplayName => "Parrot PLF firmware";
        public override string[] Aliases => new[] { "parrot", "plf", "parrot-plf" };
        public override string[] Extensions => new[] { ".plf" };

        public override bool DetectFilesystem(ImageData Image)
        {
            if ((Image == null) || (Image.Length < 56) || (Image.Length > PlfImage.MaxSize))
                return false;

            return PlfImage.DetectHeader(Image.ReadArray(0, 56), Image.Length);
        }

        public override Reader GetFilesystemReader(byte[] Data)
        {
            var Reader = new PlfReader(Data);
            return new BaseFsReader(FsType.Unknown, Reader, Reader.TotalSize);
        }
    }

    public sealed class PlfReader : IFilesystemReader
    {
        private readonly PlfImage Image;

        public bool Correct => Image != null;
        public long TotalSize => (Image != null) ? Image.Raw.Length : 0;

        public PlfReader(byte[] Data)
        {
            Image = PlfImage.TryParse(Data);
        }

        public byte[] Read(string Path)
        {
            var Node = Image?.Find(Path);
            return (Node == null || Node.IsDirectory || Node.IsLink) ? null : Node.Data;
        }

        public string ReadLink(string Path)
        {
            var Node = Image?.Find(Path);
            return (Node != null && Node.IsLink) ? Node.Target : null;
        }

        public DeviceInfo ReadDevice(string Path) => null;

        public FilesystemEntry[] ReadDir(string Path)
        {
            var Node = Image?.Find(Path);
            if (Node == null || !Node.IsDirectory)
                return Array.Empty<FilesystemEntry>();

            var Result = new FilesystemEntry[Node.Children.Count];
            var Index = 0;

            foreach (var Child in Node.Children.Values)
            {
                var FullPath = (Node.Path.Length == 0) ? "/" + Child.Name : "/" + Node.Path + "/" + Child.Name;

                if (Child.IsDirectory)
                    Result[Index++] = new FilesystemEntry(FilesystemItemType.Directory, FullPath, 0, 0, Child.Mode, 0);
                else if (Child.IsLink)
                    Result[Index++] = new FilesystemEntry(FilesystemItemType.SymLink, FullPath, 0, 0, Child.Mode, (uint)(Child.Target ?? "").Length);
                else
                    Result[Index++] = new FilesystemEntry(FilesystemItemType.File, FullPath, 0, 0, Child.Mode, (uint)(Child.Data?.Length ?? 0));
            }

            return Result;
        }
    }
}
