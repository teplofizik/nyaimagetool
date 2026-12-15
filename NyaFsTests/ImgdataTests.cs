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
    public class ImgdataTests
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
        public void Parses_Real_Nexus5_Imgdata_If_Available()
        {
            var Path = Sample("imgdata-hammerhead.img");
            if (Path == null)
                return;

            var Data = File.ReadAllBytes(Path);
            var Imgdata = AndroidImgdataImage.TryParse(Data);
            Assert.NotNull(Imgdata);
            Assert.Equal(1u, Imgdata.Version);
            Assert.Equal(15u, Imgdata.NumFiles);
            Assert.Equal(15, Imgdata.Entries.Length);
            Assert.Equal("boot", Imgdata.Entries[0].Name);
            Assert.Equal(517u, Imgdata.Entries[0].Width);
            Assert.Equal(183u, Imgdata.Entries[0].Height);
            Assert.Equal(281u, Imgdata.Entries[0].X);
            Assert.Equal(868u, Imgdata.Entries[0].Y);
            Assert.Equal(0x400u, Imgdata.Entries[0].Offset);
            Assert.Equal(22284u, Imgdata.Entries[0].Size);
            Assert.Equal("laf_no", Imgdata.Entries[14].Name);

            var BootRle = Imgdata.GetRle(Imgdata.Entries[0]);
            Assert.NotNull(BootRle);
            Assert.Equal(22284, BootRle.Length);

            var Png = Imgdata.ToPng(Imgdata.Entries[0], out var Error);
            Assert.Null(Error);
            Assert.NotNull(Png);
            Assert.Equal(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }, Png.Take(8).ToArray());
            Assert.Equal(517u, ReadBe32(Png, 16));
            Assert.Equal(183u, ReadBe32(Png, 20));

            var Proc = new ImageProcessor(new ScriptParser(new ScriptBaseAll()), new string[0]);
            Proc.Plugins.Load(new NyaFsImgdataPlugin());
            var Root = new ImageInspector(Proc.Plugins).Inspect("imgdata.img", Data, "imgdata.img");
            Assert.Equal("android-imgdata", Root.Format);
            Assert.Equal(15, Root.Children.Count);
            Assert.Equal("boot.png", Root.Children[0].Name);
            Assert.Equal("laf_no.png", Root.Children[14].Name);

            var Options = new NyaFsImgdataPlugin().ReadOptions(new ImageData(Data))
                .ToDictionary(O => O.Key, O => O.Value);
            Assert.Equal("1", Options["version"]);
            Assert.Equal("15", Options["images"]);
            Assert.Contains("517x183", Options["image/boot"]);
            Assert.Contains("0x400", Options["image/boot"]);
        }

        [Fact]
        public void Parses_Synthetic_Imgdata()
        {
            var Data = BuildSynthetic();
            var Imgdata = AndroidImgdataImage.TryParse(Data);
            Assert.NotNull(Imgdata);
            Assert.Equal(2u, Imgdata.NumFiles);
            Assert.Equal("first", Imgdata.Entries[0].Name);
            Assert.Equal(2u, Imgdata.Entries[0].Width);
            Assert.Equal(2u, Imgdata.Entries[0].Height);
            Assert.Equal(8u, Imgdata.Entries[0].Size);
            Assert.Equal("second", Imgdata.Entries[1].Name);

            var Png = Imgdata.ToPng(Imgdata.Entries[0], out var Error);
            Assert.Null(Error);
            Assert.Equal(2u, ReadBe32(Png, 16));
            Assert.Equal(2u, ReadBe32(Png, 20));

            var Proc = new ImageProcessor(new ScriptParser(new ScriptBaseAll()), new string[0]);
            Proc.Plugins.Load(new NyaFsImgdataPlugin());
            var Root = new ImageInspector(Proc.Plugins).Inspect("imgdata.bin", Data, "imgdata.bin");
            Assert.Equal("android-imgdata", Root.Format);
            Assert.Equal(new[] { "first.png", "second.png" }, Root.Children.Select(C => C.Name).ToArray());
        }

        [Fact]
        public void Rejects_Random_Truncated_And_Bad_Rle()
        {
            var Random = new byte[0x1000];
            new System.Random(73).NextBytes(Random);
            Assert.False(AndroidImgdataImage.Detect(Random));
            Assert.False(AndroidImgdataImage.Detect(Array.Empty<byte>()));

            var Data = BuildSynthetic();
            Assert.False(AndroidImgdataImage.Detect(Data.Take(40).ToArray()));

            var Broken = (byte[])Data.Clone();
            Broken[0] = (byte)'X';
            Assert.False(AndroidImgdataImage.Detect(Broken));

            var BadRle = (byte[])Data.Clone();
            BadRle[512] = 1;
            Assert.False(AndroidImgdataImage.Detect(BadRle));
        }

        private static byte[] BuildSynthetic()
        {
            const int Header = 24;
            const int EntrySize = 40;
            const int FirstOffset = 512;
            const int SecondOffset = 1024;

            var Data = new byte[SecondOffset + 4];
            Encoding.ASCII.GetBytes("IMGDATA!").CopyTo(Data, 0);
            WriteU32(Data, 8, 1);
            WriteU32(Data, 12, 2);
            WriteU32(Data, 16, 0);
            WriteU32(Data, 20, 0);

            WriteEntry(Data, Header, "first", 2, 2, 10, 20, FirstOffset, 8);
            WriteEntry(Data, Header + EntrySize, "second", 3, 1, 0, 0, SecondOffset, 4);

            Data[FirstOffset] = 2; Data[FirstOffset + 1] = 255; Data[FirstOffset + 2] = 0; Data[FirstOffset + 3] = 0;
            Data[FirstOffset + 4] = 2; Data[FirstOffset + 5] = 0; Data[FirstOffset + 6] = 0; Data[FirstOffset + 7] = 255;
            Data[SecondOffset] = 3; Data[SecondOffset + 1] = 0; Data[SecondOffset + 2] = 255; Data[SecondOffset + 3] = 0;
            return Data;
        }

        private static void WriteEntry(byte[] Data, int Offset, string Name, uint Width, uint Height,
            uint X, uint Y, uint FileOffset, uint Size)
        {
            var NameBytes = Encoding.ASCII.GetBytes(Name);
            NameBytes.CopyTo(Data, Offset);
            WriteU32(Data, Offset + 16, Width);
            WriteU32(Data, Offset + 20, Height);
            WriteU32(Data, Offset + 24, X);
            WriteU32(Data, Offset + 28, Y);
            WriteU32(Data, Offset + 32, FileOffset);
            WriteU32(Data, Offset + 36, Size);
        }

        private static uint ReadBe32(byte[] Data, int Offset) =>
            ((uint)Data[Offset] << 24) | ((uint)Data[Offset + 1] << 16) |
            ((uint)Data[Offset + 2] << 8) | Data[Offset + 3];

        private static void WriteU32(byte[] Data, int Offset, uint Value)
        {
            Data[Offset] = (byte)Value;
            Data[Offset + 1] = (byte)(Value >> 8);
            Data[Offset + 2] = (byte)(Value >> 16);
            Data[Offset + 3] = (byte)(Value >> 24);
        }
    }
}
