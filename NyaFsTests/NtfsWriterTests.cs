using NyaFs.Filesystem.Ntfs;
using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Types;
using NyaFs.ImageFormat.Elements.Fs;
using System;
using System.Linq;
using System.Text;
using Xunit;
using FDir = NyaFs.Filesystem.Universal.Items.Dir;
using FFile = NyaFs.Filesystem.Universal.Items.File;
using FLink = NyaFs.Filesystem.Universal.Items.SymLink;

namespace NyaFsTests
{
    public class NtfsWriterTests
    {
        private static byte[] Pattern(int Length) =>
            Enumerable.Range(0, Length).Select(I => (byte)((I * 29 + 11) & 0xFF)).ToArray();

        private static LinuxFilesystem Tree()
        {
            var Fs = new LinuxFilesystem();
            Fs.Fs.Root.Items.Add(new FFile("hello.txt", 0, 0, 0x1A4,
                Encoding.ASCII.GetBytes("hello ntfs")));
            Fs.Fs.Root.Items.Add(new FFile("empty.txt", 0, 0, 0x1A4, Array.Empty<byte>()));
            Fs.Fs.Root.Items.Add(new FFile("big.bin", 0, 0, 0x1A4, Pattern(70000)));

            var Dir = new FDir("dir", 0, 0, 0x1ED);
            Dir.Items.Add(new FFile("dir/a.txt", 0, 0, 0x1A4,
                Encoding.ASCII.GetBytes("aaa")));
            Dir.Items.Add(new FFile("dir/b.txt", 0, 0, 0x1A4,
                Encoding.ASCII.GetBytes("bbb")));
            Fs.Fs.Root.Items.Add(Dir);
            Fs.Fs.Root.Items.Add(new FDir("emptydir", 0, 0, 0x1ED));
            Fs.Fs.Root.Items.Add(new FFile(new string('n', 200), 0, 0, 0x1A4,
                Encoding.ASCII.GetBytes("long")));
            return Fs;
        }

        [Fact]
        public void Ntfs_WriterRoundTrip()
        {
            var Fs = Tree();
            Fs.FsSize = 16L << 20;

            var Writer = new NtfsWriter(Fs.FsSize, "NYANTFS");
            Assert.True(Writer.CheckFilesystem(Fs));
            Writer.WriteFs(Fs);
            var Data = Writer.RawStream;

            Assert.Equal(16L << 20, Data.LongLength);
            Assert.True(NtfsReader.IsNtfs(Data));

            var Reader = new NtfsReader(Data);
            Assert.Equal("hello ntfs", Encoding.ASCII.GetString(Reader.Read("/hello.txt")));
            Assert.Empty(Reader.Read("/empty.txt"));
            Assert.Equal(Pattern(70000), Reader.Read("/big.bin"));
            Assert.Equal("aaa", Encoding.ASCII.GetString(Reader.Read("/dir/a.txt")));
            Assert.Equal("bbb", Encoding.ASCII.GetString(Reader.Read("/dir/b.txt")));

            var Root = Reader.ReadDir("/");
            Assert.Equal(6, Root.Length);
            Assert.Contains(Root, E => E.Path.EndsWith("hello.txt", StringComparison.Ordinal));
            Assert.Empty(Reader.ReadDir("/emptydir"));
            Assert.Equal("long", Encoding.ASCII.GetString(Reader.Read("/" + new string('n', 200))));
        }

        [Fact]
        public void Ntfs_WriterEmptyVolume()
        {
            var Fs = new LinuxFilesystem();
            Fs.FsSize = 16L << 20;

            var Writer = new NtfsWriter(Fs.FsSize, "EMPTYNTFS");
            Assert.True(Writer.CheckFilesystem(Fs));
            Writer.WriteFs(Fs);

            var Data = Writer.RawStream;
            Assert.True(NtfsReader.IsNtfs(Data));
            var Reader = new NtfsReader(Data);
            Assert.Empty(Reader.ReadDir("/"));
        }

