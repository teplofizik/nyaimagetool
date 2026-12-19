using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using NyaFs.ImageFormat;
using NyaFs.Processor;
using NyaFs.Processor.Scripting;
using NyaFsAndroid;
using Xunit;

namespace NyaFsTests
{
    public class AndroidDatTests
    {
        private static byte[] ReadGzip(string Relative)
        {
            var Path = System.IO.Path.Combine(AppContext.BaseDirectory, Relative);
            using (var Input = new GZipStream(File.OpenRead(Path), CompressionMode.Decompress))
            using (var Memory = new MemoryStream())
            {
                Input.CopyTo(Memory);
                return Memory.ToArray();
            }
        }

        private static string Sha256(byte[] Data) =>
            Convert.ToHexString(SHA256.HashData(Data));

        private static byte[] Fixture(string Name) =>
            ReadGzip(System.IO.Path.Combine("Fixtures", Name));

        private static byte[] Ext4Image() =>
            ReadGzip(System.IO.Path.Combine("Fixtures", "ext4", "ext4-default.img.gz"));

        private static string TransferListText() =>
            File.ReadAllText(System.IO.Path.Combine(AppContext.BaseDirectory,
                "Fixtures", "androiddat", "system.transfer.list"));

        private static byte[] DecompressBrotli(byte[] Compressed)
        {
            using (var Input = new BrotliStream(new MemoryStream(Compressed), CompressionMode.Decompress))
            using (var Output = new MemoryStream())
            {
                Input.CopyTo(Output);
                return Output.ToArray();
            }
        }

        private static string MakeTempDir(string Prefix)
        {
            var Dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(),
                Prefix + "-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Dir);
            return Dir;
        }

        [Fact]
        public void AndroidDat_Brotli_Loads_Ext4_And_Extracts_System_Image()
        {
            var Ext4 = Ext4Image();
            var Compressed = Fixture(System.IO.Path.Combine("androiddat", "system.new.dat.br.gz"));
            var Dir = MakeTempDir("android-dat");
            try
            {
                var Dat = System.IO.Path.Combine(Dir, "system.new.dat.br");
                var Transfer = System.IO.Path.Combine(Dir, "system.transfer.list");
                var Extracted = System.IO.Path.Combine(Dir, "system.img");
                File.WriteAllBytes(Dat, Compressed);
                File.WriteAllText(Transfer, TransferListText(), new UTF8Encoding(false));

                var Plugin = new NyaFsDatPlugin();
                using (var Data = ImageData.OpenFile(Dat))
                {
                    Assert.True(Plugin.DetectImage(Data));
                    var Options = Plugin.ReadOptions(Data).ToDictionary(P => P.Key, P => P.Value);
                    Assert.Equal("4", Options["version"]);
                    Assert.Equal("brotli", Options["compression"]);
                    Assert.Equal("true", Options["readable"]);
                    Assert.Equal(Ext4.Length.ToString(), Options["output-size"]);
                    Assert.Equal((Ext4.Length / 4096).ToString(), Options["blocks"]);
                    Assert.Equal("system.transfer.list", Options["transfer-list"]);
                    Assert.Contains("brotli", Plugin.ReadDescription(Data));

                    var Children = Plugin.GetImages(Data);
                    var Child = Assert.Single(Children);
                    Assert.Equal("system.img", Child.Name);
                    Assert.True(Child.Primary);
                    Assert.Equal(Ext4.Length, Child.Size);
                    Assert.NotNull(Child.ContentData);
                    var Head = Child.ContentData.ReadArray(0, 2048);
                    Assert.Equal(Ext4.Take(2048).ToArray(), Head);
                }

                var Proc = new ImageProcessor(new ScriptParser(new ScriptBaseAll()), new string[0]);
                Proc.Plugins.Load(Plugin);
                Proc.Process(new ScriptParser(new ScriptBaseAll()).ParseScript("t", new[]
                {
                    "load \"" + Dat + "\"",
                    "extract \"" + Dat + "\" \"system.img\" \"" + Extracted + "\""
                }));
                var Fs = Proc.GetFs();
                Assert.NotNull(Fs);
                Assert.True(Fs.Loaded);
                Assert.Equal("ext4", Fs.FilesystemFormat);
                Assert.Equal("nested\n", Encoding.ASCII.GetString(
                    ((NyaFs.Filesystem.Universal.Items.File)Fs.GetElement("/dir/sub/note.txt")).Content));
                Assert.True(File.Exists(Extracted));
                Assert.Equal(Sha256(Ext4), Sha256(File.ReadAllBytes(Extracted)));

                var Inspector = new ImageInspector(Proc.Plugins);
                using (var InspectData = ImageData.OpenFile(Dat))
                {
                    var Tree = Inspector.Inspect("system.new.dat.br", InspectData, Dat);
                    Assert.Equal("android-dat", Tree.Format);
                    var ChildNode = Assert.Single(Tree.Children);
                    Assert.Equal("system.img", ChildNode.Name);
                    Assert.Equal("ext4", ChildNode.Format);
                    Assert.Equal(NyaFs.ImageFormat.ImageKind.Filesystem, ChildNode.Kind);
                }
            }
            finally
            {
                if (Directory.Exists(Dir)) Directory.Delete(Dir, true);
            }
        }

