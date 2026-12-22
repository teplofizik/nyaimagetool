using FsDir = NyaFs.Filesystem.Universal.Items.Dir;
using FsFile = NyaFs.Filesystem.Universal.Items.File;
using FsLink = NyaFs.Filesystem.Universal.Items.SymLink;
using FsFifo = NyaFs.Filesystem.Universal.Items.Fifo;
using FsSocket = NyaFs.Filesystem.Universal.Items.Socket;
using FsChar = NyaFs.Filesystem.Universal.Items.Char;
using FsBlock = NyaFs.Filesystem.Universal.Items.Block;
using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Types;
using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Elements.Fs;
using NyaFs.ImageFormat.Elements.Fs.Reader;
using NyaFs.Processor;
using NyaFs.Processor.Scripting;
using NyaFsAncientFs;
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using Xunit;

namespace NyaFsTests
{
    public class ScoBfsTests
    {
        private static readonly DateTime FixedTime =
            new DateTime(2024, 1, 2, 3, 4, 5, DateTimeKind.Utc);

        private static byte[] GzFixture(string Name)
        {
            string Path = System.IO.Path.Combine(AppContext.BaseDirectory, "Fixtures", "sco-bfs", Name);
            Assert.True(System.IO.File.Exists(Path), "Missing fixture " + Path);
            using var Stream = System.IO.File.OpenRead(Path);
            using var Gzip = new GZipStream(Stream, CompressionMode.Decompress);
            using var Out = new MemoryStream();
            Gzip.CopyTo(Out);
            return Out.ToArray();
        }

        private static byte[] Pattern(int Length, int Mul = 13, int Add = 7) =>
            Enumerable.Range(0, Length).Select(I => (byte)((I * Mul + Add) & 255)).ToArray();

        private static uint U32(byte[] B, int O) =>
            (uint)(B[O] | (B[O + 1] << 8) | (B[O + 2] << 16) | (B[O + 3] << 24));

        private static void WU32(byte[] B, int O, uint V)
        {
            B[O] = (byte)V;
            B[O + 1] = (byte)(V >> 8);
            B[O + 2] = (byte)(V >> 16);
            B[O + 3] = (byte)(V >> 24);
        }

        private static int InodeOffset(int InodeCount, int Ino) =>
            512 + (Ino - 2) * 64;

        [Fact]
        public void Reader_ReadsRealMkfsFixtures()
        {
            byte[] Image = GzFixture("sco-bfs-mkfs-1m.img.gz");
            Assert.Equal(1048576, Image.Length);
            Assert.True(ScoBfsReader.IsScoBfs(new ImageData(Image)));
            Assert.False(ScoBfsReader.IsScoBfs(new ImageData(new byte[512])));
            Assert.False(ScoBfsReader.IsScoBfs(new ImageData(new byte[1048576])));
            var Plugin = new ScoBfsFilesystemPlugin();
            Assert.Equal("sco-bfs", Plugin.Format);
            Assert.Contains("sco", Plugin.Aliases);
            Assert.Contains("unixware-bfs", Plugin.Aliases);
            Assert.True(Plugin.SupportRead);
            Assert.True(Plugin.SupportWrite);
            Assert.True(Plugin.DetectFilesystem(new ImageData(Image)));
            Assert.Contains(Plugin.Options, O => O.Name == "blocks");
            Assert.Contains(Plugin.Options, O => O.Name == "inodes");
            Assert.Contains(Plugin.Options, O => O.Name == "fsname");
            Assert.Contains(Plugin.Options, O => O.Name == "volume");

            var R = new ScoBfsReader(Image);
            Assert.True(R.IsComplete);
            Assert.False(R.IsUnclean);
            Assert.Equal("MYFS", R.FsName);
            Assert.Equal("MYVOL", R.Volume);
            Assert.Equal(1048576L, R.VolumeBytes);
            Assert.Equal(48, R.InodeCount);
            Assert.Equal(6, R.InodeBlocks);
            Assert.Equal(2048, R.TotalBlocks);
            Assert.True(R.TryGetRootFsItem(out uint U, out uint G, out uint M));
            Assert.Equal(0u, U);
            Assert.Equal(1u, G);
            Assert.Equal(0x1EDu, M);
            Assert.Equal("sco-bfs:root", R.GetDirectoryIdentity("/"));
            Assert.Null(R.GetDirectoryIdentity("/file"));
            Assert.Empty(R.ReadDir("/"));
            Assert.Empty(R.ReadDir(""));
            Assert.Empty(R.ReadDir("/missing"));
            Assert.Null(R.Read("missing"));
            Assert.Null(R.ReadLink("missing"));
            Assert.Null(R.ReadDevice("missing"));

            byte[] N50 = GzFixture("sco-bfs-mkfs-n50.img.gz");
            Assert.Equal(1048576, N50.Length);
            var R50 = new ScoBfsReader(N50);
            Assert.True(R50.IsComplete);
            Assert.Equal(50, R50.InodeCount);
            Assert.Equal(7, R50.InodeBlocks);
            Assert.Equal(2048, R50.TotalBlocks);
            Assert.Equal("", R50.FsName);
            Assert.Equal("", R50.Volume);
            Assert.Empty(R50.ReadDir("/"));
        }

