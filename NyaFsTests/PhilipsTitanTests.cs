using NyaFs.Filesystem.SquashFs;
using NyaFs.Filesystem.SquashFs.Types;
using NyaFs.ImageFormat;
using NyaFsPhilipsTitan;
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;
using Xunit;

namespace NyaFsTests
{
    public class PhilipsTitanTests
    {
        [Fact]
        public void Classic_Timg_Exposes_Gzip_Nfsb_And_Squashfs()
        {
            var Squash = SmallSquashFs();
            var Nfsb = BuildNfsb(Squash);
            var Gz = Gzip(Nfsb);
            var Data = BuildClassic(("fs0", "/dev/mmcblk0p19", "enc=gzip", Gz),
                ("kernel", "/dev/nvt-part-name/ker0", "enc=none", Encoding.ASCII.GetBytes("kernel")));

            var Timg = TimgImage.TryParse(new ImageData(Data));
            Assert.NotNull(Timg);
            Assert.Equal("classic", Timg.Format);
            Assert.Equal(2, Timg.Components.Length);
            Assert.Equal("fs0", Timg.Components[0].Name);

            var Plugin = new NyaFsTimgPlugin();
            Assert.True(Plugin.DetectImage(new ImageData(Data)));
            var Children = Plugin.GetImages(new ImageData(Data));
            Assert.Equal(2, Children.Length);

            var Fs0 = Find(Children, "fs0");
            Assert.NotNull(Fs0);
            var GzView = Fs0.Open();
            Assert.NotNull(GzView);
            var Plain = Gunzip(GzView.ReadArray(0, GzView.Length));

            var NfsbParsed = NfsbImage.TryParse(new ImageData(Plain));
            Assert.NotNull(NfsbParsed);
            Assert.Equal(0x1000, NfsbParsed.Start);

            var NfsbPlugin = new NyaFsNfsbPlugin();
            Assert.True(NfsbPlugin.DetectImage(new ImageData(Plain)));
            var NfsbChildren = NfsbPlugin.GetImages(new ImageData(Plain));
            Assert.Single(NfsbChildren);
            Assert.Equal("filesystem.sqsh", NfsbChildren[0].Name);

            var SquashView = NfsbChildren[0].Open();
            Assert.NotNull(SquashView);
            var Reader = new NyaFs.Filesystem.SquashFs.SquashFsReader(
                SquashView.ReadArray(0, SquashView.Length));
            Assert.Equal("philips-titan", Encoding.UTF8.GetString(Reader.Read("/hello.txt")));
        }

        [Fact]
        public void Ver40_Timg_Parses_Encrypted_Components()
        {
            var Data = BuildVer40(
                ("vertbl", "/dev/nvt-part-name/boot0", "none", new byte[] { 1, 2, 3, 4 }),
                ("kernel", "/dev/nvt-part-name/ker0", "none", new byte[32]));

            var Timg = TimgImage.TryParse(new ImageData(Data));
            Assert.NotNull(Timg);
            Assert.Equal("VER40", Timg.Format);
            Assert.Equal(2, Timg.Components.Length);
            Assert.Equal("vertbl", Timg.Components[0].Name);
            Assert.True(Timg.Components[0].Encrypted);

            var Plugin = new NyaFsTimgPlugin();
            Assert.True(Plugin.DetectImage(new ImageData(Data)));
            var Children = Plugin.GetImages(new ImageData(Data));
            Assert.Equal(2, Children.Length);
            Assert.Equal("kernel", Children[1].Name);

            var Options = new Dictionary<string, string>();
            foreach (var Pair in Plugin.ReadOptions(new ImageData(Data)))
                Options[Pair.Key] = Pair.Value;
            Assert.Equal("VER40", Options["format"]);
            Assert.Equal("true", Options["encrypted"]);
        }

        [Fact]
        public void Real_Fs0_SquashFs_If_Available()
        {
            var Path = TestCorpus.Sample("philips", "fs0.sqsh");
            if (!File.Exists(Path))
                return;

            // Real inner rootfs from PH_2K25_ALL_EU_NT72690_TPN256E_V056.002.236.191:
            // LZO, 1922 inodes, 539 fragments - exercises multi-block fragment tables.
            var Reader = new SquashFsReader(File.ReadAllBytes(Path));
            var Root = Reader.ReadDir("/");
            Assert.Contains(Root, E => E.Path == "swdl");
            Assert.Contains(Root, E => E.Path == "mtd_rwarea");

            // 66856 bytes < 128 KiB block, so its tail lives in a fragment block.
            var Linuxrc = Reader.Read("/linuxrc");
            Assert.Equal(66856, Linuxrc.Length);
            Assert.Equal(0x7F, Linuxrc[0]);
            Assert.Equal((byte)'E', Linuxrc[1]);
        }

        [Fact]
        public void Nfsb_Rejects_Random()
        {
            var Random = new byte[0x2000];
            new System.Random(5).NextBytes(Random);
            Assert.False(NfsbImage.Detect(new ImageData(Random)));
            Assert.False(new NyaFsNfsbPlugin().DetectImage(new ImageData(Random)));
        }

        private static ContainedImage Find(ContainedImage[] Children, string Name)
        {
            foreach (var Child in Children)
                if (Child.Name == Name)
                    return Child;
            return null;
        }

