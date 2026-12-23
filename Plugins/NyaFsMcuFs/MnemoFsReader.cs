using System;
using System.Collections.Generic;
using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Types;

namespace NyaFsMcuFs
{
    /// <summary>
    /// NuttX MNEMOFS reader: regular files and directories, POSIX mode/perms,
    /// ctime/mtime, no uid/gid, symlinks or device nodes.
    /// </summary>
    public sealed class MnemoFsReader : IFilesystemReader, IReadCompleteness, IRootFsInfo
    {
        private readonly MnemoFsImage Image;

        public MnemoFsImage Source => Image;
        public long TotalSize => (Image != null) ? Image.TotalSize : 0;
        public bool IsComplete => (Image != null) && Image.Complete;

        public MnemoFsReader(byte[] Data)
        {
            Image = MnemoFsImage.TryParse(Data);
        }

        private MnemoFsImage.Entry Find(string Path)
        {
            if (Image == null)
                return null;
            string P = MnemoFsImage.Normalize(Path);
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

        private static DateTime OrMin(DateTime T) => (T == DateTime.MinValue) ? DateTime.MinValue : T;

        public FilesystemEntry[] ReadDir(string Path)
        {
            if (Image == null)
                return Array.Empty<FilesystemEntry>();
            string P = MnemoFsImage.Normalize(Path);
            var Result = new List<FilesystemEntry>();
            foreach (var E in Image.Entries)
            {
                int Idx = E.Path.LastIndexOf('/');
                string Parent = (Idx < 0) ? "" : E.Path.Substring(0, Idx);
                if (Parent != P)
                    continue;
                FilesystemItemType Type = E.IsDirectory ? FilesystemItemType.Directory : FilesystemItemType.File;
                uint Size = E.IsDirectory ? 0u : (uint)(E.Content?.Length ?? 0);
                var F = new FilesystemEntry(Type, E.Path, 0, 0, E.Mode, Size);
                F.Created = E.Created;
                F.Modified = E.Modified;
                Result.Add(F);
            }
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