        [Fact]
        public void Reader_ReadsIndependentPythonFixture()
        {
            byte[] Image = GzFixture("sco-bfs-independent.img.gz");
            Assert.Equal(2097152, Image.Length);
            Assert.True(ScoBfsReader.IsScoBfs(new ImageData(Image)));
            var R = new ScoBfsReader(Image);
            Assert.True(R.IsComplete);
            Assert.Equal("SCOFS1", R.FsName);
            Assert.Equal("SCOVOL", R.Volume);
            Assert.Equal(96, R.InodeCount);
            Assert.Equal(12, R.InodeBlocks);
            Assert.Equal(4096, R.TotalBlocks);
            Assert.Equal(2097152L, R.VolumeBytes);
            Assert.True(R.TryGetRootFsItem(out uint U, out uint G, out uint M));
            Assert.Equal(0u, U);
            Assert.Equal(1u, G);
            Assert.Equal(0x1EDu, M);

            var Root = R.ReadDir("/");
            Assert.Equal(11, Root.Length);
            Assert.Equal(new[] { "hello.txt", "empty", "pattern.bin", "README", "123456789.abcd",
                "link1.txt", "link2.txt", "caf\u00e9.txt", "\u0414\u0430\u043d\u043d\u044b\u0435",
                "ro.txt", "suid.bin" }, Root.Select(E => E.ShortName).ToArray());
            Assert.All(Root, E => Assert.Equal(FilesystemItemType.File, E.NodeType));
            Assert.All(Root.Where(E => E.ShortName != "ro.txt" && E.ShortName != "suid.bin"),
                E => Assert.Equal(FixedTime, E.Modified));

            Assert.Equal("Hello SCO BFS!\n", Encoding.ASCII.GetString(R.Read("hello.txt")));
            Assert.Empty(R.Read("empty"));
            Assert.Equal(Pattern(3000, 37, 11), R.Read("pattern.bin"));
            Assert.Equal("README text\n", Encoding.ASCII.GetString(R.Read("README")));
            Assert.Equal(40, R.Read("123456789.abcd").Length);
            Assert.Equal("cafe utf8\n", Encoding.UTF8.GetString(R.Read("caf\u00e9.txt")));
            Assert.Equal("unicode name\n", Encoding.UTF8.GetString(R.Read("\u0414\u0430\u043d\u043d\u044b\u0435")));

            var L1 = Root.Single(E => E.ShortName == "link1.txt");
            var L2 = Root.Single(E => E.ShortName == "link2.txt");
            Assert.Equal(L1.InodeId, L2.InodeId);
            Assert.Equal(2u, L1.LinkCount);
            Assert.Equal(2u, L2.LinkCount);
            Assert.Equal("hardlinked content\n", Encoding.ASCII.GetString(R.Read("link1.txt")));
            Assert.Equal("hardlinked content\n", Encoding.ASCII.GetString(R.Read("link2.txt")));

            var Ro = Root.Single(E => E.ShortName == "ro.txt");
            Assert.Equal(0x124u, Ro.Mode);
            Assert.Equal(10u, Ro.User);
            Assert.Equal(20u, Ro.Group);
            Assert.Equal(FixedTime.AddHours(-1), Ro.Modified);
            Assert.Equal("read only\n", Encoding.ASCII.GetString(R.Read("ro.txt")));
            var Suid = Root.Single(E => E.ShortName == "suid.bin");
            Assert.Equal(0x9EDu, Suid.Mode);
            Assert.Equal(1000u, Suid.User);
            Assert.Equal(1001u, Suid.Group);
            Assert.Equal(FixedTime.AddHours(-2), Suid.Modified);
            Assert.Equal(Pattern(600, 7, 3), R.Read("suid.bin"));
            Assert.Equal(0x1A4u, Root.Single(E => E.ShortName == "hello.txt").Mode);

            Assert.Null(R.Read("missing"));
            Assert.Null(R.Read("sub/file"));
            Assert.Null(R.ReadLink("hello.txt"));
            Assert.Null(R.ReadDevice("hello.txt"));
            Assert.Empty(R.ReadDir("/sub"));
            Assert.Null(R.GetDirectoryIdentity("/hello.txt"));
            Assert.Equal("sco-bfs:root", R.GetDirectoryIdentity(""));

            var Imported = new LinuxFilesystem();
            new ScoBfsFilesystemPlugin().GetFilesystemReader(Image).ReadToFs(Imported);
            Assert.True(Imported.ReadComplete);
            Assert.Equal(Pattern(3000, 37, 11),
                ((FsFile)Imported.Fs.GetElement("/pattern.bin")).Content);
            var IL1 = Imported.Fs.GetElement("/link1.txt");
            var IL2 = Imported.Fs.GetElement("/link2.txt");
            Assert.NotNull(IL1.HardlinkId);
            Assert.Equal(IL1.HardlinkId, IL2.HardlinkId);
        }

