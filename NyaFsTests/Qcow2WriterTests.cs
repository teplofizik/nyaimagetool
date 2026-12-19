using System;
using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Composite;
using NyaFs.Processor;
using NyaFs.Processor.Scripting;
using NyaFsQcow2;
using Xunit;

namespace NyaFsTests
{
    public class Qcow2WriterTests
    {
        private static ImageProcessor Processor()
        {
            var Proc = new ImageProcessor(new ScriptParser(new ScriptBaseAll()), new string[0]);
            Proc.Plugins.Load(new NyaFsQcow2Plugin());
            return Proc;
        }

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

        [Fact]
        public void Qcow2_Writer_From_Disk_Layout_Supports_Cluster_Sizes_And_Compression()
        {
            foreach (var Case in new[]
            {
                (Version: "3", Compression: "none", Cluster: 4096, Code: 0),
                (Version: "3", Compression: "deflate", Cluster: 16384, Code: 0),
                (Version: "3", Compression: "zstd", Cluster: 65536, Code: 1),
                (Version: "2", Compression: "none", Cluster: 8192, Code: 0),
                (Version: "2", Compression: "deflate", Cluster: 32768, Code: 0)
            })
            {
                var Dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(),
                    "qcow2-writer-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(Dir);
                try
                {
                    var Payload = Enumerable.Range(0, 4096).Select(I => (byte)((I * 17 + 9) & 0xFF)).ToArray();
                    File.WriteAllBytes(System.IO.Path.Combine(Dir, "p0.bin"), Payload);
                    var Layout = System.IO.Path.Combine(Dir, "disk.yaml");
                    File.WriteAllText(Layout,
                        "schema: 1\nformat: disk\n" +
                        "options: { table: gpt, total: 4194304, align: 1048576, seed: qw }\n" +
                        "children:\n" +
                        "  - { name: data, offset: 1048576, size: 1048576, kind: raw, content: { file: \"p0.bin\" } }\n",
                        new UTF8Encoding(false));
                    var RawPath = System.IO.Path.Combine(Dir, "raw.img");
                    var QcowPath = System.IO.Path.Combine(Dir, "out.qcow2");
                    var ExtractDir = System.IO.Path.Combine(Dir, "extract");
                    Directory.CreateDirectory(ExtractDir);

                    var RawProc = Processor();
                    RawProc.Process(new ScriptParser(new ScriptBaseAll()).ParseScript("t", new[]
                    {
                        "build \"" + Layout + "\" \"" + RawPath + "\""
                    }));

                    var Proc = Processor();
                    Proc.Process(new ScriptParser(new ScriptBaseAll()).ParseScript("t", new[]
                    {
                        "load \"" + RawPath + "\"",
                        "set container qcow2.version " + Case.Version,
                        "set container qcow2.compression " + Case.Compression,
                        "set container qcow2.cluster-size " + Case.Cluster,
                        "store \"" + QcowPath + "\" all qcow2",
                        "extract \"" + QcowPath + "\" disk \"" + System.IO.Path.Combine(ExtractDir, "raw.img") + "\""
                    }));
                    Assert.True(File.Exists(QcowPath), "QCOW2 output was not written");
                    var QcowBytes = File.ReadAllBytes(QcowPath);
                    using (var Data = new ImageData(QcowBytes, QcowPath))
                    {
                        var Qcow = Qcow2Image.TryParse(Data);
                        Assert.NotNull(Qcow);
                        Assert.Equal(Case.Version == "2" ? 2 : 3, Qcow.Version);
                        Assert.True(Qcow.Readable, Qcow.UnsupportedReason);
                        Assert.Equal(Case.Cluster, Qcow.ClusterSize);
                        Assert.Equal(Case.Version == "3" ? Case.Code : 0, Qcow.CompressionType);
                        Assert.Equal(4194304L, Qcow.VirtualSize);
                        Assert.True(((Qcow.IncompatibleFeatures & (1UL << 3)) != 0) == (Case.Compression == "zstd"));
                    }
                    var ExtractedRaw = File.ReadAllBytes(System.IO.Path.Combine(ExtractDir, "raw.img"));
                    var RawExpected = File.ReadAllBytes(RawPath);
                    Assert.Equal(RawExpected, ExtractedRaw);
                    Assert.True(DiskImage.TryParse(ExtractedRaw, out var Disk));
                    var Part = Assert.Single(Disk.Partitions);
                    Assert.Equal("data", Part.Name);
                    Assert.Equal(1048576L, Part.Offset);
                    Assert.Equal(1048576L, Part.Size);
                    Assert.Equal(Payload, ExtractedRaw.Skip((int)Part.Offset).Take(Payload.Length).ToArray());
                    if (Case.Compression != "none")
                        Assert.True(QcowBytes.Length < RawExpected.Length, $"qcow2 {Case.Compression} cluster {Case.Cluster}: {QcowBytes.Length} vs raw {RawExpected.Length}");
                }
                finally
                {
                    if (Directory.Exists(Dir)) Directory.Delete(Dir, true);
                }
            }
        }

