using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Plugins;
using NyaFs.Processor;
using NyaFs.Processor.Scripting;
using NyaFsAncientFs;
using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Xunit;

namespace NyaFsTests
{
    public class HdvTests
    {
        private static string Fixture(string Name) =>
            Path.Combine(AppContext.BaseDirectory, "Fixtures", "hdv", Name);

        private static byte[] Partition(string Name, out string PartitionName,
            long ExpectedLength = -1)
        {
            var Image = ImageData.OpenFile(Fixture(Name));
            try
            {
                var Plugin = new HdvImagePlugin();
                Assert.True(Plugin.DetectImage(Image));

                var Images = Plugin.GetImages(Image);
                Assert.Single(Images);

                PartitionName = Images[0].Name;
                Assert.NotNull(Images[0].Open());
                var Result = Images[0].Open().Materialize();
                if (ExpectedLength >= 0)
                    Assert.Equal(ExpectedLength, Result.Length);
                return Result;
            }
            finally
            {
                Image.Dispose();
            }
        }

        [Fact]
        public void Hdv_LdosPartitionIsExposed()
        {
            var Data = Partition("ldos53.hdv", out string Name);
            Assert.Equal("LDOS53", Name);
            Assert.True(TrsDosReader.TryDetect(Data, Name));

            var Reader = new TrsDosReader(Data);
            var Root = Reader.ReadDir("/");
            Assert.Equal(6, Root.Length);
            Assert.Contains(Root, E => E.ShortName == "BOOT.SYS");
            Assert.Contains(Root, E => E.ShortName == "DIR.SYS");
            Assert.Contains(Root, E => E.ShortName == "HELLO.TXT");
            Assert.Contains(Root, E => E.ShortName == "BIG.BIN");
        }

        [Fact]
        public void Hdv_LdosFilesMatchReference()
        {
            var Data = Partition("ldos53.hdv", out _);
            var Reader = new TrsDosReader(Data);

            Assert.Equal(1024, Reader.Read("/BOOT.SYS").Length);
            Assert.Equal(8192, Reader.Read("/DIR.SYS").Length);
            Assert.Equal(10, Reader.Read("/HELLO.TXT").Length);
            Assert.Equal("Hello HDV!", Encoding.ASCII.GetString(Reader.Read("/HELLO.TXT")));
            Assert.Equal(5000, Reader.Read("/BIG.BIN").Length);
            Assert.Equal(0, Reader.Read("/EMPTY.DAT").Length);
            Assert.Equal(440, Reader.Read("/TEXT.TXT").Length);

            Assert.Equal("6aeaf4abaa1661b9edd3d15ad9c1882f076368cc5e40826269137776ec47665a",
                Hash(Reader.Read("/BOOT.SYS")));
            Assert.Equal("06c5f14ebeb3d07c19b1d81da5f57f513ec09633f2b6889d07674b13c6d8198f",
                Hash(Reader.Read("/DIR.SYS")));
            Assert.Equal("34398b85297bf7d9dfb59b8d511d8bbb44ab23e891570e4395e7871475fc8afb",
                Hash(Reader.Read("/BIG.BIN")));
            Assert.Equal("4ebe8eb2e4cbb16fc5ac880ec8ca01f470b3deffea11a50831c8b7b6961e1317",
                Hash(Reader.Read("/TEXT.TXT")));
        }

        [Fact]
        public void Hdv_LsDosFilesMatchReference()
        {
            var Data = Partition("lsdos63.hdv", out string Name);
            Assert.Equal("LSDOS63", Name);
            Assert.True(TrsDosReader.TryDetect(Data, Name));

            var Reader = new TrsDosReader(Data);
            Assert.Equal(6, Reader.ReadDir("/").Length);
            Assert.Equal(1024, Reader.Read("/BOOT.SYS").Length);
            Assert.Equal(8192, Reader.Read("/DIR.SYS").Length);
            Assert.Equal(5000, Reader.Read("/BIG.BIN").Length);
            Assert.Equal(440, Reader.Read("/TEXT.TXT").Length);
            Assert.Equal("dd637f0a94c43a19a48b545cc78d84edc4805ef544e2cbad76f72587acea4b3e",
                Hash(Reader.Read("/BOOT.SYS")));
            Assert.Equal("fe29351447650b5936cc24a323ed73d0861b7fe21a66bd4e7fb9cd412e6a3e77",
                Hash(Reader.Read("/DIR.SYS")));
        }

