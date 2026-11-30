using System;
using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Types;

namespace NyaFsTpLinkMinifs
{
    public sealed class MinifsReader : IFilesystemReader
    {
        private readonly MinifsImage Image;

        public bool Correct => Image != null;
        public long TotalSize => (Image != null) ? Image.Raw.Length : 0;

        public MinifsReader(byte[] Data)
        {
            Image = MinifsImage.TryParse(Data);
        }

        public byte[] Read(string Path) => (Image != null) ? Image.Read(Path) : null;

        public string ReadLink(string Path) => null;

        public DeviceInfo ReadDevice(string Path) => null;

        public FilesystemEntry[] ReadDir(string Path)
        {
            if (Image == null)
                return Array.Empty<FilesystemEntry>();

            var Dir = MinifsImage.Normalize(Path);
            var Result = new System.Collections.Generic.List<FilesystemEntry>();

            foreach (var Sub in Image.Directories(Dir))
                Result.Add(new FilesystemEntry(FilesystemItemType.Directory, Sub, 0, 0, 0x1EDu, 0));

            foreach (var File in Image.DirectFiles(Dir))
                Result.Add(new FilesystemEntry(FilesystemItemType.File, File.Path, 0, 0, 0x1A4u, (uint)File.Data.Length));

            return Result.ToArray();
        }
    }
}