        [Fact]
        public void Qcow2_Writer_Rejects_Zstd_On_Version2_And_Keeps_No_Output()
        {
            var Dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(),
                "qcow2-error-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Dir);
            try
            {
                var Payload = Enumerable.Range(0, 4096).Select(I => (byte)(I & 0xFF)).ToArray();
                File.WriteAllBytes(System.IO.Path.Combine(Dir, "p0.bin"), Payload);
                var Layout = System.IO.Path.Combine(Dir, "disk.yaml");
                File.WriteAllText(Layout,
                    "schema: 1\nformat: disk\n" +
                    "options: { table: mbr, total: 4194304, align: 65536 }\n" +
                    "children:\n" +
                    "  - { name: data, offset: 65536, size: 1048576, kind: raw, content: { file: \"p0.bin\" } }\n",
                    new UTF8Encoding(false));
                var RawPath = System.IO.Path.Combine(Dir, "raw.img");
                var QcowPath = System.IO.Path.Combine(Dir, "out.qcow2");
                var BuildProc = Processor();
                BuildProc.Process(new ScriptParser(new ScriptBaseAll()).ParseScript("t", new[]
                {
                    "build \"" + Layout + "\" \"" + RawPath + "\""
                }));

                var Parser = new ScriptParser(new ScriptBaseAll());
                var Proc = Processor();
                foreach (var Line in new[]
                {
                    "load \"" + RawPath + "\"",
                    "set container qcow2.version 2",
                    "set container qcow2.compression zstd"
                })
                {
                    var Result = Parser.ParseScript("t", new[] { Line }).Steps[0].Exec(Proc);
                    Assert.True(Result.Status == ScriptStepStatus.Ok,
                        $"Command '{Line}' failed: {Result.Text}");
                }
                var StoreResult = Parser.ParseScript("t", new[]
                {
                    "store \"" + QcowPath + "\" all qcow2"
                }).Steps[0].Exec(Proc);
                Assert.Equal(ScriptStepStatus.Error, StoreResult.Status);
                Assert.False(File.Exists(QcowPath), "QCOW2 output must not be created on error");
            }
            finally
            {
                if (Directory.Exists(Dir)) Directory.Delete(Dir, true);
            }
        }

        [Fact]
        public void Qcow2_Writer_Converts_Loaded_Virtual_Disk_And_Exports_Raw()
        {
            var Dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(),
                "qcow2-convert-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Dir);
            try
            {
                var VhdPath = System.IO.Path.Combine(Dir, "source.vhd");
                var Raw1 = System.IO.Path.Combine(Dir, "raw1.img");
                var QcowPath = System.IO.Path.Combine(Dir, "converted.qcow2");
                var Raw2 = System.IO.Path.Combine(Dir, "raw2.img");
                File.WriteAllBytes(VhdPath, ReadGzip(System.IO.Path.Combine("Fixtures", "vmdisks", "vhd-dynamic-mbr.vhd.gz")));

                var Proc = Processor();
                Proc.Plugins.Load(new NyaFsVmDisks.VhdImagePlugin());
                Proc.Process(new ScriptParser(new ScriptBaseAll()).ParseScript("t", new[]
                {
                    "load \"" + VhdPath + "\"",
                    "extract \"" + VhdPath + "\" disk \"" + Raw1 + "\"",
                    "set container qcow2.compression zstd",
                    "store \"" + QcowPath + "\" all qcow2",
                    "extract \"" + QcowPath + "\" disk \"" + Raw2 + "\""
                }));
                Assert.True(File.Exists(Raw1));
                Assert.True(File.Exists(QcowPath));
                Assert.True(File.Exists(Raw2));
                var A = File.ReadAllBytes(Raw1);
                var B = File.ReadAllBytes(Raw2);
                Assert.Equal(4194304, A.Length);
                Assert.Equal(Sha256(A), Sha256(B));

                using (var Data = ImageData.OpenFile(QcowPath))
                {
                    var Qcow = Qcow2Image.TryParse(Data);
                    Assert.NotNull(Qcow);
                    Assert.True(Qcow.Readable, Qcow.UnsupportedReason);
                    Assert.Equal(1, Qcow.CompressionType);
                    Assert.Equal(4194304L, Qcow.VirtualSize);
                }
                Assert.True(DiskImage.TryParse(B, out var Disk));
                Assert.Equal(1048576L, Assert.Single(Disk.Partitions).Offset);
            }
            finally
            {
                if (Directory.Exists(Dir)) Directory.Delete(Dir, true);
            }
        }
    }
}
