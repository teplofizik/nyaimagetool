using System;
using System.Text;
using NyaFs.ImageFormat;
using NyaFs.Processor;
using NyaFs.Processor.Scripting;
using NyaFsUboot;
using Xunit;

namespace NyaFsTests
{
    public class UbootBinaryTests
    {
        private static byte[] Binary(string Banner, int Size = 0x2000)
        {
            var Data = new byte[Size];
            var Bytes = Encoding.ASCII.GetBytes(Banner);
            Buffer.BlockCopy(Bytes, 0, Data, 0x100, Bytes.Length);
            return Data;
        }

        [Fact]
        public void Parse_ReadsVersionBuildAndVendor()
        {
            var Info = (UbootBinaryInfo)null;
            var Parsed = UbootBinary.TryParse(
                Binary("U-Boot 2024.01 (Jan 01 2024 - 00:00:00 +0000) Allwinner Technology"),
                out Info);

            Assert.True(Parsed);
            Assert.Equal("U-Boot", Info.Kind);
            Assert.Equal("2024.01", Info.Version);
            Assert.Equal("Jan 01 2024 - 00:00:00 +0000", Info.Build);
            Assert.Equal("Allwinner Technology", Info.Extra);
            Assert.Equal(0x100, Info.Offset);
        }

        [Fact]
        public void Parse_RecognizesSplAndOldUboot()
        {
            var Spl = (UbootBinaryInfo)null;
            Assert.True(UbootBinary.TryParse(Binary("U-Boot SPL 2018.05 (Jun 23 2022 - 08:53:18 +0000)"), out Spl));
            Assert.Equal("U-Boot SPL", Spl.Kind);
            Assert.Equal("2018.05", Spl.Version);

            var Old = (UbootBinaryInfo)null;
            Assert.True(UbootBinary.TryParse(Binary("U-Boot 1.1.3"), out Old));
            Assert.Equal("U-Boot", Old.Kind);
            Assert.Equal("1.1.3", Old.Version);
            Assert.Null(Old.Build);
        }

        [Fact]
        public void Parse_IgnoresTextMentions()
        {
            var Info = (UbootBinaryInfo)null;
            Assert.False(UbootBinary.TryParse(Binary("echo U-Boot ENV\n"), out Info));
            Assert.False(UbootBinary.TryParse(Binary("This document explains U-Boot"), out Info));
        }

        [Fact]
        public void Inspector_ShowsUbootFormatAndDescription()
        {
            var Parser = new ScriptParser(new ScriptBaseAll());
            var Processor = new ImageProcessor(Parser, new string[0]);
            Processor.Plugins.Load(new UbootImagePlugin());

            var Root = new ImageInspector(Processor.Plugins).Inspect(
                "u-boot.bin",
                Binary("U-Boot 2024.01 (Jan 01 2024 - 00:00:00 +0000) Allwinner Technology"),
                "u-boot.bin");

            Assert.Equal("uboot", Root.Format);
            Assert.Contains("U-Boot 2024.01", Root.Description);
            Assert.Equal("2024.01", Root.Options["version"]);
            Assert.Equal("U-Boot", Root.Options["kind"]);
            Assert.Single(Root.Children);
            Assert.Equal("payload", Root.Children[0].Name);
        }
    }
}
