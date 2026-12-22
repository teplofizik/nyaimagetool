using System;
using System.Collections.Generic;
using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Types;

namespace NyaFsMcuFs
{
    /// <summary>
    /// NuttX NXFFS reader: flat namespace (root files only), no symlinks,
    /// devices or directories. File data is CRC32 protected; inode UTC is
    /// exposed as created/modified time.
    /// </summary>
    public sealed class NxffsReader : IFilesystemReader, IReadCompleteness, IRootFsInfo
    {
        private const uint FileMode = 0x1A4; // 0644
        private const uint DirMode = 0x1ED;  // 0755

        private readonly NxffsImage Image;

        public NxffsImage Source => Image;
        public long TotalSize => (Image != null) ? Image.TotalSize : 0;
        public bool IsComplete => (Image != null) && Image.Complete;

        public NxffsReader(byte[] Data, int BlockSize = 0)
        {
            Image = NxffsImage.TryParse(Data, BlockSize);
        }

        public byte[] Read(string Path)
        {
            if (Image == null)
                return null;
            string P = NxffsImage.Normalize(Path);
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
            string P = NxffsImage.Normalize(Path);
            if (P.Length != 0)
                return Array.Empty<FilesystemEntry>();
            var Result = new List<FilesystemEntry>();
            foreach (var Entry in Image.Entries)
            {
                var Item = new FilesystemEntry(FilesystemItemType.File, Entry.Name, 0, 0,
                    FileMode, (uint)Entry.Content.Length);
                if (Entry.Utc != 0)
                {
                    try
                    {
                        var Time = DateTimeOffset.FromUnixTimeSeconds(Entry.Utc).UtcDateTime;
                        Item.Created = Time;
                        Item.Modified = Time;
                    }
                    catch
                    {
                    }
                }
                Result.Add(Item);
            }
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