        private static LinuxFilesystem MakeTree()
        {
            var Fs = new LinuxFilesystem();
            Fs.FsSize = 2L * 1024 * 1024;
            Fs.SetFilesystemOption("sco-bfs", "fsname", "SCOFS1");
            Fs.SetFilesystemOption("sco-bfs", "volume", "SCOVOL");
            Fs.SetFilesystemOption("sco-bfs", "inodes", "96");
            Fs.Fs.Root.User = 0;
            Fs.Fs.Root.Group = 1;
            Fs.Fs.Root.Mode = 0x1ED;
            Fs.Fs.Root.Modified = FixedTime;

            Fs.Fs.Root.Items.Add(new FsFile("hello.txt", 0, 0, 0x1A4,
                Encoding.ASCII.GetBytes("Hello SCO BFS!\n")));
            Fs.Fs.Root.Items.Add(new FsFile("empty", 0, 0, 0x1A4, Array.Empty<byte>()));
            Fs.Fs.Root.Items.Add(new FsFile("pattern.bin", 0, 0, 0x1A4, Pattern(3000, 37, 11)));
            Fs.Fs.Root.Items.Add(new FsFile("README", 0, 0, 0x1A4,
                Encoding.ASCII.GetBytes("README text\n")));
            Fs.Fs.Root.Items.Add(new FsFile("123456789.abcd", 0, 0, 0x1A4, Pattern(40, 3, 1)));
            Fs.Fs.Root.Items.Add(new FsFile("link1.txt", 0, 0, 0x1A4,
                Encoding.ASCII.GetBytes("hardlinked content\n")) { HardlinkId = 42 });
            Fs.Fs.Root.Items.Add(new FsFile("link2.txt", 0, 0, 0x1A4,
                Encoding.ASCII.GetBytes("different ignored content")) { HardlinkId = 42 });
            Fs.Fs.Root.Items.Add(new FsFile("caf\u00e9.txt", 0, 0, 0x1A4,
                Encoding.ASCII.GetBytes("cafe utf8\n")));
            Fs.Fs.Root.Items.Add(new FsFile("\u0414\u0430\u043d\u043d\u044b\u0435", 0, 0, 0x1A4,
                Encoding.ASCII.GetBytes("unicode name\n")));
            Fs.Fs.Root.Items.Add(new FsFile("ro.txt", 10, 20, 0x124,
                Encoding.ASCII.GetBytes("read only\n"))
            {
                Modified = FixedTime.AddHours(-1)
            });
            Fs.Fs.Root.Items.Add(new FsFile("suid.bin", 1000, 1001, 0x9ED, Pattern(600, 7, 3))
            {
                Modified = FixedTime.AddHours(-2)
            });
            foreach (var Item in Fs.Fs.Root.Items)
                if (Item.Modified != FixedTime.AddHours(-1) && Item.Modified != FixedTime.AddHours(-2))
                    Item.Modified = FixedTime;
            return Fs;
        }

