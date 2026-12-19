using System;
using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Plugins.Base;
using NyaFs.Processor;
using NyaFs.Processor.Scripting;
using NyaFsVmDisks;
using Xunit;

namespace NyaFsTests
{
    public class VmDiskTests
    {
        private const long VirtualSize = 4L * 1024 * 1024;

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
            ReadGzip(System.IO.Path.Combine("Fixtures", "vmdisks", Name + ".gz"));

        private static string Sha256(byte[] Data) =>
            Convert.ToHexString(SHA256.HashData(Data));

        private static byte[] ExpectedPartition()
        {
            var Result = new byte[1024 * 1024];
            for (int Pos = 0; Pos < Result.Length; Pos++)
            {
                int Chunk = Pos / 16384;
                int InChunk = Pos % 16384;
                if (InChunk < 512)
                    Result[Pos] = (byte)((InChunk * 7 + Chunk * 31 + 5) & 0xFF);
            }
            return Result;
        }

        private static string ExpectedPartitionSha256 => _ExpectedHash ??= Sha256(ExpectedPartition());
        private static string _ExpectedHash;

        private class Context : IDisposable
        {
            public string Dir;
            public string DiskPath;

            public void Dispose()
            {
                if ((Dir != null) && Directory.Exists(Dir))
                    Directory.Delete(Dir, true);
            }
        }

        private static string WriteTemp(byte[] Data, string FileName)
        {
            var Dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(),
                "vmdisk-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Dir);
            var Path = System.IO.Path.Combine(Dir, FileName);
            File.WriteAllBytes(Path, Data);
            return Path;
        }

        private static void CheckDisk(IVirtualDiskImage Image, int Offset = 0)
        {
            Assert.Equal(VirtualSize, Image.VirtualSize);
            var Boot = new byte[512];
            Image.ReadBytes(Offset, Boot, 0, Boot.Length);
            Assert.Equal(0x55, Boot[510]);
            Assert.Equal(0xAA, Boot[511]);
            Assert.Equal(0x83, Boot[446 + 4]);
            Assert.Equal(2048u, BinaryPrimitives.ReadUInt32LittleEndian(Boot.AsSpan(446 + 8)));
            Assert.Equal(2048u, BinaryPrimitives.ReadUInt32LittleEndian(Boot.AsSpan(446 + 12)));

            var Partition = new byte[1024 * 1024];
            Image.ReadBytes(Offset + 1024 * 1024, Partition, 0, Partition.Length);
            Assert.Equal(ExpectedPartitionSha256, Sha256(Partition));
            var Zero = new byte[4096];
            Image.ReadBytes(Offset + 3 * 1024 * 1024, Zero, 0, Zero.Length);
            Assert.True(Zero.All(B => B == 0));
        }

        private static void VerifyPipeline(CompositeImagePlugin Plugin, string DiskPath)
        {
            var Extract = DiskPath + ".partition";
            try
            {
                var Parser = new ScriptParser(new ScriptBaseAll());
                var Proc = new ImageProcessor(Parser, new string[0]);
                Proc.Plugins.Load(Plugin);
                Proc.Process(Parser.ParseScript("t", new[]
                {
                    "load \"" + DiskPath + "\"",
                    "extract \"" + DiskPath + "\" \"disk/partition1\" \"" + Extract + "\""
                }));
                Assert.True(File.Exists(Extract));
                Assert.Equal(ExpectedPartitionSha256, Sha256(File.ReadAllBytes(Extract)));

                using (var Data = ImageData.OpenFile(DiskPath))
                {
                    var Root = new ImageInspector(Proc.Plugins).Inspect(
                        System.IO.Path.GetFileName(DiskPath), Data, DiskPath);
                    var Part = FindNode(Root, "disk/partition1");
                    Assert.NotNull(Part);
                    Assert.Equal(1024 * 1024L, Part.Size);
                }
            }
            finally
            {
                if (File.Exists(Extract)) File.Delete(Extract);
            }
        }

