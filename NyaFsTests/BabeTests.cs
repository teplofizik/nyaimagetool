using NyaFs.ImageFormat;
using NyaFsSonyEricsson;
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Xunit;

namespace NyaFsTests
{
    public class BabeTests
    {
        private static void WriteU16(byte[] Data, int Offset, ushort Value)
        {
            Data[Offset] = (byte)Value;
            Data[Offset + 1] = (byte)(Value >> 8);
        }

        private static void WriteU32(byte[] Data, int Offset, uint Value)
        {
            Data[Offset] = (byte)Value;
            Data[Offset + 1] = (byte)(Value >> 8);
            Data[Offset + 2] = (byte)(Value >> 16);
            Data[Offset + 3] = (byte)(Value >> 24);
        }

        private static byte[] Build(params (uint Address, byte[] Data)[] Blocks)
        {
            var HeaderSize = 0x380 + Blocks.Length; // 1-byte hash per block for v3
            var Total = HeaderSize;
            foreach (var Block in Blocks)
                Total += 8 + Block.Data.Length;

            var Result = new byte[Total];
            WriteU16(Result, 0, BabeImage.Magic);
            Result[3] = 3; // version
            WriteU32(Result, 8, 0x00100000); // platform DB2010
            WriteU32(Result, 16, 49);        // cid
            WriteU32(Result, 0x2E8, (uint)Blocks.Length);

            var Position = HeaderSize;
            foreach (var Block in Blocks)
            {
                WriteU32(Result, Position, Block.Address);
                WriteU32(Result, Position + 4, (uint)Block.Data.Length);
                Buffer.BlockCopy(Block.Data, 0, Result, Position + 8, Block.Data.Length);
                Position += 8 + Block.Data.Length;
            }

            return Result;
        }

        [Fact]
        public void Parses_Synthetic()
        {
            var Data = Build(
                (0x44020000, Encoding.ASCII.GetBytes("CODE-SEGMENT")),
                (0x45400000, Encoding.ASCII.GetBytes("SEMCFS!!")));

            var Babe = BabeImage.TryParse(Data);
            Assert.NotNull(Babe);
            Assert.Equal(3, Babe.Version);
            Assert.Equal(0x00100000u, Babe.Platform);
            Assert.Equal(49u, Babe.Cid);
            Assert.Equal(2u, Babe.BlocksCount);
            Assert.Equal(0x380L + 2, Babe.HeaderSize);

            Assert.Equal(2, Babe.Blocks.Length);
            Assert.Equal(0x44020000u, Babe.Blocks[0].Address);
            Assert.Equal(12u, Babe.Blocks[0].Size);
            Assert.Equal(0x45400000u, Babe.Blocks[1].Address);

            var Plugin = new NyaFsBabePlugin();
            Assert.True(Plugin.DetectImage(new ImageData(Data)));
            var Children = Plugin.GetImages(new ImageData(Data));
            Assert.Equal(2, Children.Length);
            Assert.Equal("blk_44020000", Children[0].Name);
            Assert.Equal(12L, Children[0].Size);
        }

        [Fact]
        public void Parses_Real_K750()
        {
            var Main = TestCorpus.Resolve("private/vendor-raw/se-k750-main.mbn");
            var Fs = TestCorpus.Resolve("private/vendor-raw/se-k750-fs.fbn");
            if (!File.Exists(Main) || !File.Exists(Fs)) return;

            var Mbn = File.ReadAllBytes(Main);
            var Firmware = BabeImage.TryParse(Mbn);
            Assert.NotNull(Firmware);
            Assert.Equal(3, Firmware.Version);
            Assert.Equal(0x00100000u, Firmware.Platform);
            Assert.Equal(49u, Firmware.Cid);
            Assert.Equal(285u, Firmware.BlocksCount);
            Assert.Equal(0x380L + 285, Firmware.HeaderSize);
            Assert.Equal(0x44020000u, Firmware.Blocks[0].Address);
            Assert.Equal(3804u, Firmware.Blocks[0].Size);
            Assert.Equal((long)Mbn.Length, Firmware.Blocks[Firmware.Blocks.Length - 1].Offset + Firmware.Blocks[Firmware.Blocks.Length - 1].Size);

            var Fbn = File.ReadAllBytes(Fs);
            var Filesystem = BabeImage.TryParse(Fbn);
            Assert.NotNull(Filesystem);
            Assert.Equal(81u, Filesystem.BlocksCount);
            Assert.Equal(0x45400000u, Filesystem.Blocks[0].Address);
            Assert.Equal(0x10000u, Filesystem.Blocks[0].Size);
        }

        [Fact]
        public void Parses_Real_K850()
        {
            var Path = TestCorpus.Resolve("private/vendor-raw/se-k850-fs.fbn");
            if (!File.Exists(Path)) return;

            var Fbn = File.ReadAllBytes(Path);
            var Firmware = BabeImage.TryParse(Fbn);
            Assert.NotNull(Firmware);
            Assert.Equal(0, Firmware.Version);
            Assert.Equal(BabeImage.PlatformDb3150, Firmware.Platform);
            Assert.Equal(473u, Firmware.BlocksCount);
            Assert.Equal(BabeImage.Db3150HeaderSize, Firmware.HeaderSize);
            Assert.Equal(0x63340000u, Firmware.Blocks[0].Address);
            Assert.Equal((long)Fbn.Length,
                Firmware.Blocks[Firmware.Blocks.Length - 1].Offset + Firmware.Blocks[Firmware.Blocks.Length - 1].Size);

            var Segment = Firmware.TryBuildSemcfsSegment();
            Assert.NotNull(Segment);
            Assert.Equal(30_933_504L, Segment.Length);

            var Plugin = new NyaFsBabePlugin();
            var Children = Plugin.GetImages(new ImageData(Fbn));
            Assert.Contains(Children, C => C.Name == "semcfs");
        }

        [Fact]
        public void Rejects_Broken()
        {
            var Data = Build((0x44020000, new byte[32]));

            var BadMagic = (byte[])Data.Clone();
            BadMagic[0] = 0;
            Assert.Null(BabeImage.TryParse(BadMagic));

            var BadVersion = (byte[])Data.Clone();
            BadVersion[3] = 9;
            Assert.Null(BabeImage.TryParse(BadVersion));

            var ZeroBlocks = (byte[])Data.Clone();
            WriteU32(ZeroBlocks, 0x2E8, 0);
            Assert.Null(BabeImage.TryParse(ZeroBlocks));

            var TooBig = (byte[])Data.Clone();
            WriteU32(TooBig, 0x380 + 1 + 4, 0x10000);
            Assert.Null(BabeImage.TryParse(TooBig));

            Assert.Null(BabeImage.TryParse(Array.Empty<byte>()));
            Assert.Null(BabeImage.TryParse(new byte[0x400]));
        }
    }
}
