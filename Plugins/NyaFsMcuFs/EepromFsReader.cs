using System;
using System.Collections.Generic;
using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Types;

namespace NyaFsMcuFs
{
    /// <summary>
    /// EepromFS reader: flat root, regular files only.
    /// </summary>
    public sealed class EepromFsReader : IFilesystemReader, IReadCompleteness
    {
        private const uint FileMode = 0x1A4; // 0644

        private readonly EepromFsImage Image;
        private readonly List<KeyValuePair<string, EepromFsImage.FileEntry>> Entries =
            new List<KeyValuePair<string, EepromFsImage.FileEntry>>();

        public EepromFsImage Source => Image;
        public long TotalSize => (Image != null) ? Image.TotalSize : 0;
        public bool IsComplete => (Image != null) && Image.Complete;

        public EepromFsReader(byte[] Data)
        {
            Image = EepromFsImage.TryParse(Data);
            if (Image != null)
                foreach (var File in Image.Files)
                    Entries.Add(new KeyValuePair<string, EepromFsImage.FileEntry>(
                        Sanitize(File.Name), File));
        }

        private static string Sanitize(string Name) =>
            (Name ?? "").Replace('/', '_').Replace('\\', '_');

        public byte[] Read(string Path)
        {
            var P = Normalize(Path);
            foreach (var Entry in Entries)
                if (Entry.Key == P)
                    return Entry.Value.Content;
            return null;
        }

        public string ReadLink(string Path) => null;
        public DeviceInfo ReadDevice(string Path) => null;

        public FilesystemEntry[] ReadDir(string Path)
        {
            if ((Image == null) || (Normalize(Path).Length != 0))
                return Array.Empty<FilesystemEntry>();

            var Result = new List<FilesystemEntry>();
            foreach (var Entry in Entries)
                Result.Add(new FilesystemEntry(FilesystemItemType.File, Entry.Key,
                    0, 0, FileMode, (uint)Entry.Value.Content.Length));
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
