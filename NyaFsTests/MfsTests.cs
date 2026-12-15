using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Types;
using NyaFs.ImageFormat.Elements.Fs;
using NyaFs.Processor;
using NyaFs.Processor.Scripting;
using NyaFsAncientFs;
using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Xunit;
using FDir = NyaFs.Filesystem.Universal.Items.Dir;
using FFile = NyaFs.Filesystem.Universal.Items.File;
using FLink = NyaFs.Filesystem.Universal.Items.SymLink;
using FChar = NyaFs.Filesystem.Universal.Items.Char;

namespace NyaFsTests
{
    public class MfsTests
    {
        private static byte[] ReadFixture(string Name)
        {
            var Path = System.IO.Path.Combine(AppContext.BaseDirectory, "Fixtures", Name);
            if (!File.Exists(Path))
                return null;

            using (var Stream = File.OpenRead(Path))
            using (var Gzip = new GZipStream(Stream, CompressionMode.Decompress))
            using (var Output = new MemoryStream())
            {
                Gzip.CopyTo(Output);
                return Output.ToArray();
            }
        }

        [Fact]
        public void Mfs_ReadSample()
        {
            var Data = ReadFixture("mfs_sample.img.gz");
            if (Data == null)
                return;

            Assert.True(MfsReader.IsMfs(Data));
            var Reader = new MfsReader(Data);
            var Root = Reader.ReadDir("/");
            Assert.Equal(3, Root.Length);
            Assert.Contains(Root, E => E.ShortName == "HELLO.TXT");
            Assert.Contains(Root, E => E.ShortName == "BIG.BIN");
            Assert.Contains(Root, E => E.ShortName == "A.TXT");

            Assert.Equal("hello mfs\n", System.Text.Encoding.ASCII.GetString(Reader.Read("/HELLO.TXT")));
            Assert.Equal("aaa\n", System.Text.Encoding.ASCII.GetString(Reader.Read("/A.TXT")));
            Assert.Equal(4000, Reader.Read("/BIG.BIN").Length);
            Assert.Equal("3933f303ec65329941f26857de97b8ef7362018a5c7641c0d0386c03900d3b9f",
                Convert.ToHexString(SHA256.HashData(Reader.Read("/BIG.BIN"))).ToLowerInvariant());
        }

        [Fact]
        public void Mfs_Loads_Via_Pipeline()
        {
            var Data = ReadFixture("mfs_sample.img.gz");
            if (Data == null)
                return;

            var Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "nyafs_mfs_sample.mfs");
            File.WriteAllBytes(Path, Data);
            var Previous = NyaFs.ImageFormat.Plugins.PluginHost.Current;
            try
            {
                var Parser = new ScriptParser(new ScriptBaseAll());
                var Proc = new ImageProcessor(Parser, new string[0]);
                Proc.Plugins.Load(new MfsFilesystemPlugin());

                Proc.Process(Parser.ParseScript("t", new[] { "load \"" + Path + "\"" }));

                var Fs = Proc.GetFs();
                Assert.NotNull(Fs);
                Assert.True(Fs.Loaded);
                Assert.Equal("mfs", Fs.FilesystemFormat);
                Assert.NotNull(Fs.GetElement("BIG.BIN"));
            }
            finally
            {
                File.Delete(Path);
                NyaFs.ImageFormat.Plugins.PluginHost.SetCurrent(Previous);
            }
        }

        private static byte[] Pattern(int Length) =>
            Enumerable.Range(0, Length).Select(I => (byte)((I * 7 + 3) & 0xFF)).ToArray();

        private static LinuxFilesystem SampleTree(int NameLength)
        {
            var Fs = new LinuxFilesystem();
            Fs.Fs.Root.Items.Add(new FFile("HELLO.TXT", 0, 0, 0x1A4,
                Encoding.ASCII.GetBytes("hello mfs\n")));
            Fs.Fs.Root.Items.Add(new FFile("EMPTY.DAT", 0, 0, 0x1A4, Array.Empty<byte>()));
            Fs.Fs.Root.Items.Add(new FFile("BIG.BIN", 0, 0, 0x1A4, Pattern(40000)));
            Fs.Fs.Root.Items.Add(new FFile("RO.TXT", 0, 0, 0x124,
                Encoding.ASCII.GetBytes("read only\n")));
            Fs.Fs.Root.Items.Add(new FFile(new string('n', NameLength), 0, 0, 0x1A4,
                Encoding.ASCII.GetBytes("long")));
            return Fs;
        }

        [Fact]
        public void Mfs_WriterRoundTrip()
        {
            var Fs = SampleTree(255);
            Fs.FsSize = 400L * 1024;

            var Writer = new MfsWriter(Fs.FsSize, "TESTVOL");
            Assert.True(Writer.CheckFilesystem(Fs));
            Writer.WriteFs(Fs);
            var Data = Writer.RawStream;

            Assert.Equal(400L * 1024, Data.Length);
            Assert.True(MfsReader.IsMfs(Data));

            Assert.Equal(0xD2D7, Be16(Data, 1024));
            Assert.Equal(5, Be16(Data, 1024 + 12));
            Assert.True(Be16(Data, 1024 + 14) >= 3);
            int DirCount = Be16(Data, 1024 + 16);
            int AlBlSt = Be16(Data, 1024 + 28);
            Assert.Equal(Be16(Data, 1024 + 14) + DirCount, AlBlSt);
            Assert.Equal(512u, Be32(Data, 1024 + 20));
            Assert.Equal("TESTVOL", Encoding.ASCII.GetString(Data, 1024 + 37, Data[1024 + 36]));

            var Reader = new MfsReader(Data);
            var Root = Reader.ReadDir("/");
            Assert.Equal(5, Root.Length);
            Assert.Equal("hello mfs\n", Encoding.ASCII.GetString(Reader.Read("/HELLO.TXT")));
            Assert.Equal(0, Reader.Read("/EMPTY.DAT").Length);
            Assert.Equal(Pattern(40000), Reader.Read("/BIG.BIN"));
            Assert.Equal("read only\n", Encoding.ASCII.GetString(Reader.Read("/RO.TXT")));
            Assert.Equal("long", Encoding.ASCII.GetString(
                Reader.Read("/" + new string('n', 255))));
            Assert.Equal(0x124u, Root.First(E => E.ShortName == "RO.TXT").Mode);
            Assert.Equal(0x1A4u, Root.First(E => E.ShortName == "HELLO.TXT").Mode);
        }

