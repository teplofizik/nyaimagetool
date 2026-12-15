using System;
using System.IO;
using System.Linq;
using NyaFs.ImageFormat;
using NyaFs.Processor;
using NyaFs.Processor.Scripting;
using NyaFsNand;
using NyaFsNand.Types;
using Xunit;

namespace NyaFsTests
{
    public class NandTests
    {
        private const int Page = 2048;
        private const int Oob = 64;
        private const int BlockSize = 0x20000;

        private static byte[] Fixture(string Name)
        {
            using var Stream = File.OpenRead(Path.Combine(AppContext.BaseDirectory, "Fixtures", Name + ".gz"));
            using var Gzip = new System.IO.Compression.GZipStream(Stream, System.IO.Compression.CompressionMode.Decompress);
            using var Output = new MemoryStream();
            Gzip.CopyTo(Output);
            return Output.ToArray();
        }

        /// <summary>Wrap a logical image into a raw NAND dump with an all-FF spare area.</summary>
        private static byte[] Wrap(byte[] Logical, int PageSize, int OobSize)
        {
            Assert.Equal(0, Logical.Length % PageSize);

            var Pages = Logical.Length / PageSize;
            var Result = new byte[Pages * (PageSize + OobSize)];

            for (int I = 0; I < Pages; I++)
            {
                Array.Copy(Logical, I * PageSize, Result, I * (PageSize + OobSize), PageSize);

                for (int K = 0; K < OobSize; K++)
                    Result[I * (PageSize + OobSize) + PageSize + K] = 0xFF;
            }

            return Result;
        }

        [Fact]
        public void Nand_Detects_Geometry_And_Strips_Oob()
        {
            var Ubi = Fixture("ubifs_sample.ubi");
            Assert.Equal(0, Ubi.Length % BlockSize);

            var Raw = Wrap(Ubi, Page, Oob);
            var Plugin = new NyaFsNandCompositeImagePlugin();
            var Image = new ImageData(Raw, "dump.bin");

            Assert.True(Plugin.DetectImage(Image));

            var Options = Plugin.ReadOptions(Image).ToDictionary(X => X.Key, X => X.Value);
            Assert.Equal(Page.ToString(), Options["page"]);
            Assert.Equal(Oob.ToString(), Options["oob"]);
            Assert.Equal(BlockSize.ToString(), Options["block"]);

            var Images = Plugin.GetImages(Image);
            Assert.Single(Images);

            var Region = Images[0];
            Assert.StartsWith("ubi@", Region.Name);
            Assert.Equal(Ubi.Length, Region.Size);
            Assert.Equal(Ubi, Region.Content);
        }

        [Fact]
        public void Nand_Is_Not_Detected_For_A_Plain_Ubi_Image()
        {
            var Ubi = Fixture("ubifs_sample.ubi");
            var Plugin = new NyaFsNandCompositeImagePlugin();

            Assert.False(Plugin.DetectImage(new ImageData(Ubi, "sample.ubi")));
        }

        [Fact]
        public void Nand_Explicit_Load_Accepts_A_Data_Only_Dump()
        {
            var Ubi = Fixture("ubifs_sample.ubi");
            var Nand = NandImage.TryParse(Ubi, 0, Ubi.Length, "sample.ubin", true);

            Assert.NotNull(Nand);
            Assert.Equal(Page, Nand.Geometry.PageSize);
            Assert.Equal(0, Nand.Geometry.OobSize);
            Assert.Equal(BlockSize, Nand.Geometry.BlockSize);
            Assert.Single(Nand.Regions);
        }

        [Fact]
        public void Nand_Inspector_Reads_The_Filesystem_Inside()
        {
            var Ubi = Fixture("ubifs_sample.ubi");
            var Raw = Wrap(Ubi, Page, Oob);

            var Parser = new ScriptParser(new ScriptBaseAll());
            var Proc = new ImageProcessor(Parser, new string[0]);
            Proc.Plugins.Load(new NyaFsNandCompositeImagePlugin());

            var Root = new ImageInspector(Proc.Plugins).Inspect("dump.bin", Raw, "dump.bin");

            Assert.Equal("nand", Root.Format);
            Assert.Single(Root.Children);
            Assert.Equal(ImageKind.Filesystem, Root.Children[0].Kind);
            Assert.Equal("ubifs", Root.Children[0].Format);
        }