        [Fact]
        public void Hdv_MultiHeadFilesMatchReference()
        {
            var Data = Partition("ldos53-2h.hdv", out string Name,
                35L * 2 * 32 * 256);
            Assert.Equal("LDOS2H", Name);
            Assert.True(TrsDosReader.TryDetect(Data, Name));

            var Reader = new TrsDosReader(Data);
            Assert.Equal(6, Reader.ReadDir("/").Length);
            Assert.Equal(1280, Reader.Read("/BOOT.SYS").Length);
            Assert.Equal(8704, Reader.Read("/DIR.SYS").Length);
            Assert.Equal(5000, Reader.Read("/BIG.BIN").Length);
            Assert.Equal(440, Reader.Read("/TEXT.TXT").Length);
            Assert.Equal("9283dc8a0d77dded365c19b605631bfa4f23332b5172a14d9a6bac95d7f8ac98",
                Hash(Reader.Read("/BOOT.SYS")));
            Assert.Equal("1dce78d1908464b724ac8ad4c464e7e25d4d30c14964e908030a685ced37502d",
                Hash(Reader.Read("/DIR.SYS")));
            Assert.Equal("34398b85297bf7d9dfb59b8d511d8bbb44ab23e891570e4395e7871475fc8afb",
                Hash(Reader.Read("/BIG.BIN")));
        }

        [Fact]
        public void Hdv_HeadSplitPartitionIsFound()
        {
            // The disk has one partition on head 1 and nothing on head 0.
            var Image = ImageData.OpenFile(Fixture("hd.hdv"));
            try
            {
                var Plugin = new HdvImagePlugin();
                var Images = Plugin.GetImages(Image);
                Assert.Single(Images);
                Assert.Equal("HEAD1", Images[0].Name);

                var Data = Images[0].Open().Materialize();
                Assert.Equal(35L * 32 * 256, Data.Length);
                Assert.True(TrsDosReader.TryDetect(Data, "HEAD1"));

                var Reader = new TrsDosReader(Data);
                Assert.Equal(6, Reader.ReadDir("/").Length);
                Assert.Equal(1024, Reader.Read("/BOOT.SYS").Length);
                Assert.Equal(8192, Reader.Read("/DIR.SYS").Length);
                Assert.Equal(5000, Reader.Read("/BIG.BIN").Length);
                Assert.Equal("49a8f2cded7af6dc545f8d5d8a6d0493274637801d7731c547d66c7b22d76b18",
                    Hash(Reader.Read("/BOOT.SYS")));
                Assert.Equal("8cf9519365b2b5b0b7921692f7dfa7903a392738f43a7768e7f795b84cd69c82",
                    Hash(Reader.Read("/DIR.SYS")));
                Assert.Equal("34398b85297bf7d9dfb59b8d511d8bbb44ab23e891570e4395e7871475fc8afb",
                    Hash(Reader.Read("/BIG.BIN")));
            }
            finally
            {
                Image.Dispose();
            }
        }

        [Fact]
        public void Hdv_IsNotMistakenForAVolume()
        {
            var Data = Partition("ldos53.hdv", out _);
            // A partition is a hard disk volume, not a DMK floppy.
            Assert.False(TrsDosReader.TryDetect(Data, "volume.dmk"));
        }

        [Fact]
        public void Hdv_LoadsViaPipeline()
        {
            var Source = Fixture("ldos53.hdv");
            var Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "nyafs_hdv.hdv");
            File.Copy(Source, Path, true);

