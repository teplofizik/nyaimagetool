using System;
using System.Collections.Generic;
using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Types;

namespace NyaFsMcuFs
{
    /// <summary>
    /// MPFS2 reader: paths are stored with '/' separators; implicit parent
    /// directories are created in the generic filesystem tree.
    /// </summary>
    public sealed class Mpfs2Reader : IFilesystemReader, IReadCompleteness
    {
        private const uint FileMode = 0x1A4; // 0644
        private const uint DirMode = 0x1ED;  // 0755

        private sealed class Item
        {
            public string Path;
            public FilesystemItemType Type;
            public byte[] Content;
        }

        private readonly Mpfs2Image Image;
        private readonly List<Item> Entries = new List<Item>();

        public Mpfs2Image Source => Image;
        public long TotalSize => (Image != null) ? Image.TotalSize : 0;
        public bool IsComplete => (Image != null) && Image.Complete;

        public Mpfs2Reader(byte[] Data)
        {
            Image = Mpfs2Image.TryParse(Data);
            if (Image != null)
                BuildEntries();
        }

        private void BuildEntries()
        {
            var Dirs = new HashSet<string>(StringComparer.Ordinal);

            foreach (var File in Image.Files)
            {
                var Path = Normalize(File.Name);
                if (Path.Length == 0)
                    continue;

                int Idx = Path.IndexOf('/');
                while (Idx > 0)
                {
                    var Dir = Path.Substring(0, Idx);
                    if (Dirs.Add(Dir))
                        Entries.Add(new Item { Path = Dir, Type = FilesystemItemType.Directory });
                    Idx = Path.IndexOf('/', Idx + 1);
                }

                Entries.Add(new Item
                {
                    Path = Path,
                    Type = FilesystemItemType.File,
                    Content = File.Content
                });
            }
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

        public byte[] Read(string Path)
        {
            var P = Normalize(Path);
            foreach (var Entry in Entries)
                if ((Entry.Type == FilesystemItemType.File) && (Entry.Path == P))
                    return Entry.Content;
            return null;
        }

        public string ReadLink(string Path) => null;
        public DeviceInfo ReadDevice(string Path) => null;

        public FilesystemEntry[] ReadDir(string Path)
        {
            var P = Normalize(Path);
            var Result = new List<FilesystemEntry>();

            foreach (var Entry in Entries)
            {
                if (Entry.Path.Length == 0)
                    continue;

                var Idx = Entry.Path.LastIndexOf('/');
                var Parent = (Idx < 0) ? "" : Entry.Path.Substring(0, Idx);
                if (Parent != P)
                    continue;

                var Mode = (Entry.Type == FilesystemItemType.Directory) ? DirMode : FileMode;
                var Size = (Entry.Type == FilesystemItemType.Directory) ? 0u : (uint)Entry.Content.Length;
                Result.Add(new FilesystemEntry(Entry.Type, Entry.Path, 0, 0, Mode, Size));
            }

            return Result.ToArray();
        }
    }
}