        [Fact]
        public void Writer_RoundTripsFlatTree()
        {
            var Fs = MakeTree();
            var W = new ScoBfsWriter();
            Assert.True(W.CheckFilesystem(Fs));
            W.WriteFs(Fs);
            byte[] Img = W.RawStream;
            Assert.NotNull(Img);
            Assert.Equal(2097152, Img.Length);
            Assert.Equal(0x1BADFACEu, U32(Img, 0));
            Assert.Equal((uint)(512 + 96 * 64), U32(Img, 4));
            Assert.Equal((uint)(Img.Length - 1), U32(Img, 8));
            Assert.Equal(0xFFFFFFFFu, U32(Img, 12));
            Assert.Equal(0xFFFFFFFFu, U32(Img, 16));
            Assert.Equal(0xFFFFFFFFu, U32(Img, 20));
            Assert.Equal(0xFFFFFFFFu, U32(Img, 24));
            Assert.Equal("SCOFS1", Encoding.ASCII.GetString(Img, 28, 6));
            Assert.Equal("SCOVOL", Encoding.ASCII.GetString(Img, 34, 6));

            var WTo = new ScoBfsWriter();
            using (var Ms = new MemoryStream())
            {
                Assert.True(WTo.WriteFsTo(Ms, Fs));
                Assert.Equal(Img.Length, Ms.Length);
                Assert.Equal((byte)0xCE, Ms.ToArray()[0]);
            }

            Assert.True(ScoBfsReader.IsScoBfs(new ImageData(Img)));
            var R = new ScoBfsReader(Img);
            Assert.True(R.IsComplete);
            Assert.Equal("SCOFS1", R.FsName);
            Assert.Equal("SCOVOL", R.Volume);
            Assert.Equal(96, R.InodeCount);
            Assert.Equal(4096, R.TotalBlocks);
            Assert.True(R.TryGetRootFsItem(out uint U, out uint G, out uint M));
            Assert.Equal(0u, U);
            Assert.Equal(1u, G);
            Assert.Equal(0x1EDu, M);

            var Root = R.ReadDir("/");
            Assert.Equal(11, Root.Length);
            Assert.Equal("Hello SCO BFS!\n", Encoding.ASCII.GetString(R.Read("hello.txt")));
            Assert.Empty(R.Read("empty"));
            Assert.Equal(Pattern(3000, 37, 11), R.Read("pattern.bin"));
            Assert.Equal(Pattern(40, 3, 1), R.Read("123456789.abcd"));
            Assert.Equal("hardlinked content\n", Encoding.ASCII.GetString(R.Read("link1.txt")));
            Assert.Equal("hardlinked content\n", Encoding.ASCII.GetString(R.Read("link2.txt")));
            var L1 = Root.Single(E => E.ShortName == "link1.txt");
            var L2 = Root.Single(E => E.ShortName == "link2.txt");
            Assert.Equal(L1.InodeId, L2.InodeId);
            Assert.Equal(2u, L1.LinkCount);
            Assert.Equal(2u, L2.LinkCount);
            Assert.Equal("cafe utf8\n", Encoding.ASCII.GetString(R.Read("caf\u00e9.txt")));
            Assert.Equal("unicode name\n", Encoding.ASCII.GetString(R.Read("\u0414\u0430\u043d\u043d\u044b\u0435")));
            var Ro = Root.Single(E => E.ShortName == "ro.txt");
            Assert.Equal(0x124u, Ro.Mode);
            Assert.Equal(10u, Ro.User);
            Assert.Equal(20u, Ro.Group);
            Assert.Equal(FixedTime.AddHours(-1), Ro.Modified);
            var Suid = Root.Single(E => E.ShortName == "suid.bin");
            Assert.Equal(0x9EDu, Suid.Mode);
            Assert.Equal(1000u, Suid.User);
            Assert.Equal(1001u, Suid.Group);
            Assert.Equal(FixedTime.AddHours(-2), Suid.Modified);
            Assert.Equal(Pattern(600, 7, 3), R.Read("suid.bin"));
            Assert.Equal(FixedTime, Root.Single(E => E.ShortName == "hello.txt").Modified);

            var Imported = new LinuxFilesystem();
            new ScoBfsFilesystemPlugin().GetFilesystemReader(Img).ReadToFs(Imported);
            Assert.True(Imported.ReadComplete);
            Assert.Equal(Pattern(3000, 37, 11),
                ((FsFile)Imported.Fs.GetElement("/pattern.bin")).Content);
        }

