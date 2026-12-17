using System;
using System.Collections.Generic;
using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Types;

namespace NyaFsMcuFs
{
    /// <summary>
    /// NyaMcuFs reader: regular files and directories, no metadata beyond names
    /// and sizes. Child names are returned in the order stored in each directory.
    /// </summary>
    public sealed class NyamcuFsReader : IFilesystemReader, IReadCompleteness
    {
        private const uint FileMode = 0x1A4; // 0644
        private const uint DirMode = 0x1ED;  // 0755

        private readonly NyamcuFsImage Image;

        /// <summary>Parsed image, or null when the data is not NyaMcuFs.</summary>
        public NyamcuFsImage Source => Image;

        public long TotalSize => (Image != null) ? Image.TotalSize : 0;

        /// <summary>Always true for a parsed image; malformed data is rejected completely.</summary>
        public bool IsComplete => Image != null;

        public NyamcuFsReader(byte[] Data)
        {
            Image = NyamcuFsImage.TryParse(Data);
        }

        public byte[] Read(string Path)
        {
            if (Image == null)
                return null;
            return Image.Read(Path);
        }

        public string ReadLink(string Path) => null;
        public DeviceInfo ReadDevice(string Path) => null;

        public FilesystemEntry[] ReadDir(string Path)
        {
            if (Image == null)
                return Array.Empty<FilesystemEntry>();

            var Dir = Image.Find(Path);
            if ((Dir == null) || !Dir.IsDirectory)
                return Array.Empty<FilesystemEntry>();

            var Result = new List<FilesystemEntry>(Dir.Children.Length);
            foreach (var Child in Dir.Children)
            {
                var Mode = Child.IsDirectory ? DirMode : FileMode;
                var Size = Child.IsDirectory ? 0u : Child.Size;
                var Type = Child.IsDirectory
                    ? FilesystemItemType.Directory
                    : FilesystemItemType.File;
                Result.Add(new FilesystemEntry(Type, Child.Path, 0, 0, Mode, Size));
            }

            return Result.ToArray();
        }
    }
}
