using System;
using System.Collections.Generic;
using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Types;

namespace NyaFsMcuFs
{
    /// <summary>
    /// SMARTFS reader: directories and regular files; no symlinks/devices.
    /// </summary>
    public sealed class SmartFsReader : IFilesystemReader, IReadCompleteness
    {
        private const uint FileMode = 0x1A4; // 0644
        private const uint DirMode = 0x1ED;  // 0755

        private readonly SmartFsImage Image;

        public SmartFsImage Source => Image;
        public long TotalSize => (Image != null) ? Image.TotalSize : 0;
        public bool IsComplete => (Image != null) && Image.Complete;

        public SmartFsReader(byte[] Data)
        {
            Image = SmartFsImage.TryParse(Data);
        }

        public byte[] Read(string Path)
        {
            var P = Normalize(Path);
            if (Image == null)
                return null;

            foreach (var Entry in Image.Entries)
                if (!Entry.IsDirectory && (Entry.Path == P))
                    return Entry.Content;
            return null;
        }

        public string ReadLink(string Path) => null;
        public DeviceInfo ReadDevice(string Path) => null;

        public FilesystemEntry[] ReadDir(string Path)
        {
            var P = Normalize(Path);
            var Result = new List<FilesystemEntry>();
            if (Image == null)
                return Array.Empty<FilesystemEntry>();

            foreach (var Entry in Image.Entries)
            {
                if (Entry.Path.Length == 0)
                    continue;

                var Idx = Entry.Path.LastIndexOf('/');
                var Parent = (Idx < 0) ? "" : Entry.Path.Substring(0, Idx);
                if (Parent != P)
                    continue;

                var Type = Entry.IsDirectory ? FilesystemItemType.Directory : FilesystemItemType.File;
                var Mode = Entry.IsDirectory ? DirMode : FileMode;
                var Size = Entry.IsDirectory ? 0u : (uint)(Entry.Content?.Length ?? 0);
                Result.Add(new FilesystemEntry(Type, Entry.Path, 0, 0, Mode, Size));
            }

            return Result.ToArray();
        }

        public static string Normalize(string Path)
        {
            if (string.IsNullOrEmpty(Path)) return "";
            Path = Path.Replace('\\', '/');
            while (Path.StartsWith("./")) Path = Path.Substring(2);
            while (Path.Contains("//")) Path = Path.Replace("//", "/");
            if (Path.StartsWith("/")) Path = Path.Substring(1);
            return Path.TrimEnd('/');
        }
    }
}