        [Fact]
        public void Nand_Detects_Logical_Mtd_Image_Without_Oob()
        {
            var Ubi = Fixture("ubifs_sample.ubi");

            var Raw = new byte[Ubi.Length + 3 * BlockSize];
            for (var I = 0; I < 3 * BlockSize; I++)
                Raw[I] = 0xA5;
            Array.Copy(Ubi, 0, Raw, 3 * BlockSize, Ubi.Length);

            var Plugin = new NyaFsNandCompositeImagePlugin();
            var Image = new ImageData(Raw, "flash.bin");
            Assert.True(Plugin.DetectImage(Image));

            var Nand = NandImage.TryParse(Raw, 0, Raw.Length, "flash.bin");
            Assert.NotNull(Nand);
            Assert.True(Nand.Logical);
            Assert.Equal(BlockSize, Nand.Geometry.BlockSize);
            Assert.Equal(2, Nand.Regions.Length);

            var Region = Nand.Regions.Single(R => R.Kind == "ubi");
            Assert.Equal(3 * BlockSize, Region.Offset);
            Assert.Equal(Ubi, Nand.ReadLogical(Region.Offset, Region.Size));

            Assert.Equal(-1, Nand.BadBlocks);
        }

        [Fact]
        public void Nand_Ubi_Info_Reports_Volumes()
        {
            var Ubi = Fixture("ubifs_sample.ubi");
            var Raw = Wrap(Ubi, Page, Oob);

            var Nand = NandImage.TryParse(Raw, 0, Raw.Length, "dump.bin");
            Assert.NotNull(Nand);
            Assert.Equal(0, Nand.BadBlocks);

            var Device = Assert.Single(Nand.ReadUbiDevices());
            Assert.Equal(21, Device.Pebs);
            Assert.Equal(2, Device.LayoutPebs);
            Assert.Equal(0, Device.BadEcPebs);
            Assert.Equal(0, Device.ErasedPebs);

            var Volume = Assert.Single(Device.Volumes, V => V.Name == "rootfs");
            Assert.Equal(19u, Volume.ReservedPebs);
            Assert.Equal(19, Volume.MappedLebs);
            Assert.Equal("dynamic", Volume.TypeName);

            Assert.Equal(19, Volume.Lebs.Count);
            Assert.Equal(0u, Volume.Lebs[0].LNum);
            Assert.Equal(Volume.Lebs.OrderBy(L => L.LNum).Select(L => L.LNum), Volume.Lebs.Select(L => L.LNum));
            Assert.Same(Volume, Device.FindVolume("rootfs"));
            Assert.Same(Volume, Device.FindVolume("0"));
        }

        [Fact]
        public void Nand_Blocks_Table_Reports_State()
        {
            var Ubi = Fixture("ubifs_sample.ubi");
            var Raw = Wrap(Ubi, Page, Oob);

            var Nand = NandImage.TryParse(Raw, 0, Raw.Length, "dump.bin");
            Assert.NotNull(Nand);

            var Blocks = Nand.ReadBlocks();
            Assert.Equal(21, Blocks.Count);
            Assert.All(Blocks, B => Assert.True(B.Ubi));
            Assert.Equal(2, Blocks.Count(B => B.Layout));
            Assert.Equal(19, Blocks.Count(B => B.HasVid && !B.Layout));

            Assert.Equal(0x21000L, Blocks[1].RawOffset);
            Assert.Equal(0x20000L, Blocks[1].LogicalOffset);
        }

        [Fact]
        public void Nand_Blocks_Table_Marks_Data_Blocks()
        {
            var Ubi = Fixture("ubifs_sample.ubi");

            var Raw = new byte[Ubi.Length + 2 * BlockSize];
            for (var I = 0; I < 2 * BlockSize; I++)
                Raw[I] = 0xA5;
            Array.Copy(Ubi, 0, Raw, 2 * BlockSize, Ubi.Length);

            var Nand = NandImage.TryParse(Raw, 0, Raw.Length, "flash.nand");
            Assert.NotNull(Nand);

            var Blocks = Nand.ReadBlocks();
            Assert.Equal(23, Blocks.Count);
            Assert.All(Blocks.Take(2), B => Assert.True(B.Used && !B.Ubi && B.Container == null));
            Assert.All(Blocks.Skip(2), B => Assert.True(B.Ubi));
        }

