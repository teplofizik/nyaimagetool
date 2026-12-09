using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Types;
using NyaFs.ImageFormat.Elements.Fs;
using NyaFs.Processor;
using NyaFs.Processor.Scripting;
using NyaFsEducational;
using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Xunit;
using CBlock = NyaFs.Filesystem.Universal.Items.Block;
using CChar = NyaFs.Filesystem.Universal.Items.Char;
using FDir = NyaFs.Filesystem.Universal.Items.Dir;
using FFile = NyaFs.Filesystem.Universal.Items.File;
using FLink = NyaFs.Filesystem.Universal.Items.SymLink;

namespace NyaFsTests
{
    public class Xv6Tests
    {
        private static byte[] ReadFixture(string Name)
        {
            var Path = System.IO.Path.Combine(AppContext.BaseDirectory, "Fixtures", "xv6", Name);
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

        private static byte[] Pattern(int Length) =>
            Enumerable.Range(0, Length).Select(I => (byte)((I * 11 + 5) & 0xFF)).ToArray();

        [Fact]
        public void Xv6_ReadSample()
        {
            var Data = ReadFixture("fs.img.gz");
            if (Data == null)
                return;

            Assert.True(Xv6FsReader.IsXv6(Data));
            var Reader = new Xv6FsReader(Data);
            Assert.Equal(1024, Reader.BlockBytes);

            var Root = Reader.ReadDir("/");
            Assert.Equal(3, Root.Length);
            Assert.Contains(Root, E => E.ShortName == "hello.txt");
            Assert.Contains(Root, E => E.ShortName == "big.bin");
            Assert.Contains(Root, E => E.ShortName == "empty.txt");

            Assert.Equal("hello xv6", Encoding.ASCII.GetString(Reader.Read("/hello.txt")));
            Assert.Equal(Pattern(5000), Reader.Read("/big.bin"));
            Assert.Equal(0, Reader.Read("/empty.txt").Length);
        }

        [Fact]
        public void Xv6_WriterMatchesMkfsByteForByte()
        {
            var Fixture = ReadFixture("fs.img.gz");
            if (Fixture == null)
                return;

            var Reader = new Xv6FsReader(Fixture);
            var Fs = new LinuxFilesystem();
            CopyDirectory(Reader, "/", Fs.Fs.Root);
            Fs.FsSize = Fixture.Length;

            var Writer = new Xv6FsWriter(Fixture.Length);
            Assert.True(Writer.CheckFilesystem(Fs));
            Writer.WriteFs(Fs);
            Assert.Equal(Fixture, Writer.RawStream);
        }

        private static LinuxFilesystem SampleTree()
        {
            var Fs = new LinuxFilesystem();
            Fs.Fs.Root.Items.Add(new FFile("hello.txt", 0, 0, 0x1A4,
                Encoding.ASCII.GetBytes("hello xv6")));
            Fs.Fs.Root.Items.Add(new FFile("empty.txt", 0, 0, 0x1A4, Array.Empty<byte>()));
            Fs.Fs.Root.Items.Add(new FFile(new string('n', 14), 0, 0, 0x1A4,
                Encoding.ASCII.GetBytes("long")));

            var Dir = new FDir("dir", 0, 0, 0x1ED);
            Dir.Items.Add(new FFile("dir/a.txt", 0, 0, 0x1A4, Encoding.ASCII.GetBytes("aaa")));
            Dir.Items.Add(new FFile("dir/b.txt", 0, 0, 0x1A4, Encoding.ASCII.GetBytes("bbb")));
            Fs.Fs.Root.Items.Add(Dir);

            // 20 blocks: direct plus the single indirect block.
            Fs.Fs.Root.Items.Add(new FFile("big.bin", 0, 0, 0x1A4, Pattern(20000)));
            Fs.Fs.Root.Items.Add(new CChar("console", 0, 0, 0x1A4) { Major = 1, Minor = 0 });
            return Fs;
        }

        [Fact]
        public void Xv6_WriterRoundTrip()
        {
            var Fs = SampleTree();
            Fs.FsSize = 2000L * 1024;

            var Writer = new Xv6FsWriter(Fs.FsSize);
            Assert.True(Writer.CheckFilesystem(Fs));
            Writer.WriteFs(Fs);
            var Data = Writer.RawStream;

            Assert.Equal(2000L * 1024, Data.Length);
            Assert.True(Xv6FsReader.IsXv6(Data));

            var Reader = new Xv6FsReader(Data);
            var Root = Reader.ReadDir("/");
            Assert.Equal(6, Root.Length);
            Assert.Equal("hello xv6", Encoding.ASCII.GetString(Reader.Read("/hello.txt")));
            Assert.Equal(0, Reader.Read("/empty.txt").Length);
            Assert.Equal(Pattern(20000), Reader.Read("/big.bin"));
            Assert.Equal("aaa", Encoding.ASCII.GetString(Reader.Read("/dir/a.txt")));
            Assert.Equal("bbb", Encoding.ASCII.GetString(Reader.Read("/dir/b.txt")));

            var Dev = Reader.ReadDevice("/console");
            Assert.NotNull(Dev);
            Assert.Equal(1u, Dev.Major);
            Assert.Equal(0u, Dev.Minor);
        }

        [Fact]
        public void Xv6_WriterWith512ByteBlocks()
        {
            var Fs = new LinuxFilesystem();
            Fs.Fs.Root.Items.Add(new FFile("hello.txt", 0, 0, 0x1A4,
                Encoding.ASCII.GetBytes("hello 512")));
            Fs.Fs.Root.Items.Add(new FFile("big.bin", 0, 0, 0x1A4, Pattern(50000)));
            Fs.FsSize = 2000L * 512;

            var Writer = new Xv6FsWriter(Fs.FsSize, 512);
            Assert.True(Writer.CheckFilesystem(Fs));
            Writer.WriteFs(Fs);
            var Data = Writer.RawStream;

            Assert.Equal(2000L * 512, Data.Length);
            Assert.True(Xv6FsReader.IsXv6(Data));

            var Reader = new Xv6FsReader(Data);
            Assert.Equal(512, Reader.BlockBytes);
            Assert.Equal("hello 512", Encoding.ASCII.GetString(Reader.Read("/hello.txt")));
            Assert.Equal(Pattern(50000), Reader.Read("/big.bin"));
        }

        [Fact]
        public void Xv6_WriterLimits()
        {
            var LongName = new LinuxFilesystem();
            LongName.Fs.Root.Items.Add(new FFile("abcdefghijklmno", 0, 0, 0x1A4, new byte[1]));
            Assert.False(new Xv6FsWriter(2000L * 1024).CheckFilesystem(LongName));

            var Many = new LinuxFilesystem();
            Many.Fs.Root.Items.Add(new FFile("a.txt", 0, 0, 0x1A4, new byte[1]));
            Many.Fs.Root.Items.Add(new FFile("b.txt", 0, 0, 0x1A4, new byte[1]));
            Assert.False(new Xv6FsWriter(2000L * 1024, 1024, 3).CheckFilesystem(Many));

            var Symlink = new LinuxFilesystem();
            Symlink.Fs.Root.Items.Add(new FLink("link", 0, 0, 0x1FF, "a.txt"));
            Assert.False(new Xv6FsWriter(2000L * 1024).CheckFilesystem(Symlink));

            // 12 direct + 256 indirect blocks in 1024-byte blocks.
            var Big = new LinuxFilesystem();
            Big.Fs.Root.Items.Add(new FFile("big.bin", 0, 0, 0x1A4,
                new byte[(12 + 256) * 1024 + 1]));
            Assert.False(new Xv6FsWriter(2000L * 1024).CheckFilesystem(Big));
        }

        private static void CopyDirectory(Xv6FsReader Source, string Path, FDir Target)
        {
            foreach (var Entry in Source.ReadDir(Path))
            {
                string ChildPath = (Path == "/") ? Entry.ShortName : Path + "/" + Entry.ShortName;
                if (Entry.NodeType == FilesystemItemType.Directory)
                {
                    var Dir = new FDir(ChildPath, 0, 0, 0x1ED);
                    Target.Items.Add(Dir);
                    CopyDirectory(Source, ChildPath, Dir);
                }
                else if (Entry.NodeType == FilesystemItemType.Character)
                {
                    var Dev = Source.ReadDevice(ChildPath);
                    Target.Items.Add(new CChar(ChildPath, 0, 0, 0x1A4)
                    {
                        Major = Dev?.Major ?? 0,
                        Minor = Dev?.Minor ?? 0
                    });
                }
                else
                {
                    Target.Items.Add(new FFile(ChildPath, 0, 0, 0x1A4,
                        Source.Read(ChildPath) ?? Array.Empty<byte>()));
                }
            }
        }

        [Fact]
        public void Xv6_StoreViaPipeline()
        {
            var Previous = NyaFs.ImageFormat.Plugins.PluginHost.Current;
            var Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(),
                "nyafs_xv6_pipeline.img");
            try
            {
                var Parser = new ScriptParser(new ScriptBaseAll());
                var Proc = new ImageProcessor(Parser, new string[0]);
                Proc.Plugins.Load(new Xv6FilesystemPlugin());
                var Fs = SampleTree();
                Fs.FsSize = 2000L * 1024;
                Proc.SetFs(Fs);

                Proc.Process(Parser.ParseScript("t", new[]
                {
                    "set ramfs xv6.bsize 1024",
                    "store \"" + Path + "\" ramfs xv6"
                }));

                var Data = File.ReadAllBytes(Path);
                Assert.True(Xv6FsReader.IsXv6(Data));
                Assert.Equal(0x10203040u, BitConverter.ToUInt32(Data, 1024));
                Assert.Equal(2000u, BitConverter.ToUInt32(Data, 1024 + 4));
                Assert.Equal(31u, BitConverter.ToUInt32(Data, 1024 + 16));

                var Reader = new Xv6FsReader(Data);
                Assert.Equal(Pattern(20000), Reader.Read("/big.bin"));
                Assert.Equal("hello xv6", Encoding.ASCII.GetString(Reader.Read("/hello.txt")));
            }
            finally
            {
                NyaFs.ImageFormat.Plugins.PluginHost.SetCurrent(Previous);
                if (File.Exists(Path))
                    File.Delete(Path);
            }
        }
    }
}