        [Fact]
        public void Mfs_WriterRejectsUnsupported()
        {
            var Dir = new LinuxFilesystem();
            Dir.Fs.Root.Items.Add(new FDir("dir", 0, 0, 0x1ED));
            Assert.False(new MfsWriter(400 * 1024).CheckFilesystem(Dir));

            var Symlink = new LinuxFilesystem();
            Symlink.Fs.Root.Items.Add(new FLink("link", 0, 0, 0x1FF, "hello.txt"));
            Assert.False(new MfsWriter(400 * 1024).CheckFilesystem(Symlink));

            var Device = new LinuxFilesystem();
            Device.Fs.Root.Items.Add(new FChar("dev", 0, 0, 0x1A4) { Major = 1, Minor = 3 });
            Assert.False(new MfsWriter(400 * 1024).CheckFilesystem(Device));

            var LongName = new LinuxFilesystem();
            LongName.Fs.Root.Items.Add(new FFile(new string('x', 256), 0, 0, 0x1A4, new byte[1]));
            Assert.False(new MfsWriter(400 * 1024).CheckFilesystem(LongName));

            var Plugin = new MfsFilesystemPlugin();
            var VolumeName = new LinuxFilesystem();
            VolumeName.FsSize = 400 * 1024;
            VolumeName.SetFilesystemOption("mfs", "name", new string('v', 28));
            Assert.False(Plugin.CheckFilesystem(VolumeName));
        }

        [Fact]
        public void Mfs_WriterRebuildsRealFixture()
        {
            var Fixture = ReadFixture("mfs_sample.img.gz");
            if (Fixture == null)
                return;

            var Source = new MfsReader(Fixture);
            var Fs = new LinuxFilesystem();
            foreach (var Entry in Source.ReadDir("/"))
                Fs.Fs.Root.Items.Add(new FFile(Entry.ShortName, 0, 0, Entry.Mode,
                    Source.Read("/" + Entry.ShortName)));
            Fs.FsSize = Fixture.Length;

            string Name = Encoding.ASCII.GetString(Fixture, 1024 + 37, Fixture[1024 + 36]);
            var Writer = new MfsWriter(Fs.FsSize, Name);
            Assert.True(Writer.CheckFilesystem(Fs));
            Writer.WriteFs(Fs);
            var Rebuilt = new MfsReader(Writer.RawStream);

            var Expected = Source.ReadDir("/");
            var Actual = Rebuilt.ReadDir("/");
            Assert.Equal(Expected.Length, Actual.Length);
            foreach (var Entry in Expected)
            {
                Assert.Contains(Actual, E => E.ShortName == Entry.ShortName);
                Assert.Equal(Source.Read("/" + Entry.ShortName),
                    Rebuilt.Read("/" + Entry.ShortName));
            }

            Assert.Equal("hello mfs\n",
                Encoding.ASCII.GetString(Rebuilt.Read("/HELLO.TXT")));
            Assert.Equal(4000, Rebuilt.Read("/BIG.BIN").Length);
        }

        [Fact]
        public void Mfs_StoreViaPipeline()
        {
            var Previous = NyaFs.ImageFormat.Plugins.PluginHost.Current;
            var Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(),
                "nyafs_mfs_pipeline.mfs");
            try
            {
                var Parser = new ScriptParser(new ScriptBaseAll());
                var Proc = new ImageProcessor(Parser, new string[0]);
                Proc.Plugins.Load(new MfsFilesystemPlugin());
                var Fs = SampleTree(20);
                Fs.FsSize = 400L * 1024;
                Proc.SetFs(Fs);

                Proc.Process(Parser.ParseScript("t", new[]
                {
                    "set ramfs mfs.name PIPEVOL",
                    "store \"" + Path + "\" ramfs mfs"
                }));

                var Data = File.ReadAllBytes(Path);
                Assert.True(MfsReader.IsMfs(Data));
                Assert.Equal("PIPEVOL", Encoding.ASCII.GetString(Data, 1024 + 37, Data[1024 + 36]));

                var Reader = new MfsReader(Data);
                Assert.Equal(Pattern(40000), Reader.Read("/BIG.BIN"));
            }
            finally
            {
                NyaFs.ImageFormat.Plugins.PluginHost.SetCurrent(Previous);
                if (File.Exists(Path))
                    File.Delete(Path);
            }
        }

        private static ushort Be16(byte[] Data, int Offset) =>
            (ushort)((Data[Offset] << 8) | Data[Offset + 1]);

        private static uint Be32(byte[] Data, int Offset) =>
            ((uint)Data[Offset] << 24) | ((uint)Data[Offset + 1] << 16) |
            ((uint)Data[Offset + 2] << 8) | Data[Offset + 3];
    }
}
