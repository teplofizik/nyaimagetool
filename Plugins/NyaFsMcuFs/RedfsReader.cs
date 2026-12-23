using System;
using System.Collections.Generic;
using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Types;

namespace NyaFsMcuFs
{
    /// <summary>
    /// Tuxera Reliance Edge reader: directories, regular files, symlinks,
    /// permissions, uid/gid, mtime and hardlink identity.
    /// </summary>
    public sealed class RedfsReader : IFilesystemReader, IReadCompleteness, IRootFsInfo
    {
        private readonly RedfsImage Image;

        public RedfsImage Source => Image;
        public long TotalSize => (Image != null) ? Image.TotalSize : 0;
        public bool IsComplete => (Image != null) && Image.Complete;

        public RedfsReader(byte[] Data)
        {
            Image = RedfsImage.TryParse(Data);
        }

        private RedfsImage.Entry Find(string Path)
        {
            if (Image == null)
                return null;
            string P = RedfsImage.Normalize(Path);
            foreach (var E in Image.Entries)
                if (E.Path == P)
                    return E;
            return null;
        }

        public byte[] Read(string Path)
        {
            var E = Find(Path);
            if ((E == null) || E.IsDirectory || E.IsSymLink)
                return null;
            return E.Content ?? Array.Empty<byte>();
        }

        public string ReadLink(string Path)
        {
            var E = Find(Path);
            return ((E != null) && E.IsSymLink) ? E.Target : null;
        }

        public DeviceInfo ReadDevice(string Path) => null;

        public FilesystemEntry[] ReadDir(string Path)
        {
            if (Image == null)
                return Array.Empty<FilesystemEntry>();
            string P = RedfsImage.Normalize(Path);
            var Result = new List<FilesystemEntry>();
            foreach (var E in Image.Entries)
            {
                int Idx = E.Path.LastIndexOf('/');
                string Parent = (Idx < 0) ? "" : E.Path.Substring(0, Idx);
                if (Parent != P)
                    continue;
                FilesystemItemType Type = E.IsDirectory ? FilesystemItemType.Directory :
                    (E.IsSymLink ? FilesystemItemType.SymLink : FilesystemItemType.File);
                uint Size = E.IsDirectory ? 0u : (uint)(E.Content?.Length ?? 0);
                var Item = new FilesystemEntry(Type, E.Path, E.User, E.Group, E.Mode, Size);
                if (E.Modified != DateTime.MinValue)
                    Item.Modified = E.Modified;
                Item.InodeId = E.InodeNumber;
                Item.LinkCount = E.LinkCount;
                Result.Add(Item);
            }
            // A path that names a non-directory has no children.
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
            User = Image.RootUser;
            Group = Image.RootGroup;
            Mode = Image.RootMode;
            return true;
        }
    }
}