        [Fact]
        public void Nand_Writer_Emits_Linear_Image()
        {
            var Ubi = Fixture("ubifs_sample.ubi");
            var Raw = Wrap(Ubi, Page, Oob);

            var Dump = Path.Combine(Path.GetTempPath(), "nand-" + Guid.NewGuid().ToString("N") + ".bin");
            var Out = Path.Combine(Path.GetTempPath(), "nand-" + Guid.NewGuid().ToString("N") + ".img");

            try
            {
                File.WriteAllBytes(Dump, Raw);

                var Parser = new ScriptParser(new ScriptBaseAll());
                var Proc = new ImageProcessor(Parser, new string[0]);
                Proc.Plugins.Load(new NyaFsNandCompositeImagePlugin());
                Proc.Process(Parser.ParseScript("t", new[] {
                    "load \"" + Dump + "\"",
                    "store \"" + Out + "\" all nand"
                }));

                Assert.True(File.Exists(Out));
                var Linear = File.ReadAllBytes(Out);

                Assert.Equal(Ubi.Length, Linear.Length);
                Assert.Equal(Ubi, Linear);
            }
            finally
            {
                if (File.Exists(Dump)) File.Delete(Dump);
                if (File.Exists(Out)) File.Delete(Out);
            }
        }

        [Fact]
        public void Nand_Dropped_Region_Is_Erased()
        {
            var Ubi = Fixture("ubifs_sample.ubi");
            var Raw = Wrap(Ubi, Page, Oob);
            var Nand = NandImage.TryParse(Raw, 0, Raw.Length, "dump.bin");
            Assert.NotNull(Nand);

            Assert.True(new NyaFsNandCompositeImagePlugin().CanDropChildren(new ImageData(Raw, "dump.bin")));

            var Region = Nand.Regions[0];
            var Root = new ImageBuildNode { Name = "dump.bin", Format = "nand", Raw = Raw, Dirty = true };
            Root.Children.Add(new ImageBuildNode
            {
                Name = Region.Name,
                Path = Region.Name,
                Container = "nand",
                Kind = ImageKind.Unknown,
                Offset = Region.Offset,
                Size = Region.Size,
                Removed = true
            });

            var Blob = new BaseImageBlob { BuildPlan = new ImageBuildPlan(Root) };
            var Written = NandImageWriter.Build(Blob, out var Error);

            Assert.Null(Error);
            Assert.NotNull(Written);
            for (var I = 0; I < Region.Size; I++)
                Assert.Equal(0xFF, Written[Region.Offset + I]);
        }

        private static void PutLe32(byte[] Data, int Offset, uint Value)
        {
            Data[Offset] = (byte)Value;
            Data[Offset + 1] = (byte)(Value >> 8);
            Data[Offset + 2] = (byte)(Value >> 16);
            Data[Offset + 3] = (byte)(Value >> 24);
        }

        private static byte[] WrapWithHamming(byte[] Logical, int PageSize, int OobSize)
        {
            var Raw = Wrap(Logical, PageSize, OobSize);
            var Stride = PageSize + OobSize;

            for (int P = 0; P < Raw.Length / Stride; P++)
            {
                var Off = P * Stride;
                for (int S = 0; S < PageSize / NandOob.LinuxMtdHammingSectorSize; S++)
                {
                    var Ecc = NandOob.LinuxMtdHammingEcc256(Raw, Off + S * NandOob.LinuxMtdHammingSectorSize);
                    Array.Copy(Ecc, 0, Raw, Off + PageSize + NandOob.LinuxMtdOobEccOffset + S * 3, 3);
                }
            }

            return Raw;
        }

        [Fact]
        public void Nand_Oob_Classifies_Linux_Mtd_Hamming()
        {
            var Raw = new byte[Page + Oob];
            var State = 0x12345678u;
            for (int I = 0; I < Page; I++)
            {
                State = State * 1664525u + 1013904223u;
                Raw[I] = (byte)(State >> 24);
            }

            for (int I = 0; I < NandOob.LinuxMtdOobEccOffset; I++)
                Raw[Page + I] = 0xFF;

            for (int S = 0; S < 8; S++)
            {
                var Ecc = NandOob.LinuxMtdHammingEcc256(Raw, S * 256);
                Array.Copy(Ecc, 0, Raw, Page + NandOob.LinuxMtdOobEccOffset + S * 3, 3);
            }

            Assert.Equal(OobPageCategory.EccOnly, NandOob.Classify(Raw, Page, Oob));
            Assert.True(NandOob.LinuxMtdHammingMatches(Raw, 0, Page, Page, Oob));

            Raw[Page + NandOob.LinuxMtdOobEccOffset] ^= 0xFF;
            Assert.False(NandOob.LinuxMtdHammingMatches(Raw, 0, Page, Page, Oob));
        }

