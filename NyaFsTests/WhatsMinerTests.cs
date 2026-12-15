using System;
using System.Linq;
using System.Text;
using NyaFs.ImageFormat;
using NyaFsWhatsMiner;
using Xunit;

namespace NyaFsTests
{
    public class WhatsMinerTests
    {
        private static void W32(byte[] Data, int Offset, uint Value)
        {
            Data[Offset] = (byte)Value;
            Data[Offset + 1] = (byte)(Value >> 8);
            Data[Offset + 2] = (byte)(Value >> 16);
            Data[Offset + 3] = (byte)(Value >> 24);
        }

        private static void Name(byte[] Data, int Offset, string Value)
        {
            var Bytes = Encoding.ASCII.GetBytes(Value);
            Array.Copy(Bytes, 0, Data, Offset, Bytes.Length);
        }

        private static byte[] BuildPackage()
        {
            var Data = new byte[0x12000];
            W32(Data, 0x00, WhatsMinerImage.Magic);
            W32(Data, 0x08, 0x60000000);
            W32(Data, 0x14, 2);
            W32(Data, 0x18, 0x30);

            Name(Data, 0x90, "h6os");
            W32(Data, 0xA0, 0x10000);
            W32(Data, 0xA4, 0x1000);

            Name(Data, 0x150, "1920");
            Name(Data, 0x160, "h3");
            W32(Data, 0x170, 0x11000);
            W32(Data, 0x174, 0x1000);

            for (int I = 0x10000; I < 0x11000; I++)
                Data[I] = 0xAA;
            for (int I = 0x11000; I < 0x12000; I++)
                Data[I] = 0xBB;

            return Data;
        }

        [Fact]
        public void Parses_Model_Payloads()
        {
            var Raw = BuildPackage();
            var Package = WhatsMinerImage.TryParse(new ImageData(Raw, "Whatsminer-M3x-all.bin"));

            Assert.NotNull(Package);
            Assert.Equal(2, Package.Payloads.Length);
            Assert.Equal("h6os", Package.Payloads[0].Name);
            Assert.Equal(0x10000, Package.Payloads[0].Offset);
            Assert.Equal(0x1000, Package.Payloads[0].Size);
            Assert.Equal("1920-h3", Package.Payloads[1].Name);
            Assert.Equal(0x11000, Package.Payloads[1].Offset);
        }

        [Fact]
        public void Plugin_Exposes_Lazy_Children()
        {
            var Raw = BuildPackage();
            var Image = new ImageData(Raw, "Whatsminer-M3x-all.bin");
            var Plugin = new NyaFsWhatsMinerPlugin();

            Assert.True(Plugin.DetectImage(Image));
            var Children = Plugin.GetImages(Image);

            Assert.Equal(2, Children.Length);
            Assert.Equal(new[] { "h6os", "1920-h3" }, Children.Select(C => C.Name).ToArray());
            Assert.Equal(0x1000, Children[0].Size);
            Assert.Equal(0xAA, Children[0].Open().ReadArray(0, 1)[0]);
            Assert.Equal(0xBB, Children[1].Open().ReadArray(0, 1)[0]);

            var Options = Plugin.ReadOptions(Image).ToDictionary(X => X.Key, X => X.Value);
            Assert.Equal("2", Options["packages"]);
            Assert.Equal("2", Options["records"]);
        }

        [Fact]
        public void Rejects_Magic_Without_A_Payload_Table()
        {
            var Raw = new byte[0x2000];
            W32(Raw, 0, WhatsMinerImage.Magic);
            Assert.Null(WhatsMinerImage.TryParse(new ImageData(Raw, "empty.bin")));
        }
    }
}
