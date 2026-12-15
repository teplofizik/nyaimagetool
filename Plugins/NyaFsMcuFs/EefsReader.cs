using System;
using System.Collections.Generic;
using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Types;

namespace NyaFsMcuFs
{
    /// <summary>
    /// EEFS reader: flat root, regular files only (EEFS has no directories).
    /// </summary>
    public sealed class EefsReader : IFilesystemReader, IReadCompleteness
    {
        private const uint FileMode = 0x1A4; // 0644

        private readonly EefsImage Image;
        private readonly List<KeyValuePair<string, EefsImage.FileEntry>> Entries = new List<KeyValuePair<string, EefsImage.FileEntry>>();

        public EefsImage Source => Image;
        public long TotalSize => (Image != null) ? Image.TotalSize : 0;
        public bool IsComplete => (Image != null) && Image.Complete;

        public EefsReader(byte[] Data)
        {
            Image = EefsImage.TryParse(Data);
            if (Image != null)
                foreach (var File in Image.Files)
                    Entries.Add(new KeyValuePair<string, EefsImage.FileEntry>(Sanitize(File.Name), File));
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
            {
                var Mode = (Entry.Value.Attributes & 1) != 0 ? 0x124u : FileMode;
                Result.Add(new FilesystemEntry(FilesystemItemType.File, Entry.Key,
                    0, 0, Mode, (uint)Entry.Value.Content.Length));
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
