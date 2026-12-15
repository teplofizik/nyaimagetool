using NyaFs.ImageFormat;
using NyaFs.Processor;
using NyaFs.Processor.Scripting;
using NyaFsAvb;
using System;
using System.IO;
using System.Linq;
using System.Text;
using Xunit;

namespace NyaFsTests
{
    public class AvbTests
    {
        private static string Sample(string Name)
        {
            foreach (var Root in new[]
            {
                Environment.GetEnvironmentVariable("NYAIMAGETOOL_TEST_ROOT"),
                Environment.GetEnvironmentVariable("NYAIMAGETOOL_IMAGES"),
                @"F:\NYAFS\Images"
            })
            {
                if (String.IsNullOrEmpty(Root))
                    continue;

                var Corpus = System.IO.Path.Combine(Root, "private", "vendor-raw", Name);
                if (System.IO.File.Exists(Corpus))
                    return Corpus;
            }

            return null;
        }

        [Fact]
        public void Parses_Real_Vbmeta_If_Available()
        {
            var Path = Sample("vbmeta-small.img");
            if (Path == null)
                return;

            var Data = File.ReadAllBytes(Path);
            var Image = AvbImage.TryParse(Data);
            Assert.NotNull(Image);
            Assert.Equal(1u, Image.RequiredVersionMajor);
            Assert.Equal(0u, Image.RequiredVersionMinor);
            Assert.Equal(576ul, Image.AuthenticationSize);
            Assert.Equal(6784ul, Image.AuxiliarySize);
            Assert.Equal(2u, Image.AlgorithmType);
            Assert.Equal("SHA256_RSA4096", Image.AlgorithmName);
            Assert.Equal(0ul, Image.RollbackIndex);
            Assert.Equal(0u, Image.Flags);
            Assert.Equal("avbtool 1.1.0", Image.ReleaseString);
            Assert.Equal(32, Image.Hash.Length);
            Assert.Equal(512, Image.Signature.Length);
            Assert.Equal(1032, Image.PublicKey.Length);

            Assert.Equal(17, Image.Descriptors.Length);
            Assert.Equal(3, Image.GetDescriptors<AvbImage.ChainPartitionDescriptor>().Length);
            Assert.Equal(6, Image.GetDescriptors<AvbImage.PropertyDescriptor>().Length);
            Assert.Equal(4, Image.GetDescriptors<AvbImage.HashDescriptor>().Length);
            Assert.Equal(4, Image.GetDescriptors<AvbImage.HashtreeDescriptor>().Length);

            var Chains = Image.GetDescriptors<AvbImage.ChainPartitionDescriptor>();
            Assert.Equal(new[] { "recovery", "prism", "optics" }, Chains.Select(C => C.PartitionName).ToArray());
            Assert.Equal(new uint[] { 5, 9, 10 }, Chains.Select(C => C.RollbackIndexLocation).ToArray());
            Assert.All(Chains, C => Assert.Equal(1032, C.PublicKey.Length));

            var Properties = Image.GetDescriptors<AvbImage.PropertyDescriptor>()
                .ToDictionary(P => P.Key, P => AvbImage.Sanitize(P.Value));
            Assert.Equal("11", Properties["com.android.build.boot.os_version"]);
            Assert.Equal("2022-05-01", Properties["com.android.build.system.security_patch"]);

            var Boot = Image.GetDescriptors<AvbImage.HashDescriptor>()
                .Single(H => H.PartitionName == "boot");
            Assert.Equal(16546320ul, Boot.ImageSize);
            Assert.Equal("sha256", Boot.HashAlgorithm);
            Assert.Equal("54418b353ab2b1ea36d988741956612d77c1ac1affcca019afce0b8ed4a844e7",
                Convert.ToHexString(Boot.Digest).ToLowerInvariant());

            var System = Image.GetDescriptors<AvbImage.HashtreeDescriptor>()
                .Single(H => H.PartitionName == "system");
            Assert.Equal(3595866112ul, System.ImageSize);
            Assert.Equal(28319744ul, System.TreeSize);
            Assert.Equal(4096u, System.DataBlockSize);
            Assert.Equal(4096u, System.HashBlockSize);
            Assert.Equal(2u, System.FecNumRoots);

            var Proc = new ImageProcessor(new ScriptParser(new ScriptBaseAll()), new string[0]);
            Proc.Plugins.Load(new NyaFsAvbPlugin());
            var Root = new ImageInspector(Proc.Plugins).Inspect("vbmeta.img", Data, "vbmeta.img");
            Assert.Equal("avb", Root.Format);
            Assert.Empty(Root.Children);

            var Options = new NyaFsAvbPlugin().ReadOptions(new ImageData(Data))
                .ToDictionary(O => O.Key, O => O.Value);
            Assert.Equal("SHA256_RSA4096", Options["algorithm"]);
            Assert.Equal("avbtool 1.1.0", Options["release"]);
            Assert.Equal("11", Options["property/com.android.build.boot.os_version"]);
            Assert.Contains("16546320 bytes", Options["hash/boot"]);
            Assert.Contains("public key 1032 bytes", Options["chain/recovery"]);
        }