        [Fact]
        public void Vhd_Fixed_And_Dynamic_Read_And_Pipeline()
        {
            var Plugin = new VhdImagePlugin();
            var FixedData = Fixture("vhd-fixed-mbr.vhd");
            using (var Data = new ImageData(FixedData, "fixed.vhd"))
            {
                Assert.True(Plugin.DetectImage(Data));
                var Vhd = VhdImage.TryParse(Data);
                Assert.NotNull(Vhd);
                Assert.True(Vhd.Fixed);
                Assert.True(Vhd.Readable);
                CheckDisk(Vhd);
                var Options = Plugin.ReadOptions(Data).ToDictionary(P => P.Key, P => P.Value);
                Assert.Equal("fixed", Options["type"]);
                Assert.Equal("true", Options["readable"]);
                Assert.Contains("VHD fixed", Plugin.ReadDescription(Data));
            }
            var FixedPath = WriteTemp(FixedData, "fixed.vhd");
            try
            {
                VerifyPipeline(Plugin, FixedPath);
            }
            finally
            {
                Directory.Delete(System.IO.Path.GetDirectoryName(FixedPath), true);
            }

            var DynamicData = Fixture("vhd-dynamic-mbr.vhd");
            using (var Data = new ImageData(DynamicData, "dynamic.vhd"))
            {
                var Vhd = VhdImage.TryParse(Data);
                Assert.NotNull(Vhd);
                Assert.False(Vhd.Fixed);
                Assert.True(Vhd.Readable);
                Assert.Equal(1024 * 1024, Vhd.BlockSize);
                Assert.Equal(4u, Vhd.MaxEntries);
                CheckDisk(Vhd);
                var Options = Plugin.ReadOptions(Data).ToDictionary(P => P.Key, P => P.Value);
                Assert.Equal("dynamic", Options["type"]);
                Assert.Equal("1048576", Options["block-size"]);
            }
            var DynamicPath = WriteTemp(DynamicData, "dynamic.vhd");
            try
            {
                VerifyPipeline(Plugin, DynamicPath);
            }
            finally
            {
                Directory.Delete(System.IO.Path.GetDirectoryName(DynamicPath), true);
            }
        }

        [Fact]
        public void Vdi_Dynamic_And_Static_Read_And_Pipeline()
        {
            var Plugin = new VdiImagePlugin();
            foreach (var Case in new[]
            {
                (Name: "vdi-dynamic-mbr.vdi", Type: 1, Label: "dynamic"),
                (Name: "vdi-static-mbr.vdi", Type: 2, Label: "static")
            })
            {
                var Bytes = Fixture(Case.Name);
                using (var Data = new ImageData(Bytes, Case.Name))
                {
                    Assert.True(Plugin.DetectImage(Data));
                    var Vdi = VdiImage.TryParse(Data);
                    Assert.NotNull(Vdi);
                    Assert.Equal(Case.Type, Vdi.ImageType);
                    Assert.True(Vdi.Readable);
                    Assert.Equal(1024 * 1024, Vdi.BlockSize);
                    CheckDisk(Vdi);
                    var Options = Plugin.ReadOptions(Data).ToDictionary(P => P.Key, P => P.Value);
                    Assert.Equal(Case.Label, Options["type"]);
                    Assert.Equal("4", Options["blocks"]);
                }
                var Path = WriteTemp(Bytes, Case.Name);
                try
                {
                    VerifyPipeline(Plugin, Path);
                }
                finally
                {
                    Directory.Delete(System.IO.Path.GetDirectoryName(Path), true);
                }
            }
        }

