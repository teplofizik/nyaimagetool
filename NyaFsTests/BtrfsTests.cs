using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Types;
using NyaFs.ImageFormat.Elements.Fs;
using NyaFsBtrfs;
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using Xunit;
using FDir = NyaFs.Filesystem.Universal.Items.Dir;
using FFile = NyaFs.Filesystem.Universal.Items.File;
using FLink = NyaFs.Filesystem.Universal.Items.SymLink;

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
            Assert.True(Plugin.SupportWrite);

            var Fs = new LinuxFilesystem();
            Plugin.GetFilesystemReader(Data).ReadToFs(Fs);

            Assert.Equal(0x1EDu, Fs.Fs.Root.Mode);
            Assert.True(Fs.Fs.Root.Items.Count > 0);

            var Small = FindFile(Fs.Fs.Root, "small.txt");
            Assert.NotNull(Small);
            Assert.Equal("small file", System.Text.Encoding.ASCII.GetString(Small.Content));
        }

        private static LinuxFilesystem WriterTree()
        {
            var Fs = new LinuxFilesystem();
            Fs.Fs.Root.Mode = 0x1ED;
            Fs.Fs.Root.User = 0;
            Fs.Fs.Root.Group = 0;
            Fs.Fs.Root.Xattrs["user.rootattr"] =
                System.Text.Encoding.ASCII.GetBytes("root value");

            var Hello = new FFile("hello.txt", 0, 0, 0x1A4,
                System.Text.Encoding.ASCII.GetBytes("hello btrfs"));
            Hello.Xattrs["user.note"] = System.Text.Encoding.ASCII.GetBytes("hello xattr");
            Hello.Xattrs["user.empty"] = Array.Empty<byte>();
            Fs.Fs.Root.Items.Add(Hello);
            Fs.Fs.Root.Items.Add(new FFile("empty.txt", 0, 0, 0x1A4, Array.Empty<byte>()));
            Fs.Fs.Root.Items.Add(new FFile("big.bin", 0, 0, 0x1A4,
                Enumerable.Range(0, 70000).Select(I => (byte)((I * 13 + 7) & 0xFF)).ToArray()));
            Fs.Fs.Root.Items.Add(new FLink("link", 0, 0, 0x1FF, "hello.txt"));

            var Dir = new FDir("dir", 0, 0, 0x1ED);
            Dir.Xattrs["user.dirattr"] = System.Text.Encoding.ASCII.GetBytes("dir value");
            Dir.Items.Add(new FFile("dir/a.txt", 0, 0, 0x1A4,
                System.Text.Encoding.ASCII.GetBytes("aaa")));
            Dir.Items.Add(new FFile("dir/b.txt", 0, 0, 0x1A4,
                System.Text.Encoding.ASCII.GetBytes("bbb")));
            Fs.Fs.Root.Items.Add(Dir);

            Fs.Fs.Root.Items.Add(new NyaFs.Filesystem.Universal.Items.Char("chardev", 0, 0, 0x1A4)
            {
                Major = 1,
                Minor = 3
            });
            Fs.Fs.Root.Items.Add(new NyaFs.Filesystem.Universal.Items.Fifo("pipe", 0, 0, 0x1A4));
            return Fs;
        }

        private static void VerifyWriterTree(byte[] Data)
        {
            Assert.True(BtrfsReader.IsBtrfs(Data));
            var Reader = new BtrfsReader(Data);
            Assert.True(Reader.IsComplete);

            Assert.Equal("hello btrfs", System.Text.Encoding.ASCII.GetString(
                Reader.Read("/hello.txt")));
            Assert.Empty(Reader.Read("/empty.txt"));

            var Big = Reader.Read("/big.bin");
            Assert.NotNull(Big);
            Assert.Equal(70000, Big.Length);
            for (int I = 0; I < Big.Length; I++)
                Assert.Equal((byte)((I * 13 + 7) & 0xFF), Big[I]);

            Assert.Equal("aaa", System.Text.Encoding.ASCII.GetString(Reader.Read("/dir/a.txt")));
            Assert.Equal("bbb", System.Text.Encoding.ASCII.GetString(Reader.Read("/dir/b.txt")));
            Assert.Equal("hello.txt", Reader.ReadLink("/link"));

            var Device = Reader.ReadDevice("/chardev");
            Assert.NotNull(Device);
            Assert.Equal(1u, Device.Major);
            Assert.Equal(3u, Device.Minor);

            var Root = Reader.ReadDir("/");
            Assert.Equal(7, Root.Length);
            var Fifo = FindEntryByPath(Root, "/pipe");
            Assert.NotNull(Fifo);
            Assert.Equal(FilesystemItemType.Fifo, Fifo.NodeType);
            Assert.Equal(FilesystemItemType.Character, FindEntryByPath(Root, "/chardev").NodeType);

            var Hello = FindEntryByPath(Root, "/hello.txt");
            Assert.NotNull(Hello);
            Assert.NotNull(Hello.Xattrs);
            Assert.Equal("hello xattr", System.Text.Encoding.ASCII.GetString(
                Hello.Xattrs["user.note"]));
            Assert.Empty(Hello.Xattrs["user.empty"]);

            var DirEntry = FindEntryByPath(Root, "/dir");
            Assert.Equal("dir value", System.Text.Encoding.ASCII.GetString(
                DirEntry.Xattrs["user.dirattr"]));

            var RootXattrs = Reader.GetRootXattrs();
            Assert.NotNull(RootXattrs);
            Assert.Equal("root value", System.Text.Encoding.ASCII.GetString(
                RootXattrs["user.rootattr"]));
        }

        private static FilesystemEntry FindEntryByPath(FilesystemEntry[] Entries, string Path)
        {
            foreach (var Entry in Entries)
                if (Entry.Path == Path)
                    return Entry;
            return null;
        }

        [Fact]
        public void Btrfs_WriterRoundTrip()
        {
            var Fs = WriterTree();
            Fs.FsSize = 16L << 20;

            var Writer = new BtrfsWriter(Fs.FsSize, "NYABTRFS", 4096);
            Assert.True(Writer.CheckFilesystem(Fs));
            Writer.WriteFs(Fs);
            var Data = Writer.RawStream;

            Assert.Equal(16L << 20, Data.LongLength);
            Assert.Equal(0x4D5F53665248425FUL, BitConverter.ToUInt64(Data, 0x10040));
            Assert.Equal(4096u, BitConverter.ToUInt32(Data, 0x10094));
            Assert.Equal(0x345UL, BitConverter.ToUInt64(Data, 0x100BC));
            Assert.Equal("NYABTRFS", System.Text.Encoding.ASCII.GetString(Data, 0x10000 + 299, 8));

            VerifyWriterTree(Data);
        }

        [Fact]
        public void Btrfs_WriterMirrorAndLargeData()
        {
            var Content = new byte[60_000_000];
            for (int I = 0; I < Content.Length; I++)
                Content[I] = (byte)((I * 17 + 5) & 0xFF);

            var Fs = new LinuxFilesystem();
            Fs.FsSize = 80L << 20;
            var Big = new FFile("big.bin", 0, 0, 0x1A4, Content);
            Big.Xattrs["user.size"] = System.Text.Encoding.ASCII.GetBytes("big");
            Fs.Fs.Root.Items.Add(Big);

            var Writer = new BtrfsWriter(Fs.FsSize, "MIRROR", 4096);
            Assert.True(Writer.CheckFilesystem(Fs));
            Writer.WriteFs(Fs);
            var Data = Writer.RawStream;

            const int Mirror = 0x4000000;
            Assert.Equal(80L << 20, Data.LongLength);
            Assert.Equal(0x4D5F53665248425FUL, BitConverter.ToUInt64(Data, Mirror + 0x40));
            Assert.Equal((ulong)Mirror, BitConverter.ToUInt64(Data, Mirror + 0x30));
            Assert.Equal(BtrfsTreeReader.Crc32c(Data, Mirror + 32, 4096 - 32),
                BitConverter.ToUInt32(Data, Mirror));

            var Reader = new BtrfsReader(Data);
            Assert.True(Reader.IsComplete);
            var Read = Reader.Read("/big.bin");
            Assert.NotNull(Read);
            Assert.Equal(Content.LongLength, Read.LongLength);
            Assert.Equal(Sha256(Content), Sha256(Read));

            var Entries = Reader.ReadDir("/");
            var BigEntry = FindEntryByPath(Entries, "/big.bin");
            Assert.NotNull(BigEntry);
            Assert.Equal("big", System.Text.Encoding.ASCII.GetString(
                BigEntry.Xattrs["user.size"]));
        }

        [Fact]
        public void Btrfs_WriterRejects16kNodes()
        {
            var Fs = WriterTree();
            Fs.FsSize = 16L << 20;

            Assert.Throws<ArgumentOutOfRangeException>(
                () => new BtrfsWriter(Fs.FsSize, "BIG", 16384));

            var Plugin = new BtrfsFilesystemPlugin();
            Fs.SetFilesystemOption("btrfs", "nodesize", "16384");
            Assert.False(Plugin.CheckFilesystem(Fs));
        }

        [Fact]
        public void Btrfs_WriterRejectsUnsupported()
        {
            var LongName = WriterTree();
            LongName.Fs.Root.Items.Add(new FFile(new string('x', 256), 0, 0, 0x1A4,
                new byte[1]));
            Assert.False(new BtrfsWriter(16L << 20).CheckFilesystem(LongName));

            var Small = WriterTree();
            Small.FsSize = 4L << 20;
            Assert.False(new BtrfsWriter(Small.FsSize).CheckFilesystem(Small));

            Assert.False(new BtrfsWriter(16L << 20, new string('l', 256))
                .CheckFilesystem(WriterTree()));

            var Plugin = new BtrfsFilesystemPlugin();
            var BadNode = WriterTree();
            BadNode.FsSize = 16L << 20;
            BadNode.SetFilesystemOption("btrfs", "nodesize", "12345");
            Assert.False(Plugin.CheckFilesystem(BadNode));

            var BigXattr = WriterTree();
            BigXattr.Fs.Root.Items[0].Xattrs["user.big"] = new byte[4000];
            Assert.False(new BtrfsWriter(16L << 20).CheckFilesystem(BigXattr));
        }

        [Theory]
        [InlineData(BtrfsCompression.Zlib)]
        [InlineData(BtrfsCompression.Lzo)]
        [InlineData(BtrfsCompression.Zstd)]
        public void Btrfs_WriterCompression(BtrfsCompression Compression)
        {
            var Fs = WriterTree();
            Fs.FsSize = 16L << 20;

            var Writer = new BtrfsWriter(Fs.FsSize, "COMPRESS", 4096, Compression);
            Assert.True(Writer.CheckFilesystem(Fs));
            Writer.WriteFs(Fs);
            var Data = Writer.RawStream;

            Assert.True(BtrfsReader.IsBtrfs(Data));
            var Reader = new BtrfsReader(Data);
            Assert.True(Reader.IsComplete);
            Assert.Equal("hello btrfs", System.Text.Encoding.ASCII.GetString(
                Reader.Read("/hello.txt")));

            var Big = Reader.Read("/big.bin");
            Assert.NotNull(Big);
            Assert.Equal(70000, Big.Length);
            for (int I = 0; I < Big.Length; I++)
                Assert.Equal((byte)((I * 13 + 7) & 0xFF), Big[I]);

            var Dir = Reader.Read("/dir");
            Assert.Equal("aaa", System.Text.Encoding.ASCII.GetString(
                Reader.Read("/dir/a.txt")));
        }

        [Fact]
        public void Btrfs_DiffersWithCompression()
        {
            var Fs = new LinuxFilesystem();
            Fs.FsSize = 16L << 20;
            var Text = new byte[200000];
            for (int I = 0; I < Text.Length; I++)
                Text[I] = (byte)('a' + (I % 10));
            Fs.Fs.Root.Items.Add(new FFile("text.bin", 0, 0, 0x1A4, Text));

            var Plain = new BtrfsWriter(Fs.FsSize, "PLAIN", 4096,
                BtrfsCompression.None);
            Assert.True(Plain.CheckFilesystem(Fs));
            Plain.WriteFs(Fs);

            var Packed = new BtrfsWriter(Fs.FsSize, "PACKED", 4096,
                BtrfsCompression.Zlib);
            Assert.True(Packed.CheckFilesystem(Fs));
            Packed.WriteFs(Fs);

            Assert.Equal(Plain.RawStream.LongLength, Packed.RawStream.LongLength);
            Assert.Equal(Sha256(Text), Sha256(new BtrfsReader(Packed.RawStream)
                .Read("/text.bin")));
        }

        [Fact]
        public void Btrfs_StoreViaPipeline()
        {
            var Previous = NyaFs.ImageFormat.Plugins.PluginHost.Current;
            var Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(),
                "nyafs_btrfs_store.img");
            try
            {
                var Parser = new NyaFs.Processor.Scripting.ScriptParser(
                    new NyaFs.Processor.Scripting.ScriptBaseAll());
                var Proc = new NyaFs.Processor.ImageProcessor(Parser, new string[0]);
                Proc.Plugins.Load(new BtrfsFilesystemPlugin());

                var Fs = WriterTree();
                Fs.FsSize = 16L << 20;
                Proc.SetFs(Fs);

                Proc.Process(Parser.ParseScript("t", new[]
                {
                    "set ramfs btrfs.label PIPEBTRFS",
                    "store \"" + Path + "\" ramfs btrfs"
                }));

                var Data = System.IO.File.ReadAllBytes(Path);
                Assert.True(BtrfsReader.IsBtrfs(Data));
                Assert.Equal("PIPEBTRFS", System.Text.Encoding.ASCII.GetString(
                    Data, 0x10000 + 299, 9));

                var Reader = new BtrfsReader(Data);
                Assert.Equal("hello btrfs", System.Text.Encoding.ASCII.GetString(
                    Reader.Read("/hello.txt")));
                Assert.Equal("bbb", System.Text.Encoding.ASCII.GetString(
                    Reader.Read("/dir/b.txt")));
            }
            finally
            {
                NyaFs.ImageFormat.Plugins.PluginHost.SetCurrent(Previous);
                if (System.IO.File.Exists(Path))
                    System.IO.File.Delete(Path);
            }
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
