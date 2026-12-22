using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Types;
using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Elements.Fs;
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
using FChar = NyaFs.Filesystem.Universal.Items.Char;
using FDir = NyaFs.Filesystem.Universal.Items.Dir;
using FFile = NyaFs.Filesystem.Universal.Items.File;
using FLink = NyaFs.Filesystem.Universal.Items.SymLink;

namespace NyaFsTests
{
    public class AmigaSfsTests
    {
        private static readonly DateTime RootDate = new DateTime(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        private static readonly DateTime HelloDate = new DateTime(2021, 5, 6, 7, 8, 9, DateTimeKind.Utc);

        private static byte[] Fixture(string Name)
        {
            string Path = System.IO.Path.Combine(AppContext.BaseDirectory, "Fixtures", "sfs", Name);
            Assert.True(System.IO.File.Exists(Path), "Missing fixture " + Path);
            using var Stream = System.IO.File.OpenRead(Path);
            using var Gzip = new GZipStream(Stream, CompressionMode.Decompress);
            using var Out = new MemoryStream();
            Gzip.CopyTo(Out);
            return Out.ToArray();
        }

        private static byte[] Pattern(int Length, int Mul = 37, int Add = 11) =>
            Enumerable.Range(0, Length).Select(I => (byte)((I * Mul + Add) & 0xFF)).ToArray();

        private static uint ReadBe32(byte[] Data, int Offset) =>
            ((uint)Data[Offset] << 24) | ((uint)Data[Offset + 1] << 16) |
            ((uint)Data[Offset + 2] << 8) | Data[Offset + 3];

        private static void WriteBe32(byte[] Data, int Offset, uint Value)
        {
            Data[Offset] = (byte)(Value >> 24);
            Data[Offset + 1] = (byte)(Value >> 16);
            Data[Offset + 2] = (byte)(Value >> 8);
            Data[Offset + 3] = (byte)Value;
        }

        private static void SealSfs0Block(byte[] Data, int Offset, int BlockSize)
        {
            WriteBe32(Data, Offset + 4, 0);
            uint Sum = 0;
            for (int I = 0; I < BlockSize; I += 4)
                Sum = unchecked(Sum + ReadBe32(Data, Offset + I));
            WriteBe32(Data, Offset + 4, unchecked(0u - (Sum + 1u)));
        }

        private static uint FindDirFirstContainer(byte[] Data, int BlockSize, string Wanted)
        {
            uint RootContainer = ReadBe32(Data, 104);
            int RootOff = checked((int)RootContainer * BlockSize);
            uint First = ReadBe32(Data, RootOff + 24 + 16);
            uint Blk = First;
            int Guard = 0;
            while ((Blk != 0) && (Guard++ < 1000))
            {
                int Off = checked((int)Blk * BlockSize);
                int Pos = 24;
                while (Pos + 27 + 2 <= BlockSize)
                {
                    int NameStart = Pos + 25;
                    if (Data[Off + NameStart] == 0)
                        break;
                    int NameEnd = Array.IndexOf(Data, (byte)0, Off + NameStart, BlockSize - NameStart) - Off;
                    if (NameEnd < 0)
                        break;
                    int CommentEnd = Array.IndexOf(Data, (byte)0, Off + NameEnd + 1, BlockSize - NameEnd - 1) - Off;
                    if (CommentEnd < 0)
                        break;
                    string Name = Encoding.Latin1.GetString(Data, Off + NameStart, NameEnd - NameStart);
                    if (Name == Wanted)
                        return ReadBe32(Data, Off + Pos + 16);
                    int Len = CommentEnd + 1 - Pos;
                    if ((Len & 1) != 0)
                        Len++;
                    Pos += Len;
                }
                Blk = ReadBe32(Data, Off + 16);
            }
            throw new InvalidOperationException("Directory not found: " + Wanted);
        }

        private static LinuxFilesystem WriterTree(bool Sfs2, int BlockSize)
        {
            string Prefix = Sfs2 ? "sfs2" : "amiga-sfs";
            var Fs = new LinuxFilesystem();
            Fs.FsSize = 4L * 1024 * 1024;
            Fs.SetFilesystemOption(Prefix, "name", Sfs2 ? "WRT2" : "WRT0");
            Fs.SetFilesystemOption(Prefix, "blocksize", BlockSize.ToString());
            Fs.Fs.Root.User = 1;
            Fs.Fs.Root.Group = 2;
            Fs.Fs.Root.Mode = 0x1FF;
            Fs.Fs.Root.Modified = RootDate;

            var Hello = new FFile("hello.txt", 123, 456, 0x1A4,
                Encoding.ASCII.GetBytes("hello sfs writer\n"));
            Hello.Modified = HelloDate;
            Hello.Xattrs["user.sfs.comment"] = Encoding.ASCII.GetBytes("note");
            Fs.Fs.Root.Items.Add(Hello);
            Fs.Fs.Root.Items.Add(new FFile("empty.bin", 0, 0, 0x1FF, Array.Empty<byte>()));
            Fs.Fs.Root.Items.Add(new FFile("big.bin", 7, 8, 0x1FF, Pattern(70000)));
            Fs.Fs.Root.Items.Add(new FFile("ro.txt", 0, 0, 0x124, Encoding.ASCII.GetBytes("read only\n")));
            string LongName = new string('A', 100) + ".txt";
            Fs.Fs.Root.Items.Add(new FFile(LongName, 0, 0, 0x1FF, Encoding.ASCII.GetBytes("long writer\n")));
            Fs.Fs.Root.Items.Add(new FFile("caf\u00E9.txt", 0, 0, 0x1FF, Encoding.ASCII.GetBytes("latin1 writer\n")));
            Fs.Fs.Root.Items.Add(new FLink("link", 0, 0, 0x1FF, "sub/nested.txt"));

            var Sub = new FDir("sub", 3, 4, 0x1FF);
            Sub.Items.Add(new FFile("sub/nested.txt", 0, 0, 0x1FF, Encoding.ASCII.GetBytes("nested writer\n")));
            var Deep = new FDir("sub/deep", 0, 0, 0x1FF);
            Deep.Items.Add(new FFile("sub/deep/deep.bin", 0, 0, 0x1FF, Pattern(1000, 13, 5)));
            Sub.Items.Add(Deep);
            Fs.Fs.Root.Items.Add(Sub);

            var Many = new FDir("many", 0, 0, 0x1FF);
            for (int I = 0; I < 130; I++)
                Many.Items.Add(new FFile("many/f" + I.ToString("D3") + ".bin", 0, 0, 0x1FF,
                    new byte[] { (byte)(I & 0xFF) }));
            Fs.Fs.Root.Items.Add(Many);
            return Fs;
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Reader_ReadsIndependentFixtures(bool Sfs2)
        {
            byte[] Data = Fixture(Sfs2 ? "sfs2-sample.img.gz" : "sfs0-sample.img.gz");
            Assert.Equal(4 * 1024 * 1024, Data.Length);
            var Classic = new AmigaSfsFilesystemPlugin();
            var Second = new AmigaSfs2FilesystemPlugin();
            Assert.Equal(!Sfs2, Classic.DetectFilesystem(new ImageData(Data)));
            Assert.Equal(Sfs2, Second.DetectFilesystem(new ImageData(Data)));
            Assert.Equal(!Sfs2, SfsFormat.IsSfs0(Data));
            Assert.Equal(Sfs2, SfsFormat.IsSfs2(Data));

            var Reader = new SfsReader(Data, null, Sfs2);
            Assert.True(Reader.IsComplete);
            Assert.Equal(Sfs2, Reader.IsSfs2);
            Assert.Equal(Sfs2 ? "SFS2FIX" : "SFS0FIX", Reader.VolumeName);
            Assert.False(Reader.CaseSensitive);
            Assert.Equal(4 * 1024 * 1024L, Reader.VolumeBytes);
            Assert.Equal(Sfs2 ? 4096u : 8192u, Reader.TotalBlocks);
            Assert.Equal(Sfs2 ? 1024 : 512, Reader.BlockSize);
            Assert.Equal(Sfs2 ? 3641u : 7441u, Reader.FreeBlocks);
            Assert.Equal(0u, Reader.DeletedBlocks);
            Assert.Equal(0u, Reader.DeletedFiles);
            Assert.True(Reader.TryGetRootFsItem(out uint RootU, out uint RootG, out uint RootMode));
            Assert.Equal(10u, RootU);
            Assert.Equal(20u, RootG);
            Assert.Equal(0x1FFu, RootMode);
            Assert.Equal("sfs:1", Reader.GetDirectoryIdentity("/"));

            var Root = Reader.ReadDir("/");
            Assert.Equal(9, Root.Length);
            Assert.DoesNotContain(Root, E => E.ShortName == ".recycled");
            Assert.Contains(Root, E => E.ShortName == "subdir" && E.NodeType == FilesystemItemType.Directory);
            Assert.Contains(Root, E => E.ShortName == "many" && E.NodeType == FilesystemItemType.Directory);
            Assert.Contains(Root, E => E.ShortName == "link" && E.NodeType == FilesystemItemType.SymLink);
            var RootEntry = Root.Single(E => E.ShortName == "subdir");
            Assert.Equal(new DateTime(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc), RootEntry.Modified);

            var Hello = Root.Single(E => E.ShortName == "hello.txt");
            Assert.Equal(1234u, Hello.User);
            Assert.Equal(56u, Hello.Group);
            Assert.Equal(0x1B6u, Hello.Mode);
            Assert.Equal((uint)Encoding.ASCII.GetByteCount("Hello from independent SFS fixture!\n"), Hello.Size);
            Assert.Equal(new DateTime(2021, 5, 6, 7, 8, 9, DateTimeKind.Utc), Hello.Modified);
            Assert.Equal("Hello from independent SFS fixture!\n",
                Encoding.ASCII.GetString(Reader.Read("hello.txt")));
            Assert.Equal("fixture comment", Encoding.ASCII.GetString(Hello.Xattrs["user.sfs.comment"]));

            var Empty = Root.Single(E => E.ShortName == "empty.bin");
            Assert.Equal(0u, Empty.Size);
            Assert.NotNull(Reader.Read("empty.bin"));
            Assert.Empty(Reader.Read("empty.bin"));
            Assert.Equal(Pattern(300000), Reader.Read("/big.bin"));
            Assert.Equal(0x124u, Root.Single(E => E.ShortName == "ro.txt").Mode);
            Assert.Equal("read only\n", Encoding.ASCII.GetString(Reader.Read("ro.txt")));
            string LongName = new string('L', 100) + ".txt";
            Assert.Equal("long name\n", Encoding.ASCII.GetString(Reader.Read(LongName)));
            string Latin = "caf\u00E9.txt";
            Assert.Equal("latin1\n", Encoding.ASCII.GetString(Reader.Read(Latin)));
            Assert.Equal("subdir/nested.txt", Reader.ReadLink("/link"));
            Assert.Equal("nested\n", Encoding.ASCII.GetString(Reader.Read("subdir/nested.txt")));
            Assert.Equal(Enumerable.Range(0, 768).Select(I => (byte)(I & 0xFF)).ToArray(),
                Reader.Read("subdir/deep/deep.bin"));
            var Sub = Reader.ReadDir("subdir");
            Assert.Equal(2, Sub.Length);
            Assert.Contains(Sub, E => E.ShortName == "nested.txt");
            Assert.Contains(Sub, E => E.ShortName == "deep" && E.NodeType == FilesystemItemType.Directory);
            Assert.NotEqual("sfs:1", Reader.GetDirectoryIdentity("subdir"));

            var Many = Reader.ReadDir("many");
            Assert.Equal(120, Many.Length);
            Assert.All(Many, E => Assert.Equal(1u, E.Size));
            for (int I = 0; I < 120; I += 17)
            {
                string Name = "many/f" + I.ToString("D3") + ".bin";
                Assert.Equal(new byte[] { (byte)I }, Reader.Read(Name));
            }
            Assert.Equal(new byte[] { 119 }, Reader.Read("/many/f119.bin"));
            Assert.True(Reader.IsComplete);
            Assert.Null(Reader.ReadLink("hello.txt"));
            Assert.Null(Reader.Read("subdir"));
            Assert.Null(Reader.ReadDevice("hello.txt"));

            var Imported = new LinuxFilesystem();
            (Sfs2 ? (NyaFs.ImageFormat.Plugins.Base.FilesystemPlugin)Second : Classic)
                .GetFilesystemReader(Data).ReadToFs(Imported);
            Assert.True(Imported.ReadComplete);
            var ImpHello = (FFile)Imported.Fs.Root.Items.Single(I => I.ShortFilename == "hello.txt");
            Assert.Equal("Hello from independent SFS fixture!\n", Encoding.ASCII.GetString(ImpHello.Content));
            Assert.Equal(1234u, ImpHello.User);
            Assert.Equal(56u, ImpHello.Group);
            var ImpSub = (FDir)Imported.Fs.Root.Items.Single(I => I.ShortFilename == "subdir");
            Assert.NotNull(ImpSub.Items.Single(I => I.ShortFilename == "nested.txt"));
            Assert.NotNull(ImpSub.Items.Single(I => I.ShortFilename == "deep"));
            Assert.Equal("subdir/nested.txt",
                ((FLink)Imported.Fs.Root.Items.Single(I => I.ShortFilename == "link")).Target);
        }

        [Fact]
        public void Rdb_ExposesSfsPartitionAndReadsBothDirectAndRdbImages()
        {
            byte[] Data = Fixture("sfs2-rdb.hdf.gz");
            Assert.True(AmigaRdb.TryParse(Data, out var Parts));
            Assert.Single(Parts, P => P.Name == "DH0");
            Assert.Equal(0x53465302u, Parts[0].DosType);
            Assert.Equal("SFS\\2", AmigaRdb.DosTypeToString(Parts[0].DosType));
            Assert.Equal("SFS\\0", AmigaRdb.DosTypeToString(0x53465300));
            Assert.True(AmigaRdb.IsSfsDosType(0x53465300));
            Assert.True(AmigaRdb.IsSfsDosType(0x53465302));
            Assert.False(AmigaRdb.IsSfsDosType(0x50465303));

            var Plugin = new AmigaRdbImagePlugin();
            Assert.True(Plugin.DetectImage(new ImageData(Data)));
            var Children = Plugin.GetImages(new ImageData(Data));
            var Part = Assert.Single(Children);
            Assert.Equal("DH0", Part.Name);
            var Child = Part.Open();
            Assert.NotNull(Child);
            byte[] PartData = Child.Materialize();
            Assert.True(new AmigaSfs2FilesystemPlugin().DetectFilesystem(new ImageData(PartData)));
            Assert.False(new AmigaSfsFilesystemPlugin().DetectFilesystem(new ImageData(PartData)));
            var Reader = new SfsReader(PartData, null, true);
            Assert.True(Reader.IsComplete);
            Assert.True(Reader.IsSfs2);
            Assert.Equal("SFS2RDB", Reader.VolumeName);
            Assert.Equal("hello from RDB SFS2\n",
                Encoding.ASCII.GetString(Reader.Read("hello.txt")));
            Assert.Equal("hello from RDB SFS2\n",
                Encoding.ASCII.GetString(Reader.Read("sub/nested.txt")));
            Assert.Equal(2, Reader.ReadDir("/").Length);
            Assert.NotNull(Reader.ReadDir("/").Single(E => E.ShortName == "sub"));
            Assert.DoesNotContain(Reader.ReadDir("/"), E => E.ShortName == ".recycled");

            // The reader also locates the SFS partition in an RDB container directly.
            var Auto = new SfsReader(Data);
            Assert.True(Auto.IsComplete);
            Assert.True(Auto.IsSfs2);
            Assert.Equal("hello from RDB SFS2\n",
                Encoding.ASCII.GetString(Auto.Read("sub/nested.txt")));
            Assert.True(SfsFormat.IsSfs2(Data));
            Assert.False(SfsFormat.IsSfs0(Data));
        }

        [Theory]
        [InlineData(false, 512)]
        [InlineData(false, 1024)]
        [InlineData(false, 8192)]
        [InlineData(true, 512)]
        [InlineData(true, 1024)]
        [InlineData(true, 4096)]
        public void Writer_RoundtripsBothVariantsAndBlockSizes(bool Sfs2, int BlockSize)
        {
            var Fs = WriterTree(Sfs2, BlockSize);
            var Plugin = Sfs2 ? (NyaFs.ImageFormat.Plugins.Base.FilesystemPlugin)new AmigaSfs2FilesystemPlugin()
                : new AmigaSfsFilesystemPlugin();
            Assert.True(Plugin.CheckFilesystem(Fs));
            var Writer = Plugin.GetFilesystemWriter(Fs);
            Writer.WriteFs(Fs);
            byte[] Image = Writer.RawStream;
            Assert.NotNull(Image);
            Assert.Equal(4 * 1024 * 1024, Image.Length);
            Assert.True(SfsFormat.IsSfs2(Image) == Sfs2);
            Assert.True(SfsFormat.IsSfs0(Image) == !Sfs2);
            Assert.True(Plugin.DetectFilesystem(new ImageData(Image)));

            var Reader = new SfsReader(Image, null, Sfs2);
            Assert.True(Reader.IsComplete);
            Assert.Equal(Sfs2, Reader.IsSfs2);
            Assert.Equal(Sfs2 ? "WRT2" : "WRT0", Reader.VolumeName);
            Assert.Equal(BlockSize, Reader.BlockSize);
            Assert.Equal(4 * 1024 * 1024u / (uint)BlockSize, Reader.TotalBlocks);
            Assert.False(Reader.CaseSensitive);
            Assert.True(Reader.FreeBlocks > 0);
            Assert.True(Reader.TryGetRootFsItem(out uint RootU, out uint RootG, out uint RootMode));
            Assert.Equal(1u, RootU);
            Assert.Equal(2u, RootG);
            Assert.Equal(0x1FFu, RootMode);

            var Root = Reader.ReadDir("/");
            Assert.DoesNotContain(Root, E => E.ShortName == ".recycled");
            Assert.Equal(9, Root.Length);
            var Hello = Root.Single(E => E.ShortName == "hello.txt");
            Assert.Equal(123u, Hello.User);
            Assert.Equal(456u, Hello.Group);
            Assert.Equal(0x1B6u, Hello.Mode);
            Assert.Equal(HelloDate, Hello.Modified);
            Assert.Equal("note", Encoding.ASCII.GetString(Hello.Xattrs["user.sfs.comment"]));
            Assert.Equal("hello sfs writer\n", Encoding.ASCII.GetString(Reader.Read("hello.txt")));
            Assert.Empty(Reader.Read("empty.bin"));
            Assert.Equal(Pattern(70000), Reader.Read("big.bin"));
            Assert.Equal(0x124u, Root.Single(E => E.ShortName == "ro.txt").Mode);
            Assert.Equal("read only\n", Encoding.ASCII.GetString(Reader.Read("ro.txt")));
            string LongName = new string('A', 100) + ".txt";
            Assert.Equal("long writer\n", Encoding.ASCII.GetString(Reader.Read(LongName)));
            Assert.Equal("latin1 writer\n", Encoding.ASCII.GetString(Reader.Read("caf\u00E9.txt")));
            Assert.Equal("sub/nested.txt", Reader.ReadLink("link"));
            Assert.Equal("nested writer\n", Encoding.ASCII.GetString(Reader.Read("sub/nested.txt")));
            Assert.Equal(Pattern(1000, 13, 5), Reader.Read("sub/deep/deep.bin"));
            var Many = Reader.ReadDir("many");
            Assert.Equal(130, Many.Length);
            for (int I = 0; I < 130; I += 23)
                Assert.Equal(new byte[] { (byte)(I & 0xFF) }, Reader.Read("many/f" + I.ToString("D3") + ".bin"));
            Assert.Equal(new byte[] { 129 }, Reader.Read("many/f129.bin"));
            Assert.True(Reader.IsComplete);

            var Imported = new LinuxFilesystem();
            Plugin.GetFilesystemReader(Image).ReadToFs(Imported);
            Assert.True(Imported.ReadComplete);
            Assert.Equal(Pattern(70000),
                ((FFile)Imported.Fs.Root.Items.Single(I => I.ShortFilename == "big.bin")).Content);
        }

        [Fact]
        public void Writer_Options_AutoSize_ExplicitBlocks_NoRecycled_CaseSensitive()
        {
            // Auto sizing produces at least a 4 MiB volume aligned to 4 MiB.
            var Auto = new LinuxFilesystem();
            Auto.SetFilesystemOption("amiga-sfs", "name", "AUTO");
            Auto.Fs.Root.Items.Add(new FFile("a.txt", 0, 0, 0x1FF, Encoding.ASCII.GetBytes("auto\n")));
            var Classic = new AmigaSfsFilesystemPlugin();
            Assert.True(Classic.CheckFilesystem(Auto));
            var AutoWriter = Classic.GetFilesystemWriter(Auto);
            AutoWriter.WriteFs(Auto);
            Assert.True(AutoWriter.RawStream.Length >= 4 * 1024 * 1024);
            Assert.Equal(0, AutoWriter.RawStream.Length % (4 * 1024 * 1024));
            var AutoReader = new SfsReader(AutoWriter.RawStream, null, false);
            Assert.Equal("AUTO", AutoReader.VolumeName);
            Assert.Equal("auto\n", Encoding.ASCII.GetString(AutoReader.Read("a.txt")));
            Assert.Equal(0x40, AutoWriter.RawStream[20] & 0x40);

            // Explicit small volume in blocks.
            var Small = new LinuxFilesystem();
            Small.SetFilesystemOption("amiga-sfs", "name", "SMALL");
            Small.SetFilesystemOption("amiga-sfs", "blocks", "2048");
            Small.Fs.Root.Items.Add(new FFile("small.txt", 0, 0, 0x1FF, Encoding.ASCII.GetBytes("small\n")));
            Assert.True(Classic.CheckFilesystem(Small));
            var SmallWriter = Classic.GetFilesystemWriter(Small);
            SmallWriter.WriteFs(Small);
            Assert.Equal(2048 * 512, SmallWriter.RawStream.Length);
            Assert.Equal("small\n", Encoding.ASCII.GetString(new SfsReader(SmallWriter.RawStream).Read("small.txt")));

            // SFS2 without .recycled and with case-sensitive lookup.
            var Sensitive = new LinuxFilesystem();
            Sensitive.SetFilesystemOption("sfs2", "name", "CASE2");
            Sensitive.SetFilesystemOption("sfs2", "blocks", "2048");
            Sensitive.SetFilesystemOption("sfs2", "recycled", "false");
            Sensitive.SetFilesystemOption("sfs2", "case-sensitive", "true");
            Sensitive.Fs.Root.Items.Add(new FFile("Readme.txt", 0, 0, 0x1FF, Encoding.ASCII.GetBytes("upper\n")));
            Sensitive.Fs.Root.Items.Add(new FFile("README.TXT", 0, 0, 0x1FF, Encoding.ASCII.GetBytes("lower\n")));
            var Second = new AmigaSfs2FilesystemPlugin();
            Assert.True(Second.CheckFilesystem(Sensitive));
            var SensWriter = Second.GetFilesystemWriter(Sensitive);
            SensWriter.WriteFs(Sensitive);
            byte[] SensImage = SensWriter.RawStream;
            Assert.Equal(2048 * 512, SensImage.Length);
            Assert.Equal(0, SensImage[20] & 0x40);
            Assert.Equal(0x80, SensImage[20] & 0x80);
            var SensReader = new SfsReader(SensImage, null, true);
            Assert.True(SensReader.CaseSensitive);
            Assert.Equal("upper\n", Encoding.ASCII.GetString(SensReader.Read("Readme.txt")));
            Assert.Equal("lower\n", Encoding.ASCII.GetString(SensReader.Read("README.TXT")));
            Assert.Null(SensReader.Read("readme.txt"));
            Assert.Equal(2, SensReader.ReadDir("/").Length);
            Assert.DoesNotContain(SensReader.ReadDir("/"), E => E.ShortName == ".recycled");

            // Largest supported SFS2 block size (32768 bytes).
            var BigBlock = new LinuxFilesystem();
            BigBlock.FsSize = 4L * 1024 * 1024;
            BigBlock.SetFilesystemOption("sfs2", "name", "BIGBLK");
            BigBlock.SetFilesystemOption("sfs2", "blocksize", "32768");
            BigBlock.Fs.Root.Items.Add(new FFile("hi.txt", 0, 0, 0x1FF, Encoding.ASCII.GetBytes("big block\n")));
            Assert.True(Second.CheckFilesystem(BigBlock));
            var BigWriter = Second.GetFilesystemWriter(BigBlock);
            BigWriter.WriteFs(BigBlock);
            var BigReader = new SfsReader(BigWriter.RawStream, null, true);
            Assert.Equal(32768, BigReader.BlockSize);
            Assert.Equal(128u, BigReader.TotalBlocks);
            Assert.Equal("big block\n", Encoding.ASCII.GetString(BigReader.Read("hi.txt")));
        }

        [Fact]
        public void Writer_BuildsThreeLevelTreesAndMultipleAdminAreas()
        {
            var Fs = new LinuxFilesystem();
            Fs.SetFilesystemOption("amiga-sfs", "name", "DEEP0");
            var Bulk = new FDir("bulk", 0, 0, 0x1FF);
            for (int I = 0; I < 6050; I++)
            {
                byte[] Content = I < 2200 ? new byte[] { (byte)(I & 0xFF) } : Array.Empty<byte>();
                Bulk.Items.Add(new FFile("bulk/f" + I.ToString("D5"), 0, 0, 0x1FF, Content));
            }
            Fs.Fs.Root.Items.Add(Bulk);
            var Plugin = new AmigaSfsFilesystemPlugin();
            Assert.True(Plugin.CheckFilesystem(Fs));
            var Writer = Plugin.GetFilesystemWriter(Fs);
            Writer.WriteFs(Fs);
            byte[] Image = Writer.RawStream;
            Assert.Equal(4 * 1024 * 1024, Image.Length);
            // 6050 files need a 3-level object node tree and 2200 extents need a 3-level extent tree.
            var Reader = new SfsReader(Image, null, false);
            Assert.True(Reader.IsComplete);
            Assert.Equal("DEEP0", Reader.VolumeName);
            var Entries = Reader.ReadDir("bulk");
            Assert.Equal(6050, Entries.Length);
            for (int I = 0; I < 2200; I += 311)
                Assert.Equal(new byte[] { (byte)(I & 0xFF) },
                    Reader.Read("bulk/f" + I.ToString("D5")));
            Assert.Empty(Reader.Read("bulk/f06049"));
            Assert.Equal(new byte[] { 2199 & 0xFF }, Reader.Read("bulk/f02199"));
            Assert.True(Reader.IsComplete);
        }

        [Fact]
        public void Writer_RejectsInvalidNamesTypesOptionsAndSizes()
        {
            var Classic = new AmigaSfsFilesystemPlugin();
            var Second = new AmigaSfs2FilesystemPlugin();
            LinuxFilesystem Fs;

            Fs = new LinuxFilesystem();
            Fs.FsSize = 4 * 1024 * 1024;
            Fs.Fs.Root.Items.Add(new FFile("Readme.txt", 0, 0, 0x1FF, new byte[] { 1 }));
            Fs.Fs.Root.Items.Add(new FFile("README.TXT", 0, 0, 0x1FF, new byte[] { 1 }));
            Assert.False(Classic.CheckFilesystem(Fs));

            Fs = new LinuxFilesystem();
            Fs.FsSize = 4 * 1024 * 1024;
            Fs.SetFilesystemOption("amiga-sfs", "case-sensitive", "true");
            Fs.Fs.Root.Items.Add(new FFile("same", 0, 0, 0x1FF, new byte[0]));
            Fs.Fs.Root.Items.Add(new FFile("same", 0, 0, 0x1FF, new byte[0]));
            Assert.False(Classic.CheckFilesystem(Fs));

            foreach (string Bad in new[] { "bad:name", "bad\u0001name", ".", ".." })
            {
                Fs = new LinuxFilesystem();
                Fs.FsSize = 4 * 1024 * 1024;
                Fs.Fs.Root.Items.Add(new FFile(Bad, 0, 0, 0x1FF, Array.Empty<byte>()));
                Assert.False(Classic.CheckFilesystem(Fs));
            }

            Fs = new LinuxFilesystem();
            Fs.FsSize = 4 * 1024 * 1024;
            Fs.Fs.Root.Items.Add(new FFile(new string('a', 108), 0, 0, 0x1FF, Array.Empty<byte>()));
            Assert.False(Classic.CheckFilesystem(Fs));

            Fs = new LinuxFilesystem();
            Fs.FsSize = 4 * 1024 * 1024;
            Fs.Fs.Root.Items.Add(new FChar("dev", 0, 0, 0x1FF));
            Assert.False(Classic.CheckFilesystem(Fs));

            Fs = new LinuxFilesystem();
            Fs.FsSize = 4 * 1024 * 1024;
            Fs.SetFilesystemOption("amiga-sfs", "name", "bad:label");
            Assert.False(Classic.CheckFilesystem(Fs));

            Fs = new LinuxFilesystem();
            Fs.FsSize = 4 * 1024 * 1024;
            Fs.SetFilesystemOption("amiga-sfs", "name", new string('N', 108));
            Assert.False(Classic.CheckFilesystem(Fs));

            Fs = new LinuxFilesystem();
            Fs.FsSize = 4 * 1024 * 1024;
            Fs.SetFilesystemOption("amiga-sfs", "blocksize", "1536");
            Assert.False(Classic.CheckFilesystem(Fs));

            Fs = new LinuxFilesystem();
            Fs.FsSize = 4 * 1024 * 1024;
            Fs.SetFilesystemOption("amiga-sfs", "blocksize", "256");
            Assert.False(Classic.CheckFilesystem(Fs));

            Fs = new LinuxFilesystem();
            Fs.FsSize = 1001;
            Assert.False(Classic.CheckFilesystem(Fs));

            Fs = new LinuxFilesystem();
            Fs.SetFilesystemOption("amiga-sfs", "blocks", "32");
            Fs.Fs.Root.Items.Add(new FFile("x", 0, 0, 0x1FF, new byte[0]));
            Assert.False(Classic.CheckFilesystem(Fs));

            Fs = new LinuxFilesystem();
            Fs.FsSize = 4 * 1024 * 1024;
            Fs.Fs.Root.Items.Add(new FFile(".recycled", 0, 0, 0x1FF, new byte[0]));
            Assert.False(Classic.CheckFilesystem(Fs));

            Fs = new LinuxFilesystem();
            Fs.FsSize = 4 * 1024 * 1024;
            var WithLongComment = new FFile("c", 0, 0, 0x1FF, new byte[0]);
            WithLongComment.Xattrs["user.sfs.comment"] = new byte[80];
            Fs.Fs.Root.Items.Add(WithLongComment);
            Assert.False(Classic.CheckFilesystem(Fs));

            Fs = new LinuxFilesystem();
            Fs.FsSize = 4 * 1024 * 1024;
            Fs.Fs.Root.Items.Add(new FLink("link", 0, 0, 0x1FF, new string('t', 600)));
            Assert.False(Classic.CheckFilesystem(Fs));

            Fs = new LinuxFilesystem();
            Fs.FsSize = 4 * 1024 * 1024;
            Fs.Fs.Root.Items.Add(new FLink("link", 0, 0, 0x1FF, ""));
            Assert.False(Classic.CheckFilesystem(Fs));

            Fs = new LinuxFilesystem();
            Fs.FsSize = 4 * 1024 * 1024;
            Fs.SetFilesystemOption("sfs2", "blocksize", "bad");
            Assert.False(Second.CheckFilesystem(Fs));

            // '?' is legal in SFS names, including on disk.
            Fs = new LinuxFilesystem();
            Fs.SetFilesystemOption("sfs2", "blocks", "2048");
            Fs.Fs.Root.Items.Add(new FFile("what?.txt", 0, 0, 0x1FF, Encoding.ASCII.GetBytes("q\n")));
            Assert.True(Second.CheckFilesystem(Fs));
            var QWriter = Second.GetFilesystemWriter(Fs);
            QWriter.WriteFs(Fs);
            Assert.Equal("q\n", Encoding.ASCII.GetString(new SfsReader(QWriter.RawStream).Read("what?.txt")));
        }

        [Fact]
        public void Reader_HandlesRootFallback_InvalidInputAndDamage()
        {
            byte[] Good = Fixture("sfs0-sample.img.gz");
            Assert.Throws<InvalidOperationException>(() => new SfsReader(new byte[4096]));
            Assert.Throws<InvalidOperationException>(() => new SfsReader(Array.Empty<byte>()));
            Assert.False(SfsFormat.IsSfs0(new byte[4096]));
            Assert.False(SfsFormat.IsSfs2(new byte[4096]));

            // A bad primary root checksum falls back to the secondary copy.
            byte[] PrimaryBad = (byte[])Good.Clone();
            PrimaryBad[4] ^= 0x5A;
            var Fallback = new SfsReader(PrimaryBad, null, false);
            Assert.False(Fallback.IsComplete);
            Assert.Equal("SFS0FIX", Fallback.VolumeName);
            Assert.Equal("Hello from independent SFS fixture!\n",
                Encoding.ASCII.GetString(Fallback.Read("hello.txt")));

            // Both root copies bad: the reader refuses the volume.
            byte[] BothBad = (byte[])Good.Clone();
            BothBad[4] ^= 0x5A;
            BothBad[BothBad.Length - 512 + 4] ^= 0x5A;
            Assert.Throws<InvalidOperationException>(() => new SfsReader(BothBad));

            // Corrupt the extent B-tree root: the reader stays bounded and reports incomplete.
            byte[] ExtentBad = (byte[])Good.Clone();
            uint ExtentRoot = ReadBe32(Good, 108);
            ExtentBad[checked((int)ExtentRoot * 512)] ^= 0xFF;
            var BadExtentReader = new SfsReader(ExtentBad, null, false);
            Assert.True(BadExtentReader.IsComplete);
            Assert.Empty(BadExtentReader.Read("hello.txt"));
            Assert.False(BadExtentReader.IsComplete);

            // Corrupt a subdirectory container: other directories still load, the damaged one is empty.
            byte[] DirBad = (byte[])Good.Clone();
            uint ManyContainer = FindDirFirstContainer(DirBad, 512, "many");
            DirBad[checked((int)ManyContainer * 512)] ^= 0xFF;
            var BadDirReader = new SfsReader(DirBad, null, false);
            Assert.False(BadDirReader.IsComplete);
            Assert.Empty(BadDirReader.ReadDir("many"));
            Assert.Equal("Hello from independent SFS fixture!\n",
                Encoding.ASCII.GetString(BadDirReader.Read("hello.txt")));
            Assert.Equal("nested\n", Encoding.ASCII.GetString(BadDirReader.Read("subdir/nested.txt")));

            // Directory cycle in a container chain must not loop the reader.
            byte[] Cycle = (byte[])Good.Clone();
            uint RootContainer = ReadBe32(Good, 104);
            int RootOff = checked((int)RootContainer * 512);
            uint FirstChildContainer = ReadBe32(Good, RootOff + 24 + 16);
            // Make the first child container point to itself.
            for (int I = 0; I < 4; I++)
                Cycle[checked((int)FirstChildContainer * 512 + 16 + I)] =
                    Good[checked((int)FirstChildContainer * 512 + 8 + I)];
            SealSfs0Block(Cycle, checked((int)FirstChildContainer * 512), 512);
            var CycleReader = new SfsReader(Cycle, null, false);
            Assert.False(CycleReader.IsComplete);
            Assert.NotEmpty(CycleReader.ReadDir("/"));
        }

        [Fact]
        public void Pipeline_InspectsAndLoadsSfsAndRdbSfs2()
        {
            var Proc = new ImageProcessor(new ScriptParser(new ScriptBaseAll()), new string[0]);
            Proc.Plugins.Load(new AmigaRdbImagePlugin());
            Proc.Plugins.Load(new AmigaSfsFilesystemPlugin());
            Proc.Plugins.Load(new AmigaSfs2FilesystemPlugin());

            byte[] Raw = Fixture("sfs0-sample.img.gz");
            var RawRoot = new ImageInspector(Proc.Plugins).Inspect("sfs0.img", Raw, "sfs0.img");
            Assert.Equal("amiga-sfs", RawRoot.Format);
            var RawBlob = new BaseImageBlob();
            Assert.True(new ImagePipeline(Proc.Plugins, RawBlob).Load(Raw, "sfs0.img"));
            var RawFs = RawBlob.GetFilesystem();
            Assert.NotNull(RawFs);
            Assert.Equal("amiga-sfs", RawFs.FilesystemFormat);
            Assert.Equal("Hello from independent SFS fixture!\n",
                Encoding.ASCII.GetString(((FFile)RawFs.GetElement("hello.txt")).Content));

            byte[] Hdf = Fixture("sfs2-rdb.hdf.gz");
            var HdfRoot = new ImageInspector(Proc.Plugins).Inspect("rdb.hdf", Hdf, "rdb.hdf");
            Assert.Equal("amiga-rdb", HdfRoot.Format);
            var Child = Assert.Single(HdfRoot.Children);
            Assert.Equal("DH0", Child.Name);
            Assert.Equal("sfs2", Child.Format);
            var HdfBlob = new BaseImageBlob();
            Assert.True(new ImagePipeline(Proc.Plugins, HdfBlob).Load(Hdf, "rdb.hdf"));
            var HdfFs = HdfBlob.GetFilesystem();
            Assert.NotNull(HdfFs);
            Assert.Equal("sfs2", HdfFs.FilesystemFormat);
            Assert.Equal("hello from RDB SFS2\n",
                Encoding.ASCII.GetString(((FFile)HdfFs.GetElement("sub/nested.txt")).Content));
        }
    }
}