        [Fact]
        public void Parses_Synthetic_Vbmeta()
        {
            var Data = BuildSynthetic();
            var Image = AvbImage.TryParse(Data);
            Assert.NotNull(Image);
            Assert.Equal(1u, Image.RequiredVersionMajor);
            Assert.Equal(0u, Image.RequiredVersionMinor);
            Assert.Equal(0u, Image.AlgorithmType);
            Assert.Equal("NONE", Image.AlgorithmName);
            Assert.Equal(7ul, Image.RollbackIndex);
            Assert.Equal(3u, Image.RollbackIndexLocation);
            Assert.Equal("NyaImageTool test", Image.ReleaseString);
            Assert.Equal(5, Image.Descriptors.Length);

            var Property = Image.GetDescriptors<AvbImage.PropertyDescriptor>().Single();
            Assert.Equal("test.key", Property.Key);
            Assert.Equal("value", AvbImage.Sanitize(Property.Value));

            var Hash = Image.GetDescriptors<AvbImage.HashDescriptor>().Single();
            Assert.Equal("boot", Hash.PartitionName);
            Assert.Equal(0x1000ul, Hash.ImageSize);
            Assert.Equal(32, Hash.Digest.Length);

            var Chain = Image.GetDescriptors<AvbImage.ChainPartitionDescriptor>().Single();
            Assert.Equal("recovery", Chain.PartitionName);
            Assert.Equal(4u, Chain.RollbackIndexLocation);
            Assert.Equal(new byte[] { 1, 2, 3, 4 }, Chain.PublicKey);

            var Cmdline = Image.GetDescriptors<AvbImage.KernelCmdlineDescriptor>().Single();
            Assert.Equal("androidboot.test=1", Cmdline.CommandLine);

            Assert.Single(Image.GetDescriptors<AvbImage.UnknownDescriptor>());

            var Proc = new ImageProcessor(new ScriptParser(new ScriptBaseAll()), new string[0]);
            Proc.Plugins.Load(new NyaFsAvbPlugin());
            var Root = new ImageInspector(Proc.Plugins).Inspect("vbmeta.bin", Data, "vbmeta.bin");
            Assert.Equal("avb", Root.Format);
        }

        [Fact]
        public void Rejects_Random_And_Truncated()
        {
            var Random = new byte[0x1000];
            new System.Random(67).NextBytes(Random);
            Assert.False(AvbImage.Detect(Random));
            Assert.False(AvbImage.Detect(Array.Empty<byte>()));

            var Data = BuildSynthetic();
            Assert.False(AvbImage.Detect(Data.Take(200).ToArray()));

            var Broken = (byte[])Data.Clone();
            Broken[0] = (byte)'X';
            Assert.False(AvbImage.Detect(Broken));
        }

        private static byte[] BuildSynthetic()
        {
            var Descriptors = Concat(
                Property("test.key", Encoding.ASCII.GetBytes("value")),
                Hash("boot", 0x1000, Enumerable.Range(0, 32).Select(I => (byte)I).ToArray()),
                Chain("recovery", 4, new byte[] { 1, 2, 3, 4 }),
                Cmdline(1, "androidboot.test=1"),
                Descriptor(99, new byte[8]));

            const int AuxSize = 512;
            Assert.True(Descriptors.Length <= AuxSize);

            var Data = new byte[256 + 64 + AuxSize];
            Encoding.ASCII.GetBytes("AVB0").CopyTo(Data, 0);
            WriteU32(Data, 4, 1);
            WriteU32(Data, 8, 0);
            WriteU64(Data, 12, 64);
            WriteU64(Data, 20, AuxSize);
            WriteU32(Data, 28, 0);
            WriteU64(Data, 32, 0);
            WriteU64(Data, 40, 0);
            WriteU64(Data, 48, 0);
            WriteU64(Data, 56, 0);
            WriteU64(Data, 64, (ulong)Descriptors.Length);
            WriteU64(Data, 72, 0);
            WriteU64(Data, 80, 0);
            WriteU64(Data, 88, 0);
            WriteU64(Data, 96, 0);
            WriteU64(Data, 104, (ulong)Descriptors.Length);
            WriteU64(Data, 112, 7);
            WriteU32(Data, 120, 0);
            WriteU32(Data, 124, 3);
            Encoding.ASCII.GetBytes("NyaImageTool test").CopyTo(Data, 128);

            Descriptors.CopyTo(Data, 256 + 64);
            return Data;
        }

