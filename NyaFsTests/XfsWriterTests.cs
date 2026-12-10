using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Types;
using NyaFs.Filesystem.Xfs;
using NyaFs.ImageFormat.Elements.Fs;
using System;
using System.IO;
using System.Linq;
using System.Text;
using Xunit;
using FBlock = NyaFs.Filesystem.Universal.Items.Block;
using FChar = NyaFs.Filesystem.Universal.Items.Char;
using FDir = NyaFs.Filesystem.Universal.Items.Dir;
using FFile = NyaFs.Filesystem.Universal.Items.File;
using FFifo = NyaFs.Filesystem.Universal.Items.Fifo;
using FLink = NyaFs.Filesystem.Universal.Items.SymLink;
using FSocket = NyaFs.Filesystem.Universal.Items.Socket;

namespace NyaFsTests
{
    public class XfsWriterTests
    {
        private const long TestSize = 32L << 20;

        private static byte[] Pattern(int Length) =>
            Enumerable.Range(0, Length).Select(I => (byte)((I * 37 + 13) & 0xFF)).ToArray();

        private static LinuxFilesystem Tree()
        {
            var Fs = new LinuxFilesystem();
            Fs.Fs.Root.Mode = 0x1ED;

            Fs.Fs.Root.Items.Add(new FFile("hello.txt", 0, 0, 0x1A4,
                Encoding.ASCII.GetBytes("hello xfs")));
            Fs.Fs.Root.Items.Add(new FFile("empty.txt", 0, 0, 0x1A4, Array.Empty<byte>()));
            Fs.Fs.Root.Items.Add(new FFile("one.bin", 0, 0, 0x1A4, new byte[] { 0x42 }));
            Fs.Fs.Root.Items.Add(new FFile("block.bin", 0, 0, 0x1A4, Pattern(4096)));
            Fs.Fs.Root.Items.Add(new FFile("big.bin", 0, 0, 0x1A4, Pattern(70000)));

            var Dir = new FDir("dir", 0, 0, 0x1ED);
            Dir.Items.Add(new FFile("dir/a.txt", 0, 0, 0x1A4, Encoding.ASCII.GetBytes("aaa")));
            Dir.Items.Add(new FFile("dir/b.txt", 0, 0, 0x1A4, Encoding.ASCII.GetBytes("bbb")));
            Fs.Fs.Root.Items.Add(Dir);

            var Nested = new FDir("dir/nested", 0, 0, 0x1ED);
            Nested.Items.Add(new FFile("dir/nested/deep.txt", 0, 0, 0x1A4,
                Encoding.ASCII.GetBytes("deep")));
            Dir.Items.Add(Nested);

            Fs.Fs.Root.Items.Add(new FDir("emptydir", 0, 0, 0x1ED));
            Fs.Fs.Root.Items.Add(new FFile(new string('n', 200), 0, 0, 0x1A4,
                Encoding.ASCII.GetBytes("long")));

            return Fs;
        }

        [Fact]
        public void Xfs_WriterRoundTrip()
        {
            var Fs = Tree();
            Fs.FsSize = TestSize;

            var Writer = new XfsWriter(XfsWriter.ImageSize(Fs));
            Assert.True(Writer.CheckFilesystem(Fs));
            Writer.WriteFs(Fs);
            var Data = Writer.RawStream;

            Assert.Equal(TestSize, Data.LongLength);
            Assert.True(XfsReader.IsXfs(Data));

            var Reader = new XfsReader(Data);
            Assert.Equal("hello xfs", Encoding.ASCII.GetString(Reader.Read("/hello.txt")));
            Assert.Empty(Reader.Read("/empty.txt"));
            Assert.Equal(new byte[] { 0x42 }, Reader.Read("/one.bin"));
            Assert.Equal(Pattern(4096), Reader.Read("/block.bin"));
            Assert.Equal(Pattern(70000), Reader.Read("/big.bin"));
            Assert.Equal("aaa", Encoding.ASCII.GetString(Reader.Read("/dir/a.txt")));
            Assert.Equal("bbb", Encoding.ASCII.GetString(Reader.Read("/dir/b.txt")));
            Assert.Equal("deep", Encoding.ASCII.GetString(Reader.Read("/dir/nested/deep.txt")));
            Assert.Equal("long", Encoding.ASCII.GetString(
                Reader.Read("/" + new string('n', 200))));

            var Root = Reader.ReadDir("/");
            Assert.Equal(8, Root.Length);
            Assert.Contains(Root, E => E.Path == "hello.txt" && E.NodeType == FilesystemItemType.File);
            Assert.Contains(Root, E => E.Path == "dir" && E.NodeType == FilesystemItemType.Directory);

            Assert.Equal(3, Reader.ReadDir("/dir").Length);
            Assert.Empty(Reader.ReadDir("/emptydir"));
        }

