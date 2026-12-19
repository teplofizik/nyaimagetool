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
    /// Android OTA update ZIP archive: exposes synthetic <c>&lt;partition&gt;.img</c>
    /// entries rebuilt from <c>*.new.dat</c>/<c>*.new.dat.br</c> +
    /// <c>*.transfer.list</c> pairs, while keeping all original ZIP entries.
    /// Read-only.
    /// </summary>
    public sealed class AndroidOtaZipArchivePlugin : ArchivePlugin
    {
        public AndroidOtaZipArchivePlugin() : base("archive.android-ota", "android-ota-zip")
        {
        }

        public override string DisplayName => "Android OTA update ZIP";
        public override string[] Aliases => new[] { "android-ota-zip", "ota-zip", "android-zip", "ota" };
        public override string[] Extensions => new[] { ".zip" };
        public override int Priority => 125;
        public override string Description => "Android OTA ZIP with *.new.dat(.br) + *.transfer.list";

        private static string Normalize(string Name) =>
            (Name ?? "").Replace('\\', '/').TrimStart('/');

        private static bool IsDirectory(ZipArchiveEntry Entry) =>
            String.IsNullOrEmpty(Entry.Name) || Entry.FullName.EndsWith("/", StringComparison.Ordinal);

        private static bool TryBlockName(string Name, out bool Brotli, out string BaseName)
        {
            Brotli = false;
            BaseName = null;
            if (String.IsNullOrEmpty(Name))
                return false;
            if (Name.EndsWith(".new.dat.br", StringComparison.OrdinalIgnoreCase))
            {
                Brotli = true;
                BaseName = Name.Substring(0, Name.Length - ".new.dat.br".Length);
                return true;
            }
            if (Name.EndsWith(".new.dat", StringComparison.OrdinalIgnoreCase))
            {
                BaseName = Name.Substring(0, Name.Length - ".new.dat".Length);
                return true;
            }
            return false;
        }

        private static byte[] ReadEntry(ZipArchiveEntry Entry)
        {
            if (Entry.Length > Int32.MaxValue)
                return null;
            try
            {
                using (var Input = Entry.Open())
                using (var Output = new MemoryStream(Entry.Length > 0 ? (int)Entry.Length : 0))
                {
                    Input.CopyTo(Output);
                    return Output.ToArray();
                }
            }
            catch
            {
                return null;
            }
        }

        private static AndroidTransferList ParseTransfer(ZipArchiveEntry Entry, string Name)
        {
            if (Entry.Length > 4L * 1024 * 1024)
                return null;
            var Content = ReadEntry(Entry);
            if (Content == null)
                return null;
            try
            {
                var Text = Encoding.UTF8.GetString(Content).Replace("\r\n", "\n").Replace('\r', '\n');
                var Lines = Text.Split('\n');
                return AndroidTransferList.ParseLines(Name, Lines);
            }
            catch
            {
                return null;
            }
        }

        private static List<(string BaseName, bool Brotli, ZipArchiveEntry Data, ZipArchiveEntry Transfer, AndroidTransferList List)>
            FindPairs(ZipArchive Archive)
        {
            var Map = new Dictionary<string, ZipArchiveEntry>(StringComparer.OrdinalIgnoreCase);
            foreach (var Entry in Archive.Entries)
            {
                if (IsDirectory(Entry))
                    continue;
                var Name = Normalize(Entry.FullName);
                if (Name.Length == 0)
                    continue;
                if (!Map.ContainsKey(Name))
                    Map[Name] = Entry;
            }

            var Result = new List<(string, bool, ZipArchiveEntry, ZipArchiveEntry, AndroidTransferList)>();
            var Seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var Entry in Archive.Entries)
            {
                if (IsDirectory(Entry))
                    continue;
                var Name = Normalize(Entry.FullName);
                if (!TryBlockName(Name, out bool Brotli, out string BaseName))
                    continue;
                if (Brotli && Seen.Contains(BaseName))
                    continue;
                if (!Seen.Add(BaseName))
                    continue;
                var TransferName = BaseName + ".transfer.list";
                if (!Map.TryGetValue(TransferName, out var TransferEntry))
                    continue;
                var Transfer = ParseTransfer(TransferEntry, TransferName);
                if ((Transfer == null) || !Transfer.Valid || !Transfer.Readable || (Transfer.OutputSize <= 0))
                    continue;
                Result.Add((BaseName, Brotli, Entry, TransferEntry, Transfer));
            }
            return Result;
        }

        public override bool DetectArchive(ImageData Data)
        {
            if ((Data == null) || (Data.Length < 22))
                return false;
            byte[] Raw = Data.RawOrNull;
            if (Raw == null)
            {
                if (!Data.CanMaterialize)
                    return false;
                try { Raw = Data.ReadArray(0, Data.Length); }
                catch { return false; }
            }
            if ((Raw.Length < 4) || ((ReadU32(Raw, 0) != 0x04034B50u) && (ReadU32(Raw, 0) != 0x06054B50u)))
                return false;
            try
            {
                using (var Stream = new MemoryStream(Raw, false))
                using (var Zip = new ZipArchive(Stream, ZipArchiveMode.Read, false))
                {
                    return FindPairs(Zip).Count > 0;
                }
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
                Error = "cannot open Android OTA ZIP: " + E.Message;
                return null;
            }
        }

        private static byte[] BuildImage(ZipArchiveEntry DataEntry, AndroidTransferList Transfer, bool Brotli)
        {
            var Raw = ReadEntry(DataEntry);
            if (Raw == null)
                return null;
            try
            {
                using (var Store = new AndroidDataStore(Transfer, Raw, null, Brotli))
                {
                    if (Store.Length > Int32.MaxValue)
                        return null;
                    var Result = new byte[(int)Store.Length];
                    long Done = 0;
                    while (Done < Result.LongLength)
                    {
                        int Want = (int)Math.Min(1L << 20, Result.LongLength - Done);
                        Store.Read(Done, Result, (int)Done, Want);
                        Done += Want;
                    }
                    return Result;
                }
            }
            catch
            {
                return null;
            }
        }

        private static uint ReadU32(byte[] Data, long Offset) =>
            (uint)(Data[Offset] | (Data[Offset + 1] << 8) | (Data[Offset + 2] << 16) | (Data[Offset + 3] << 24));

        private sealed class Reader : IArchive
        {
            private readonly MemoryStream Stream;
            private readonly ZipArchive Zip;
            private readonly List<ArchiveEntry> Items = new List<ArchiveEntry>();

            public Reader(byte[] Data)
            {
                Stream = new MemoryStream(Data, false);
                Zip = new ZipArchive(Stream, ZipArchiveMode.Read, false);

                var Used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var Entry in Zip.Entries)
                {
                    var Name = Normalize(Entry.FullName);
                    if (Name.Length == 0)
                        continue;
                    var Dir = IsDirectory(Entry);
                    var EntryName = Dir ? Name.TrimEnd('/') : Name;
                    if (EntryName.Length == 0 || !Used.Add(EntryName))
                        continue;
                    var Captured = Entry;
                    Items.Add(new ArchiveEntry
                    {
                        Name = EntryName,
                        Size = Dir ? 0 : Entry.Length,
                        IsDirectory = Dir,
                        Reader = Dir ? null : new Func<byte[]>(() => ReadEntry(Captured))
                    });
                }

                foreach (var Pair in FindPairs(Zip))
                {
                    var ImageName = Pair.BaseName + ".img";
                    if (!Used.Add(ImageName))
                        continue;
                    var DataEntry = Pair.Data;
                    var Transfer = Pair.List;
                    var Brotli = Pair.Brotli;
                    Items.Add(new ArchiveEntry
                    {
                        Name = ImageName,
                        Size = Transfer.OutputSize,
                        IsDirectory = false,
                        Reader = new Func<byte[]>(() => BuildImage(DataEntry, Transfer, Brotli))
                    });
                }
            }

            public IEnumerable<ArchiveEntry> Entries => Items;

            public void Dispose()
            {
                try { Zip.Dispose(); } catch { }
                try { Stream.Dispose(); } catch { }
            }
        }
    }
}
