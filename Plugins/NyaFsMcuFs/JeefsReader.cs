using System;
using System.Collections.Generic;
using System.Text;
using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Types;

namespace NyaFsMcuFs
{
    /// <summary>
    /// JEEFS (JetHome EEPROM filesystem) reader. The format is a flat, singly-linked
    /// list of files behind a board identity header: no directories, permissions,
    /// timestamps or symlinks. Names that contain '/' are exposed as nested paths so
    /// the generic filesystem tree keeps them intact (the writer joins them back).
    /// </summary>
    public sealed class JeefsReader : IFilesystemReader, IReadCompleteness
    {
        private const uint FileMode = 0x1A4; // 0644
        private const uint DirMode = 0x1ED;  // 0755

        private sealed class Entry
        {
            public string Path;
            public FilesystemItemType Type;
            public byte[] Content;
        }

        private readonly JeefsImage Image;
        private readonly List<Entry> Entries = new List<Entry>();

        /// <summary>Parsed image, or null when the data is not JEEFS.</summary>
        public JeefsImage Source => Image;

        /// <summary>Raw board header bytes (for preservation on write).</summary>
        public byte[] HeaderBytes => Image?.Header;

        public long TotalSize => (Image != null) ? Image.Data.Length : 0;

        /// <summary>False when the header CRC or a file record failed verification.</summary>
        public bool IsComplete =>
            (Image != null) && Image.HeaderCrcOk && Image.Complete && AllFilesValid();

        public JeefsReader(byte[] Data)
        {
            Image = JeefsImage.TryParse(Data);
            if (Image != null)
                BuildEntries();
        }

        private bool AllFilesValid()
        {
            foreach (var F in Image.Files)
                if (!F.Crc32Ok) return false;
            return true;
        }

        private void BuildEntries()
        {
            var Dirs = new HashSet<string>(StringComparer.Ordinal);

            foreach (var F in Image.Files)
            {
                var Path = Normalize(F.Name);
                if (Path.Length == 0) continue;

                // Implicit parent directories for names that contain '/'.
                int Idx = Path.IndexOf('/');
                while (Idx > 0)
                {
                    var Dir = Path.Substring(0, Idx);
                    if (Dirs.Add(Dir))
                        Entries.Add(new Entry { Path = Dir, Type = FilesystemItemType.Directory });
                    Idx = Path.IndexOf('/', Idx + 1);
                }

                var Content = new byte[F.Size];
                Array.Copy(Image.Data, F.DataOffset, Content, 0, F.Size);

                Entries.Add(new Entry { Path = Path, Type = FilesystemItemType.File, Content = Content });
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
            foreach (var E in Entries)
                if ((E.Type == FilesystemItemType.File) && (E.Path == P))
                    return E.Content;
            return null;
        }

        public string ReadLink(string Path) => null;
        public DeviceInfo ReadDevice(string Path) => null;

        public FilesystemEntry[] ReadDir(string Path)
        {
            var P = Normalize(Path);
            var Result = new List<FilesystemEntry>();

            foreach (var E in Entries)
            {
                if (E.Path.Length == 0) continue;

                int Idx = E.Path.LastIndexOf('/');
                var Parent = (Idx < 0) ? "" : E.Path.Substring(0, Idx);
                if (Parent != P) continue;

                var Mode = (E.Type == FilesystemItemType.Directory) ? DirMode : FileMode;
                var Size = (E.Type == FilesystemItemType.Directory) ? 0 : (uint)E.Content.Length;
                Result.Add(new FilesystemEntry(E.Type, E.Path, 0, 0, Mode, Size));
            }

            return Result.ToArray();
        }
    }
}