        [Fact]
        public void Xfs_WriterEmptyVolume()
        {
            var Fs = new LinuxFilesystem();
            Fs.FsSize = TestSize;

            var Writer = new XfsWriter(XfsWriter.ImageSize(Fs));
            Assert.True(Writer.CheckFilesystem(Fs));
            Writer.WriteFs(Fs);

            var Data = Writer.RawStream;
            Assert.Equal(TestSize, Data.LongLength);
            Assert.True(XfsReader.IsXfs(Data));

            var Reader = new XfsReader(Data);
            Assert.Empty(Reader.ReadDir("/"));
            Assert.True(Reader.TryGetRootFsItem(out _, out _, out uint Mode));
            Assert.Equal(0x1EDu, Mode);
        }

        [Fact]
        public void Xfs_WriterSingleBlockDirectory()
        {
            var Fs = new LinuxFilesystem();
            Fs.FsSize = TestSize;

            var Dir = new FDir("many", 0, 0, 0x1ED);
            for (int I = 0; I < 100; I++)
                Dir.Items.Add(new FFile("many/m" + I.ToString("D3") + ".txt", 0, 0, 0x1A4,
                    Encoding.ASCII.GetBytes("value " + I)));
            Fs.Fs.Root.Items.Add(Dir);

            var Writer = new XfsWriter(XfsWriter.ImageSize(Fs));
            Assert.True(Writer.CheckFilesystem(Fs));
            Writer.WriteFs(Fs);

            var Reader = new XfsReader(Writer.RawStream);
            Assert.Equal(100, Reader.ReadDir("/many").Length);
            Assert.Equal("value 0", Encoding.ASCII.GetString(Reader.Read("/many/m000.txt")));
            Assert.Equal("value 99", Encoding.ASCII.GetString(Reader.Read("/many/m099.txt")));
        }

        [Fact]
        public void Xfs_WriterDirectoryCapacity()
        {
            // A single XDB3 block holds 167 entries including "." and ".."; with
            // 4-character names that is 165 user entries.
            var Fits = new LinuxFilesystem();
            Fits.FsSize = TestSize;
            var Many = new FDir("many", 0, 0, 0x1ED);
            for (int I = 0; I < 165; I++)
                Many.Items.Add(new FFile("many/f" + I.ToString("D3"), 0, 0, 0x1A4, new byte[1]));
            Fits.Fs.Root.Items.Add(Many);

            var Writer = new XfsWriter(XfsWriter.ImageSize(Fits));
            Assert.True(Writer.CheckFilesystem(Fits));
            Writer.WriteFs(Fits);
            Assert.Equal(165, new XfsReader(Writer.RawStream).ReadDir("/many").Length);

            var TooBig = new LinuxFilesystem();
            TooBig.FsSize = TestSize;
            var Overflow = new FDir("many", 0, 0, 0x1ED);
            for (int I = 0; I < 166; I++)
                Overflow.Items.Add(new FFile("many/f" + I.ToString("D3"), 0, 0, 0x1A4, new byte[1]));
            TooBig.Fs.Root.Items.Add(Overflow);
            Assert.False(new XfsWriter(XfsWriter.ImageSize(TooBig)).CheckFilesystem(TooBig));
        }

        [Fact]
        public void Xfs_WriterLargeFile()
        {
            var Fs = new LinuxFilesystem();
            Fs.FsSize = TestSize;
            Fs.Fs.Root.Items.Add(new FFile("large.bin", 0, 0, 0x1A4, Pattern(1 << 20)));

            var Writer = new XfsWriter(XfsWriter.ImageSize(Fs));
            Assert.True(Writer.CheckFilesystem(Fs));
            Writer.WriteFs(Fs);

            var Reader = new XfsReader(Writer.RawStream);
            Assert.Equal(Pattern(1 << 20), Reader.Read("/large.bin"));
        }