        [Fact]
        public void Vmdk_Flat_Descriptor_Sparse_And_StreamOptimized_Read_And_Pipeline()
        {
            var Plugin = new VmdkImagePlugin();

            // Flat descriptor with a ZERO second extent.
            var Dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(),
                "vmdisk-vmdk-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Dir);
            try
            {
                var DescPath = System.IO.Path.Combine(Dir, "desk.vmdk");
                var FlatPath = System.IO.Path.Combine(Dir, "vmdk-flat-descriptor-flat.vmdk");
                File.WriteAllBytes(DescPath, Fixture("vmdk-flat-descriptor.vmdk"));
                File.WriteAllBytes(FlatPath, Fixture("vmdk-flat-descriptor-flat.vmdk"));
                using (var Data = ImageData.OpenFile(DescPath))
                {
                    Assert.True(Plugin.DetectImage(Data));
                    var Vmdk = VmdkImage.TryParse(Data);
                    Assert.NotNull(Vmdk);
                    Assert.False(Vmdk.SparseSingleFile);
                    Assert.True(Vmdk.Readable, Vmdk.UnsupportedReason);
                    Assert.Equal(2, Vmdk.ExtentCount);
                    CheckDisk(Vmdk);
                    var Options = Plugin.ReadOptions(Data).ToDictionary(P => P.Key, P => P.Value);
                    Assert.Equal("descriptor", Options["kind"]);
                    Assert.Equal("2", Options["extents"]);
                }
                VerifyPipeline(Plugin, DescPath);
            }
            finally
            {
                if (Directory.Exists(Dir)) Directory.Delete(Dir, true);
            }

            // Monolithic sparse (uncompressed) and streamOptimized (deflate + markers).
            foreach (var Case in new[]
            {
                (Name: "vmdk-sparse-mbr.vmdk", Compressed: false, Version: 1),
                (Name: "vmdk-stream-mbr.vmdk", Compressed: true, Version: 3)
            })
            {
                var Bytes = Fixture(Case.Name);
                using (var Data = new ImageData(Bytes, Case.Name))
                {
                    Assert.True(Plugin.DetectImage(Data));
                    var Vmdk = VmdkImage.TryParse(Data);
                    Assert.NotNull(Vmdk);
                    Assert.True(Vmdk.SparseSingleFile);
                    Assert.True(Vmdk.Readable, Vmdk.UnsupportedReason);
                    Assert.Equal(Case.Compressed, Vmdk.Compressed);
                    Assert.Equal(Case.Version, Vmdk.Version);
                    Assert.Equal(128 * 512, Vmdk.GrainSizeBytes);
                    CheckDisk(Vmdk);
                    var Options = Plugin.ReadOptions(Data).ToDictionary(P => P.Key, P => P.Value);
                    Assert.Equal("sparse", Options["kind"]);
                    Assert.Equal(Case.Compressed ? "deflate" : "none", Options["compression"]);
                }
                var Path = WriteTemp(Bytes, Case.Name);
                try
                {
                    VerifyPipeline(Plugin, Path);
                }
                finally
                {
                    Directory.Delete(System.IO.Path.GetDirectoryName(Path), true);
                }
            }
        }

        [Fact]
        public void Vhdx_Dynamic_Fixed_And_Differencing_Metadata()
        {
            var Plugin = new VhdxImagePlugin();
            foreach (var Case in new[]
            {
                (Name: "vhdx-dynamic-mbr.vhdx", Fixed: false, Label: "dynamic"),
                (Name: "vhdx-fixed-mbr.vhdx", Fixed: true, Label: "fixed")
            })
            {
                var Bytes = Fixture(Case.Name);
                using (var Data = new ImageData(Bytes, Case.Name))
                {
                    Assert.True(Plugin.DetectImage(Data));
                    var Vhdx = VhdxImage.TryParse(Data);
                    Assert.NotNull(Vhdx);
                    Assert.True(Vhdx.Readable, Vhdx.UnsupportedReason);
                    Assert.Equal(Case.Fixed, Vhdx.Fixed);
                    Assert.Equal(1024 * 1024, Vhdx.BlockSize);
                    Assert.Equal(512, Vhdx.LogicalSectorSize);
                    Assert.Equal(512, Vhdx.PhysicalSectorSize);
                    Assert.Equal(4, (int)(Vhdx.BatEntryCount));
                    CheckDisk(Vhdx);
                    var Options = Plugin.ReadOptions(Data).ToDictionary(P => P.Key, P => P.Value);
                    Assert.Equal(Case.Label, Options["type"]);
                    Assert.Equal("1048576", Options["block-size"]);
                    Assert.Equal("512", Options["logical-sector-size"]);
                    Assert.Equal("true", Options["readable"]);
                    Assert.Contains("VHDX", Plugin.ReadDescription(Data));
                }
                var Path = WriteTemp(Bytes, Case.Name);
                try
                {
                    VerifyPipeline(Plugin, Path);
                }
                finally
                {
                    Directory.Delete(System.IO.Path.GetDirectoryName(Path), true);
                }
            }

            var DiffBytes = Fixture("vhdx-differencing-mbr.vhdx");
            using (var Data = new ImageData(DiffBytes, "diff.vhdx"))
            {
                var Vhdx = VhdxImage.TryParse(Data);
                Assert.NotNull(Vhdx);
                Assert.False(Vhdx.Readable);
                Assert.True(Vhdx.HasParent);
                Assert.Equal("vhdx-fixed-mbr.vhdx", Vhdx.ParentName);
                Assert.Contains("differencing", Vhdx.UnsupportedReason, StringComparison.OrdinalIgnoreCase);
                Assert.Empty(Plugin.GetImages(Data));
                var Options = Plugin.ReadOptions(Data).ToDictionary(P => P.Key, P => P.Value);
                Assert.Equal("vhdx-fixed-mbr.vhdx", Options["parent"]);
                Assert.Contains("parent", Plugin.ReadDescription(Data));
            }
        }

