using System;
using System.Collections.Generic;
using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Types;

namespace NyaFsMcuFs
{
    /// <summary>
    /// STfs reader: flat namespace, regular files only. Names are the 31-byte
    /// C strings stored in chunk 0; '/' and '\' are replaced with '_' because
    /// STfs has no directories.
    /// </summary>
    public sealed class StfsReader : IFilesystemReader, IReadCompleteness
    {
        private const uint FileMode = 0x1A4; // 0644

        private readonly StfsImage Image;
        private readonly List<StfsImage.FileEntry> Entries = new List<StfsImage.FileEntry>();

        /// <summary>Parsed image, or null when the data is not STfs.</summary>
        public StfsImage Source => Image;

        public long TotalSize => (Image != null) ? Image.TotalSize : 0;

        /// <summary>False when a descriptor chain, chunk or file name is damaged.</summary>
        public bool IsComplete => (Image != null) && Image.Complete;

        public StfsReader(byte[] Data)
        {
            Image = StfsImage.TryParse(Data);
            if (Image != null)
                Entries.AddRange(Image.Files);
        }

        public byte[] Read(string Path)
        {
            var P = Normalize(Path);
            foreach (var Entry in Entries)
                if (Entry.Name == P)
                    return Entry.Content;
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
                Result.Add(new FilesystemEntry(FilesystemItemType.File, Entry.Name,
                    0, 0, FileMode, (uint)Entry.Content.Length));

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
