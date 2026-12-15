using System;
using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Types;

namespace NyaFsCbfs
{
    public sealed class CbfsReader : IFilesystemReader
    {
        private readonly CbfsImage Image;

        public bool Correct => Image != null;
        public long TotalSize => (Image != null) ? Image.RomSize : 0;

        public CbfsReader(byte[] Data)
        {
            Image = CbfsImage.TryParse(Data);
        }

        public byte[] Read(string Path) => Image?.File(Path)?.Data;

        public string ReadLink(string Path) => null;

        public DeviceInfo ReadDevice(string Path) => null;

        public FilesystemEntry[] ReadDir(string Path)
        {
            if (Image == null)
                return Array.Empty<FilesystemEntry>();

            var Dir = CbfsImage.Normalize(Path);
            var Result = new System.Collections.Generic.List<FilesystemEntry>();

            foreach (var Sub in Image.Directories(Dir))
                Result.Add(new FilesystemEntry(FilesystemItemType.Directory, Sub, 0, 0, 0x1EDu, 0));

            foreach (var File in Image.DirectFiles(Dir))
                Result.Add(new FilesystemEntry(FilesystemItemType.File, CbfsImage.Normalize(File.Name), 0, 0, 0x1A4u, (uint)File.Data.Length));

            return Result.ToArray();
        }
    }
}