            var Previous = NyaFs.ImageFormat.Plugins.PluginHost.Current;
            try
            {
                var Parser = new ScriptParser(new ScriptBaseAll());
                var Proc = new ImageProcessor(Parser, new string[0]);
                Proc.Plugins.Load(new HdvImagePlugin());
                Proc.Plugins.Load(new TrsDosFilesystemPlugin());

                Proc.Process(Parser.ParseScript("t", new[] { "load \"" + Path + "\"" }));

                var Fs = Proc.GetFs();
                Assert.NotNull(Fs);
                Assert.True(Fs.Loaded);
                Assert.Equal("trsdos", Fs.FilesystemFormat);
                Assert.NotNull(Fs.GetElement("HELLO.TXT"));
                Assert.Equal(10, Fs.GetElement("HELLO.TXT").Size);
                Assert.Equal(5000, Fs.GetElement("BIG.BIN").Size);
            }
            finally
            {
                File.Delete(Path);
                NyaFs.ImageFormat.Plugins.PluginHost.SetCurrent(Previous);
            }
        }

        [Fact]
        public void Hdv_HardDiskWriterRoundTrip()
        {
            var Fs = new NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem();
            Fs.Fs.Root.Items.Add(new NyaFs.Filesystem.Universal.Items.File("HELLO.TXT",
                0, 0, 0x1A4, Encoding.ASCII.GetBytes("Hello HDV writer!\n")));
            Fs.Fs.Root.Items.Add(new NyaFs.Filesystem.Universal.Items.File("BIG.BIN",
                0, 0, 0x1A4, Pattern(40000)));
            Fs.Fs.Root.Items.Add(new NyaFs.Filesystem.Universal.Items.File("EMPTY.DAT",
                0, 0, 0x1A4, Array.Empty<byte>()));
            Fs.Fs.Root.Items.Add(new NyaFs.Filesystem.Universal.Items.File("RO.TXT",
                0, 0, 0x124, Encoding.ASCII.GetBytes("read only\n")));
            Fs.SetFilesystemOption("trsdos", "name", "TESTHD");
            Fs.SetFilesystemOption("trsdos", "date", "12/09/26");

            var Writer = new TrsDosHardDiskWriter(35, 2, 17, 8, 8);
            Assert.True(Writer.CheckFilesystem(Fs));
            Writer.WriteFs(Fs);
            var Image = Writer.RawStream;

            Assert.Equal(35L * 2 * 32 * 256, Image.Length);
            Assert.Equal(0x00, Image[0]);
            Assert.Equal(0xFE, Image[1]);
            Assert.Equal(17, Image[2]);
            Assert.Equal(0xF3, Image[3]);

            long Gat = 17L * 2 * 32 * 256;
            Assert.Equal("TESTHD  ", Encoding.ASCII.GetString(Image, (int)Gat + 0xD0, 8));
            Assert.Equal("12/09/26", Encoding.ASCII.GetString(Image, (int)Gat + 0xD8, 8));
            Assert.Equal(0x63, Image[Gat + 0xCB]);
            Assert.Equal(0x00, Image[Gat + 0xCC]);
            Assert.Equal(0x87, Image[Gat + 0xCD]);
            Assert.Equal(0xE0, Image[Gat + 0xCE]);
            Assert.Equal(0x42, Image[Gat + 0xCF]);
            Assert.Equal(0x03, Image[Gat + 0xF5]);
            Assert.Equal("RSH", Encoding.ASCII.GetString(Image, (int)Gat + 0xF6, 3));
            Assert.Equal(0x0C, Image[Gat + 0xF9]);
            Assert.Equal(0x10, Image[Gat + 0xFA]);
            Assert.Equal(0x00, Image[Gat + 0xFB]);
            Assert.Equal(34, Image[Gat + 0xFC]);
            Assert.Equal(0x3F, Image[Gat + 0xFD]);
            Assert.Equal(0xE7, Image[Gat + 0xFE]);
            Assert.Equal(17, Image[Gat + 0xFF]);

            var Reader = new TrsDosReader(Image);
            var Root = Reader.ReadDir("/");
            Assert.Equal(6, Root.Length);
            Assert.Contains(Root, E => E.ShortName == "BOOT.SYS");
            Assert.Contains(Root, E => E.ShortName == "DIR.SYS");
            Assert.Equal("Hello HDV writer!\n",
                Encoding.ASCII.GetString(Reader.Read("/HELLO.TXT")));
            Assert.Equal(Pattern(40000), Reader.Read("/BIG.BIN"));
            Assert.Equal(0, Reader.Read("/EMPTY.DAT").Length);
            Assert.Equal(0x124u, Root.First(E => E.ShortName == "RO.TXT").Mode);
            Assert.Equal(1280, Reader.Read("/BOOT.SYS").Length);
            Assert.Equal(8704, Reader.Read("/DIR.SYS").Length);
        }

