using NyaFs.Archives;
using NyaFs.ImageFormat;
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;

namespace NyaFsAndroid
{
    /// <summary>
    /// Google Nexus/Pixel factory-image bundle: a ZIP containing flash-all scripts,
    /// a bootloader/radio image and a nested image-*.zip with the actual partitions.
    /// The nested ZIP is flattened into virtual entries so `archive list/load/extract`
    /// can address e.g. "image-...zip/boot.img" directly.
    /// </summary>
    public sealed class GoogleFactoryArchivePlugin : ArchivePlugin
    {
        public GoogleFactoryArchivePlugin() : base("archive.google-factory", "google-factory")
        {
        }

        public override string DisplayName => "Google factory image bundle";
        public override string[] Aliases => new[] { "google-factory", "factory", "google", "nexus", "pixel", "fastboot" };
        public override int Priority => 130;
        public override string Description => "Google Nexus/Pixel factory image ZIP with nested image-*.zip";

        public override bool DetectArchive(ImageData Data)
        {
            if ((Data == null) || (Data.Length < 4))
                return false;

            var Raw = Data.RawOrNull;
            if (Raw == null)
            {
                try { Raw = Data.ReadArray(0, Data.Length); }
                catch { return false; }
            }

            if ((Raw.Length < 4) || (ReadU32(Raw, 0) != 0x04034B50u))
                return false;

            try
            {
                using var Stream = new MemoryStream(Raw, false);
                using var Zip = new ZipArchive(Stream, ZipArchiveMode.Read, false);

                var HasScript = false;
                var HasImage = false;
                var HasFirmware = false;
                foreach (var Entry in Zip.Entries)
                {
                    var Name = Normalize(Entry.FullName);
                    if (IsScript(Name))
                        HasScript = true;
                    if (IsImageZip(Name))
                        HasImage = true;
                    if (IsFirmware(Name))
                        HasFirmware = true;
                }

                // The nested image ZIP is the essential part. Scripts are present in
                // factory bundles, but some repacked bundles drop them; accept either
                // a script or a bootloader/radio image next to image-*.zip.
                return HasImage && (HasScript || HasFirmware);
            }
            catch
            {
                return false;
            }
        }

        public override IArchive Open(byte[] Data, out string Error)
        {
            Error = null;
            try
            {
                return new Reader(Data);
            }
            catch (Exception E)
            {
                Error = "cannot open Google factory image: " + E.Message;
                return null;
            }
        }

        private static bool IsScript(string Name) =>
            Name.EndsWith("flash-all.sh", StringComparison.OrdinalIgnoreCase) ||
            Name.EndsWith("flash-all.bat", StringComparison.OrdinalIgnoreCase) ||
            Name.EndsWith("flash-base.sh", StringComparison.OrdinalIgnoreCase);

        private static bool IsImageZip(string Name) =>
            Name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) &&
            (Name.Contains("/image-", StringComparison.OrdinalIgnoreCase) ||
             Name.StartsWith("image-", StringComparison.OrdinalIgnoreCase));

        private static bool IsFirmware(string Name) =>
            Name.EndsWith(".img", StringComparison.OrdinalIgnoreCase) &&
            (Name.Contains("bootloader-", StringComparison.OrdinalIgnoreCase) ||
             Name.Contains("radio-", StringComparison.OrdinalIgnoreCase));

        private static string Normalize(string Name) =>
            Name.Replace('\\', '/').TrimStart('/');

        private static uint ReadU32(byte[] Data, long Offset) =>
            (uint)(Data[Offset] | (Data[Offset + 1] << 8) | (Data[Offset + 2] << 16) | (Data[Offset + 3] << 24));

        private static ushort ReadU16(byte[] Data, long Offset) =>
            (ushort)(Data[Offset] | (Data[Offset + 1] << 8));

        private sealed class Reader : IArchive
        {
            private readonly MemoryStream OuterStream;
            private readonly ZipArchive Outer;
            private readonly List<ArchiveEntry> Items = new List<ArchiveEntry>();
            private readonly List<IDisposable> Nested = new List<IDisposable>();