        [Fact]
        public void Writer_MatchesRealMkfsEmptyImageByteForByte()
        {
            byte[] Mkfs = GzFixture("sco-bfs-mkfs-1m.img.gz");
            uint RootMTime = U32(Mkfs, 512 + 40);
            DateTime RootTime = DateTimeOffset.FromUnixTimeSeconds(RootMTime).UtcDateTime;
            var Fs = new LinuxFilesystem();
            Fs.FsSize = 1048576;
            Fs.SetFilesystemOption("sco-bfs", "fsname", "MYFS");
            Fs.SetFilesystemOption("sco-bfs", "volume", "MYVOL");
            Fs.Fs.Root.User = 0;
            Fs.Fs.Root.Group = 1;
            Fs.Fs.Root.Mode = 0x1ED;
            Fs.Fs.Root.Modified = RootTime;
            var W = new ScoBfsWriter();
            Assert.True(W.CheckFilesystem(Fs));
            W.WriteFs(Fs);
            byte[] Ours = W.RawStream;
            Assert.Equal(Mkfs.Length, Ours.Length);
            Assert.Equal(Mkfs, Ours);

            // Non-multiple-of-8 inode count image from mkfs -N 50:
            byte[] N50 = GzFixture("sco-bfs-mkfs-n50.img.gz");
            uint RootMTime50 = U32(N50, 512 + 40);
            var Fs50 = new LinuxFilesystem();
            Fs50.FsSize = 1048576;
            Fs50.SetFilesystemOption("sco-bfs", "inodes", "50");
            Fs50.Fs.Root.User = 0;
            Fs50.Fs.Root.Group = 1;
            Fs50.Fs.Root.Mode = 0x1ED;
            Fs50.Fs.Root.Modified = DateTimeOffset.FromUnixTimeSeconds(RootMTime50).UtcDateTime;
            var W50 = new ScoBfsWriter();
            Assert.True(W50.CheckFilesystem(Fs50));
            W50.WriteFs(Fs50);
            Assert.Equal(N50, W50.RawStream);
        }

        [Fact]
        public void Writer_AutoSizesAndOptionFallbacks()
        {
            var Fs = new LinuxFilesystem();
            Fs.Fs.Root.Mode = 0x1ED;
            Fs.Fs.Root.Modified = FixedTime;
            Fs.Fs.Root.Items.Add(new FsFile("auto.txt", 0, 0, 0x1A4,
                Encoding.ASCII.GetBytes("auto sized\n")));
            Fs.Fs.Root.Items.Add(new FsFile("A.TXT", 0, 0, 0x1A4, new byte[] { 1 }));
            Fs.Fs.Root.Items.Add(new FsFile("a.txt", 0, 0, 0x1A4, new byte[] { 2 }));
            var W = new ScoBfsWriter();
            Assert.True(W.CheckFilesystem(Fs));
            W.WriteFs(Fs);
            byte[] Img = W.RawStream;
            Assert.NotNull(Img);
            Assert.Equal(0, Img.Length % 512);
            // The minimum volume is 1 + 6 inode blocks + 32 data blocks = 39 blocks.
            Assert.Equal(39 * 512, Img.Length);
            var R = new ScoBfsReader(Img);
            Assert.True(R.IsComplete);
            Assert.Equal(48, R.InodeCount);
            Assert.Equal(39, R.TotalBlocks);
            Assert.Equal("", R.FsName);
            Assert.Equal("", R.Volume);
            Assert.Equal("auto sized\n", Encoding.ASCII.GetString(R.Read("auto.txt")));
            Assert.Equal(new byte[] { 1 }, R.Read("A.TXT"));
            Assert.Equal(new byte[] { 2 }, R.Read("a.txt"));

            // Explicit non-multiple-of-8 inode count (50) and short labels.
            var Fs2 = new LinuxFilesystem();
            Fs2.SetFilesystemOption("sco-bfs", "blocks", "1024");
            Fs2.SetFilesystemOption("sco-bfs", "inodes", "50");
            Fs2.SetFilesystemOption("sco-bfs", "fsname", "F");
            Fs2.SetFilesystemOption("sco-bfs", "volume", "VOL");
            Fs2.Fs.Root.Mode = 0x1ED;
            Fs2.Fs.Root.Modified = FixedTime;
            Fs2.Fs.Root.Items.Add(new FsFile("x.bin", 0, 0, 0x1A4, Pattern(1300)));
            var W2 = new ScoBfsWriter();
            Assert.True(W2.CheckFilesystem(Fs2));
            W2.WriteFs(Fs2);
            byte[] Img2 = W2.RawStream;
            Assert.Equal(1024 * 512, Img2.Length);
            var R2 = new ScoBfsReader(Img2);
            Assert.True(R2.IsComplete);
            Assert.Equal(50, R2.InodeCount);
            Assert.Equal("F", R2.FsName);
            Assert.Equal("VOL", R2.Volume);
            Assert.Equal(Pattern(1300), R2.Read("x.bin"));
            // Free blocks are not touched after file contents; image ends at blocks*512.
            Assert.Equal(1024 * 512, Img2.Length);
        }

