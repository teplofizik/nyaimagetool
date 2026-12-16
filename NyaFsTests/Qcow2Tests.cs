using System;
using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Plugins;
using NyaFs.Processor;
using NyaFs.Processor.Scripting;
using NyaFsQcow2;
using Xunit;

namespace NyaFsTests
{
    public class Qcow2Tests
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

        private static byte[] Fixture(string Name) =>
            ReadGzip(System.IO.Path.Combine("Fixtures", "qcow2", Name));

        private static string Sha256(byte[] Data) =>
            Convert.ToHexString(SHA256.HashData(Data));

        private static string WriteTemp(byte[] Data, string Extension)
        {
            var Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(),
                "qcow2-" + Guid.NewGuid().ToString("N") + Extension);
            File.WriteAllBytes(Path, Data);
            return Path;
        }

        private class ImageWrapper : IDisposable
        {
            public ImageData Data;
            public void Dispose() => Data?.Dispose();
        }

        private static ImageWrapper Load(Guid Name, byte[] Bytes)
        {
            return new ImageWrapper { Data = new ImageData(Bytes, Name + ".qcow2") };
        }

        [Fact]
        public void Qcow2_V2_Mbr_Deflate_Reads_Standard_And_Compressed_Clusters()
        {
            var Bytes = Fixture("qcow2-v2-mbr-ext4.qcow2.gz");
            var Ext4 = ReadGzip(System.IO.Path.Combine("Fixtures", "ext4", "ext4-default.img.gz"));
            using (var Wrapper = Load(Guid.NewGuid(), Bytes))
            {
                var Image = Wrapper.Data;
                Assert.True(Qcow2Image.Detect(Image));
                var Qcow = Qcow2Image.TryParse(Image);
                Assert.NotNull(Qcow);
                Assert.Equal(2, Qcow.Version);
                Assert.Equal(65536, Qcow.ClusterSize);
                Assert.Equal(51380224L, Qcow.VirtualSize);
                Assert.True(Qcow.Readable);
                Assert.Equal(0, Qcow.CompressionType);

                var Store = new Qcow2DiskStore(Qcow);
                var Boot = new byte[512];
                Store.Read(0, Boot, 0, 512);
                Assert.Equal(0x55, Boot[510]);
                Assert.Equal(0xAA, Boot[511]);
                Assert.Equal(0x83, Boot[446 + 4]);
                Assert.Equal(2048u, BinaryPrimitives.ReadUInt32LittleEndian(Boot.AsSpan(446 + 8)));

                var Plugin = new NyaFsQcow2Plugin();
                Assert.True(Plugin.DetectImage(Image));
                var Children = Plugin.GetImages(Image);
                Assert.Single(Children);
                Assert.Equal("disk", Children[0].Name);
                Assert.True(Children[0].Primary);
                Assert.NotNull(Children[0].ContentData);
                var Child = Children[0].Open();
                var Magic = Child.ReadArray(1048576 + 0x438, 2);
                Assert.Equal(0x53, Magic[0]);
                Assert.Equal(0xEF, Magic[1]);

                var Options = Plugin.ReadOptions(Image).ToDictionary(P => P.Key, P => P.Value);
                Assert.Equal("2", Options["version"]);
                Assert.Equal("65536", Options["cluster-size"]);
                Assert.Equal("deflate", Options["compression-type"]);
                Assert.Equal("true", Options["readable"]);
                Assert.Contains("QCOW2 v2", Plugin.ReadDescription(Image));

                var Temp = WriteTemp(Bytes, ".qcow2");
                var Extract = Temp + ".ext4";
                try
                {
                    var Parser = new ScriptParser(new ScriptBaseAll());
                    var Proc = new ImageProcessor(Parser, new string[0]);
                    Proc.Plugins.Load(Plugin);
                    Proc.Process(Parser.ParseScript("t", new[]
                    {
                        "load \"" + Temp + "\"",
                        "extract \"" + Temp + "\" \"disk/partition1\" \"" + Extract + "\""
                    }));

                    var Fs = Proc.GetFs();
                    Assert.NotNull(Fs);
                    Assert.True(Fs.Loaded);
                    Assert.Equal("ext4", Fs.FilesystemFormat);
                    Assert.Equal("nested\n", Encoding.ASCII.GetString(
                        ((NyaFs.Filesystem.Universal.Items.File)Fs.GetElement("/dir/sub/note.txt")).Content));
                    Assert.True(File.Exists(Extract));
                    Assert.Equal(Sha256(Ext4), Sha256(File.ReadAllBytes(Extract)));

                    var Inspect = new ImageInspector(Proc.Plugins).Inspect(
                        System.IO.Path.GetFileName(Temp), new ImageData(Bytes, Temp), Temp);
                    Assert.Equal("qcow2", Inspect.Format);
                    var Disk = FindNode(Inspect, "disk");
                    Assert.NotNull(Disk);
                    var Partition = FindNode(Inspect, "disk/partition1");
                    Assert.NotNull(Partition);
                    Assert.Equal(ImageKind.Filesystem, Partition.Kind);
                    Assert.Equal("ext4", Partition.Format);
                }
                finally
                {
                    if (File.Exists(Temp)) File.Delete(Temp);
                    if (File.Exists(Extract)) File.Delete(Extract);
                }
            }
        }

        [Fact]
        public void Qcow2_V3_Gpt_Zstd_Reads_Zero_Standard_And_Compressed_Clusters()
        {
            var Bytes = Fixture("qcow2-v3-gpt-ext4-zstd.qcow2.gz");
            var Ext4 = ReadGzip(System.IO.Path.Combine("Fixtures", "ext4", "ext4-default.img.gz"));
            using (var Wrapper = Load(Guid.NewGuid(), Bytes))
            {
                var Image = Wrapper.Data;
                var Qcow = Qcow2Image.TryParse(Image);
                Assert.NotNull(Qcow);
                Assert.Equal(3, Qcow.Version);
                Assert.Equal(65536, Qcow.ClusterSize);
                Assert.Equal(50L * 1024 * 1024, Qcow.VirtualSize);
                Assert.Equal(1, Qcow.CompressionType);
                Assert.True(Qcow.Readable);
                Assert.True((Qcow.IncompatibleFeatures & (1UL << 3)) != 0);

                var Store = new Qcow2DiskStore(Qcow);
                var Header = new byte[8];
                Store.Read(512, Header, 0, 8);
                Assert.Equal("EFI PART", Encoding.ASCII.GetString(Header));
                var Zero = new byte[4096];
                Store.Read(2 * 65536, Zero, 0, Zero.Length); // guest cluster 2 is zero-flagged
                Assert.True(Zero.All(B => B == 0));

                var Plugin = new NyaFsQcow2Plugin();
                var Options = Plugin.ReadOptions(Image).ToDictionary(P => P.Key, P => P.Value);
                Assert.Equal("3", Options["version"]);
                Assert.Equal("zstd", Options["compression-type"]);
                Assert.Contains("zstd", Plugin.ReadDescription(Image));

                var Temp = WriteTemp(Bytes, ".qcow2");
                var Extract = Temp + ".ext4";
                try
                {
                    var Parser = new ScriptParser(new ScriptBaseAll());
                    var Proc = new ImageProcessor(Parser, new string[0]);
                    Proc.Plugins.Load(Plugin);
                    Proc.Process(Parser.ParseScript("t", new[]
                    {
                        "load \"" + Temp + "\"",
                        "extract \"" + Temp + "\" \"disk/rootfs\" \"" + Extract + "\""
                    }));

                    var Fs = Proc.GetFs();
                    Assert.NotNull(Fs);
                    Assert.True(Fs.Loaded);
                    Assert.Equal("ext4", Fs.FilesystemFormat);
                    var Hello = (NyaFs.Filesystem.Universal.Items.File)Fs.GetElement("/hello.txt");
                    Assert.Equal("hello ext4 metadata_csum\n", Encoding.ASCII.GetString(Hello.Content));
                    Assert.Equal(Sha256(Ext4), Sha256(File.ReadAllBytes(Extract)));
                }
                finally
                {
                    if (File.Exists(Temp)) File.Delete(Temp);
                    if (File.Exists(Extract)) File.Delete(Extract);
                }
            }
        }

        [Fact]
        public void Qcow2_Unsupported_Metadata_Is_Reported_Without_Children()
        {
            var Base = Fixture("qcow2-v3-gpt-ext4-zstd.qcow2.gz");
            var Plugin = new NyaFsQcow2Plugin();

            // Encryption.
            var Encrypted = (byte[])Base.Clone();
            BinaryPrimitives.WriteUInt32BigEndian(Encrypted.AsSpan(32, 4), 2);
            using (var W = Load(Guid.NewGuid(), Encrypted))
            {
                Assert.True(Plugin.DetectImage(W.Data));
                Assert.Empty(Plugin.GetImages(W.Data));
                var Options = Plugin.ReadOptions(W.Data).ToDictionary(P => P.Key, P => P.Value);
                Assert.Equal("luks", Options["encryption"]);
                Assert.Equal("false", Options["readable"]);
                Assert.Contains("not readable", Plugin.ReadDescription(W.Data));
            }

            // Extended L2 feature bit.
            var Extended = (byte[])Base.Clone();
            var Incompat = BinaryPrimitives.ReadUInt64BigEndian(Extended.AsSpan(72, 8));
            BinaryPrimitives.WriteUInt64BigEndian(Extended.AsSpan(72, 8), Incompat | (1UL << 4));
            using (var W = Load(Guid.NewGuid(), Extended))
            {
                var Q = Qcow2Image.TryParse(W.Data);
                Assert.NotNull(Q);
                Assert.False(Q.Readable);
                Assert.Contains("Extended L2", Q.UnsupportedReason, StringComparison.OrdinalIgnoreCase);
                Assert.Empty(Plugin.GetImages(W.Data));
            }

            // Unknown incompatible feature bit.
            var Unknown = (byte[])Base.Clone();
            BinaryPrimitives.WriteUInt64BigEndian(Unknown.AsSpan(72, 8), Incompat | (1UL << 5));
            using (var W = Load(Guid.NewGuid(), Unknown))
            {
                var Q = Qcow2Image.TryParse(W.Data);
                Assert.NotNull(Q);
                Assert.False(Q.Readable);
                Assert.Contains("unknown incompatible", Q.UnsupportedReason, StringComparison.OrdinalIgnoreCase);
            }

            // Backing file name stored at the end of the image.
            var Backing = new byte[Base.Length + 12];
            Buffer.BlockCopy(Base, 0, Backing, 0, Base.Length);
            var Name = Encoding.UTF8.GetBytes("base.qcow2");
            Buffer.BlockCopy(Name, 0, Backing, Base.Length, Name.Length);
            BinaryPrimitives.WriteUInt64BigEndian(Backing.AsSpan(8, 8), (ulong)Base.Length);
            BinaryPrimitives.WriteUInt32BigEndian(Backing.AsSpan(16, 4), (uint)Name.Length);
            using (var W = Load(Guid.NewGuid(), Backing))
            {
                var Q = Qcow2Image.TryParse(W.Data);
                Assert.NotNull(Q);
                Assert.False(Q.Readable);
                Assert.Equal("base.qcow2", Q.BackingFile);
                var Options = Plugin.ReadOptions(W.Data).ToDictionary(P => P.Key, P => P.Value);
                Assert.Equal("base.qcow2", Options["backing-file"]);
                Assert.Contains("backing file", Plugin.ReadDescription(W.Data));
                Assert.Empty(Plugin.GetImages(W.Data));
            }

            // Snapshot count is metadata only; the active L1 table remains readable.
            var Snapshots = (byte[])Base.Clone();
            BinaryPrimitives.WriteUInt32BigEndian(Snapshots.AsSpan(60, 4), 2);
            using (var W = Load(Guid.NewGuid(), Snapshots))
            {
                var Q = Qcow2Image.TryParse(W.Data);
                Assert.NotNull(Q);
                Assert.True(Q.Readable);
                Assert.Equal(2u, Q.SnapshotCount);
                var Options = Plugin.ReadOptions(W.Data).ToDictionary(P => P.Key, P => P.Value);
                Assert.Equal("2", Options["snapshots"]);
                Assert.Contains("2 snapshot", Plugin.ReadDescription(W.Data));
                Assert.Single(Plugin.GetImages(W.Data));
            }
        }

        private static ImageNode FindNode(ImageNode Node, string Path)
        {
            if (Node.Path == Path)
                return Node;
            foreach (var Child in Node.Children)
            {
                var Found = FindNode(Child, Path);
                if (Found != null)
                    return Found;
            }
            return null;
        }
    }
}