        private static byte[] Property(string Key, byte[] Value)
        {
            var KeyBytes = Encoding.UTF8.GetBytes(Key);
            var Body = new byte[16 + KeyBytes.Length + 1 + Value.Length + 1];
            WriteU64(Body, 0, (ulong)KeyBytes.Length);
            WriteU64(Body, 8, (ulong)Value.Length);
            KeyBytes.CopyTo(Body, 16);
            Value.CopyTo(Body, 16 + KeyBytes.Length + 1);
            return Descriptor(0, Pad8(Body));
        }

        private static byte[] Hash(string Name, ulong ImageSize, byte[] Digest)
        {
            var NameBytes = Encoding.UTF8.GetBytes(Name);
            var Body = new byte[116 + NameBytes.Length + Digest.Length];
            WriteU64(Body, 0, ImageSize);
            Encoding.ASCII.GetBytes("sha256").CopyTo(Body, 8);
            WriteU32(Body, 40, (uint)NameBytes.Length);
            WriteU32(Body, 44, 0);
            WriteU32(Body, 48, (uint)Digest.Length);
            WriteU32(Body, 52, 0);
            NameBytes.CopyTo(Body, 116);
            Digest.CopyTo(Body, 116 + NameBytes.Length);
            return Descriptor(2, Body);
        }

        private static byte[] Chain(string Name, uint Location, byte[] PublicKey)
        {
            var NameBytes = Encoding.UTF8.GetBytes(Name);
            var Body = new byte[76 + NameBytes.Length + PublicKey.Length];
            WriteU32(Body, 0, Location);
            WriteU32(Body, 4, (uint)NameBytes.Length);
            WriteU32(Body, 8, (uint)PublicKey.Length);
            NameBytes.CopyTo(Body, 76);
            PublicKey.CopyTo(Body, 76 + NameBytes.Length);
            return Descriptor(4, Body);
        }

        private static byte[] Cmdline(uint Flags, string CommandLine)
        {
            var Text = Encoding.UTF8.GetBytes(CommandLine);
            var Body = new byte[8 + Text.Length];
            WriteU32(Body, 0, Flags);
            WriteU32(Body, 4, (uint)Text.Length);
            Text.CopyTo(Body, 8);
            return Descriptor(3, Pad8(Body));
        }

        private static byte[] Descriptor(ulong Tag, byte[] Body)
        {
            var Result = new byte[16 + Body.Length];
            WriteU64(Result, 0, Tag);
            WriteU64(Result, 8, (ulong)Body.Length);
            Body.CopyTo(Result, 16);
            return Result;
        }

        private static byte[] Pad8(byte[] Data)
        {
            var Length = (Data.Length + 7) / 8 * 8;
            if (Length == Data.Length)
                return Data;

            var Result = new byte[Length];
            Data.CopyTo(Result, 0);
            return Result;
        }

        private static byte[] Concat(params byte[][] Parts)
        {
            var Length = Parts.Sum(P => P.Length);
            var Result = new byte[Length];
            var Offset = 0;
            foreach (var Part in Parts)
            {
                Part.CopyTo(Result, Offset);
                Offset += Part.Length;
            }
            return Result;
        }

        private static void WriteU64(byte[] Data, int Offset, ulong Value)
        {
            for (var I = 0; I < 8; I++)
                Data[Offset + I] = (byte)(Value >> (56 - I * 8));
        }

        private static void WriteU32(byte[] Data, int Offset, uint Value)
        {
            for (var I = 0; I < 4; I++)
                Data[Offset + I] = (byte)(Value >> (24 - I * 8));
        }
    }
}