        private static byte[] SmallSquashFs()
        {
            var Builder = new SquashFsBuilder(SqCompressionType.Xz, 0x40000);
            Builder.Directory("/", 0, 0, 0x1ED);
            Builder.File("/hello.txt", Encoding.ASCII.GetBytes("philips-titan"), 0, 0, 0x1A4);
            return Builder.GetFilesystemImage();
        }

        private static byte[] BuildNfsb(byte[] Squash)
        {
            const int HeaderSize = 0x1000;
            const int BlockSize = 4096;
            var Blocks = (uint)((Squash.Length + BlockSize - 1) / BlockSize);
            var DataLength = (int)Blocks * BlockSize;
            var Result = new byte[HeaderSize + DataLength];

            WriteAscii(Result, 0, "NFSB");
            Result[0x04] = 1;
            Result[0x05] = 1;
            WriteBe32(Result, 0x06, HeaderSize / 512);
            WriteBe32(Result, 0x0A, (uint)(DataLength / 512));
            WriteBe32(Result, 0x12, Blocks);
            WriteBe32(Result, 0x16, BlockSize);
            WriteAscii(Result, 0x1A, "sha256");
            WriteBe32(Result, 0x2A, BlockSize);
            WriteAscii(Result, 0x2E, new string('0', 64));
            WriteAscii(Result, 0x6F, new string('0', 64));

            Buffer.BlockCopy(Squash, 0, Result, HeaderSize, Squash.Length);
            return Result;
        }

        private static byte[] BuildClassic(params (string Name, string Target, string Compression, byte[] Payload)[] Components)
        {
            using var Body = new MemoryStream();
            foreach (var Component in Components)
            {
                var Header = new byte[0x488];
                WriteAscii(Header, 0, "PIMG");
                WriteLe64(Header, 0x08, (ulong)Component.Payload.Length);
                WriteAscii(Header, 0x20, Component.Name);
                WriteAscii(Header, 0x30, Component.Target);
                WriteAscii(Header, 0x70, Component.Compression);
                WriteAscii(Header, 0x84, "TEST");
                Body.Write(Header, 0, Header.Length);
                Body.Write(Component.Payload, 0, Component.Payload.Length);
            }

            var Result = new byte[0x120 + Body.Length];
            WriteAscii(Result, 0, "TIMG");
            WriteLe64(Result, 0x08, (ulong)Body.Length);
            Body.ToArray().CopyTo(Result, 0x120);
            return Result;
        }

        private static byte[] BuildVer40(params (string Name, string Target, string Compression, byte[] Payload)[] Components)
        {
            var Header = new byte[0x120];
            WriteAscii(Header, 0, "TIMGPKGVER40");

            var Prefix = new byte[0x720 - 0x120];
            // A false PIMG magic that does not walk to EOF.
            Prefix[0x200 - 0x120] = (byte)'P';
            Prefix[0x201 - 0x120] = (byte)'I';
            Prefix[0x202 - 0x120] = (byte)'M';
            Prefix[0x203 - 0x120] = (byte)'G';

            using var Result = new MemoryStream();
            Result.Write(Header, 0, Header.Length);
            Result.Write(Prefix, 0, Prefix.Length);

            foreach (var Component in Components)
            {
                var Pimg = new byte[0x460];
                WriteAscii(Pimg, 0, "PIMG");
                WriteLe32(Pimg, 0x04, (uint)Component.Payload.Length);
                WriteAscii(Pimg, 0x18, Component.Name);
                WriteAscii(Pimg, 0x28, Component.Target);
                WriteAscii(Pimg, 0x48, Component.Compression);
                Result.Write(Pimg, 0, Pimg.Length);
                Result.Write(Component.Payload, 0, Component.Payload.Length);
            }

            return Result.ToArray();
        }

        private static byte[] Gzip(byte[] Data)
        {
            using var Output = new MemoryStream();
            using (var Gz = new GZipStream(Output, CompressionMode.Compress, true))
                Gz.Write(Data, 0, Data.Length);
            return Output.ToArray();
        }

        private static byte[] Gunzip(byte[] Data)
        {
            using var Input = new MemoryStream(Data);
            using var Gz = new GZipStream(Input, CompressionMode.Decompress);
            using var Output = new MemoryStream();
            Gz.CopyTo(Output);
            return Output.ToArray();
        }

        private static void WriteAscii(byte[] Data, int Offset, string Value)
        {
            var Bytes = Encoding.ASCII.GetBytes(Value);
            Buffer.BlockCopy(Bytes, 0, Data, Offset, Math.Min(Bytes.Length, Data.Length - Offset));
        }

        private static void WriteLe32(byte[] Data, int Offset, uint Value)
        {
            Data[Offset] = (byte)Value;
            Data[Offset + 1] = (byte)(Value >> 8);
            Data[Offset + 2] = (byte)(Value >> 16);
            Data[Offset + 3] = (byte)(Value >> 24);
        }

        private static void WriteLe64(byte[] Data, int Offset, ulong Value)
        {
            WriteLe32(Data, Offset, (uint)Value);
            WriteLe32(Data, Offset + 4, (uint)(Value >> 32));
        }

        private static void WriteBe32(byte[] Data, int Offset, uint Value)
        {
            Data[Offset] = (byte)(Value >> 24);
            Data[Offset + 1] = (byte)(Value >> 16);
            Data[Offset + 2] = (byte)(Value >> 8);
            Data[Offset + 3] = (byte)Value;
        }
    }
}
