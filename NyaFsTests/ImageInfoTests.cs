using NyaFs.ImageFormat;
using NyaFs.Processor;
using NyaFs.Processor.Scripting;
using NyaFsImageInfo;
using System;
using System.IO;
using System.Linq;
using Xunit;

namespace NyaFsTests
{
    public class ImageInfoTests
    {
        private static string Fixture(string Name) =>
            Path.Combine(AppContext.BaseDirectory, "Fixtures", "images", Name);

        private static ImageInfo Parse(string Name) =>
            ImageInfo.TryParse(File.ReadAllBytes(Fixture(Name)));

        [Fact]
        public void Parses_Jpeg_Metadata()
        {
            var Info = Parse("sample.jpg");
            Assert.NotNull(Info);
            Assert.Equal("JPEG", Info.Format);
            Assert.Equal("image/jpeg", Info.Mime);
            Assert.Equal(32u, Info.Width);
            Assert.Equal(24u, Info.Height);
            Assert.Equal(8, Info.BitDepth);
            Assert.Equal("YCbCr", Info.Color);
            Assert.Equal("NyaCam", Info.Make);
            Assert.Equal("Model X", Info.Model);
            Assert.Equal(6, Info.Orientation);
            Assert.Equal("NyaImageTool", Info.Software);
            Assert.Equal("2024:01:02 03:04:05", Info.DateTime);
            Assert.True(Info.HasExif);
            Assert.False(Info.Progressive);
        }

        [Fact]
        public void Parses_Png_Metadata()
        {
            var Info = Parse("sample.png");
            Assert.NotNull(Info);
            Assert.Equal("PNG", Info.Format);
            Assert.Equal(40u, Info.Width);
            Assert.Equal(30u, Info.Height);
            Assert.Equal(8, Info.BitDepth);
            Assert.Equal("RGBA", Info.Color);
            Assert.True(Info.HasAlpha);
            Assert.Equal("Deflate", Info.Compression);
            Assert.Equal("Nya", Info.Text["Author"]);
            Assert.Equal("metadata test", Info.Comment);
        }

        [Fact]
        public void Parses_Gif_Bmp_Tiff_WebP_Avif()
        {
            var Gif = Parse("sample.gif");
            Assert.NotNull(Gif);
            Assert.Equal("GIF", Gif.Format);
            Assert.Equal(20u, Gif.Width);
            Assert.Equal(10u, Gif.Height);
            Assert.Equal(2, Gif.Frames);

            var Bmp = Parse("sample.bmp");
            Assert.NotNull(Bmp);
            Assert.Equal("BMP", Bmp.Format);
            Assert.Equal(16u, Bmp.Width);
            Assert.Equal(8u, Bmp.Height);
            Assert.Equal(24, Bmp.BitDepth);

            var Tiff = Parse("sample.tiff");
            Assert.NotNull(Tiff);
            Assert.Equal("TIFF", Tiff.Format);
            Assert.Equal(12u, Tiff.Width);
            Assert.Equal(10u, Tiff.Height);
            Assert.Equal("RGB", Tiff.Color);

            var WebP = Parse("sample.webp");
            Assert.NotNull(WebP);
            Assert.Equal("WebP", WebP.Format);
            Assert.Equal(24u, WebP.Width);
            Assert.Equal(12u, WebP.Height);
            Assert.Equal("VP8", WebP.Compression);

            var Avif = Parse("sample.avif");
            Assert.NotNull(Avif);
            Assert.Equal("AVIF", Avif.Format);
            Assert.Equal("avif", Avif.Brand);
            Assert.Equal(28u, Avif.Width);
            Assert.Equal(14u, Avif.Height);
            Assert.Equal("AV1", Avif.Compression);
        }

        [Fact]
        public void Plugin_Reports_Options_And_Description()
        {
            var Data = File.ReadAllBytes(Fixture("sample.jpg"));
            var Proc = new ImageProcessor(new ScriptParser(new ScriptBaseAll()), new string[0]);
            Proc.Plugins.Load(new NyaFsImageInfoPlugin());
            var Root = new ImageInspector(Proc.Plugins).Inspect("photo.jpg", Data, "photo.jpg");
            Assert.Equal("image-info", Root.Format);
            Assert.Empty(Root.Children);

            var Plugin = new NyaFsImageInfoPlugin();
            var Options = Plugin.ReadOptions(new ImageData(Data)).ToDictionary(O => O.Key, O => O.Value);
            Assert.Equal("JPEG", Options["format"]);
            Assert.Equal("32", Options["width"]);
            Assert.Equal("24", Options["height"]);
            Assert.Equal("NyaCam", Options["camera-make"]);
            Assert.Equal("6", Options["orientation"]);
            Assert.Equal("yes", Options["exif"]);
            Assert.Contains("32x24", Plugin.ReadDescription(new ImageData(Data)));
        }

        [Fact]
        public void Rejects_Random_And_Truncated()
        {
            var Random = new byte[0x1000];
            new System.Random(83).NextBytes(Random);
            Assert.False(ImageInfo.Detect(Random));
            Assert.False(ImageInfo.Detect(Array.Empty<byte>()));
            Assert.False(ImageInfo.Detect(File.ReadAllBytes(Fixture("sample.jpg")).Take(10).ToArray()));
            Assert.False(ImageInfo.Detect(File.ReadAllBytes(Fixture("sample.png")).Take(20).ToArray()));
            Assert.False(ImageInfo.Detect(File.ReadAllBytes(Fixture("sample.avif")).Take(8).ToArray()));
        }
    }
}
