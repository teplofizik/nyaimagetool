using NyaFs.ImageFormat;
using NyaFs.Processor;
using NyaFs.Processor.Scripting;
using NyaFs.Processor.Scripting.Commands;
using NyaFsMcuFs;
using System;
using System.IO;
using System.Text;
using Xunit;

namespace NyaFsTests
{
    public class EepromFsTests
    {
        private static string FixturePath =>
            Path.Combine(AppContext.BaseDirectory, "Fixtures", "eepromfs", "eepromfs-4k.bin");

        private static byte[] Fixture() => File.ReadAllBytes(FixturePath);

        [Fact]
        public void Parses_Generated_Eepromfs()
        {
            var Image = EepromFsImage.TryParse(Fixture());

            Assert.NotNull(Image);
            Assert.Equal(8, Image.Slots);
            Assert.Equal(511, Image.SlotSize);
            Assert.Equal(494, Image.MaxFileSize);
            Assert.True(Image.Complete);
            Assert.Equal(4, Image.Files.Length);

            var Hello = Array.Find(Image.Files, F => F.Name == "hello.txt");
            Assert.NotNull(Hello);
            Assert.Equal("Hello EepromFS!", Encoding.ASCII.GetString(Hello.Content));

            var Config = Array.Find(Image.Files, F => F.Name == "config.bin");
            Assert.NotNull(Config);
            Assert.Equal(100, Config.Content.Length);
            for (var I = 0; I < Config.Content.Length; I++)
                Assert.Equal((byte)I, Config.Content[I]);

            var Empty = Array.Find(Image.Files, F => F.Name == "empty.txt");
            Assert.NotNull(Empty);
            Assert.Empty(Empty.Content);

            var Big = Array.Find(Image.Files, F => F.Name == "big.bin");
            Assert.NotNull(Big);
            Assert.Equal(400, Big.Content.Length);
            for (var I = 0; I < Big.Content.Length; I++)
                Assert.Equal((byte)((I * 17 + 9) & 0xFF), Big.Content[I]);
        }

        [Fact]
        public void Reader_Exposes_Flat_Files()
        {
            var Reader = new EepromFsReader(Fixture());

            Assert.True(Reader.IsComplete);
            Assert.Equal(4096, Reader.TotalSize);
            Assert.Equal("Hello EepromFS!", Encoding.ASCII.GetString(Reader.Read("hello.txt")));
            Assert.Empty(Reader.Read("empty.txt"));
            Assert.Null(Reader.Read("nope"));

            var Root = Reader.ReadDir("/");
            Assert.Equal(4, Root.Length);
            Assert.Contains(Root, E => E.Path == "hello.txt");
            Assert.Contains(Root, E => E.Path == "big.bin" && E.Size == 400u);
            Assert.Empty(Reader.ReadDir("sub"));
        }

        [Fact]
        public void Stores_And_Reloads_Image()
        {
            var Temp = Path.Combine(Path.GetTempPath(), "nyafs-eepromfs-" + Guid.NewGuid().ToString("N") + ".bin");
            var Out = Path.Combine(Path.GetTempPath(), "nyafs-eepromfs-out-" + Guid.NewGuid().ToString("N") + ".bin");
            File.WriteAllBytes(Temp, Fixture());

            try
            {
                var Parser = new ScriptParser(new ScriptBaseAll());
                var Proc = new ImageProcessor(Parser, new string[0]);
                Proc.Plugins.Load(new EepromFsFilesystemPlugin());

                Proc.Process(Parser.ParseScript("t", new[] { "load \"" + Temp + "\"" }));
                var Fs = Proc.GetFs();
                Assert.NotNull(Fs);
                Assert.True(Fs.Loaded);
                Assert.Equal("eepromfs", Fs.FilesystemFormat);

                var Result = new Store().Get(new ScriptArgs(1, new[] { Out, "ramfs", "eepromfs" })).Exec(Proc);
                Assert.Equal(ScriptStepStatus.Ok, Result.Status);

                var Built = File.ReadAllBytes(Out);
                var Image = EepromFsImage.TryParse(Built);
                Assert.NotNull(Image);
                Assert.Equal(8, Image.Slots);
                Assert.Equal(4, Image.Files.Length);

                var Reader = new EepromFsReader(Built);
                Assert.Equal("Hello EepromFS!", Encoding.ASCII.GetString(Reader.Read("hello.txt")));
                Assert.Equal(100, Reader.Read("config.bin").Length);
                Assert.Empty(Reader.Read("empty.txt"));
                Assert.Equal(400, Reader.Read("big.bin").Length);
            }
            finally
            {
                if (File.Exists(Temp)) File.Delete(Temp);
                if (File.Exists(Out)) File.Delete(Out);
            }
        }

