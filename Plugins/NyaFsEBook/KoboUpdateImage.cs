using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;

namespace NyaFsEBook
{
    /// <summary>
    /// Kobo / Tolino e-reader firmware update ZIP. Kobo updates are regular ZIP
    /// archives containing `manifest.md5sum`, `KoboRoot.tgz` and
    /// `upgrade/&lt;platform&gt;/{uImage,u-boot.bin}`.
    /// </summary>
    public sealed class KoboUpdateImage
    {
        public sealed class Entry
        {
            public string Name;
            public long Size;
            public long CompressedSize;
        }

        public bool Correct { get; private set; }
        public byte[] Raw { get; private set; }
        public Entry[] Entries { get; private set; }
        public bool HasRoot { get; private set; }
        public bool HasManifest { get; private set; }

        private KoboUpdateImage(byte[] Raw, Entry[] Entries, bool HasRoot, bool HasManifest)
        {
            this.Raw = Raw;
            this.Entries = Entries;
            this.HasRoot = HasRoot;
            this.HasManifest = HasManifest;
            Correct = true;
        }

        public static bool Detect(byte[] Data) => TryParse(Data) != null;

        public static KoboUpdateImage TryParse(byte[] Data)
        {
            if (Data == null || Data.Length < 22 || Data[0] != (byte)'P' || Data[1] != (byte)'K' ||
                Data[2] != 3 || Data[3] != 4)
                return null;

            try
            {
                using (var Stream = new MemoryStream(Data, false))
                using (var Zip = new ZipArchive(Stream, ZipArchiveMode.Read, false))
                {
                    bool HasManifest = false;
                    bool HasRoot = false;
                    bool HasUpgrade = false;
                    var List = new List<Entry>();
                    foreach (var Item in Zip.Entries)
                    {
                        var Name = NormalizeName(Item.FullName);
                        if (Name.Length == 0 || Item.FullName.EndsWith("/"))
                        {
                            if (Name == "upgrade")
                                HasUpgrade = true;
                            continue;
                        }

                        if (Name == "manifest.md5sum")
                            HasManifest = true;
                        if (Name == "KoboRoot.tgz")
                            HasRoot = true;
                        if (Name.StartsWith("upgrade/", StringComparison.Ordinal))
                            HasUpgrade = true;

                        List.Add(new Entry
                        {
                            Name = Name,
                            Size = Item.Length,
                            CompressedSize = Item.CompressedLength
                        });
                    }

                    if (!HasManifest || !(HasRoot || HasUpgrade) || List.Count == 0)
                        return null;

                    return new KoboUpdateImage(Data, List.ToArray(), HasRoot, HasManifest);
                }
            }
            catch
            {
                return null;
            }
        }

        public static byte[] ExtractEntry(byte[] Raw, string Name)
        {
            if (Raw == null || String.IsNullOrEmpty(Name))
                return null;

            try
            {
                using (var Stream = new MemoryStream(Raw, false))
                using (var Zip = new ZipArchive(Stream, ZipArchiveMode.Read, false))
                {
                    var Wanted = NormalizeName(Name);
                    foreach (var Item in Zip.Entries)
                    {
                        if (NormalizeName(Item.FullName) != Wanted)
                            continue;
                        using (var Input = Item.Open())
                        using (var Output = new MemoryStream())
                        {
                            Input.CopyTo(Output);
                            return Output.ToArray();
                        }
                    }
                }
            }
            catch
            {
                return null;
            }
            return null;
        }

        private static string NormalizeName(string Name)
        {
            if (String.IsNullOrEmpty(Name))
                return "";
            var Result = Name.Replace('\\', '/').TrimStart('/');
            while (Result.EndsWith("/", StringComparison.Ordinal))
                Result = Result.Substring(0, Result.Length - 1);
            return Result;
        }
    }
}