        [Fact]
        public void Writer_RejectsInvalidInputAndOptions()
        {
            var Plugin = new ScoBfsFilesystemPlugin();
            Func<LinuxFilesystem, bool> Check = F => Plugin.CheckFilesystem(F);
            LinuxFilesystem Make() { var F = new LinuxFilesystem(); F.Fs.Root.Mode = 0x1ED; return F; }

            Assert.False(Check(null));

            // Unsupported hierarchy/types.
            var SubDir = Make();
            SubDir.Fs.Root.Items.Add(new FsDir("sub", 0, 0, 0x1ED));
            Assert.False(Check(SubDir));
            foreach (var Item in new FilesystemItem[]
            {
                new FsLink("link", 0, 0, 0x1FF, "target"),
                new FsChar("tty", 0, 0, 0x1A4),
                new FsBlock("blk", 0, 0, 0x1A4),
                new FsFifo("fifo", 0, 0, 0x1A4),
                new FsSocket("sock", 0, 0, 0x1A4)
            })
            {
                var F = Make();
                F.Fs.Root.Items.Add(Item);
                Assert.False(Check(F));
            }

            var RootXattr = Make();
            RootXattr.Fs.Root.Xattrs["user.test"] = new byte[] { 1 };
            Assert.False(Check(RootXattr));
            var FileXattr = Make();
            var XF = new FsFile("x.txt", 0, 0, 0x1A4, Array.Empty<byte>());
            XF.Xattrs["user.test"] = new byte[] { 1 };
            FileXattr.Fs.Root.Items.Add(XF);
            Assert.False(Check(FileXattr));

            // Names.
            foreach (string Bad in new[] { "", ".", "..", "0123456789abcde", "\u0416\u0416\u0416\u0416\u0416\u0416\u0416\u0416" })
            {
                var F = Make();
                F.Fs.Root.Items.Add(new FsFile(Bad, 0, 0, 0x1A4, Array.Empty<byte>()));
                Assert.False(Check(F));
            }
            var Dup = Make();
            Dup.Fs.Root.Items.Add(new FsFile("dup.txt", 0, 0, 0x1A4, Array.Empty<byte>()));
            Dup.Fs.Root.Items.Add(new FsFile("dup.txt", 0, 0, 0x1A4, Array.Empty<byte>()));
            Assert.False(Check(Dup));
            var NulName = Make();
            NulName.Fs.Root.Items.Add(new FsFile("bad\0name", 0, 0, 0x1A4, Array.Empty<byte>()));
            Assert.False(Check(NulName));

            // Options.
            var BadBlocks = Make();
            BadBlocks.SetFilesystemOption("sco-bfs", "blocks", "abc");
            Assert.False(Check(BadBlocks));
            var NegBlocks = Make();
            NegBlocks.SetFilesystemOption("sco-bfs", "blocks", "-1");
            Assert.False(Check(NegBlocks));
            var SmallBlocks = Make();
            SmallBlocks.SetFilesystemOption("sco-bfs", "blocks", "32");
            Assert.False(Check(SmallBlocks));
            var BadInodes = Make();
            BadInodes.SetFilesystemOption("sco-bfs", "inodes", "513");
            Assert.False(Check(BadInodes));
            var InodesTooSmall = Make();
            InodesTooSmall.SetFilesystemOption("sco-bfs", "inodes", "2");
            InodesTooSmall.Fs.Root.Items.Add(new FsFile("a", 0, 0, 0x1A4, new byte[] { 1 }));
            InodesTooSmall.Fs.Root.Items.Add(new FsFile("b", 0, 0, 0x1A4, new byte[] { 1 }));
            Assert.False(Check(InodesTooSmall));
            var BadLabel = Make();
            BadLabel.SetFilesystemOption("sco-bfs", "volume", "");
            Assert.False(Check(BadLabel));
            var LongLabel = Make();
            LongLabel.SetFilesystemOption("sco-bfs", "fsname", "1234567");
            Assert.False(Check(LongLabel));
            var BadFsSize = Make();
            BadFsSize.FsSize = 1000;
            Assert.False(Check(BadFsSize));
            var TooSmall = Make();
            TooSmall.SetFilesystemOption("sco-bfs", "blocks", "64");
            TooSmall.Fs.Root.Items.Add(new FsFile("big", 0, 0, 0x1A4, Pattern(40000)));
            Assert.False(Check(TooSmall));

            // Root directory capacity (32 entries in one reserved block) vs inodes.
            var DirCapacity = Make();
            DirCapacity.SetFilesystemOption("sco-bfs", "inodes", "32");
            for (int I = 0; I < 31; I++)
                DirCapacity.Fs.Root.Items.Add(new FsFile("f" + I.ToString("D2"), 0, 0, 0x1A4,
                    new byte[] { (byte)I }));
            Assert.False(Check(DirCapacity));

            // 48 explicit inodes can hold 47 unique files (root + 47); the 48th file exceeds them.
            var TooManyInodes = Make();
            TooManyInodes.SetFilesystemOption("sco-bfs", "inodes", "48");
            for (int I = 0; I < 48; I++)
                TooManyInodes.Fs.Root.Items.Add(new FsFile("f" + I.ToString("D2"), 0, 0, 0x1A4,
                    new byte[] { (byte)I }));
            Assert.False(Check(TooManyInodes));

            // Hardlinked files are allowed and share inode/content.
            var Hard = Make();
            Hard.Fs.Root.Items.Add(new FsFile("h1", 0, 0, 0x1A4, new byte[] { 1, 2, 3 }) { HardlinkId = 7 });
            Hard.Fs.Root.Items.Add(new FsFile("h2", 0, 0, 0x1A4, new byte[] { 9 }) { HardlinkId = 7 });
            Assert.True(Check(Hard));
        }