        [Fact]
        public void AndroidDat_Raw_New_Dat_Sibling_Transfer_List_Reconstructs_Image()
        {
            var Ext4 = Ext4Image();
            var Compressed = Fixture(System.IO.Path.Combine("androiddat", "system.new.dat.br.gz"));
            var RawNewDat = DecompressBrotli(Compressed);
            var Dir = MakeTempDir("android-dat-raw");
            try
            {
                var Dat = System.IO.Path.Combine(Dir, "system.new.dat");
                var Transfer = System.IO.Path.Combine(Dir, "system.transfer.list");
                var Extracted = System.IO.Path.Combine(Dir, "out.img");
                File.WriteAllBytes(Dat, RawNewDat);
                File.WriteAllText(Transfer, TransferListText(), new UTF8Encoding(false));

                var Plugin = new NyaFsDatPlugin();
                using (var Data = ImageData.OpenFile(Dat))
                {
                    Assert.True(Plugin.DetectImage(Data));
                    var Options = Plugin.ReadOptions(Data).ToDictionary(P => P.Key, P => P.Value);
                    Assert.Equal("none", Options["compression"]);
                    Assert.Equal("true", Options["readable"]);
                    Assert.Equal(RawNewDat.Length.ToString(), Options["data-size"]);
                }

                var Proc = new ImageProcessor(new ScriptParser(new ScriptBaseAll()), new string[0]);
                Proc.Plugins.Load(Plugin);
                Proc.Process(new ScriptParser(new ScriptBaseAll()).ParseScript("t", new[]
                {
                    "load \"" + Dat + "\"",
                    "extract \"" + Dat + "\" \"system.img\" \"" + Extracted + "\""
                }));
                var Fs = Proc.GetFs();
                Assert.NotNull(Fs);
                Assert.True(Fs.Loaded);
                Assert.Equal("ext4", Fs.FilesystemFormat);
                Assert.Equal(Sha256(Ext4), Sha256(File.ReadAllBytes(Extracted)));
            }
            finally
            {
                if (Directory.Exists(Dir)) Directory.Delete(Dir, true);
            }
        }

