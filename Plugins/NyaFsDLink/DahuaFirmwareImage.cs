using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;

namespace NyaFsDLink
{
    /// <summary>
    /// Dahua IP camera / NVR firmware upgrade image. The file is a regular ZIP
    /// archive whose first two bytes are "DH" instead of "PK" (the vendor
    /// updater patches them). Entries are named uImage containers (for example
    /// kernel.img, dhboot.bin.img, romfs-x.squashfs.img, user-x.squashfs.img)
    /// plus hwid and Install JSON metadata.
    /// Reference: BotoX/Dahua-Firmware-Mod-Kit (extract.py).
    /// </summary>
    public sealed class DahuaFirmwareImage
    {
        public sealed class FileEntry
        {
            public string Name;
            public byte[] Data;
        }

        public readonly bool Correct;
        public readonly FileEntry[] Files;

        public int NumFiles => Files.Length;

        private DahuaFirmwareImage(FileEntry[] Files)
        {
            this.Files = Files;
            Correct = true;
        }

        public static bool Detect(byte[] Data) => TryParse(Data) != null;

        public static DahuaFirmwareImage TryParse(byte[] Data)
        {
            if ((Data == null) || (Data.Length < 22))
                return null;
            if ((Data[0] != (byte)'D') || (Data[1] != (byte)'H') ||
                (Data[2] != 3) || (Data[3] != 4))
                return null;

            var Copy = (byte[])Data.Clone();
            Copy[0] = (byte)'P';
            Copy[1] = (byte)'K';

            try
            {
                using (var Stream = new MemoryStream(Copy, false))
                using (var Zip = new ZipArchive(Stream, ZipArchiveMode.Read, false))
                {
                    var Files = new List<FileEntry>();
                    foreach (var Entry in Zip.Entries)
                    {
                        if (String.IsNullOrEmpty(Entry.Name) || Entry.FullName.EndsWith("/", StringComparison.Ordinal))
                            continue;

                        byte[] Content;
                        using (var Input = Entry.Open())
                        using (var Output = new MemoryStream())
                        {
                            Input.CopyTo(Output);
                            Content = Output.ToArray();
                        }

                        Files.Add(new FileEntry
                        {
                            Name = NormalizeName(Entry.FullName),
                            Data = Content
                        });
                    }

                    if (Files.Count == 0)
                        return null;
                    return new DahuaFirmwareImage(Files.ToArray());
                }
            }
            catch
            {
                return null;
            }
        }

        private static string NormalizeName(string Name)
        {
            var Result = Name.Replace('\\', '/').TrimStart('/').TrimEnd('/');
            return (Result.Length == 0) ? "file" : Result;
        }
    }
}