        [Fact]
        public void Ntfs_WriterManyDirectoryEntries()
        {
            var Fs = new LinuxFilesystem();
            Fs.FsSize = 32L << 20;
            var Dir = new FDir("many", 0, 0, 0x1ED);
            for (int I = 0; I < 300; I++)
                Dir.Items.Add(new FFile("many/f" + I.ToString("D4") + ".txt", 0, 0, 0x1A4,
                    Encoding.ASCII.GetBytes("value " + I)));
            Fs.Fs.Root.Items.Add(Dir);

            var Writer = new NtfsWriter(Fs.FsSize, "MANY");
            Assert.True(Writer.CheckFilesystem(Fs));
            Writer.WriteFs(Fs);

            var Reader = new NtfsReader(Writer.RawStream);
            Assert.Equal(300, Reader.ReadDir("/many").Length);
            Assert.Equal("value 0", Encoding.ASCII.GetString(Reader.Read("/many/f0000.txt")));
            Assert.Equal("value 299", Encoding.ASCII.GetString(Reader.Read("/many/f0299.txt")));
        }

        [Fact]
        public void Ntfs_WriterRejectsUnsupported()
        {
            // Symbolic links are written as $REPARSE_POINT entries and are no longer rejected.
            var Link = new LinuxFilesystem();
            Link.Fs.Root.Items.Add(new FLink("link", 0, 0, 0x1FF, "hello.txt"));
            Assert.True(new NtfsWriter(16L << 20).CheckFilesystem(Link));

            var Device = new LinuxFilesystem();
            Device.Fs.Root.Items.Add(new NyaFs.Filesystem.Universal.Items.Char("dev", 0, 0, 0x1A4));
            Assert.False(new NtfsWriter(16L << 20).CheckFilesystem(Device));

            var Pipe = new LinuxFilesystem();
            Pipe.Fs.Root.Items.Add(new NyaFs.Filesystem.Universal.Items.Fifo("pipe", 0, 0, 0x1A4));
            Assert.False(new NtfsWriter(16L << 20).CheckFilesystem(Pipe));

            var Sock = new LinuxFilesystem();
            Sock.Fs.Root.Items.Add(new NyaFs.Filesystem.Universal.Items.Socket("sock", 0, 0, 0x1A4));
            Assert.False(new NtfsWriter(16L << 20).CheckFilesystem(Sock));

            var LongName = new LinuxFilesystem();
            LongName.Fs.Root.Items.Add(new FFile(new string('x', 256), 0, 0, 0x1A4,
                new byte[1]));
            Assert.False(new NtfsWriter(16L << 20).CheckFilesystem(LongName));

            Assert.False(new NtfsWriter(2L << 20).CheckFilesystem(new LinuxFilesystem()));
            Assert.False(new NtfsWriter(16L << 20, new string('l', 129))
                .CheckFilesystem(new LinuxFilesystem()));
        }

        [Fact]
        public void Ntfs_StoreViaPipeline()
        {
            var Previous = NyaFs.ImageFormat.Plugins.PluginHost.Current;
            var Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(),
                "nyafs_ntfs_store.img");
            try
            {
                var Parser = new NyaFs.Processor.Scripting.ScriptParser(
                    new NyaFs.Processor.Scripting.ScriptBaseAll());
                var Proc = new NyaFs.Processor.ImageProcessor(Parser, new string[0]);
                Proc.Plugins.Load(new NyaFs.ImageFormat.Plugins.ImagePlugins.FilesystemPlugins.NtfsFilesystemPlugin());

                var Fs = Tree();
                Fs.FsSize = 16L << 20;
                Proc.SetFs(Fs);

                Proc.Process(Parser.ParseScript("t", new[]
                {
                    "set ramfs ntfs.label PIPENTFS",
                    "store \"" + Path + "\" ramfs ntfs"
                }));

                var Data = System.IO.File.ReadAllBytes(Path);
                Assert.True(NtfsReader.IsNtfs(Data));
                var Reader = new NtfsReader(Data);
                Assert.Equal("hello ntfs", Encoding.ASCII.GetString(Reader.Read("/hello.txt")));
                Assert.Equal(Pattern(70000), Reader.Read("/big.bin"));
            }
            finally
            {
                NyaFs.ImageFormat.Plugins.PluginHost.SetCurrent(Previous);
                if (System.IO.File.Exists(Path))
                    System.IO.File.Delete(Path);
            }
        }
    }
}