        [Fact]
        public void Vhd_Differencing_Overlay_Uses_Parent_And_Bitmaps()
        {
            var Base = Fixture("vhd-dynamic-mbr.vhd");
            var Child = Fixture("vhd-differencing-mbr.vhd");
            var Plugin = new VhdImagePlugin();
            var Dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(),
                "vmdisk-vhd-diff-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Dir);
            try
            {
                var BasePath = System.IO.Path.Combine(Dir, "vhd-diff-base.vhd");
                var ChildPath = System.IO.Path.Combine(Dir, "vhd-diff-child.vhd");
                File.WriteAllBytes(BasePath, Base);
                File.WriteAllBytes(ChildPath, Child);

                using (var Data = ImageData.OpenFile(ChildPath))
                {
                    Assert.True(Plugin.DetectImage(Data));
                    var Vhd = VhdImage.TryParse(Data);
                    Assert.NotNull(Vhd);
                    Assert.True(Vhd.Readable, Vhd.UnsupportedReason);
                    Assert.True(Vhd.BackingResolved);
                    Assert.Equal(4u, Vhd.DiskType);
                    Assert.Equal("vhd-diff-base.vhd", Vhd.ParentName);
                    CheckDisk(Vhd);
                    var Marker = new byte[5];
                    Vhd.ReadBytes(0x100, Marker, 0, 5);
                    Assert.Equal("CHILD", Encoding.ASCII.GetString(Marker));
                    var Options = Plugin.ReadOptions(Data).ToDictionary(P => P.Key, P => P.Value);
                    Assert.Equal("differencing", Options["type"]);
                    Assert.Equal("vhd-diff-base.vhd", Options["parent"]);
                    Assert.Contains("parent", Plugin.ReadDescription(Data));
                }
                VerifyPipeline(Plugin, ChildPath);

                var MissingDir = System.IO.Path.Combine(Dir, "missing");
                Directory.CreateDirectory(MissingDir);
                var MissingPath = System.IO.Path.Combine(MissingDir, "vhd-diff-child.vhd");
                File.WriteAllBytes(MissingPath, Child);
                using (var Data = ImageData.OpenFile(MissingPath))
                {
                    var Vhd = VhdImage.TryParse(Data);
                    Assert.NotNull(Vhd);
                    Assert.False(Vhd.Readable);
                    Assert.Contains("not found", Vhd.UnsupportedReason, StringComparison.OrdinalIgnoreCase);
                    Assert.Empty(Plugin.GetImages(Data));
                }
            }
            finally
            {
                if (Directory.Exists(Dir)) Directory.Delete(Dir, true);
            }
        }

