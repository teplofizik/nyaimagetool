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
    public class Sfs161Tests
    {
        private static byte[] Pattern(int Length) =>
            Enumerable.Range(0, Length).Select(I => (byte)((I * 31 + 13) & 0xFF)).ToArray();

        private static LinuxFilesystem SampleTree()
        {
            var Fs = new LinuxFilesystem();
            Fs.Fs.Root.Items.Add(new FFile("hello.txt", 0, 0, 0x1A4,
                Encoding.ASCII.GetBytes("hello sfs161")));
            Fs.Fs.Root.Items.Add(new FFile("empty.txt", 0, 0, 0x1A4, Array.Empty<byte>()));
            Fs.Fs.Root.Items.Add(new FFile(new string('n', 59), 0, 0, 0x1A4,
                Encoding.ASCII.GetBytes("long")));

            var Dir = new FDir("dir", 0, 0, 0x1ED);
            Dir.Items.Add(new FFile("dir/a.txt", 0, 0, 0x1A4, Encoding.ASCII.GetBytes("aaa")));
            Dir.Items.Add(new FFile("dir/b.txt", 0, 0, 0x1A4, Encoding.ASCII.GetBytes("bbb")));
            Fs.Fs.Root.Items.Add(Dir);

            // 121 entries: 16 directory data blocks, so the directory needs an indirect block.
            var Many = new FDir("many", 0, 0, 0x1ED);
            for (int I = 0; I < 121; I++)
                Many.Items.Add(new FFile("many/f" + I.ToString("D3"), 0, 0, 0x1A4,
                    Encoding.ASCII.GetBytes("x")));
            Fs.Fs.Root.Items.Add(Many);

            // 137 blocks: the file needs its indirect block.
            Fs.Fs.Root.Items.Add(new FFile("big.bin", 0, 0, 0x1A4, Pattern(70000)));
            return Fs;
        }

        [Fact]
        public void Sfs161_WriterRoundTrip()
        {
            var Fs = SampleTree();
            Fs.FsSize = 2048L * 512;

            var Writer = new Sfs161Writer(Fs.FsSize, "NYASFS");
            Assert.True(Writer.CheckFilesystem(Fs));
            Writer.WriteFs(Fs);
            var Data = Writer.RawStream;

            Assert.Equal(2048L * 512, Data.Length);
            Assert.True(Sfs161Reader.IsSfs161(Data));

            Assert.Equal(0xABADF001u, BitConverter.ToUInt32(Data, 0));
            Assert.Equal(2048u, BitConverter.ToUInt32(Data, 4));
            Assert.Equal("NYASFS", Encoding.ASCII.GetString(Data, 8, 6));

            var Reader = new Sfs161Reader(Data);
            Assert.Equal("NYASFS", Reader.VolumeName);
            var Root = Reader.ReadDir("/");
            Assert.Equal(6, Root.Length);
            Assert.Equal("hello sfs161", Encoding.ASCII.GetString(Reader.Read("/hello.txt")));
            Assert.Equal(0, Reader.Read("/empty.txt").Length);
            Assert.Equal(Pattern(70000), Reader.Read("/big.bin"));
            Assert.Equal("long", Encoding.ASCII.GetString(
                Reader.Read("/" + new string('n', 59))));
            Assert.Equal("aaa", Encoding.ASCII.GetString(Reader.Read("/dir/a.txt")));
            Assert.Equal("bbb", Encoding.ASCII.GetString(Reader.Read("/dir/b.txt")));
            Assert.Equal(121, Reader.ReadDir("/many").Length);
            Assert.Equal("x", Encoding.ASCII.GetString(Reader.Read("/many/f120")));
        }

        [Fact]
        public void Sfs161_WriterEmptyVolume()
        {
            var Fs = new LinuxFilesystem();
            Fs.FsSize = 2048L * 512;

            var Writer = new Sfs161Writer(Fs.FsSize, "EMPTY");
            Assert.True(Writer.CheckFilesystem(Fs));
            Writer.WriteFs(Fs);

            var Data = Writer.RawStream;
            Assert.True(Sfs161Reader.IsSfs161(Data));
            Assert.Empty(new Sfs161Reader(Data).ReadDir("/"));

            // Root inode in block 1: directory, one link, empty.
            Assert.Equal(2, BitConverter.ToUInt16(Data, 512 + 4));
            Assert.Equal(1, BitConverter.ToUInt16(Data, 512 + 6));
            Assert.Equal(0u, BitConverter.ToUInt32(Data, 512));

            // Blocks 0, 1 and 2 are used (bit = 1), the next ones are free.
            Assert.Equal(0x07, Data[2 * 512] & 0x07);
            Assert.Equal(0, Data[2 * 512 + 1]);
        }

        [Fact]
        public void Sfs161_WriterRejectsUnsupported()
        {
            var LongName = new LinuxFilesystem();
            LongName.Fs.Root.Items.Add(new FFile(new string('x', 60), 0, 0, 0x1A4,
                new byte[1]));
            Assert.False(new Sfs161Writer(2048L * 512).CheckFilesystem(LongName));

            var Symlink = new LinuxFilesystem();
            Symlink.Fs.Root.Items.Add(new FLink("link", 0, 0, 0x1FF, "hello.txt"));
            Assert.False(new Sfs161Writer(2048L * 512).CheckFilesystem(Symlink));

            var Device = new LinuxFilesystem();
            Device.Fs.Root.Items.Add(new CChar("dev", 0, 0, 0x1A4) { Major = 1, Minor = 3 });
            Assert.False(new Sfs161Writer(2048L * 512).CheckFilesystem(Device));

            var Big = new LinuxFilesystem();
            Big.Fs.Root.Items.Add(new FFile("big.bin", 0, 0, 0x1A4,
                new byte[(15 + 128) * 512 + 1]));
            Assert.False(new Sfs161Writer(2048L * 512).CheckFilesystem(Big));

            var Small = new LinuxFilesystem();
            Small.FsSize = 2L * 512;
            Assert.False(new Sfs161Writer(Small.FsSize).CheckFilesystem(Small));

            var Plugin = new Sfs161FilesystemPlugin();
            var VolName = new LinuxFilesystem();
            VolName.FsSize = 2048L * 512;
            VolName.SetFilesystemOption("sfs161", "name", new string('v', 32));
            Assert.False(Plugin.CheckFilesystem(VolName));
        }

        [Fact]
        public void Sfs161_StoreViaPipeline()
        {
            var Previous = NyaFs.ImageFormat.Plugins.PluginHost.Current;
            var Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(),
                "nyafs_sfs161_pipeline.img");
            try
            {
                var Parser = new ScriptParser(new ScriptBaseAll());
                var Proc = new ImageProcessor(Parser, new string[0]);
                Proc.Plugins.Load(new Sfs161FilesystemPlugin());
                var Fs = SampleTree();
                Fs.FsSize = 2048L * 512;
                Proc.SetFs(Fs);

                Proc.Process(Parser.ParseScript("t", new[]
                {
                    "set ramfs sfs161.name TESTSFS",
                    "store \"" + Path + "\" ramfs sfs161"
                }));

                var Data = File.ReadAllBytes(Path);
                Assert.True(Sfs161Reader.IsSfs161(Data));
                Assert.Equal("TESTSFS", Encoding.ASCII.GetString(Data, 8, 7));

                var Reader = new Sfs161Reader(Data);
                Assert.Equal(Pattern(70000), Reader.Read("/big.bin"));
                Assert.Equal("hello sfs161", Encoding.ASCII.GetString(Reader.Read("/hello.txt")));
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
