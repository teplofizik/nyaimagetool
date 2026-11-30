using NyaFs.ImageFormat;
using NyaFs.Processor;
using NyaFs.Processor.Scripting;
using NyaFsAndroid;
using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Xunit;

namespace NyaFsTests
{
    public class AndroidTests
    {
        private static byte[] Fixture(string Name) =>
            File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", "android", Name));

        [Fact]
        public void Sparse_Expands_Mixed_Chunks()
        {
            var Data = Fixture("sparse-mixed.img");
            var Image = AndroidSparseImage.TryParse(new ImageData(Data));

            Assert.NotNull(Image);
            Assert.Equal(4096, Image.BlockSize);
            Assert.Equal(8, Image.TotalBlocks);
            Assert.Equal(5, Image.TotalChunks);
            Assert.Equal(32768, Image.ExpandedSize);

            var Plain = Image.Expand();
            Assert.NotNull(Plain);
            Assert.Equal(32768, Plain.Length);
            Assert.Equal("aa4976b0f75bff7c28fa9aae9a62b63fd352235195c7d782c85755f87639708b",
                Convert.ToHexString(SHA256.HashData(Plain)).ToLowerInvariant());
        }

        [Fact]
        public void Sparse_Expands_Nested_Filesystem()
        {
            var Data = Fixture("sparse-squashfs.img");
            var Plugin = new NyaFsSparsePlugin();
            Assert.True(Plugin.DetectImage(new ImageData(Data)));

            var Children = Plugin.GetImages(new ImageData(Data));
            Assert.Single(Children);
            Assert.Equal("disk.img", Children[0].Name);
            Assert.NotNull(Children[0].Open());

            var Proc = new ImageProcessor(new ScriptParser(new ScriptBaseAll()), new string[0]);
            Proc.Plugins.Load(new NyaFsSparsePlugin());
            var Blob = new BaseImageBlob();
            Assert.True(new ImagePipeline(Proc.Plugins, Blob).Load(Data, "system.img"));

            var Fs = Blob.GetFilesystem();
            Assert.NotNull(Fs);
            Assert.True(Fs.Loaded);
            Assert.Equal("android-super-system", Encoding.ASCII.GetString(ReadFile(Fs, "hello.txt")));
        }

        [Fact]
        public void Sparse_Rejects_Bad_Input()
        {
            var Random = new byte[0x2000];
            new System.Random(17).NextBytes(Random);
            Assert.False(AndroidSparseImage.Detect(new ImageData(Random)));

            var Data = (byte[])Fixture("sparse-mixed.img").Clone();
            Data[0] = 0;
            Assert.False(AndroidSparseImage.Detect(new ImageData(Data)));

            var Truncated = new byte[16];
            Assert.False(AndroidSparseImage.Detect(new ImageData(Truncated)));
        }

        [Fact]
        public void Super_Parses_LP_Metadata()
        {
            var Data = Fixture("super-test.img");
            var Image = AndroidSuperImage.TryParse(new ImageData(Data));

            Assert.NotNull(Image);
            Assert.Equal(10, Image.MajorVersion);
            Assert.Equal(0, Image.MinorVersion);
            Assert.Equal(1, Image.MetadataSlotCount);
            Assert.Equal(4096, Image.LogicalBlockSize);
            Assert.Equal("super", Image.BlockDeviceName);
            Assert.Equal(288, Image.FirstLogicalSector);
            Assert.Equal(2, Image.Partitions.Length);

            var System = Image.Partitions.Single(P => P.Name == "system_a");
            var Vendor = Image.Partitions.Single(P => P.Name == "vendor_a");
            Assert.Equal(8704, System.Size);
            Assert.Equal(8704, Vendor.Size);
            Assert.True(System.Supported);
            Assert.Contains("default", Image.Groups);
        }

        [Fact]
        public void Super_Exposes_Partition_Content()
        {
            var Data = Fixture("super-test.img");
            var Image = AndroidSuperImage.TryParse(new ImageData(Data));
            var Plugin = new NyaFsSuperPlugin();
            Assert.True(Plugin.DetectImage(new ImageData(Data)));

            var Children = Plugin.GetImages(new ImageData(Data));
            Assert.Equal(2, Children.Length);
            Assert.Equal("system_a", Children[0].Name);
            Assert.Equal("vendor_a", Children[1].Name);
            Assert.NotNull(Children[0].Open());

            var System = Image.Partitions.Single(P => P.Name == "system_a");
            var Content = Image.GetContent(System, out _);
            Assert.Equal("6918af9de23ca11bce78216c60d62bfbad692c392be5610e2bef9ee00383d5bd",
                Convert.ToHexString(SHA256.HashData(Content)).ToLowerInvariant());
        }

        [Fact]
        public void Super_Rejects_Corrupt_Checksum()
        {
            var Data = (byte[])Fixture("super-test.img").Clone();
            Data[4096 + 8] ^= 0x5A;  // primary geometry checksum
            Data[8192 + 8] ^= 0x5A;  // backup geometry checksum
            Assert.Null(AndroidSuperImage.TryParse(new ImageData(Data)));

            var HeaderData = (byte[])Fixture("super-test.img").Clone();
            HeaderData[0x3000 + 12] ^= 0x5A;  // primary metadata header checksum
            HeaderData[0x13000 + 12] ^= 0x5A; // backup metadata header checksum
            Assert.Null(AndroidSuperImage.TryParse(new ImageData(HeaderData)));
        }

        [Fact]
        public void Super_Rejects_Random()
        {
            var Random = new byte[0x4000];
            new System.Random(19).NextBytes(Random);
            Assert.False(AndroidSuperImage.Detect(new ImageData(Random)));
        }

        [Fact]
        public void Real_Sparse_If_Available()
        {
            var Path = TestCorpus.Corpus("private", "vendor-raw", "t113_i_linux_ok113i_uart0.img.fs.bin");
            if (!File.Exists(Path))
                return;

            var Image = AndroidSparseImage.TryParse(new ImageData(File.ReadAllBytes(Path)));
            Assert.NotNull(Image);
            Assert.Equal(4096, Image.BlockSize);
            Assert.Equal(262144, Image.TotalBlocks);
            Assert.Equal(1073741824L, Image.ExpandedSize);

            var Plain = Image.Expand();
            Assert.NotNull(Plain);
            Assert.Equal(Image.ExpandedSize, Plain.Length);
        }

        private static byte[] ReadFile(NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem Fs, string Path)
        {
            var Element = Fs.GetElement(Path);
            Assert.NotNull(Element);
            return ((NyaFs.Filesystem.Universal.Items.File)Element).Content;
        }
    }
}
