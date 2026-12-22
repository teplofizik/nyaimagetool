using System;
using System.Collections.Generic;
using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Types;

namespace NyaFsMcuFs
{
    /// <summary>
    /// Contiki Coffee reader: flat namespace (root files only), no symlinks,
    /// devices or directories.
    /// </summary>
    public sealed class CoffeeReader : IFilesystemReader, IReadCompleteness, IRootFsInfo
    {
        private const uint FileMode = 0x1A4; // 0644
        private const uint DirMode = 0x1ED;  // 0755

        private readonly CoffeeImage Image;

        public CoffeeImage Source => Image;
        public long TotalSize => (Image != null) ? Image.TotalSize : 0;
        public bool IsComplete => (Image != null) && Image.Complete;

        public CoffeeReader(byte[] Data)
        {
            Image = CoffeeImage.TryParse(Data, false);
        }

        public byte[] Read(string Path)
        {
            if (Image == null)
                return null;
            string P = CoffeeImage.Normalize(Path);
            if (P.IndexOf('/') >= 0)
                return null;
            foreach (var Entry in Image.Entries)
                if (Entry.Name == P)
                    return Entry.Content;
            return null;
        }

        public string ReadLink(string Path) => null;
        public DeviceInfo ReadDevice(string Path) => null;

        public FilesystemEntry[] ReadDir(string Path)
        {
            if (Image == null)
                return Array.Empty<FilesystemEntry>();
            string P = CoffeeImage.Normalize(Path);
            if (P.Length != 0)
                return Array.Empty<FilesystemEntry>();
            var Result = new List<FilesystemEntry>();
            foreach (var Entry in Image.Entries)
                Result.Add(new FilesystemEntry(FilesystemItemType.File, Entry.Name, 0, 0,
                    FileMode, (uint)Entry.Content.Length));
            return Result.ToArray();
        }

        public bool TryGetRootFsItem(out uint User, out uint Group, out uint Mode)
        {
            User = 0;
            Group = 0;
            Mode = DirMode;
            return Image != null;
        }
    }
}
