using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Types;
using NyaFs.ImageFormat.Elements.Fs;
using NyaFsBtrfs;
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using Xunit;

namespace NyaFsTests
{
    public class BtrfsTests
    {
        private static readonly Dictionary<string, byte[]> Cache = new();

        private static string FixtureDir => Path.Combine(AppContext.BaseDirectory,
            "Fixtures", "btrfs");

        private static byte[] LoadImage(string Name)
        {
            lock (Cache)
            {
                if (Cache.TryGetValue(Name, out var Cached))
                    return Cached;
            }

            var PathName = Path.Combine(FixtureDir, Name + ".gz");
            using var File = System.IO.File.OpenRead(PathName);
            using var Gzip = new GZipStream(File, CompressionMode.Decompress);
            using var Output = new MemoryStream();
            Gzip.CopyTo(Output);
            var Data = Output.ToArray();

            lock (Cache)
                Cache[Name] = Data;
            return Data;
        }

        private static JsonElement LoadManifest(string Image)
        {
            using var Doc = JsonDocument.Parse(System.IO.File.ReadAllBytes(
                Path.Combine(FixtureDir, "manifest.json")));
            return Doc.RootElement.GetProperty(Image).GetProperty("entries").Clone();
        }

        private static string Sha256(byte[] Data)
        {
            using var Sha = SHA256.Create();
            return Convert.ToHexString(Sha.ComputeHash(Data)).ToLowerInvariant();
        }

        private static Dictionary<string, FilesystemEntry[]> ReadAll(BtrfsReader Reader)
        {
            var Result = new Dictionary<string, FilesystemEntry[]>(StringComparer.Ordinal);
            var Pending = new Stack<string>();
            Pending.Push("/");

            while (Pending.Count > 0)
            {
                var Dir = Pending.Pop();
                var Entries = Reader.ReadDir(Dir);
                Result[Dir] = Entries;
                foreach (var Entry in Entries)
                    if (Entry.NodeType == FilesystemItemType.Directory)
                        Pending.Push(Entry.Path);
            }

            return Result;
        }

        private static FilesystemEntry FindEntry(Dictionary<string, FilesystemEntry[]> Dirs,
            string Path)
        {
            int Pos = Path.LastIndexOf('/');
            string Parent = Pos <= 0 ? "/" : Path.Substring(0, Pos);
            if (!Dirs.TryGetValue(Parent, out var Entries))
                return null;

            foreach (var Entry in Entries)
                if (Entry.Path == Path)
                    return Entry;
            return null;
        }

        private static void VerifyManifest(byte[] Data, string Image)
        {
            Assert.True(BtrfsReader.IsBtrfs(Data));

            var Reader = new BtrfsReader(Data);
            var Dirs = ReadAll(Reader);
            var Entries = LoadManifest(Image);

            int Checked = 0;
            foreach (var Entry in Entries.EnumerateArray())
            {
                string Path = Entry.GetProperty("path").GetString();
                string Type = Entry.GetProperty("type").GetString();
                uint Mode = Entry.GetProperty("mode").GetUInt32();

                if (Type == "dir")
                {
                    Assert.True(Dirs.ContainsKey(Path), "missing directory " + Path);
                    var Found = FindEntry(Dirs, Path);
                    Assert.NotNull(Found);
                    Assert.Equal(Mode, Found.HexMode);
                }
                else
                {
                    var Found = FindEntry(Dirs, Path);
                    Assert.True(Found != null, "missing entry " + Path);
                    Assert.Equal(Mode, Found.HexMode);

                    if (Type == "file")
                    {
                        uint Size = Entry.GetProperty("size").GetUInt32();
                        string Hash = Entry.GetProperty("sha256").GetString();
                        var Content = Reader.Read(Path);
                        Assert.True(Content != null, "no content " + Path);
                        Assert.Equal(Size, (uint)Content.Length);
                        Assert.Equal(Hash, Sha256(Content));
                        Assert.Equal(Size, Found.Size);
                    }
                    else if (Type == "link")
                    {
                        Assert.Equal(FilesystemItemType.SymLink, Found.NodeType);
                        Assert.Equal(Entry.GetProperty("target").GetString(), Reader.ReadLink(Path));
                    }
                    else if (Type == "char")
                    {
                        Assert.Equal(FilesystemItemType.Character, Found.NodeType);
                        var Device = Reader.ReadDevice(Path);
                        Assert.NotNull(Device);
                        Assert.Equal(Entry.GetProperty("major").GetUInt32(), Device.Major);
                        Assert.Equal(Entry.GetProperty("minor").GetUInt32(), Device.Minor);
                    }
                    else
                    {
                        Assert.Fail("unsupported manifest type " + Type);
                    }
                }
                Checked++;
            }

            Assert.True(Checked > 0);
            Assert.True(Reader.IsComplete);
        }

