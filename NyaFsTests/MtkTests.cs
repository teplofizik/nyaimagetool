using NyaFs.ImageFormat;
using NyaFs.Processor;
using NyaFs.Processor.Scripting;
using NyaFsAndroid;
using System;
using System.Linq;
using System.Text;
using Xunit;

namespace NyaFsTests
{
    public class MtkTests
    {
        [Fact]
        public void Parses_Synthetic_Lk_Image()
        {
            var Payload = Encoding.ASCII.GetBytes("LK payload data");
            var Data = Build(Payload);
            var Mtk = MtkLkImage.TryParse(Data);
            Assert.NotNull(Mtk);
            Assert.Equal("U-Boot", Mtk.Name);
            Assert.Equal(0x81E00000u, Mtk.LoadAddress);
            Assert.Equal(0u, Mtk.Mode);
            Assert.Equal((uint)Payload.Length, Mtk.PayloadSize);
            Assert.Equal(Payload, Mtk.Payload);

            var Proc = new ImageProcessor(new ScriptParser(new ScriptBaseAll()), new string[0]);
            Proc.Plugins.Load(new NyaFsMtkPlugin());
            var Root = new ImageInspector(Proc.Plugins).Inspect("lk.img", Data, "lk.img");
            Assert.Equal("mtk", Root.Format);
            Assert.Single(Root.Children);
            Assert.Equal("lk.bin", Root.Children[0].Name);
            Assert.Equal(Payload.Length, Root.Children[0].Size);

            var Options = new NyaFsMtkPlugin().ReadOptions(new ImageData(Data))
                .ToDictionary(O => O.Key, O => O.Value);
            Assert.Equal("U-Boot", Options["name"]);
            Assert.Equal("0x81e00000", Options["load-address"]);
            Assert.Equal(Payload.Length.ToString(), Options["payload-size"]);
        }

        [Fact]
        public void Rejects_Random_Truncated_And_Bad_Size()
        {
            var Random = new byte[0x1000];
            new System.Random(97).NextBytes(Random);
            Assert.False(MtkLkImage.Detect(Random));
            Assert.False(MtkLkImage.Detect(Array.Empty<byte>()));

            var Data = Build(Encoding.ASCII.GetBytes("payload"));
            Assert.False(MtkLkImage.Detect(Data.Take(100).ToArray()));

            var BadMagic = (byte[])Data.Clone();
            BadMagic[0] = 0;
            Assert.False(MtkLkImage.Detect(BadMagic));

            var BadSize = (byte[])Data.Clone();
            BadSize[4] = 0xFF;
            BadSize[5] = 0xFF;
            BadSize[6] = 0xFF;
            BadSize[7] = 0x7F;
            Assert.False(MtkLkImage.Detect(BadSize));
        }

        private static byte[] Build(byte[] Payload)
        {
            var Data = new byte[MtkLkImage.HeaderSize + Payload.Length];
            WriteU32(Data, 0, MtkLkImage.Magic);
            WriteU32(Data, 4, (uint)Payload.Length);
            Encoding.ASCII.GetBytes("U-Boot").CopyTo(Data, 8);
            WriteU32(Data, 40, 0x81E00000);
            WriteU32(Data, 44, 0);
            Payload.CopyTo(Data, MtkLkImage.HeaderSize);
            return Data;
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
