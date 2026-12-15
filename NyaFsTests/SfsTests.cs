using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Types;
using NyaFs.ImageFormat.Elements.Fs;
using NyaFs.Processor;
using NyaFs.Processor.Scripting;
using NyaFsEducational;
using System;
using System.IO;
using System.Linq;
using System.Text;
using Xunit;
using CChar = NyaFs.Filesystem.Universal.Items.Char;
using FDir = NyaFs.Filesystem.Universal.Items.Dir;
using FFile = NyaFs.Filesystem.Universal.Items.File;
using FLink = NyaFs.Filesystem.Universal.Items.SymLink;

namespace NyaFsTests
{
    public class SfsTests
    {
        private static byte[] Pattern(int Length) =>
            Enumerable.Range(0, Length).Select(I => (byte)((I * 23 + 11) & 0xFF)).ToArray();

        private static LinuxFilesystem SampleTree()
        {
            var Fs = new LinuxFilesystem();
            Fs.Fs.Root.Items.Add(new FFile("hello.txt", 0, 0, 0x1A4,
                Encoding.ASCII.GetBytes("hello sfs")));
            Fs.Fs.Root.Items.Add(new FFile("empty.txt", 0, 0, 0x1A4, Array.Empty<byte>()));
            Fs.Fs.Root.Items.Add(new FFile(new string('n', 255), 0, 0, 0x1A4,
                Encoding.ASCII.GetBytes("long")));
            Fs.Fs.Root.Items.Add(new FLink("link", 0, 0, 0x1FF, "hello.txt"));

            var Dir = new FDir("dir", 0, 0, 0x1ED);
            Dir.Items.Add(new FFile("dir/a.txt", 0, 0, 0x1A4, Encoding.ASCII.GetBytes("aaa")));
            Dir.Items.Add(new FFile("dir/b.txt", 0, 0, 0x1A4, Encoding.ASCII.GetBytes("bbb")));
            Fs.Fs.Root.Items.Add(Dir);

            // 13 blocks -> the directory needs its own indirect block.
            var Many = new FDir("many", 0, 0, 0x1ED);
            for (int I = 0; I < 13; I++)
                Many.Items.Add(new FFile("many/f" + I.ToString("D2"), 0, 0, 0x1A4,
                    Encoding.ASCII.GetBytes("x")));
            Fs.Fs.Root.Items.Add(Many);

            // 13 blocks -> single indirect block for the file.
            Fs.Fs.Root.Items.Add(new FFile("big.bin", 0, 0, 0x1A4, Pattern(50000)));
            Fs.Fs.Root.Items.Add(new FFile("huge.bin", 0, 0, 0x1A4, Pattern(200000)));
            return Fs;
        }

        [Fact]
        public void Sfs_WriterRoundTrip()
        {
            var Fs = SampleTree();
            Fs.FsSize = 1024L * 4096;

            var Writer = new SfsWriter(Fs.FsSize, "NYASFS");
            Assert.True(Writer.CheckFilesystem(Fs));
            Writer.WriteFs(Fs);
            var Data = Writer.RawStream;

            Assert.Equal(1024L * 4096, Data.Length);
            Assert.True(SfsReader.IsSfs(Data));

            Assert.Equal(0x2F8DBE2Au, BitConverter.ToUInt32(Data, 0));
            Assert.Equal(1024u, BitConverter.ToUInt32(Data, 4));
            Assert.Equal("NYASFS", Encoding.ASCII.GetString(Data, 12, 6));

            var Reader = new SfsReader(Data);
            var Root = Reader.ReadDir("/");
            Assert.Equal(8, Root.Length);
            Assert.Equal("hello sfs", Encoding.ASCII.GetString(Reader.Read("/hello.txt")));
            Assert.Equal(0, Reader.Read("/empty.txt").Length);
            Assert.Equal("hello.txt", Reader.ReadLink("/link"));
            Assert.Equal(Pattern(50000), Reader.Read("/big.bin"));
            Assert.Equal(Pattern(200000), Reader.Read("/huge.bin"));
            Assert.Equal("long", Encoding.ASCII.GetString(
                Reader.Read("/" + new string('n', 255))));
            Assert.Equal("aaa", Encoding.ASCII.GetString(Reader.Read("/dir/a.txt")));
            Assert.Equal("bbb", Encoding.ASCII.GetString(Reader.Read("/dir/b.txt")));
            Assert.Equal(13, Reader.ReadDir("/many").Length);
            Assert.Equal("x", Encoding.ASCII.GetString(Reader.Read("/many/f12")));
        }