        [Fact]
        public void Nand_Oob_Classifies_Yaffs2_Packed_Tags()
        {
            var Raw = new byte[Page + Oob];
            for (int I = 0; I < Page; I++)
                Raw[I] = (byte)(I * 13 + 5);

            Raw[Page] = 0xFF;
            Raw[Page + 1] = 0x55;
            PutLe32(Raw, Page + 2, 1);         // seq
            PutLe32(Raw, Page + 6, 2);         // object id
            PutLe32(Raw, Page + 10, 3);        // chunk
            PutLe32(Raw, Page + 14, 0x800);    // n_bytes

            for (int I = Page + 18; I < Page + Oob; I++)
                Raw[I] = 0xFF;

            Assert.Equal(OobPageCategory.Tagged, NandOob.Classify(Raw, Page, Oob));
            Assert.True(NandOob.Yaffs2PackedTagsOk(Raw, Page, Oob, Page));
        }

        [Fact]
        public void Nand_Oob_Classifies_Small_Page()
        {
            var Raw = new byte[512 + 16];
            for (int I = 0; I < 16; I++)
                Raw[512 + I] = 0x00;
            Raw[512 + NandOob.SmallPageBbmOffset] = 0xFF;

            Assert.True(NandOob.SmallPageLooksLikeOob(Raw, 512, 16));
        }

        [Fact]
        public void Nand_Detects_Geometry_With_Hamming_Ecc()
        {
            var Ubi = Fixture("ubifs_sample.ubi");
            Assert.Equal(0, Ubi.Length % BlockSize);

            var Raw = WrapWithHamming(Ubi, Page, Oob);
            var Image = NandImage.TryParse(Raw, 0, Raw.Length, "dump.nand", true);

            Assert.NotNull(Image);
            Assert.Equal(Page, Image.Geometry.PageSize);
            Assert.Equal(Oob, Image.Geometry.OobSize);
            Assert.Equal("ecc-only", Image.Geometry.OobClass);
            Assert.True(Image.Geometry.EccChecked > 0);
            Assert.Equal(Image.Geometry.EccChecked, Image.Geometry.EccValid);
        }

        [Fact]
        public void Nand_Detects_Geometry_From_Yaffs2_Tags()
        {
            const int Pages = 64;
            var Raw = new byte[Pages * (Page + Oob)];
            var State = 0x2468ACE0u;

            for (int P = 0; P < Pages; P++)
            {
                var Off = P * (Page + Oob);
                for (int I = 0; I < Page; I++)
                {
                    State = State * 1664525u + 1013904223u;
                    Raw[Off + I] = (byte)(State >> 24);
                }

                Raw[Off + Page] = 0xFF;
                Raw[Off + Page + 1] = 0x55;
                PutLe32(Raw, Off + Page + 2, (uint)P + 1);
                PutLe32(Raw, Off + Page + 6, 0x100);
                PutLe32(Raw, Off + Page + 10, (uint)P);
                PutLe32(Raw, Off + Page + 14, Page);

                for (int I = Page + 18; I < Page + Oob; I++)
                    Raw[Off + I] = 0xFF;
            }

            var Image = NandImage.TryParse(Raw, 0, Raw.Length, "yaffs.nand", true);

            Assert.NotNull(Image);
            Assert.Equal(Page, Image.Geometry.PageSize);
            Assert.Equal(Oob, Image.Geometry.OobSize);
            Assert.Equal("yaffs2", Image.Geometry.OobClass);
        }

        [Fact]
        public void Nand_Writer_Rejects_Oversized_Region()
        {
            var Ubi = Fixture("ubifs_sample.ubi");
            var Raw = Wrap(Ubi, Page, Oob);

            var Nand = NandImage.TryParse(Raw, 0, Raw.Length, "dump.bin");
            Assert.NotNull(Nand);

            var Root = new ImageBuildNode { Name = "dump.bin", Raw = Raw };
            Root.Children.Add(new ImageBuildNode
            {
                Name = Nand.Regions[0].Name,
                Raw = new byte[Nand.Regions[0].Size + 1]
            });

            var Blob = new BaseImageBlob { BuildPlan = new ImageBuildPlan(Root) };
            var Written = NandImageWriter.Build(Blob, out var Error);

            Assert.Null(Written);
            Assert.Contains("too large", Error);
        }
    }
}
