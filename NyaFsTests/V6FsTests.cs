using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Types;
using NyaFs.ImageFormat.Elements.Fs;
using NyaFs.Processor;
using NyaFs.Processor.Scripting;
using NyaFsAncientFs;
using System;
using System.IO;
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
    public class V6FsTests
    {
        private static string Sample()
        {
            var Path = Environment.GetEnvironmentVariable("NYAIMAGETOOL_V6_IMAGE");
            if (!string.IsNullOrEmpty(Path) && File.Exists(Path))
                return Path;

            foreach (var Candidate in new[]
            {
                TestCorpus.Sample("v6_samples", "ra1boot.rx50"),
                TestCorpus.Sample("v6", "ra1boot.rx50")
            })
                if (File.Exists(Candidate))
                    return Candidate;

            return null;
        }

        [Fact]
        public void V6_ReadSample()
        {
            var Source = Sample();
            if (Source == null)
                return;

            var Data = File.ReadAllBytes(Source);
            Assert.True(V6FsReader.IsV6(Data));

            var Reader = new V6FsReader(Data);
            var Root = Reader.ReadDir("/");
            Assert.Equal(9, Root.Length);
            Assert.Contains(Root, E => E.ShortName == "bin");
            Assert.Contains(Root, E => E.ShortName == "etc");
            Assert.Contains(Root, E => E.ShortName == "unix");

            Assert.Equal(4900, Reader.Read("/bin/ls").Length);
            Assert.Equal("177cf8131f066b3ab35d017e09e4fc8f6b672b7f10445ad3ccf816b13e6d1da4",
                Convert.ToHexString(SHA256.HashData(Reader.Read("/bin/ls"))).ToLowerInvariant());
            Assert.Equal(37452, Reader.Read("/unix").Length);
            Assert.Equal("04c6cf542d61933c66bfe346263ac0ceb4cdbea2d221fceaed89e26831224420",
                Convert.ToHexString(SHA256.HashData(Reader.Read("/unix"))).ToLowerInvariant());
            Assert.Equal("root::0:", System.Text.Encoding.ASCII.GetString(Reader.Read("/etc/passwd")).Substring(0, 8));
        }

        [Fact]
        public void V6_Loads_Via_Pipeline()
        {
            var Source = Sample();
            if (Source == null)
                return;

            var Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "nyafs_v6_sample.rx50");
            File.Copy(Source, Path, true);
            var Previous = NyaFs.ImageFormat.Plugins.PluginHost.Current;
            try
            {
                var Parser = new ScriptParser(new ScriptBaseAll());
                var Proc = new ImageProcessor(Parser, new string[0]);
                Proc.Plugins.Load(new V6FsFilesystemPlugin());

                Proc.Process(Parser.ParseScript("t", new[] { "load \"" + Path + "\"" }));

                var Fs = Proc.GetFs();
                Assert.NotNull(Fs);
                Assert.True(Fs.Loaded);
                Assert.Equal("v6", Fs.FilesystemFormat);
                Assert.NotNull(Fs.GetElement("unix"));
                Assert.Equal(37452, Fs.GetElement("unix").Size);
            }
            finally
            {
                File.Delete(Path);
                NyaFs.ImageFormat.Plugins.PluginHost.SetCurrent(Previous);
            }
        }

        private static byte[] Pattern(int Length) =>
            Enumerable.Range(0, Length).Select(I => (byte)((I * 29 + 5) & 0xFF)).ToArray();

        private static LinuxFilesystem SampleTree()
        {
            var Fs = new LinuxFilesystem();
            Fs.Fs.Root.Items.Add(new FFile("hello.txt", 12, 56, 0x1A4,
                Encoding.ASCII.GetBytes("hello v6\n")));
            Fs.Fs.Root.Items.Add(new FFile("empty.txt", 0, 0, 0x1A4, Array.Empty<byte>()));
            Fs.Fs.Root.Items.Add(new FFile(new string('n', 14), 0, 0, 0x1A4,
                Encoding.ASCII.GetBytes("long")));

            var Src = new FDir("src", 0, 0, 0x1ED);
            Src.Items.Add(new FFile("src/a.txt", 0, 0, 0x1A4, Encoding.ASCII.GetBytes("aaa\n")));
            var Deep = new FDir("src/deep", 0, 0, 0x1ED);
            Deep.Items.Add(new FFile("src/deep/x.txt", 0, 0, 0x1A4,
                Encoding.ASCII.GetBytes("xxx\n")));
            Src.Items.Add(Deep);
            Fs.Fs.Root.Items.Add(Src);

            // 79 blocks: single indirect; 274 blocks: second indirect block;
            // 1954 blocks: double indirect (starts at logical block 1792).
            Fs.Fs.Root.Items.Add(new FFile("big.bin", 0, 0, 0x1A4, Pattern(40000)));
            Fs.Fs.Root.Items.Add(new FFile("huge.bin", 0, 0, 0x1A4, Pattern(140000)));
            Fs.Fs.Root.Items.Add(new FFile("giant.bin", 0, 0, 0x1A4, Pattern(1000000)));

            Fs.Fs.Root.Items.Add(new CChar("dev", 0, 0, 0x1A4) { Major = 1, Minor = 3 });
            Fs.Fs.Root.Items.Add(new CBlock("blk", 0, 0, 0x1A4) { Major = 2, Minor = 7 });
            return Fs;
        }

        [Fact]
        public void V6_WriterRoundTrip()
        {
            var Fs = SampleTree();
            Fs.FsSize = 4L * 1024 * 1024;

            var Writer = new V6FsWriter(Fs.FsSize);
            Assert.True(Writer.CheckFilesystem(Fs));
            Writer.WriteFs(Fs);
            var Data = Writer.RawStream;

            Assert.Equal(4L * 1024 * 1024, Data.Length);
            Assert.True(V6FsReader.IsV6(Data));

            var Reader = new V6FsReader(Data);
            var Root = Reader.ReadDir("/");
            Assert.Equal(9, Root.Length);

            Assert.Equal("hello v6\n", Encoding.ASCII.GetString(Reader.Read("/hello.txt")));
            Assert.Equal(0, Reader.Read("/empty.txt").Length);
            Assert.Equal("long", Encoding.ASCII.GetString(
                Reader.Read("/" + new string('n', 14))));
            Assert.Equal("aaa\n", Encoding.ASCII.GetString(Reader.Read("/src/a.txt")));
            Assert.Equal("xxx\n", Encoding.ASCII.GetString(Reader.Read("/src/deep/x.txt")));
            Assert.Equal(Pattern(40000), Reader.Read("/big.bin"));
            Assert.Equal(Pattern(140000), Reader.Read("/huge.bin"));
            Assert.Equal(Pattern(1000000), Reader.Read("/giant.bin"));

            var Hello = Root.First(E => E.ShortName == "hello.txt");
            Assert.Equal(12u, Hello.User);
            Assert.Equal(56u, Hello.Group);
            Assert.Equal(0x1A4u, Hello.Mode);

            var Dev = Reader.ReadDevice("/dev");
            Assert.NotNull(Dev);
            Assert.Equal(1u, Dev.Major);
            Assert.Equal(3u, Dev.Minor);
            var Blk = Reader.ReadDevice("/blk");
            Assert.NotNull(Blk);
            Assert.Equal(2u, Blk.Major);
            Assert.Equal(7u, Blk.Minor);
        }

        [Fact]
        public void V6_WriterRejectsUnsupported()
        {
            var LongName = new LinuxFilesystem();
            LongName.Fs.Root.Items.Add(new FFile("abcdefghijklmno", 0, 0, 0x1A4, new byte[1]));
            var Writer = new V6FsWriter(1024 * 1024);
            Assert.False(Writer.CheckFilesystem(LongName));

            var BigIds = new LinuxFilesystem();
            BigIds.Fs.Root.Items.Add(new FFile("hello.txt", 300, 0, 0x1A4, new byte[1]));
            Assert.False(new V6FsWriter(1024 * 1024).CheckFilesystem(BigIds));

            var Symlink = new LinuxFilesystem();
            Symlink.Fs.Root.Items.Add(new FLink("link", 0, 0, 0x1FF, "hello.txt"));
            Assert.False(new V6FsWriter(1024 * 1024).CheckFilesystem(Symlink));

            var TooBig = new LinuxFilesystem();
            TooBig.FsSize = 64L * 1024 * 1024;
            Assert.False(new V6FsWriter(TooBig.FsSize).CheckFilesystem(TooBig));

            var BigFile = new LinuxFilesystem();
            BigFile.Fs.Root.Items.Add(new FFile("big.bin", 0, 0, 0x1A4,
                new byte[17 * 1024 * 1024]));
            Assert.False(new V6FsWriter(32L * 1024 * 1024).CheckFilesystem(BigFile));
        }

        private static void CopyDirectory(V6FsReader Source, string Path, FDir Target)
        {
            foreach (var Entry in Source.ReadDir(Path))
            {
                string ChildPath = (Path == "/") ? Entry.ShortName : Path + "/" + Entry.ShortName;
                if (Entry.NodeType == FilesystemItemType.Directory)
                {
                    var Dir = new FDir(ChildPath, Entry.User, Entry.Group, Entry.Mode);
                    Target.Items.Add(Dir);
                    CopyDirectory(Source, ChildPath, Dir);
                }
                else if ((Entry.NodeType == FilesystemItemType.Character) ||
                         (Entry.NodeType == FilesystemItemType.Block))
                {
                    var Dev = Source.ReadDevice(ChildPath);
                    if (Entry.NodeType == FilesystemItemType.Character)
                        Target.Items.Add(new CChar(ChildPath, Entry.User, Entry.Group, Entry.Mode)
                        {
                            Major = Dev?.Major ?? 0,
                            Minor = Dev?.Minor ?? 0
                        });
                    else
                        Target.Items.Add(new CBlock(ChildPath, Entry.User, Entry.Group, Entry.Mode)
                        {
                            Major = Dev?.Major ?? 0,
                            Minor = Dev?.Minor ?? 0
                        });
                }
                else
                {
                    Target.Items.Add(new FFile(ChildPath, Entry.User, Entry.Group, Entry.Mode,
                        Source.Read(ChildPath) ?? Array.Empty<byte>()));
                }
            }
        }

        [Fact]
        public void V6_WriterRebuildsRealSample()
        {
            var Source = Sample();
            if (Source == null)
                return;

            var Data = File.ReadAllBytes(Source);
            var Reader = new V6FsReader(Data);
            var Fs = new LinuxFilesystem();
            CopyDirectory(Reader, "/", Fs.Fs.Root);
            Fs.FsSize = Data.Length;

            var Writer = new V6FsWriter(Fs.FsSize);
            Assert.True(Writer.CheckFilesystem(Fs));
            Writer.WriteFs(Fs);
            var Rebuilt = new V6FsReader(Writer.RawStream);

            var Expected = Reader.ReadDir("/");
            var Actual = Rebuilt.ReadDir("/");
            Assert.Equal(Expected.Length, Actual.Length);
            foreach (var Entry in Expected)
            {
                Assert.Contains(Actual, E => E.ShortName == Entry.ShortName);
                if (Entry.NodeType == FilesystemItemType.Directory)
                    continue;
                if ((Entry.NodeType == FilesystemItemType.Character) ||
                    (Entry.NodeType == FilesystemItemType.Block))
                    continue;

                Assert.Equal(Reader.Read("/" + Entry.ShortName),
                    Rebuilt.Read("/" + Entry.ShortName));
            }

            Assert.Equal(37452, Rebuilt.Read("/unix").Length);
            Assert.Equal("root::0:",
                Encoding.ASCII.GetString(Rebuilt.Read("/etc/passwd")).Substring(0, 8));
        }

        [Fact]
        public void V6_StoreViaPipeline()
        {
            var Previous = NyaFs.ImageFormat.Plugins.PluginHost.Current;
            var Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(),
                "nyafs_v6_pipeline.rx50");
            try
            {
                var Parser = new ScriptParser(new ScriptBaseAll());
                var Proc = new ImageProcessor(Parser, new string[0]);
                Proc.Plugins.Load(new V6FsFilesystemPlugin());
                var Fs = SampleTree();
                Fs.FsSize = 4L * 1024 * 1024;
                Proc.SetFs(Fs);

                Proc.Process(Parser.ParseScript("t", new[]
                {
                    "set ramfs v6.inodes 64",
                    "store \"" + Path + "\" ramfs v6"
                }));

                var Data = File.ReadAllBytes(Path);
                Assert.True(V6FsReader.IsV6(Data));
                Assert.Equal(4, Data[512] | (Data[513] << 8)); // 64 inodes = 4 blocks

                var Reader = new V6FsReader(Data);
                Assert.Equal(Pattern(40000), Reader.Read("/big.bin"));
                Assert.Equal(Pattern(1000000), Reader.Read("/giant.bin"));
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