        [Fact]
        public void Reader_HandlesDamagedImages()
        {
            byte[] Good = GzFixture("sco-bfs-independent.img.gz");
            Assert.Throws<InvalidOperationException>(() => new ScoBfsReader(null));
            Assert.Throws<InvalidOperationException>(() => new ScoBfsReader(new byte[64]));
            Assert.False(ScoBfsReader.IsScoBfs(new ImageData(new byte[64])));

            byte[] BadMagic = (byte[])Good.Clone();
            WU32(BadMagic, 0, 0x12345678);
            Assert.False(ScoBfsReader.IsScoBfs(new ImageData(BadMagic)));
            Assert.Throws<InvalidOperationException>(() => new ScoBfsReader(BadMagic));

            byte[] BadStart = (byte[])Good.Clone();
            WU32(BadStart, 4, 560); // inode bytes are not a multiple of 64
            Assert.Throws<InvalidOperationException>(() => new ScoBfsReader(BadStart));

            byte[] TooManyInodes = (byte[])Good.Clone();
            WU32(TooManyInodes, 4, (uint)(512 + 513 * 64));
            Assert.False(ScoBfsReader.IsScoBfs(new ImageData(TooManyInodes)));
            Assert.Throws<InvalidOperationException>(() => new ScoBfsReader(TooManyInodes));

            byte[] BadEnd = (byte[])Good.Clone();
            WU32(BadEnd, 8, (uint)(Good.Length - 2)); // not block aligned
            Assert.False(ScoBfsReader.IsScoBfs(new ImageData(BadEnd)));
            Assert.Throws<InvalidOperationException>(() => new ScoBfsReader(BadEnd));

            byte[] Truncated = Good.Take(Good.Length - 512).ToArray();
            Assert.False(ScoBfsReader.IsScoBfs(new ImageData(Truncated)));
            Assert.Throws<InvalidOperationException>(() => new ScoBfsReader(Truncated));

            byte[] BadRootType = (byte[])Good.Clone();
            WU32(BadRootType, 512 + 16, 1); // root vtype=file
            Assert.Throws<InvalidOperationException>(() => new ScoBfsReader(BadRootType));

            byte[] BadRootBlock = (byte[])Good.Clone();
            WU32(BadRootBlock, 512 + 4, 0xFFFFFF00);
            Assert.Throws<InvalidOperationException>(() => new ScoBfsReader(BadRootBlock));

            // Root directory size not divisible by 16 -> incomplete, entries still parsed.
            byte[] BadDirSize = (byte[])Good.Clone();
            uint OldEnd = U32(Good, 512 + 12);
            WU32(BadDirSize, 512 + 12, OldEnd + 1);
            var RDS = new ScoBfsReader(BadDirSize);
            Assert.False(RDS.IsComplete);
            Assert.Equal(11, RDS.ReadDir("/").Length);

            // Unclean flags (interrupted compaction) mark incomplete but remain readable.
            byte[] Unclean = (byte[])Good.Clone();
            WU32(Unclean, 12, 1);
            WU32(Unclean, 16, 2);
            var RU = new ScoBfsReader(Unclean);
            Assert.False(RU.IsComplete);
            Assert.True(RU.IsUnclean);
            Assert.Equal("Hello SCO BFS!\n", Encoding.ASCII.GetString(RU.Read("hello.txt")));

            // First file entry points to an out-of-range inode.
            byte[] BadEntryIno = (byte[])Good.Clone();
            int RootData = (int)U32(Good, 512 + 4) * 512;
            ushort FirstIno = (ushort)(Good[RootData + 32] | (Good[RootData + 33] << 8));
            Assert.True(FirstIno >= 3);
            BadEntryIno[RootData + 32] = 0xFF;
            BadEntryIno[RootData + 33] = 0x7F;
            var RE = new ScoBfsReader(BadEntryIno);
            Assert.False(RE.IsComplete);
            Assert.Null(RE.Read("hello.txt"));
            Assert.Equal(Pattern(3000, 37, 11), RE.Read("pattern.bin"));

            // Corrupt the README inode (ino 6) end offset: entry is skipped, others survive.
            byte[] BadFile = (byte[])Good.Clone();
            int ReadmeOff = InodeOffset(96, 6);
            Assert.Equal((ushort)6, (ushort)(BadFile[ReadmeOff] | (BadFile[ReadmeOff + 1] << 8)));
            WU32(BadFile, ReadmeOff + 12, 0xFFFFFFF0);
            var RF = new ScoBfsReader(BadFile);
            Assert.False(RF.IsComplete);
            Assert.Null(RF.Read("README"));
            Assert.Equal(Pattern(3000, 37, 11), RF.Read("pattern.bin"));

            // Wrong inode number stored in the inode header.
            byte[] BadInoField = (byte[])Good.Clone();
            ReadmeOff = InodeOffset(96, 6);
            BadInoField[ReadmeOff] = 7;
            BadInoField[ReadmeOff + 1] = 0;
            var RI = new ScoBfsReader(BadInoField);
            Assert.False(RI.IsComplete);
            Assert.Null(RI.Read("README"));

            // nlink mismatch (README inode claims 2 links but only one directory entry).
            byte[] BadNlink = (byte[])Good.Clone();
            ReadmeOff = InodeOffset(96, 6);
            WU32(BadNlink, ReadmeOff + 32, 2);
            var RN = new ScoBfsReader(BadNlink);
            Assert.False(RN.IsComplete);
            Assert.NotNull(RN.Read("README"));
        }

