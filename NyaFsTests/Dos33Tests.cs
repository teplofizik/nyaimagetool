using NyaFsAncientFs;
using System;
using System.IO;
using System.Linq;
using System.Text;
using Xunit;
using FsFile = NyaFs.Filesystem.Universal.Items.File;

namespace NyaFsTests
{
    public class Dos33Tests
    {
        private static byte[] ReadFixture()
        {
            var Path = System.IO.Path.Combine(AppContext.BaseDirectory, "Fixtures", "dos33", "dos33-test.dsk");
            return File.Exists(Path) ? File.ReadAllBytes(Path) : null;
        }

        private static byte[] Pattern(int Length) =>
            Enumerable.Range(0, Length).Select(I => (byte)((I * 7) & 0xFF)).ToArray();

        [Fact]
        public void Dos33_ReadsFixture()
        {
            var Data = ReadFixture();
            if (Data == null)
                return;

            Assert.True(Dos33Reader.IsDos33(Data, "dos33-test.dsk"));
            var Reader = new Dos33Reader(Data, "dos33-test.dsk");

            var Entries = Reader.ReadDir("/");
            Assert.Equal(3, Entries.Length);

            var Hello = Entries.First(E => E.Path == "HELLO");
            Assert.Equal(0x124u, Hello.Mode); // locked
            Assert.Equal("HELLO DOS 3.3\nSECOND LINE\n",
                Encoding.ASCII.GetString(Reader.Read("/HELLO")));

            var DataEntry = Entries.First(E => E.Path == "DATA");
            Assert.Equal(0x1A4u, DataEntry.Mode);
            var Binary = Reader.Read("/DATA");
            Assert.Equal(4 + 1000, Binary.Length);
            Assert.Equal(0x2000, Binary[0] | (Binary[1] << 8));
            Assert.Equal(1000, Binary[2] | (Binary[3] << 8));
            Assert.Equal(Pattern(1000), Binary.Skip(4).ToArray());

            var Basic = Entries.First(E => E.Path == "BASIC");
            Assert.Equal(0x1A4u, Basic.Mode);
            Assert.Equal(512u, Basic.Size);
            Assert.StartsWith("HELLO DOS 3.3", Encoding.ASCII.GetString(Reader.Read("/BASIC")));
        }

        [Fact]
        public void Dos33_ReadsProDosOrderedImage()
        {
            var Data = ReadFixture();
            if (Data == null)
                return;

            // WOZ/SCP decoding stores physical 5.25" sectors in ProDOS order.
            // Convert the DOS-ordered fixture the same way and make sure the
            // reader selects the ProDOS interleave from the image itself.
            int[] DosToProDos = { 0, 14, 13, 12, 11, 10, 9, 8, 7, 6, 5, 4, 3, 2, 1, 15 };
            var Ordered = new byte[Data.Length];
            for (int Track = 0; Track < 35; Track++)
            {
                for (int Sector = 0; Sector < 16; Sector++)
                {
                    int Source = (Track * 16 + Sector) * 256;
                    int Target = (Track * 16 + DosToProDos[Sector]) * 256;
                    Array.Copy(Data, Source, Ordered, Target, 256);
                }
            }

            Assert.True(Dos33Reader.IsDos33(Ordered, "dos33-test.po"));
            var Reader = new Dos33Reader(Ordered, "dos33-test.po");
            Assert.Equal(3, Reader.ReadDir("/").Length);
            Assert.Equal("HELLO DOS 3.3\nSECOND LINE\n",
                Encoding.ASCII.GetString(Reader.Read("/HELLO")));
            Assert.Equal(Pattern(1000), Reader.Read("/DATA").Skip(4).ToArray());
        }

