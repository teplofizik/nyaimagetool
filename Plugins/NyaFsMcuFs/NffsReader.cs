using System;
using System.Collections.Generic;
using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Types;

namespace NyaFsMcuFs
{
    /// <summary>
    /// Apache Mynewt NFFS reader: directories and regular files (no symlinks,
    /// devices, permissions or timestamps in the format).
    /// </summary>
    public sealed class NffsReader : IFilesystemReader, IReadCompleteness, IRootFsInfo
    {
        private const uint FileMode = 0x1A4; // 0644
        private const uint DirMode = 0x1ED;  // 0755

        private readonly NffsImage Image;

        public NffsImage Source => Image;
        public long TotalSize => (Image != null) ? Image.TotalSize : 0;
        public bool IsComplete => (Image != null) && Image.Complete;

        public NffsReader(byte[] Data)
        {
            Image = NffsImage.TryParse(Data);
        }

        public byte[] Read(string Path)
        {
            if (Image == null)
                return null;
            string P = NffsImage.Normalize(Path);
            foreach (var Entry in Image.Entries)
                if (!Entry.IsDirectory && (Entry.Path == P))
                    return Entry.Content;
            return null;
        }

        public string ReadLink(string Path) => null;
        public DeviceInfo ReadDevice(string Path) => null;

        public FilesystemEntry[] ReadDir(string Path)
        {
            if (Image == null)
                return Array.Empty<FilesystemEntry>();
            string P = NffsImage.Normalize(Path);
            var Result = new List<FilesystemEntry>();

            foreach (var Entry in Image.Entries)
            {
                if (Entry.Path.Length == 0)
                    continue;
                int Idx = Entry.Path.LastIndexOf('/');
                string Parent = (Idx < 0) ? "" : Entry.Path.Substring(0, Idx);
                if (Parent != P)
                    continue;

                var Type = Entry.IsDirectory ? FilesystemItemType.Directory : FilesystemItemType.File;
                var Mode = Entry.IsDirectory ? DirMode : FileMode;
                var Size = Entry.IsDirectory ? 0u : (uint)(Entry.Content?.Length ?? 0);
                Result.Add(new FilesystemEntry(Type, Entry.Path, 0, 0, Mode, Size));
            }

            // If a non-directory path is requested, return no children.
            if (P.Length > 0)
            {
                foreach (var Entry in Image.Entries)
                    if (!Entry.IsDirectory && (Entry.Path == P))
                        return Array.Empty<FilesystemEntry>();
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
