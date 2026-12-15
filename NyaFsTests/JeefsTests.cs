using System;
using System.IO;
using System.Text;
using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Types;
using NyaFs.Processor;
using NyaFs.Processor.Scripting;
using NyaFs.Processor.Scripting.Commands;
using Xunit;

namespace NyaFsTests
{
    /// <summary>
    /// JEEFS (JetHome EEPROM filesystem) tests.
    /// Format: https://github.com/jethome-iot/jeefs .
    /// Fixture: real 8 KiB EEPROM dump of a JetHome JXD-CPU-E1ETH board (header v4,
    /// one file: device.id).
    /// </summary>
    public class JeefsTests
    {
        private static string FixturePath =>
            Path.Combine(AppContext.BaseDirectory, "Fixtures", "jeefs", "eeprom-8k.bin");

        private static byte[] Fixture() => File.ReadAllBytes(FixturePath);

        [Fact]
        public void Parses_Board_Header()
        {
            var Image = NyaFsMcuFs.JeefsImage.TryParse(Fixture());

            Assert.NotNull(Image);
            Assert.Equal(4, Image.HeaderVersion);
            Assert.Equal(0, Image.SignatureVersion);
            Assert.Equal(1, Image.FsVersion);
            Assert.Equal(256, Image.BoardHeaderSize);
            Assert.True(Image.HeaderCrcOk);
            Assert.True(Image.Complete);

            Assert.Equal("JXD-CPU-E1ETH", Image.BoardName);
            Assert.Equal("1.4", Image.BoardVersion);
            Assert.Equal("jxde1_01022611ak0900000326b58e", Image.Usid);
            Assert.Equal("D0:EF:76:5D:00:9C", Image.Cpuid);
            Assert.Equal("F0:57:8D:01:01:FC", Image.Mac);
            Assert.Equal(1794985360L, BitConverter.ToInt64(Image.Header, 244));
        }

        [Fact]
        public void Reads_File_Chain()
        {
            var Image = NyaFsMcuFs.JeefsImage.TryParse(Fixture());
            Assert.NotNull(Image);

            Assert.Single(Image.Files);
            var File = Image.Files[0];
            Assert.Equal("device.id", File.Name);
            Assert.Equal(0x100, File.HeaderOffset);
            Assert.Equal(0x11C, File.DataOffset);
            Assert.Equal(256, File.Size);
            Assert.True(File.Crc32Ok);
            Assert.Equal(0x2144DF1Cu, File.Crc32);

            var Data = new byte[File.Size];
            Array.Copy(Image.Data, File.DataOffset, Data, 0, File.Size);
            Assert.Equal("JHDEVID", Encoding.ASCII.GetString(Data, 0, 7));
            Assert.Equal(0x54C79D01u, NyaFsMcuFs.JeefsImage.ReadLe32(Image.Data, File.HeaderOffset + 24));
        }

        [Fact]
        public void Reader_Exposes_Files()
        {
            var Reader = new NyaFsMcuFs.JeefsReader(Fixture());

            Assert.True(Reader.IsComplete);
            Assert.Equal(8192, Reader.TotalSize);

            var Device = Reader.Read("device.id");
            Assert.NotNull(Device);
            Assert.Equal(256, Device.Length);
            Assert.Equal("JHDEVID", Encoding.ASCII.GetString(Device, 0, 7));

            var Root = Reader.ReadDir("/");
            Assert.Single(Root);
            Assert.Equal("device.id", Root[0].Path);
            Assert.Equal(NyaFs.Filesystem.Universal.Types.FilesystemItemType.File, Root[0].NodeType);
            Assert.Equal(256u, Root[0].Size);

            Assert.Empty(Reader.ReadDir("/nope"));
            Assert.Null(Reader.Read("nope"));
        }

        [Fact]
        public void Builder_RoundTrips_Fixture_Byte_By_Byte()
        {
            var Source = Fixture();
            var Image = NyaFsMcuFs.JeefsImage.TryParse(Source);
            Assert.NotNull(Image);

            var Builder = new NyaFsMcuFs.JeefsBuilder(Source.Length, Image.Header);
            var Content = new byte[Image.Files[0].Size];
            Array.Copy(Source, Image.Files[0].DataOffset, Content, 0, Content.Length);
            Builder.File(Image.Files[0].Name, Content, 0, 0, 0);

            var Rebuilt = Builder.GetFilesystemImage();
            Assert.NotNull(Rebuilt);
            Assert.Equal(Source, Rebuilt);
        }