        [Fact]
        public void Dos33_Reads_Real_System_Master_When_Corpus_Is_Present()
        {
            var Images = Environment.GetEnvironmentVariable("NYAIMAGETOOL_IMAGES");
            if (string.IsNullOrEmpty(Images))
                return;

            var Path = System.IO.Path.Combine(Images, "public", "ancient", "dos33-system-master.dsk");
            if (!File.Exists(Path))
                return;

            var Reader = new Dos33Reader(File.ReadAllBytes(Path));
            var Entries = Reader.ReadDir("/");

            Assert.Equal(19, Entries.Length);
            var Hello = Entries.First(E => E.Path == "HELLO");
            Assert.Equal(0x124u, Hello.Mode);
            Assert.Contains(Entries, E => E.Path == "FPBASIC");
            Assert.Equal(10244, Reader.Read("/FPBASIC").Length);
            Assert.Contains("DOS VERSION 3.3  SYSTEM MASTER",
                Encoding.ASCII.GetString(Reader.Read("/HELLO")));
        }

        [Fact]
        public void Dos33_WriterRoundTrip()
        {
            var Fs = new NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem();
            Fs.Fs.Root.Items.Add(new FsFile("HELLO", 0, 0, 0x1A4,
                Encoding.ASCII.GetBytes("HELLO DOS 3.3 WRITER\n")));
            Fs.Fs.Root.Items.Add(new FsFile("LOCKED", 0, 0, 0x124,
                Encoding.ASCII.GetBytes("read only\n")));
            Fs.SetFilesystemOption("dos33", "type", "T");

            var Writer = new Dos33Writer();
            Assert.True(Writer.CheckFilesystem(Fs));
            Writer.WriteFs(Fs);
            var Image = Writer.RawStream;

            Assert.Equal(35 * 16 * 256, Image.Length);
            Assert.Equal(35, Image[17 * 16 * 256 + 0x34]);
            Assert.Equal(17, Image[17 * 16 * 256 + 0x01]);
            Assert.Equal(15, Image[17 * 16 * 256 + 0x02]);

            var Reader = new Dos33Reader(Image, "written.dsk");
            var Root = Reader.ReadDir("/");
            Assert.Equal(2, Root.Length);
            Assert.Equal("HELLO DOS 3.3 WRITER\n",
                Encoding.ASCII.GetString(Reader.Read("/HELLO")));
            Assert.Equal(0x124u, Root.First(E => E.Path == "LOCKED").Mode);
            Assert.Equal("read only\n", Encoding.ASCII.GetString(Reader.Read("/LOCKED")));
        }

        [Fact]
        public void Dos33_Writer40TracksAndBinary()
        {
            var Payload = Pattern(1000);
            var Content = new byte[4 + Payload.Length];
            Content[0] = 0x00;
            Content[1] = 0x20;
            Content[2] = 1000 & 0xFF;
            Content[3] = (1000 >> 8) & 0xFF;
            Array.Copy(Payload, 0, Content, 4, Payload.Length);

            var Fs = new NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem();
            Fs.Fs.Root.Items.Add(new FsFile("DATA", 0, 0, 0x1A4, Content));
            Fs.FsSize = 40L * 16 * 256;
            Fs.SetFilesystemOption("dos33", "type", "B");

            var Writer = new Dos33Writer();
            Writer.WriteFs(Fs);
            var Image = Writer.RawStream;

            Assert.Equal(40 * 16 * 256, Image.Length);
            Assert.Equal(40, Image[17 * 16 * 256 + 0x34]);

            var Reader = new Dos33Reader(Image, "written40.dsk");
            var Data = Reader.Read("/DATA");
            Assert.Equal(1004, Data.Length);
            Assert.Equal(0x2000, Data[0] | (Data[1] << 8));
            Assert.Equal(1000, Data[2] | (Data[3] << 8));
            Assert.Equal(Payload, Data.Skip(4).ToArray());
        }

        [Fact]
        public void Dos33_PluginDetectsAndLoads()
        {
            var Data = ReadFixture();
            if (Data == null)
                return;

            var Plugin = new Dos33FilesystemPlugin();
            Assert.True(Plugin.DetectFilesystem(new NyaFs.ImageFormat.ImageData(Data)));

            var Reader = Plugin.GetFilesystemReader(Data);
            var Fs = new NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem();
            Reader.ReadToFs(Fs);

            var Hello = Fs.Fs.Root.Items.First(I => I.ShortFilename == "HELLO");
            Assert.Equal(0x124u, Hello.Mode);
        }
    }
}