        [Fact]
        public void Btrfs_BasicImage()
        {
            var Data = LoadImage("btrfs-basic.img");
            Assert.Equal(128L * 1024 * 1024, Data.LongLength);

            var Reader = new BtrfsReader(Data);
            Assert.Equal("", Reader.VolumeName);
            Assert.Equal(128L * 1024 * 1024, Reader.VolumeBytes);
            Assert.True(Reader.TryGetRootFsItem(out uint User, out uint Group, out uint Mode));
            Assert.Equal(0u, User);
            Assert.Equal(0u, Group);
            Assert.Equal(0x1EDu, Mode);

            VerifyManifest(Data, "basic");
        }

        [Fact]
        public void Btrfs_MixedCompressionImage()
        {
            var Data = LoadImage("btrfs-mixed.img");
            Assert.Equal(32L * 1024 * 1024, Data.LongLength);

            var Reader = new BtrfsReader(Data);
            Assert.True(Reader.IsComplete);

            // zlib, LZO and zstd extents must all decode to the source bytes.
            VerifyManifest(Data, "mixed");
        }

        [Fact]
        public void Btrfs_DetectRejectsForeignData()
        {
            var Random = new byte[0x20000];
            new Random(7).NextBytes(Random);
            Assert.False(BtrfsReader.IsBtrfs(Random));

            var Short = new byte[0x1000];
            Assert.False(BtrfsReader.IsBtrfs(Short));
            Assert.False(BtrfsReader.IsBtrfs(null));

            var Data = LoadImage("btrfs-mixed.img");
            var Broken = (byte[])Data.Clone();
            Broken[0x10040] = 0;
            Assert.False(BtrfsReader.IsBtrfs(Broken));
        }

        [Fact]
        public void Btrfs_PluginReaderImportsFilesystem()
        {
            var Data = LoadImage("btrfs-mixed.img");
            var Plugin = new BtrfsFilesystemPlugin();

            Assert.True(Plugin.DetectFilesystem(new NyaFs.ImageFormat.ImageData(Data)));
            Assert.True(Plugin.SupportRead);
            Assert.False(Plugin.SupportWrite);

            var Fs = new LinuxFilesystem();
            Plugin.GetFilesystemReader(Data).ReadToFs(Fs);

            Assert.Equal(0x1EDu, Fs.Fs.Root.Mode);
            Assert.True(Fs.Fs.Root.Items.Count > 0);

            var Small = FindFile(Fs.Fs.Root, "small.txt");
            Assert.NotNull(Small);
            Assert.Equal("small file", System.Text.Encoding.ASCII.GetString(Small.Content));
        }

        private static NyaFs.Filesystem.Universal.Items.File FindFile(
            NyaFs.Filesystem.Universal.Items.Dir Dir, string Name)
        {
            foreach (var Item in Dir.Items)
            {
                if (Item is NyaFs.Filesystem.Universal.Items.File File &&
                    File.ShortFilename == Name)
                    return File;

                if (Item is NyaFs.Filesystem.Universal.Items.Dir Sub)
                {
                    var Found = FindFile(Sub, Name);
                    if (Found != null)
                        return Found;
                }
            }
            return null;
        }
    }
}