        [Fact]
        public void AndroidDat_Ranges_New_Zero_Erase_And_Partial_Reads()
        {
            var Dir = MakeTempDir("android-dat-ranges");
            try
            {
                var PatternA = Enumerable.Range(0, 4096).Select(I => (byte)(I % 251 + 1)).ToArray();
                var PatternB = Enumerable.Range(0, 4096).Select(I => (byte)(I * 7 + 3)).ToArray();
                var NewData = PatternA.Concat(PatternB).ToArray();
                var Dat = System.IO.Path.Combine(Dir, "sample.new.dat");
                var Transfer = System.IO.Path.Combine(Dir, "sample.transfer.list");
                File.WriteAllBytes(Dat, NewData);
                File.WriteAllText(Transfer,
                    "3\n" +
                    "10\n" +
                    "0\n" +
                    "0\n" +
                    "new 4,1,2,7,8\n" +
                    "zero 4,2,4,8,10\n" +
                    "erase 2,4,7\n",
                    new UTF8Encoding(false));

                var Plugin = new NyaFsDatPlugin();
                using (var Data = ImageData.OpenFile(Dat))
                {
                    Assert.True(Plugin.DetectImage(Data));
                    var Options = Plugin.ReadOptions(Data).ToDictionary(P => P.Key, P => P.Value);
                    Assert.Equal("3", Options["version"]);
                    Assert.Equal("10", Options["blocks"]);
                    Assert.Equal("40960", Options["output-size"]);
                    Assert.Equal("2", Options["new-blocks"]);
                    Assert.Equal("4", Options["zero-blocks"]);
                    Assert.Equal("3", Options["erase-blocks"]);
                    Assert.Equal("8192", Options["data-size"]);

                    var Child = Assert.Single(Plugin.GetImages(Data));
                    using (var StoreImage = Child.Open())
                    {
                        Assert.Equal(40960, StoreImage.Length);
                        var All = StoreImage.ReadArray(0, 40960);
                        var Expected = new byte[40960];
                        Buffer.BlockCopy(PatternA, 0, Expected, 1 * 4096, 4096);
                        Buffer.BlockCopy(PatternB, 0, Expected, 7 * 4096, 4096);
                        Assert.Equal(Expected, All);

                        var Partial = StoreImage.ReadArray(4096 + 1000, 5000);
                        var ExpectedPartial = new byte[5000];
                        Buffer.BlockCopy(PatternA, 1000, ExpectedPartial, 0, 4096 - 1000);
                        Assert.Equal(ExpectedPartial, Partial);
                    }
                }
            }
            finally
            {
                if (Directory.Exists(Dir)) Directory.Delete(Dir, true);
            }
        }

        [Fact]
        public void AndroidDat_Incremental_Transfer_List_Is_Reported_Unsupported()
        {
            var Dir = MakeTempDir("android-dat-inc");
            try
            {
                var Dat = System.IO.Path.Combine(Dir, "system.new.dat");
                var Transfer = System.IO.Path.Combine(Dir, "system.transfer.list");
                File.WriteAllBytes(Dat, new byte[4096]);
                File.WriteAllText(Transfer,
                    "4\n" +
                    "1\n" +
                    "0\n" +
                    "0\n" +
                    "move 0000000000000000000000000000000000000000 2,0,1 1,0,1\n",
                    new UTF8Encoding(false));

                var Plugin = new NyaFsDatPlugin();
                using (var Data = ImageData.OpenFile(Dat))
                {
                    Assert.True(Plugin.DetectImage(Data));
                    Assert.Empty(Plugin.GetImages(Data));
                    var Options = Plugin.ReadOptions(Data).ToDictionary(P => P.Key, P => P.Value);
                    Assert.Equal("false", Options["readable"]);
                    Assert.Contains("incremental", Options["unsupported"]);
                    Assert.Contains("move", Options["unsupported"]);
                }

                // Missing sibling transfer list is not detected as this format.
                var Orphan = System.IO.Path.Combine(Dir, "orphan.new.dat.br");
                File.WriteAllBytes(Orphan, new byte[] { 1, 2, 3, 4 });
                using (var Data = ImageData.OpenFile(Orphan))
                {
                    Assert.False(Plugin.DetectImage(Data));
                }

                // Overlapping target ranges are rejected by the transfer list parser.
                var Overlap = AndroidTransferList.ParseLines("overlap.transfer.list", new[]
                {
                    "4", "2", "0", "0", "new 4,0,2,1,3"
                });
                Assert.False(Overlap.Valid);
                Assert.Contains("overlapping", Overlap.Error);
            }
            finally
            {
                if (Directory.Exists(Dir)) Directory.Delete(Dir, true);
            }
        }
    }
}
