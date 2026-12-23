using System;
using System.Collections.Generic;
using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Types;

namespace NyaFsMcuFs
{
    /// <summary>
    /// Microchip MPFS Classic reader: flat root files with 12-character
    /// uppercase names; no directories, symlinks, devices, permissions or
    /// timestamps.
    /// </summary>
    public sealed class MpfsClassicReader : IFilesystemReader, IReadCompleteness, IRootFsInfo
    {
        private const uint FileMode = 0x1A4; // 0644
        private const uint DirMode = 0x1ED;  // 0755

        private readonly MpfsClassicImage Image;

        public MpfsClassicImage Source => Image;
        public long TotalSize => (Image != null) ? Image.TotalSize : 0;
        public bool IsComplete => (Image != null) && Image.Complete;

        public MpfsClassicReader(byte[] Data, int Reserve = 0)
        {
            Image = MpfsClassicImage.TryParse(Data, Reserve);
        }

        public byte[] Read(string Path)
        {
            if (Image == null)
                return null;
            return Image.Find(Path)?.Content;
        }

        public string ReadLink(string Path) => null;
        public DeviceInfo ReadDevice(string Path) => null;

        public FilesystemEntry[] ReadDir(string Path)
        {
            if (Image == null)
                return Array.Empty<FilesystemEntry>();
            string P = MpfsClassicImage.NormalizePath(Path);
            if (P.Length != 0)
                return Array.Empty<FilesystemEntry>();
            var Result = new List<FilesystemEntry>();
            foreach (var E in Image.Entries)
                Result.Add(new FilesystemEntry(FilesystemItemType.File, E.Name, 0, 0,
                    FileMode, (uint)E.Content.Length));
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