        [Fact]
        public void Builder_Uses_Slot_Count()
        {
            var Builder = new EepromFsBuilder(4096, 16);
            var Content = new byte[200];
            for (var I = 0; I < Content.Length; I++)
                Content[I] = (byte)(I * 3 + 1);
            Builder.File("x.bin", Content, 0, 0, 0x1A4);

            var Data = Builder.GetFilesystemImage();
            var Image = EepromFsImage.TryParse(Data);
            Assert.NotNull(Image);
            Assert.Equal(16, Image.Slots);
            Assert.Single(Image.Files);
            Assert.Equal("x.bin", Image.Files[0].Name);
            Assert.Equal(Content, Image.Files[0].Content);
        }

        [Fact]
        public void Plugin_Detects_Image()
        {
            var Plugin = new EepromFsFilesystemPlugin();
            var Data = Fixture();

            Assert.True(Plugin.DetectFilesystem(new ImageData(Data, "eepromfs.bin")));
            Assert.False(Plugin.DetectFilesystem(new ImageData(new byte[1024], "bad.bin")));
            Assert.NotNull(Plugin.GetFilesystemReader(Data));
        }

        [Fact]
        public void Detect_Rejects_Firmware_Block_That_Looks_Like_Slots()
        {
            // A firmware block can start with 'E' and contain printable strings
            // at slot boundaries; format() also zeroes bytes 2..3, so this must
            // not be accepted.
            var Data = new byte[65536];
            Data[0] = (byte)'E';
            Data[1] = 80;
            Data[2] = 0x54;
            Data[3] = 0x00;

            var Slot = (Data.Length - EepromFsImage.HeaderSize) / 80;
            for (var S = 0; S < 80; S++)
            {
                var Offset = EepromFsImage.HeaderSize + (S * Slot);
                var Name = Encoding.ASCII.GetBytes("EPT" + S.ToString("D3"));
                Buffer.BlockCopy(Name, 0, Data, Offset, Name.Length);
            }

            Assert.False(EepromFsImage.Detect(Data));
            Assert.False(new EepromFsFilesystemPlugin().DetectFilesystem(new ImageData(Data, "block.bin")));
        }

        [Fact]
        public void Detect_Requires_Zero_Slot_Reserved_Bytes()
        {
            var Data = (byte[])Fixture().Clone();
            Assert.True(EepromFsImage.Detect(Data));

            Data[EepromFsImage.HeaderSize + 12] = 1;
            Assert.NotNull(EepromFsImage.TryParse(Data));
            Assert.False(EepromFsImage.Detect(Data));
        }

        [Fact]
        public void ThirtyTwo_KiB_Uses_Probed_Storage_Size()
        {
            var Builder = new EepromFsBuilder(32768, 9);
            Builder.File("x", new byte[] { 1, 2, 3 }, 0, 0, 0x1A4);

            var Data = Builder.GetFilesystemImage();
            var Image = EepromFsImage.TryParse(Data);
            Assert.NotNull(Image);
            Assert.Equal(32768, Data.Length);
            Assert.Equal((32767 - EepromFsImage.HeaderSize) / 9, Image.SlotSize);
        }
    }
}