        [Fact]
        public void Hdv_HardDiskWriterRejectsBadGeometry()
        {
            // A partition holds at most 203 cylinders (the GAT runs to byte 0xCA).
            Assert.Throws<ArgumentOutOfRangeException>(
                () => new TrsDosHardDiskWriter(204, 1, 17, 8, 4));
            Assert.Throws<ArgumentOutOfRangeException>(
                () => new TrsDosHardDiskWriter(35, 2, 17, 7, 8));
            Assert.Throws<ArgumentOutOfRangeException>(
                () => new TrsDosHardDiskWriter(35, 1, 17, 8, 8));
            Assert.Throws<ArgumentOutOfRangeException>(
                () => new TrsDosHardDiskWriter(35, 2, 35, 8, 8));
        }

        [Fact]
        public void Hdv_StoreRebuildsOnlyTheEditedPartition()
        {
            var Heads = 1;
            const int Cylinders = 35;
            var A = HardDiskPartition("HARDA", Cylinders, Heads, 0, new[]
            {
                ("HELLO.TXT", Encoding.ASCII.GetBytes("Hello partition A!\n")),
                ("BIG.BIN", Pattern(40000))
            });
            var B = HardDiskPartition("HARDB", Cylinders, Heads, Cylinders, new[]
            {
                ("TEXT.TXT", Encoding.ASCII.GetBytes("Second partition\n"))
            });

            var Source = HardDiskImage(Heads, Cylinders * 2, new[] { A, B });
            var Dir = Path.Combine(Path.GetTempPath(),
                "nyafs_hdv_store_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Dir);
            var In = Path.Combine(Dir, "in.hdv");
            var Out = Path.Combine(Dir, "out.hdv");

            var Previous = NyaFs.ImageFormat.Plugins.PluginHost.Current;
            try
            {
                File.WriteAllBytes(In, Source);

                var Parser = new ScriptParser(new ScriptBaseAll());
                var Proc = new ImageProcessor(Parser, new string[0]);
                Proc.Plugins.Load(new HdvImagePlugin());
                Proc.Plugins.Load(new TrsDosFilesystemPlugin());
                Proc.Process(Parser.ParseScript("t", new[]
                {
                    "load \"" + In + "\"",
                    "use HARDA",
                    "rm /HELLO.TXT",
                    "store \"" + Out + "\" all hdv"
                }));

                Assert.True(File.Exists(Out));
                var Result = File.ReadAllBytes(Out);
                Assert.Equal(Source.Length, Result.Length);
                Assert.Equal(Source.AsSpan(0, 256).ToArray(),
                    Result.AsSpan(0, 256).ToArray());

                var TrackBytes = Heads * 32 * 256;
                var ASpan = Source.AsSpan(256, TrackBytes * Cylinders).ToArray();
                var BSpan = Source.AsSpan(256 + TrackBytes * Cylinders,
                    TrackBytes * Cylinders).ToArray();
                var AOut = Result.AsSpan(256, TrackBytes * Cylinders).ToArray();
                var BOut = Result.AsSpan(256 + TrackBytes * Cylinders,
                    TrackBytes * Cylinders).ToArray();
                Assert.NotEqual(ASpan, AOut);
                Assert.Equal(BSpan, BOut);

                var Children = new HdvImagePlugin().GetImages(new ImageData(Result));
                Assert.Equal(2, Children.Length);
                Assert.Equal("HARDA", Children[0].Name);
                Assert.Equal("HARDB", Children[1].Name);

                var ReaderA = new TrsDosReader(Children[0].Open().Materialize());
                Assert.DoesNotContain(ReaderA.ReadDir("/"),
                    E => E.ShortName == "HELLO.TXT");
                Assert.Equal(Pattern(40000), ReaderA.Read("/BIG.BIN"));

                var ReaderB = new TrsDosReader(Children[1].Open().Materialize());
                Assert.Equal("Second partition\n",
                    Encoding.ASCII.GetString(ReaderB.Read("/TEXT.TXT")));
            }
            finally
            {
                NyaFs.ImageFormat.Plugins.PluginHost.SetCurrent(Previous);
                if (Directory.Exists(Dir))
                    Directory.Delete(Dir, true);
            }
        }

        [Fact]
        public void Hdv_StoreRejectsNewdos80PartitionEdit()
        {
            var Source = Fixture("newdos80.hdv");
            var Dir = Path.Combine(Path.GetTempPath(),
                "nyafs_hdv_newdos_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Dir);
            var Out = Path.Combine(Dir, "out.hdv");

            var Previous = NyaFs.ImageFormat.Plugins.PluginHost.Current;
            try
            {
                var Parser = new ScriptParser(new ScriptBaseAll());
                var Proc = new ImageProcessor(Parser, new string[0]);
                Proc.Plugins.Load(new HdvImagePlugin());
                Proc.Plugins.Load(new TrsDosFilesystemPlugin());
                Proc.Process(Parser.ParseScript("t", new[]
                {
                    "load \"" + Source + "\"",
                    "rm /PARK306.SRC",
                    "store \"" + Out + "\" all hdv"
                }));

                // NEWDOS/80 hard disk partitions are read-only, so the store
                // must fail instead of silently dropping the edit.
                Assert.False(File.Exists(Out));
            }
            finally
            {
                NyaFs.ImageFormat.Plugins.PluginHost.SetCurrent(Previous);
                if (Directory.Exists(Dir))
                    Directory.Delete(Dir, true);
            }
        }

        private static byte[] Pattern(int Length) =>
            Enumerable.Range(0, Length).Select(I => (byte)((I * 17 + 3) & 0xFF)).ToArray();

        private static byte[] HardDiskPartition(string Name, int Cylinders, int Heads,
            int StartCylinder, (string Name, byte[] Content)[] Files)
        {
            var Fs = new NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem();
            foreach (var File in Files)
                Fs.Fs.Root.Items.Add(new NyaFs.Filesystem.Universal.Items.File(File.Name,
                    0, 0, 0x1A4, File.Content));
            Fs.SetFilesystemOption("trsdos", "name", Name);
            Fs.SetFilesystemOption("trsdos", "date", "12/09/26");

            var Writer = new TrsDosHardDiskWriter(Cylinders, Heads, 17, 8, Heads * 32 / 8,
                0x63, StartCylinder, 0);
            Assert.True(Writer.CheckFilesystem(Fs));
            Writer.WriteFs(Fs);
            return Writer.RawStream;
        }

        private static byte[] HardDiskImage(int Heads, int Cylinders, byte[][] Partitions)
        {
            var TrackBytes = Heads * 32 * 256;
            var Image = new byte[256 + (long)Cylinders * TrackBytes];
            Image[0] = 0x56;
            Image[1] = 0xCB;
            Image[2] = 0x10;
            Image[3] = 0x16;
            Image[4] = 0x01;
            Image[5] = 0x04;
            Image[6] = 0x00;
            Image[26] = (byte)Heads;

            var Start = 256L;
            foreach (var Partition in Partitions)
            {
                Array.Copy(Partition, 0, Image, Start, Partition.Length);
                Start += Partition.Length;
            }
            return Image;
        }

        private static string Hash(byte[] Data) =>
            Convert.ToHexString(SHA256.HashData(Data)).ToLowerInvariant();
    }
}