        [Fact]
        public void Xfs_WriterRejectsUnsupported()
        {
            var Link = new LinuxFilesystem();
            Link.Fs.Root.Items.Add(new FLink("link", 0, 0, 0x1FF, "hello.txt"));
            Assert.False(new XfsWriter(TestSize).CheckFilesystem(Link));

            var Device = new LinuxFilesystem();
            Device.Fs.Root.Items.Add(new FChar("dev", 0, 0, 0x1A4));
            Assert.False(new XfsWriter(TestSize).CheckFilesystem(Device));

            var BlockDev = new LinuxFilesystem();
            BlockDev.Fs.Root.Items.Add(new FBlock("blk", 0, 0, 0x1A4));
            Assert.False(new XfsWriter(TestSize).CheckFilesystem(BlockDev));

            var Pipe = new LinuxFilesystem();
            Pipe.Fs.Root.Items.Add(new FFifo("pipe", 0, 0, 0x1A4));
            Assert.False(new XfsWriter(TestSize).CheckFilesystem(Pipe));

            var Sock = new LinuxFilesystem();
            Sock.Fs.Root.Items.Add(new FSocket("sock", 0, 0, 0x1A4));
            Assert.False(new XfsWriter(TestSize).CheckFilesystem(Sock));

            var LongName = new LinuxFilesystem();
            LongName.Fs.Root.Items.Add(new FFile(new string('x', 256), 0, 0, 0x1A4, new byte[1]));
            Assert.False(new XfsWriter(TestSize).CheckFilesystem(LongName));

            var Duplicate = new LinuxFilesystem();
            Duplicate.Fs.Root.Items.Add(new FFile("dup", 0, 0, 0x1A4, new byte[1]));
            Duplicate.Fs.Root.Items.Add(new FFile("dup", 0, 0, 0x1A4, new byte[1]));
            Assert.False(new XfsWriter(TestSize).CheckFilesystem(Duplicate));

            // Too small: each allocation group must be at least 16 MiB.
            Assert.False(new XfsWriter(16L << 20).CheckFilesystem(new LinuxFilesystem()));
        }

        [Fact]
        public void Xfs_HashMatchesReference()
        {
            Assert.Equal(0x2Eu, XfsWriter.HashName(Encoding.ASCII.GetBytes(".")));
            Assert.Equal(0x172Eu, XfsWriter.HashName(Encoding.ASCII.GetBytes("..")));
            Assert.Equal(0x0DAC1831u, XfsWriter.HashName(Encoding.ASCII.GetBytes("m001")));
            Assert.Equal(0x0DAC1832u, XfsWriter.HashName(Encoding.ASCII.GetBytes("m002")));
        }

        [Fact]
        public void Xfs_WriterWritesCleanLogRecord()
        {
            var Fs = new LinuxFilesystem();
            Fs.FsSize = TestSize;

            var Writer = new XfsWriter(XfsWriter.ImageSize(Fs));
            Assert.True(Writer.CheckFilesystem(Fs));
            Writer.WriteFs(Fs);
            var Data = Writer.RawStream;

            // A 32 MiB image is two 16 MiB AGs, so the log starts at AG1 block 4.
            const int LogOffset = (4096 + 4) * 4096;
            Assert.Equal(0xFE, Data[LogOffset + 0]);
            Assert.Equal(0xED, Data[LogOffset + 1]);
            Assert.Equal(0xBA, Data[LogOffset + 2]);
            Assert.Equal(0xBE, Data[LogOffset + 3]);
            Assert.Equal(1u, ReadBe32(Data, LogOffset + 0x04));   // h_cycle
            Assert.Equal(2u, ReadBe32(Data, LogOffset + 0x08));   // h_version
            Assert.Equal(0x8000u, ReadBe32(Data, LogOffset + 0x140)); // h_size
            Assert.Equal(0x20, Data[LogOffset + 512 + 9]);        // XLOG_UNMOUNT_TRANS
        }

        private static uint ReadBe32(byte[] Data, int Offset) =>
            (uint)((Data[Offset] << 24) | (Data[Offset + 1] << 16) |
                   (Data[Offset + 2] << 8) | Data[Offset + 3]);

        [Fact]
        public void Xfs_StoreViaPipeline()
        {
            var Previous = NyaFs.ImageFormat.Plugins.PluginHost.Current;
            var Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(),
                "nyafs_xfs_store.img");
            try
            {
                var Parser = new NyaFs.Processor.Scripting.ScriptParser(
                    new NyaFs.Processor.Scripting.ScriptBaseAll());
                var Proc = new NyaFs.Processor.ImageProcessor(Parser, new string[0]);
                Proc.Plugins.Load(new NyaFs.ImageFormat.Plugins.ImagePlugins.FilesystemPlugins.XfsFilesystemPlugin());

                var Fs = Tree();
                Fs.FsSize = TestSize;
                Proc.SetFs(Fs);

                Proc.Process(Parser.ParseScript("t", new[]
                {
                    "store \"" + Path + "\" ramfs xfs"
                }));

                var Data = File.ReadAllBytes(Path);
                Assert.True(XfsReader.IsXfs(Data));
                var Reader = new XfsReader(Data);
                Assert.Equal("hello xfs", Encoding.ASCII.GetString(Reader.Read("/hello.txt")));
                Assert.Equal(Pattern(70000), Reader.Read("/big.bin"));
                Assert.Equal("deep", Encoding.ASCII.GetString(Reader.Read("/dir/nested/deep.txt")));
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
