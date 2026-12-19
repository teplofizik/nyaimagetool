using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using NyaFs.ImageFormat;
using NyaFsSercomm;
using Xunit;

namespace NyaFsTests
{
    public class SercommNetgearTests
    {
        [Fact]
        public void Parses_Synthetic_Sercomm_Netgear_Zip()
        {
            var Raw = new byte[0x800];
            Raw[0x100] = 0x27;
            Raw[0x101] = 0x05;
            Raw[0x102] = 0x19;
            Raw[0x103] = 0x56;
            WriteBe32(Raw, 0x100 + 12, 0x100);
            Raw[0x100 + 0x1E] = 2;
            Encoding.ASCII.GetBytes("hsqs").CopyTo(Raw, 0x400);
            var FooterStart = Raw.Length - SercommNetgearImage.FooterSize;
            Encoding.ASCII.GetBytes("sErCoMm").CopyTo(Raw, FooterStart + 6);

            var ZipBytes = BuildZip("inner.bin", Raw);
            var Header = new byte[SercommNetgearImage.HeaderSize];
            Encoding.ASCII.GetBytes("sErCoMm").CopyTo(Header, 0);
            Encoding.ASCII.GetBytes("sErCoMm").CopyTo(Header, 0x3F);
            Header[7] = 0; Header[8] = 1; Header[9] = 0; Header[10] = 0;
            Encoding.ASCII.GetBytes("TESTHW").CopyTo(Header, 0x0B);
            Encoding.ASCII.GetBytes("V1").CopyTo(Header, 0x2D);
            WriteBe32(Header, 0x37, 0x1234);
            var Data = new byte[Header.Length + ZipBytes.Length];
            Header.CopyTo(Data, 0);
            ZipBytes.CopyTo(Data, Header.Length);
            Data[0x1FF] = (byte)(-(Data.Where((B, I) => I != 0x1FF).Sum(B => (int)B)));

            var Fw = SercommNetgearImage.TryParse(new ImageData(Data));
            Assert.NotNull(Fw);
            Assert.Equal("TESTHW", Fw.HardwareId);
            Assert.Equal("V1", Fw.HardwareVersion);
            Assert.Equal(0x1234u, Fw.SoftwareVersion);
            Assert.Equal("inner.bin", Fw.ArchiveName);
            Assert.True(Fw.HasFooter);
            Assert.Equal(new[] { "kernel", "rootfs" }, Fw.Partitions.Select(P => P.Name).ToArray());
            Assert.Equal(0x100, Fw.Partitions[0].Offset);
            Assert.Equal(0x400, Fw.Partitions[1].Offset);

            var Plugin = new NyaFsSercommNetgearPlugin();
            Assert.True(Plugin.DetectImage(new ImageData(Data)));
            var Images = Plugin.GetImages(new ImageData(Data));
            Assert.Equal(new[] { "kernel", "rootfs" }, Images.Select(I => I.Name).ToArray());
            Assert.Equal(0x27, Images[0].Content[0]);
            Assert.Equal("hsqs", Encoding.ASCII.GetString(Images[1].Content, 0, 4));

            var Broken = (byte[])Data.Clone();
            Broken[Broken.Length - 1] ^= 1;
            if (Broken[Broken.Length - 1] == Data[Data.Length - 1])
                Broken[Broken.Length - 1] ^= 1;
            Assert.Null(SercommNetgearImage.TryParse(new ImageData(Broken)));
        }

        [Fact]
        public void Parses_Real_Wndr3700_V5_Factory_If_Available()
        {
            var Path = TestCorpus.Resolve("private/router-quirks/netgear-wndr3700-v5-sercomm/factory.img");
            if (!File.Exists(Path))
                return;

            var Data = File.ReadAllBytes(Path);
            var Fw = SercommNetgearImage.TryParse(new ImageData(Data));
            Assert.NotNull(Fw);
            Assert.Equal("AYB", Fw.HardwareId);
            Assert.Equal("A001", Fw.HardwareVersion);
            Assert.Equal(0x1054u, Fw.SoftwareVersion);
            Assert.Equal("WNDR3700v5.bin", Fw.ArchiveName);
            Assert.True(Fw.HasFooter);
            Assert.Equal(new[] { "kernel", "rootfs" }, Fw.Partitions.Select(P => P.Name).ToArray());
            Assert.Equal(0x50000, Fw.Partitions[0].Offset);
            Assert.Equal(0x300000, Fw.Partitions[1].Offset);
            Assert.Equal(0x6C0039 - 0x300000, Fw.Partitions[1].Size);

            var Plugin = new NyaFsSercommNetgearPlugin();
            Assert.True(Plugin.DetectImage(new ImageData(Data)));
            var Images = Plugin.GetImages(new ImageData(Data));
            Assert.Equal(new[] { "kernel", "rootfs" }, Images.Select(I => I.Name).ToArray());
            Assert.Equal(0x27, Images[0].Content[0]);
            Assert.Equal("hsqs", Encoding.ASCII.GetString(Images[1].Content, 0, 4));
        }

        private static byte[] BuildZip(string Name, byte[] Content)
        {
            using (var Stream = new MemoryStream())
            {
                using (var Zip = new ZipArchive(Stream, ZipArchiveMode.Create, true))
                {
                    var Entry = Zip.CreateEntry(Name, CompressionLevel.NoCompression);
                    using (var Out = Entry.Open())
                        Out.Write(Content, 0, Content.Length);
                }
                return Stream.ToArray();
            }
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