        [Fact]
        public void Builder_Writes_New_Header_And_Files()
        {
            var Builder = new NyaFsMcuFs.JeefsBuilder(4096);
            Builder.File("first.bin", new byte[] { 1, 2, 3 }, 0, 0, 0);
            Builder.Directory("dir", 0, 0, 0); // ignored: jeefs is flat
            Builder.File("second.txt", Encoding.ASCII.GetBytes("hello"), 0, 0, 0);

            var Raw = Builder.GetFilesystemImage();
            Assert.NotNull(Raw);
            Assert.Equal(4096, Raw.Length);
            Assert.True(NyaFsMcuFs.JeefsImage.HasMagic(Raw));

            var Image = NyaFsMcuFs.JeefsImage.TryParse(Raw);
            Assert.NotNull(Image);
            Assert.True(Image.HeaderCrcOk);
            Assert.True(Image.Complete);
            Assert.Equal(4, Image.HeaderVersion);
            Assert.Equal(1, Image.FsVersion);
            Assert.Equal(2, Image.Files.Count);
            Assert.Equal("first.bin", Image.Files[0].Name);
            Assert.Equal("second.txt", Image.Files[1].Name);
            Assert.True(Image.Files[0].Crc32Ok);
            Assert.True(Image.Files[1].Crc32Ok);
            Assert.Equal(Image.Files[0].DataOffset + 3, Image.Files[1].HeaderOffset);

            // Trailing erased space stays 0xFF.
            Assert.Equal(0xFF, Raw[Raw.Length - 1]);

            var Reader = new NyaFsMcuFs.JeefsReader(Raw);
            Assert.Equal(new byte[] { 1, 2, 3 }, Reader.Read("first.bin"));
            Assert.Equal("hello", Encoding.ASCII.GetString(Reader.Read("second.txt")));
        }

        [Fact]
        public void Builder_Rejects_Invalid_Files()
        {
            var Long = new NyaFsMcuFs.JeefsBuilder(4096);
            Long.File("this-name-is-too-long", new byte[] { 1 }, 0, 0, 0);
            Assert.Null(Long.GetFilesystemImage());

            var Empty = new NyaFsMcuFs.JeefsBuilder(4096);
            Empty.File("empty", Array.Empty<byte>(), 0, 0, 0);
            Assert.Null(Empty.GetFilesystemImage());

            var TooBig = new NyaFsMcuFs.JeefsBuilder(65535);
            TooBig.File("big", new byte[NyaFsMcuFs.JeefsImage.MaxFileSize + 1], 0, 0, 0);
            Assert.Null(TooBig.GetFilesystemImage());
        }

        [Fact]
        public void Plugin_Detects_And_Rejects_Random()
        {
            var Plugin = new NyaFsMcuFs.JeefsFilesystemPlugin();
            Assert.True(Plugin.DetectFilesystem(new ImageData(Fixture(), "eeprom.bin")));

            var Random = new byte[8192];
            new Random(7).NextBytes(Random);
            Assert.False(Plugin.DetectFilesystem(new ImageData(Random, "random.bin")));

            // A different header version must not be claimed.
            var Broken = Fixture();
            Broken[8] = 9;
            Assert.False(Plugin.DetectFilesystem(new ImageData(Broken, "broken.bin")));
        }

        [Fact]
        public void Reports_Corruption_Without_Throwing()
        {
            var BadData = Fixture();
            BadData[0x11C + 10] ^= 0x40; // inside device.id data
            var Reader = new NyaFsMcuFs.JeefsReader(BadData);
            Assert.NotNull(Reader.Read("device.id"));
            Assert.False(Reader.IsComplete);

            var BadHeader = Fixture();
            BadHeader[20] ^= 0x01; // boardname byte
            var Broken = NyaFsMcuFs.JeefsImage.TryParse(BadHeader);
            Assert.NotNull(Broken);
            Assert.False(Broken.HeaderCrcOk);
            Assert.True(Broken.Complete);
            Assert.Single(Broken.Files);
        }

        [Fact]
        public void Loads_And_Stores_Via_Pipeline()
        {
            // The .nyas parser splits paths on spaces, so feed the pipeline a copy
            // from a space-free temporary directory.
            var Temp = Path.Combine(Path.GetTempPath(), "nyafs-jeefs-" + Guid.NewGuid().ToString("N") + ".bin");
            var Out = Path.Combine(Path.GetTempPath(), "nyafs-jeefs-out-" + Guid.NewGuid().ToString("N") + ".bin");
            File.WriteAllBytes(Temp, Fixture());

            try
            {
                var Parser = new ScriptParser(new ScriptBaseAll());
                var Proc = new ImageProcessor(Parser, new string[0]);
                Proc.Plugins.Load(new NyaFsMcuFs.JeefsFilesystemPlugin());

                Proc.Process(Parser.ParseScript("t", new[] { "load \"" + Temp + "\"" }));

                var Fs = Proc.GetFs();
                Assert.NotNull(Fs);
                Assert.True(Fs.Loaded);
                Assert.Equal(FsType.Unknown, Fs.FilesystemType);
                Assert.Equal("jeefs", Fs.FilesystemFormat);
                Assert.Equal(8192, Fs.FsSize);

                var Element = Fs.GetElement("device.id");
                Assert.NotNull(Element);
                var Content = (Element as NyaFs.Filesystem.Universal.Items.File)?.Content;
                Assert.NotNull(Content);
                Assert.Equal(256, Content.Length);
                Assert.Equal("JHDEVID", Encoding.ASCII.GetString(Content, 0, 7));

                var Result = new Store().Get(new ScriptArgs(1, new[] { Out, "ramfs", "jeefs" })).Exec(Proc);
                Assert.Equal(ScriptStepStatus.Ok, Result.Status);
                Assert.True(File.Exists(Out));

                // The board header is preserved, so the rebuilt image is identical.
                Assert.Equal(Fixture(), File.ReadAllBytes(Out));
            }
            finally
            {
                if (File.Exists(Temp)) File.Delete(Temp);
                if (File.Exists(Out)) File.Delete(Out);
            }
        }
    }
}