        [Fact]
        public void Sfs_WriterEmptyVolume()
        {
            var Fs = new LinuxFilesystem();
            Fs.FsSize = 1024L * 4096;

            var Writer = new SfsWriter(Fs.FsSize);
            Assert.True(Writer.CheckFilesystem(Fs));
            Writer.WriteFs(Fs);

            var Data = Writer.RawStream;
            Assert.True(SfsReader.IsSfs(Data));
            Assert.Empty(new SfsReader(Data).ReadDir("/"));

            // Root inode lives in block 1: a directory with "." and ".." entries.
            Assert.Equal(2, BitConverter.ToUInt16(Data, 4096 + 4)); // type dir
            Assert.Equal(2, BitConverter.ToUInt16(Data, 4096 + 6)); // nlinks
            Assert.Equal(2u, BitConverter.ToUInt32(Data, 4096 + 8)); // blocks
            Assert.Equal(512u, BitConverter.ToUInt32(Data, 4096 + 0)); // size

            // Block 0..2 are metadata and marked used (freemap bit = 0); the next
            // blocks are free (bit = 1).
            Assert.Equal(0, Data[2 * 4096] & 0x07);
            Assert.Equal(0xFF, Data[2 * 4096 + 1]);
        }

        [Fact]
        public void Sfs_WriterRejectsUnsupported()
        {
            var LongName = new LinuxFilesystem();
            LongName.Fs.Root.Items.Add(new FFile(new string('x', 256), 0, 0, 0x1A4,
                new byte[1]));
            Assert.False(new SfsWriter(1024L * 4096).CheckFilesystem(LongName));

            var Device = new LinuxFilesystem();
            Device.Fs.Root.Items.Add(new CChar("dev", 0, 0, 0x1A4) { Major = 1, Minor = 3 });
            Assert.False(new SfsWriter(1024L * 4096).CheckFilesystem(Device));

            var Big = new LinuxFilesystem();
            Big.Fs.Root.Items.Add(new FFile("big.bin", 0, 0, 0x1A4,
                new byte[(12 + 1024) * 4096 + 1]));
            Assert.False(new SfsWriter(1024L * 4096).CheckFilesystem(Big));

            var TooSmall = new LinuxFilesystem();
            TooSmall.FsSize = 2L * 4096;
            Assert.False(new SfsWriter(TooSmall.FsSize).CheckFilesystem(TooSmall));

            var Plugin = new SfsFilesystemPlugin();
            var Info = new LinuxFilesystem();
            Info.FsSize = 1024L * 4096;
            Info.SetFilesystemOption("sfs", "info", new string('i', 32));
            Assert.False(Plugin.CheckFilesystem(Info));
        }

        [Fact]
        public void Sfs_StoreViaPipeline()
        {
            var Previous = NyaFs.ImageFormat.Plugins.PluginHost.Current;
            var Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(),
                "nyafs_sfs_pipeline.img");
            try
            {
                var Parser = new ScriptParser(new ScriptBaseAll());
                var Proc = new ImageProcessor(Parser, new string[0]);
                Proc.Plugins.Load(new SfsFilesystemPlugin());
                var Fs = SampleTree();
                Fs.FsSize = 1024L * 4096;
                Proc.SetFs(Fs);

                Proc.Process(Parser.ParseScript("t", new[]
                {
                    "set ramfs sfs.info TESTSFS",
                    "store \"" + Path + "\" ramfs sfs"
                }));

                var Data = File.ReadAllBytes(Path);
                Assert.True(SfsReader.IsSfs(Data));
                Assert.Equal("TESTSFS", Encoding.ASCII.GetString(Data, 12, 7));

                var Reader = new SfsReader(Data);
                Assert.Equal(Pattern(200000), Reader.Read("/huge.bin"));
                Assert.Equal("hello sfs", Encoding.ASCII.GetString(Reader.Read("/hello.txt")));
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
