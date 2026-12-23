using System;
using System.Collections.Generic;
using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Types;

namespace NyaFsMcuFs
{
    /// <summary>
    /// NuttX CROMFS reader: directories and regular files, read-only
    /// permissions, no uid/gid/timestamps.
    /// </summary>
    public sealed class CromfsReader : IFilesystemReader, IReadCompleteness, IRootFsInfo
    {
        private readonly CromfsImage Image;

        public CromfsImage Source => Image;
        public long TotalSize => (Image != null) ? Image.TotalSize : 0;
        public bool IsComplete => (Image != null) && Image.Complete;

        public CromfsReader(byte[] Data)
        {
            Image = CromfsImage.TryParse(Data);
        }

        private CromfsImage.Entry Find(string Path)
        {
            if (Image == null)
                return null;
            string P = CromfsImage.Normalize(Path);
            foreach (var E in Image.Entries)
                if (E.Path == P)
                    return E;
            return null;
        }

        public byte[] Read(string Path)
        {
            var E = Find(Path);
            if ((E == null) || E.IsDirectory)
                return null;
            return E.Content ?? Array.Empty<byte>();
        }

        public string ReadLink(string Path) => null;
        public DeviceInfo ReadDevice(string Path) => null;

        public FilesystemEntry[] ReadDir(string Path)
        {
            if (Image == null)
                return Array.Empty<FilesystemEntry>();
            string P = CromfsImage.Normalize(Path);
            var Result = new List<FilesystemEntry>();
            foreach (var E in Image.Entries)
            {
                int Idx = E.Path.LastIndexOf('/');
                string Parent = (Idx < 0) ? "" : E.Path.Substring(0, Idx);
                if (Parent != P)
                    continue;
                FilesystemItemType Type = E.IsDirectory ? FilesystemItemType.Directory : FilesystemItemType.File;
                uint Size = E.IsDirectory ? 0u : (uint)(E.Content?.Length ?? 0);
                Result.Add(new FilesystemEntry(Type, E.Path, 0, 0, E.Mode, Size));
            }
            foreach (var E in Image.Entries)
                if ((E.Path == P) && !E.IsDirectory)
                    return Array.Empty<FilesystemEntry>();
            return Result.ToArray();
        }

        public bool TryGetRootFsItem(out uint User, out uint Group, out uint Mode)
        {
            if (Image == null)
            {
                User = 0;
                Group = 0;
                Mode = 0;
                return false;
            }
            User = 0;
            Group = 0;
            Mode = Image.RootMode;
            return true;
        }
    }
}