        [Fact]
        public void Vmdk_Parent_Hint_Overlay_Uses_Parent_For_Unallocated_Grains()
        {
            var Base = Fixture("vmdk-sparse-mbr.vmdk");
            var ChildDesc = Fixture("vmdk-parent-child.vmdk");
            var ChildSparse = Fixture("vmdk-parent-child-sparse.vmdk");
            var Plugin = new VmdkImagePlugin();
            var Dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(),
                "vmdisk-vmdk-parent-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Dir);
            try
            {
                var BasePath = System.IO.Path.Combine(Dir, "vmdk-parent-base.vmdk");
                var ChildPath = System.IO.Path.Combine(Dir, "vmdk-parent-child.vmdk");
                var SparsePath = System.IO.Path.Combine(Dir, "vmdk-parent-child-sparse.vmdk");
                File.WriteAllBytes(BasePath, Base);
                File.WriteAllBytes(ChildPath, ChildDesc);
                File.WriteAllBytes(SparsePath, ChildSparse);

                using (var Data = ImageData.OpenFile(ChildPath))
                {
                    Assert.True(Plugin.DetectImage(Data));
                    var Vmdk = VmdkImage.TryParse(Data);
                    Assert.NotNull(Vmdk);
                    Assert.True(Vmdk.Readable, Vmdk.UnsupportedReason);
                    Assert.True(Vmdk.BackingResolved);
                    Assert.Equal("vmdk-parent-base.vmdk", Vmdk.ParentHint);
                    CheckDisk(Vmdk);
                    var Marker = new byte[5];
                    Vmdk.ReadBytes(0x100, Marker, 0, 5);
                    Assert.Equal("CHILD", Encoding.ASCII.GetString(Marker));
                    var Options = Plugin.ReadOptions(Data).ToDictionary(P => P.Key, P => P.Value);
                    Assert.Equal("vmdk-parent-base.vmdk", Options["parent-file"]);
                    Assert.Contains("parent", Plugin.ReadDescription(Data));
                }
                VerifyPipeline(Plugin, ChildPath);

                var MissingDir = System.IO.Path.Combine(Dir, "missing");
                Directory.CreateDirectory(MissingDir);
                var MissingPath = System.IO.Path.Combine(MissingDir, "vmdk-parent-child.vmdk");
                File.WriteAllBytes(MissingPath, ChildDesc);
                File.WriteAllBytes(System.IO.Path.Combine(MissingDir, "vmdk-parent-child-sparse.vmdk"), ChildSparse);
                using (var Data = ImageData.OpenFile(MissingPath))
                {
                    var Vmdk = VmdkImage.TryParse(Data);
                    Assert.NotNull(Vmdk);
                    Assert.False(Vmdk.Readable);
                    Assert.Contains("parent VMDK", Vmdk.UnsupportedReason, StringComparison.OrdinalIgnoreCase);
                    Assert.Empty(Plugin.GetImages(Data));
                }
            }
            finally
            {
                if (Directory.Exists(Dir)) Directory.Delete(Dir, true);
            }
        }

        [Fact]
        public void VmDisk_Unsupported_Chains_Are_Metadata_Only()
        {
            var VhdBytes = Fixture("vhd-dynamic-mbr.vhd");
            // Change both footer copies from dynamic (3) to differencing (4) and fix checksums.
            foreach (var Offset in new[] { 0, VhdBytes.Length - 512 })
                BinaryPrimitives.WriteUInt32BigEndian(VhdBytes.AsSpan(Offset + 60, 4), 4);
            var Footer = new byte[512];
            Buffer.BlockCopy(VhdBytes, 0, Footer, 0, 512);
            var Check = VhdChecksum(Footer, 64);
            BinaryPrimitives.WriteUInt32BigEndian(VhdBytes.AsSpan(64, 4), Check);
            Buffer.BlockCopy(VhdBytes, 0, Footer, 0, 512);
            BinaryPrimitives.WriteUInt32BigEndian(VhdBytes.AsSpan(VhdBytes.Length - 512 + 64, 4), Check);
            using (var Data = new ImageData(VhdBytes, "diff.vhd"))
            {
                var Vhd = VhdImage.TryParse(Data);
                Assert.NotNull(Vhd);
                Assert.False(Vhd.Readable);
                Assert.Contains("differencing", Vhd.UnsupportedReason, StringComparison.OrdinalIgnoreCase);
                Assert.Empty(new VhdImagePlugin().GetImages(Data));
            }

            var VdiBytes = Fixture("vdi-dynamic-mbr.vdi");
            VdiBytes[0x1A8] = 0x42; // uuid_link non-zero -> snapshot chain
            using (var Data = new ImageData(VdiBytes, "snap.vdi"))
            {
                var Vdi = VdiImage.TryParse(Data);
                Assert.NotNull(Vdi);
                Assert.False(Vdi.Readable);
                Assert.Contains("snapshot", Vdi.UnsupportedReason, StringComparison.OrdinalIgnoreCase);
                Assert.Empty(new VdiImagePlugin().GetImages(Data));
            }
        }

        private static uint VhdChecksum(byte[] Data, int ChecksumOffset)
        {
            uint Sum = 0;
            for (int I = 0; I < Data.Length; I++)
                Sum += (I >= ChecksumOffset && I < ChecksumOffset + 4) ? 0u : Data[I];
            return ~Sum;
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
