using System;
using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Types;

namespace NyaFsAmbaRomfs
{
    public sealed class AmbaRomfsReader : IFilesystemReader
    {
        private readonly AmbaRomfsImage Image;

        public bool Correct => Image != null;
        public long TotalSize => (Image != null) ? Image.Raw.Length : 0;

        public AmbaRomfsReader(byte[] Data)
        {
            Image = AmbaRomfsImage.TryParse(Data);
        }

        public byte[] Read(string Path) => (Image != null) ? Image.ReadFile(Path) : null;

        public string ReadLink(string Path) => null;

        public DeviceInfo ReadDevice(string Path) => null;

        public FilesystemEntry[] ReadDir(string Path)
        {
            if (Image == null)
                return Array.Empty<FilesystemEntry>();

            var Normalized = AmbaRomfsImage.Normalize(Path);
            if (Normalized.Length != 0)
                return Array.Empty<FilesystemEntry>();

            var Result = new FilesystemEntry[Image.Files.Length];
            for (var I = 0; I < Image.Files.Length; I++)
            {
                var File = Image.Files[I];
                Result[I] = new FilesystemEntry(FilesystemItemType.File, "/" + File.Name,
                    0, 0, 0x1A4u, (uint)File.Length);
            }
            return Result;
        }
    }
}
