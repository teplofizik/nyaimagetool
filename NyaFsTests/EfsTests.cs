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
    public class EfsTests
    {
        private static byte[] Pattern(int Length) =>
            Enumerable.Range(0, Length).Select(I => (byte)((I * 19 + 7) & 0xFF)).ToArray();

        private static LinuxFilesystem SampleTree()
        {
            var Fs = new LinuxFilesystem();
            Fs.Fs.Root.Items.Add(new FFile("hello.txt", 0, 0, 0x1A4,
                Encoding.ASCII.GetBytes("hello efs")));
            Fs.Fs.Root.Items.Add(new FFile("empty.txt", 0, 0, 0x1A4, Array.Empty<byte>()));
            Fs.Fs.Root.Items.Add(new FFile(new string('n', 27), 0, 0, 0x1A4,
                Encoding.ASCII.GetBytes("long")));

            var Dir = new FDir("dir", 0, 0, 0x1ED);
            Dir.Items.Add(new FFile("dir/a.txt", 0, 0, 0x1A4, Encoding.ASCII.GetBytes("aaa")));
            Dir.Items.Add(new FFile("dir/b.txt", 0, 0, 0x1A4, Encoding.ASCII.GetBytes("bbb")));
            Fs.Fs.Root.Items.Add(Dir);

            // 40 blocks -> indirect1; 196 blocks -> indirect2 plus inner blocks.
            Fs.Fs.Root.Items.Add(new FFile("big.bin", 0, 0, 0x1A4, Pattern(20000)));
            Fs.Fs.Root.Items.Add(new FFile("huge.bin", 0, 0, 0x1A4, Pattern(100000)));
            return Fs;
        }

        [Fact]
        public void Efs_WriterRoundTrip()
        {
            var Fs = SampleTree();
            Fs.FsSize = 4096L * 512;

            var Writer = new EfsWriter(Fs.FsSize);
            Assert.True(Writer.CheckFilesystem(Fs));
            Writer.WriteFs(Fs);
            var Data = Writer.RawStream;

            Assert.Equal(4096L * 512, Data.Length);
            Assert.True(EfsReader.IsEfs(Data));

            Assert.Equal(0x3B800001u, BitConverter.ToUInt32(Data, 0));
            Assert.Equal(4096u, BitConverter.ToUInt32(Data, 4));
            Assert.Equal(1u, BitConverter.ToUInt32(Data, 8));
            Assert.Equal(1024u, BitConverter.ToUInt32(Data, 12));
            Assert.Equal(1u, BitConverter.ToUInt32(Data, 16));
            Assert.Equal(3069u, BitConverter.ToUInt32(Data, 20));

            var Reader = new EfsReader(Data);
            var Root = Reader.ReadDir("/");
            Assert.Equal(6, Root.Length);
            Assert.Equal("hello efs", Encoding.ASCII.GetString(Reader.Read("/hello.txt")));
            Assert.Equal(0, Reader.Read("/empty.txt").Length);
            Assert.Equal(Pattern(20000), Reader.Read("/big.bin"));
            Assert.Equal(Pattern(100000), Reader.Read("/huge.bin"));
            Assert.Equal("long", Encoding.ASCII.GetString(
                Reader.Read("/" + new string('n', 27))));
            Assert.Equal("aaa", Encoding.ASCII.GetString(Reader.Read("/dir/a.txt")));
            Assert.Equal("bbb", Encoding.ASCII.GetString(Reader.Read("/dir/b.txt")));
            Assert.Equal(2, Reader.ReadDir("/dir").Length);
        }

        [Fact]
        public void Efs_WriterEmptyVolume()
        {
            var Fs = new LinuxFilesystem();
            Fs.FsSize = 4096L * 512;

            var Writer = new EfsWriter(Fs.FsSize);
            Assert.True(Writer.CheckFilesystem(Fs));
            Writer.WriteFs(Fs);

            var Data = Writer.RawStream;
            Assert.True(EfsReader.IsEfs(Data));
            Assert.Empty(new EfsReader(Data).ReadDir("/"));

            // The inode bitmap bit 0 marks the root inode; no data is allocated.
            Assert.Equal(0x01, Data[512]);
            Assert.Equal(0, Data[1026 * 512]);
        }

        [Fact]
        public void Efs_WriterRejectsUnsupported()
        {
            var LongName = new LinuxFilesystem();
            LongName.Fs.Root.Items.Add(new FFile(new string('x', 28), 0, 0, 0x1A4,
                new byte[1]));
            Assert.False(new EfsWriter(4096L * 512).CheckFilesystem(LongName));

            var Symlink = new LinuxFilesystem();
            Symlink.Fs.Root.Items.Add(new FLink("link", 0, 0, 0x1FF, "hello.txt"));
            Assert.False(new EfsWriter(4096L * 512).CheckFilesystem(Symlink));

            var Device = new LinuxFilesystem();
            Device.Fs.Root.Items.Add(new CChar("dev", 0, 0, 0x1A4) { Major = 1, Minor = 3 });
            Assert.False(new EfsWriter(4096L * 512).CheckFilesystem(Device));

            var Full = new LinuxFilesystem();
            Full.Fs.Root.Items.Add(new FFile("big.bin", 0, 0, 0x1A4,
                new byte[(3069 + 1) * 512]));
            Assert.False(new EfsWriter(4096L * 512).CheckFilesystem(Full));

            var Map = new NyaFsEducational.EfsFilesystemPlugin();
            var BadMap = new LinuxFilesystem();
            BadMap.FsSize = 4096L * 512;
            BadMap.SetFilesystemOption("efs", "inode-bitmap", "0");
            Assert.False(Map.CheckFilesystem(BadMap));
        }

        [Fact]
        public void Efs_StoreViaPipeline()
        {
            var Previous = NyaFs.ImageFormat.Plugins.PluginHost.Current;
            var Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(),
                "nyafs_efs_pipeline.img");
            try
            {
                var Parser = new ScriptParser(new ScriptBaseAll());
                var Proc = new ImageProcessor(Parser, new string[0]);
                Proc.Plugins.Load(new EfsFilesystemPlugin());
                var Fs = SampleTree();
                Fs.FsSize = 4096L * 512;
                Proc.SetFs(Fs);

                Proc.Process(Parser.ParseScript("t", new[]
                {
                    "set ramfs efs.inode-bitmap 1",
                    "store \"" + Path + "\" ramfs efs"
                }));

                var Data = File.ReadAllBytes(Path);
                Assert.True(EfsReader.IsEfs(Data));

                var Reader = new EfsReader(Data);
                Assert.Equal(Pattern(100000), Reader.Read("/huge.bin"));
                Assert.Equal("hello efs", Encoding.ASCII.GetString(Reader.Read("/hello.txt")));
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