        [Fact]
        public void Pipeline_InspectsLoadsAndStoresScoBfs()
        {
            string Input = Path.Combine(Path.GetTempPath(), "nyafs_scobfs_input.img");
            string Output = Path.Combine(Path.GetTempPath(), "nyafs_scobfs_output.img");
            try
            {
                File.WriteAllBytes(Input, GzFixture("sco-bfs-independent.img.gz"));
                var Parser = new ScriptParser(new ScriptBaseAll());
                var Proc = new ImageProcessor(Parser, new string[0]);
                Proc.Plugins.Load(new ScoBfsFilesystemPlugin());
                var Root = new ImageInspector(Proc.Plugins).Inspect("sco.img", File.ReadAllBytes(Input), "sco.img");
                Assert.Equal("sco-bfs", Root.Format);
                Proc.Process(Parser.ParseScript("load-sco", new[] { "load \"" + Input + "\"" }));
                var Loaded = Proc.GetFs();
                Assert.NotNull(Loaded);
                Assert.True(Loaded.Loaded);
                Assert.Equal("sco-bfs", Loaded.FilesystemFormat);
                Assert.Equal(Pattern(3000, 37, 11),
                    ((FsFile)Loaded.Fs.GetElement("/pattern.bin")).Content);
                Assert.Equal("hardlinked content\n",
                    Encoding.ASCII.GetString(((FsFile)Loaded.Fs.GetElement("/link1.txt")).Content));

                Proc.Process(Parser.ParseScript("store-sco", new[]
                {
                    "set ramfs sco-bfs.fsname PIPE1",
                    "set ramfs sco-bfs.volume PIPE2",
                    "set ramfs sco-bfs.blocks 4096",
                    "set ramfs sco-bfs.inodes 128",
                    "store \"" + Output + "\" ramfs sco-bfs"
                }));
                Assert.True(File.Exists(Output));
                byte[] Stored = File.ReadAllBytes(Output);
                Assert.Equal(4096 * 512, Stored.Length);
                Assert.True(ScoBfsReader.IsScoBfs(new ImageData(Stored)));
                var R = new ScoBfsReader(Stored);
                Assert.True(R.IsComplete);
                Assert.Equal("PIPE1", R.FsName);
                Assert.Equal("PIPE2", R.Volume);
                Assert.Equal(128, R.InodeCount);
                Assert.Equal(Pattern(3000, 37, 11), R.Read("pattern.bin"));
                Assert.Equal("unicode name\n", Encoding.UTF8.GetString(R.Read("\u0414\u0430\u043d\u043d\u044b\u0435")));
                var L1 = R.ReadDir("/").Single(E => E.ShortName == "link1.txt");
                var L2 = R.ReadDir("/").Single(E => E.ShortName == "link2.txt");
                Assert.Equal(L1.InodeId, L2.InodeId);
                Assert.Equal(2u, L1.LinkCount);
            }
            finally
            {
                if (File.Exists(Input)) File.Delete(Input);
                if (File.Exists(Output)) File.Delete(Output);
            }
        }
    }
}