            public Reader(byte[] Data)
            {
                OuterStream = new MemoryStream(Data, false);
                Outer = new ZipArchive(OuterStream, ZipArchiveMode.Read, false);

                foreach (var Entry in Outer.Entries)
                {
                    var Name = Normalize(Entry.FullName);
                    if (String.IsNullOrEmpty(Name))
                        continue;

                    Add(Items, Name, Entry);

                    if (!IsImageZip(Name))
                        continue;

                    var Offset = FindStoredDataOffset(Data, Name);
                    if (Offset < 0)
                        continue;

                    var Size = (long)Entry.Length;
                    if ((Size <= 0) || (Size > Int32.MaxValue) || (Offset + Size > Data.Length))
                        continue;

                    try
                    {
                        var View = new MemoryStream(Data, (int)Offset, (int)Size, false);
                        var Zip = new ZipArchive(View, ZipArchiveMode.Read, true);
                        Nested.Add(View);
                        Nested.Add(Zip);

                        foreach (var NestedEntry in Zip.Entries)
                        {
                            var NestedName = Normalize(NestedEntry.FullName);
                            if (String.IsNullOrEmpty(NestedName))
                                continue;
                            Add(Items, Name + "/" + NestedName, NestedEntry);
                        }
                    }
                    catch
                    {
                        // A malformed nested ZIP stays visible as the outer entry.
                    }
                }
            }

            public IEnumerable<ArchiveEntry> Entries => Items;

            public void Dispose()
            {
                for (var I = Nested.Count - 1; I >= 0; I--)
                {
                    try { Nested[I].Dispose(); } catch { }
                }
                Outer.Dispose();
                OuterStream.Dispose();
            }

            private static void Add(List<ArchiveEntry> Items, string Name, ZipArchiveEntry Entry)
            {
                var IsDirectory = String.IsNullOrEmpty(Entry.Name) || Name.EndsWith("/", StringComparison.Ordinal);
                Items.Add(new ArchiveEntry
                {
                    Name = IsDirectory ? Name.TrimEnd('/') : Name,
                    Size = Entry.Length,
                    IsDirectory = IsDirectory,
                    Reader = IsDirectory ? null : new Func<byte[]>(() => ReadEntry(Entry))
                });
            }

            private static byte[] ReadEntry(ZipArchiveEntry Entry)
            {
                if (Entry.Length > Int32.MaxValue)
                    return null;

                try
                {
                    using var Input = Entry.Open();
                    using var Output = new MemoryStream((int)Entry.Length);
                    Input.CopyTo(Output);
                    return Output.ToArray();
                }
                catch
                {
                    return null;
                }
            }

            /// <summary>
            /// Data offset of a stored ZIP entry. Returns -1 for compressed/ZIP64
            /// entries; those are left unflattened instead of being copied eagerly.
            /// </summary>
            private static long FindStoredDataOffset(byte[] Data, string Name)
            {
                var Eocd = FindEocd(Data);
                if (Eocd < 0)
                    return -1;

                var Count = ReadU16(Data, Eocd + 10);
                var CdOffset = ReadU32(Data, Eocd + 16);
                if ((CdOffset < 0) || (CdOffset >= Data.Length))
                    return -1;

                var Position = (long)CdOffset;
                for (var I = 0; I < Count; I++)
                {
                    if ((Position + 46 > Data.Length) || (ReadU32(Data, Position) != 0x02014B50u))
                        return -1;

                    var Method = ReadU16(Data, Position + 10);
                    var Compressed = ReadU32(Data, Position + 20);
                    var NameLength = ReadU16(Data, Position + 28);
                    var ExtraLength = ReadU16(Data, Position + 30);
                    var CommentLength = ReadU16(Data, Position + 32);
                    var LocalOffset = ReadU32(Data, Position + 42);

                    if (Position + 46 + NameLength > Data.Length)
                        return -1;

                    var EntryName = Encoding.UTF8.GetString(Data, (int)(Position + 46), NameLength).Replace('\\', '/').TrimStart('/');
                    if (String.Equals(EntryName, Name, StringComparison.Ordinal))
                    {
                        if ((Method != 0) || (Compressed == 0xFFFFFFFFu) || (LocalOffset == 0xFFFFFFFFu))
                            return -1;

                        var Local = (long)LocalOffset;
                        if ((Local + 30 > Data.Length) || (ReadU32(Data, Local) != 0x04034B50u))
                            return -1;

                        var LocalName = ReadU16(Data, Local + 26);
                        var LocalExtra = ReadU16(Data, Local + 28);
                        var DataOffset = Local + 30 + LocalName + LocalExtra;
                        return ((DataOffset >= 0) && (DataOffset <= Data.Length)) ? DataOffset : -1;
                    }

                    Position += 46 + NameLength + ExtraLength + CommentLength;
                }

                return -1;
            }

            private static long FindEocd(byte[] Data)
            {
                var Limit = Math.Max(0, Data.Length - 0x10000 - 22);
                for (var I = Data.Length - 22; I >= Limit; I--)
                    if (ReadU32(Data, I) == 0x06054B50u)
                        return I;
                return -1;
            }
        }
    }
}
