using NyaFs.ImageFormat;
using NyaFs.Processor;
using NyaFs.Processor.Scripting;
using NyaFsAndroid;
using System;
using System.IO;
using System.Linq;
using System.Text;
using Xunit;

namespace NyaFsTests
{
    public class BootldrTests
    {
        private static string Sample(string Name)
        {
            foreach (var Root in new[]
            {
                Environment.GetEnvironmentVariable("NYAIMAGETOOL_TEST_ROOT"),
                Environment.GetEnvironmentVariable("NYAIMAGETOOL_IMAGES"),
                @"F:\NYAFS\Images"
            })
            {
                if (String.IsNullOrEmpty(Root))
                    continue;

                var Corpus = System.IO.Path.Combine(Root, "private", "vendor-raw", Name);
                if (System.IO.File.Exists(Corpus))
                    return Corpus;
            }

            return null;
        }

        [Fact]
        public void Parses_Real_Nexus5_Bootloader_If_Available()
        {
            var Path = Sample("bootloader-hammerhead-hhz20h.img");
            if (Path == null)
                return;

            var Data = File.ReadAllBytes(Path);
            var Bootldr = BootldrImage.TryParse(Data);
            Assert.NotNull(Bootldr);
            Assert.Equal(6u, Bootldr.NumImages);
            Assert.Equal(0x200u, Bootldr.StartOffset);
            Assert.Equal(3198676u, Bootldr.PayloadSize);
            Assert.Equal(new[] { "sbl1", "tz", "rpm", "aboot", "sdi", "imgdata" },
                Bootldr.Entries.Select(E => E.Name).ToArray());
            Assert.Equal(new uint[] { 310836, 285848, 156776, 339180, 18100, 2087936 },
                Bootldr.Entries.Select(E => E.Size).ToArray());
            Assert.Equal(new long[] { 0x200, 0x4c034, 0x91ccc, 0xb8134, 0x10ae20, 0x10f4d4 },
                Bootldr.Entries.Select(E => E.Offset).ToArray());

            var Imgdata = Bootldr.GetContent(Bootldr.Entries[5]);
            Assert.NotNull(Imgdata);
            Assert.Equal("IMGDATA!", Encoding.ASCII.GetString(Imgdata, 0, 8));

            var Proc = new ImageProcessor(new ScriptParser(new ScriptBaseAll()), new string[0]);
            Proc.Plugins.Load(new NyaFsBootldrPlugin());
            Proc.Plugins.Load(new NyaFsImgdataPlugin());
            var Root = new ImageInspector(Proc.Plugins).Inspect("bootloader.img", Data, "bootloader.img");
            Assert.Equal("bootldr", Root.Format);
            Assert.Equal(6, Root.Children.Count);
            Assert.Equal("sbl1", Root.Children[0].Name);
            var NestedImgdata = Root.Children.Single(C => C.Name == "imgdata");
            Assert.Equal("android-imgdata", NestedImgdata.Format);
        }

        [Fact]
        public void Parses_Synthetic_Bootldr()
        {
            var Data = BuildSynthetic();
            var Bootldr = BootldrImage.TryParse(Data);
            Assert.NotNull(Bootldr);
            Assert.Equal(2u, Bootldr.NumImages);
            Assert.Equal(512u, Bootldr.StartOffset);
            Assert.Equal("first", Bootldr.Entries[0].Name);
            Assert.Equal(new byte[] { 1, 2, 3 }, Bootldr.GetContent(Bootldr.Entries[0]));
            Assert.Equal("second", Bootldr.Entries[1].Name);
            Assert.Equal(Encoding.ASCII.GetBytes("IMG"), Bootldr.GetContent(Bootldr.Entries[1]));

            var Proc = new ImageProcessor(new ScriptParser(new ScriptBaseAll()), new string[0]);
            Proc.Plugins.Load(new NyaFsBootldrPlugin());
            var Root = new ImageInspector(Proc.Plugins).Inspect("bootloader.bin", Data, "bootloader.bin");
            Assert.Equal("bootldr", Root.Format);
            Assert.Equal(new[] { "first", "second" }, Root.Children.Select(C => C.Name).ToArray());
        }

        [Fact]
        public void Rejects_Random_Truncated_And_Bad_Table()
        {
            var Random = new byte[0x1000];
            new System.Random(79).NextBytes(Random);
            Assert.False(BootldrImage.Detect(Random));
            Assert.False(BootldrImage.Detect(Array.Empty<byte>()));

            var Data = BuildSynthetic();
            Assert.False(BootldrImage.Detect(Data.Take(100).ToArray()));

            var Broken = (byte[])Data.Clone();
            Broken[0] = (byte)'X';
            Assert.False(BootldrImage.Detect(Broken));

            var BadStart = (byte[])Data.Clone();
            WriteU32(BadStart, 12, 10);
            Assert.False(BootldrImage.Detect(BadStart));

            var BadSize = (byte[])Data.Clone();
            WriteU32(BadSize, 20 + 64, 0x7FFFFFFF);
            Assert.False(BootldrImage.Detect(BadSize));
        }

        private static byte[] BuildSynthetic()
        {
            const int Header = 20;
            const int Entry = 68;
            const int Start = 512;
            var First = new byte[] { 1, 2, 3 };
            var Second = Encoding.ASCII.GetBytes("IMG");
            var Data = new byte[Start + First.Length + Second.Length];

            Encoding.ASCII.GetBytes("BOOTLDR!").CopyTo(Data, 0);
            WriteU32(Data, 8, 2);
            WriteU32(Data, 12, Start);
            WriteU32(Data, 16, (uint)(First.Length + Second.Length));

            WriteName(Data, Header, "first");
            WriteU32(Data, Header + 64, (uint)First.Length);
            WriteName(Data, Header + Entry, "second");
            WriteU32(Data, Header + Entry + 64, (uint)Second.Length);

            First.CopyTo(Data, Start);
            Second.CopyTo(Data, Start + First.Length);
            return Data;
        }

        private static void WriteName(byte[] Data, int Offset, string Name)
        {
            var Bytes = Encoding.ASCII.GetBytes(Name);
            Bytes.CopyTo(Data, Offset);
        }

        private static void WriteU32(byte[] Data, int Offset, uint Value)
        {
            Data[Offset] = (byte)Value;
            Data[Offset + 1] = (byte)(Value >> 8);
            Data[Offset + 2] = (byte)(Value >> 16);
            Data[Offset + 3] = (byte)(Value >> 24);
        }
    }
}
