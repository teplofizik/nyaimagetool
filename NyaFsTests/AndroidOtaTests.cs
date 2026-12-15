using NyaFs.ImageFormat;
using NyaFs.Processor;
using NyaFs.Processor.Scripting;
using NyaFsAndroid;
using System;
using System.IO;
using System.Linq;
using System.Text;
using Xunit;

namespace NyaFsTests
{
    public class AndroidOtaTests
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
        public void Parses_Real_Full_Payload_If_Available()
        {
            var Path = Sample("ota-full-payload.bin");
            if (Path == null)
                return;

            var Data = File.ReadAllBytes(Path);
            var Ota = AndroidOtaImage.TryParse(Data);
            Assert.NotNull(Ota);
            Assert.Equal(2ul, Ota.Version);
            Assert.Equal(257ul, Ota.ManifestSize);
            Assert.Equal(0u, Ota.MetadataSignatureSize);
            Assert.Equal(4096u, Ota.BlockSize);
            Assert.Equal(0u, Ota.MinorVersion);
            Assert.Equal(281, Ota.DataStart);
            Assert.Equal(2, Ota.Partitions.Length);

            var Kernel = Ota.Partitions.Single(P => P.Name == "kernel");
            Assert.Equal(4194304ul, Kernel.Size);
            Assert.Equal(2, Kernel.Operations.Length);
            Assert.All(Kernel.Operations, O => Assert.Equal(AndroidOtaImage.OperationType.ReplaceBz, O.Type));
            Assert.True(Kernel.SelfContained);
            Assert.True(Kernel.Extractable);
            var KernelContent = Ota.Extract(Kernel, out var KernelError);
            Assert.Null(KernelError);
            Assert.NotNull(KernelContent);
            Assert.Equal(4194304, KernelContent.Length);
            Assert.Equal(new byte[] { 0x53, 0xEF }, KernelContent.Skip(0x438).Take(2).ToArray());

            var Root = Ota.Partitions.Single(P => P.Name == "root");
            Assert.Equal(12288ul, Root.Size);
            Assert.Single(Root.Operations);
            Assert.Equal(AndroidOtaImage.OperationType.ReplaceXz, Root.Operations[0].Type);
            var RootContent = Ota.Extract(Root, out var RootError);
            Assert.Null(RootError);
            Assert.NotNull(RootContent);
            Assert.Equal("hsqs", Encoding.ASCII.GetString(RootContent, 0, 4));

            var Proc = new ImageProcessor(new ScriptParser(new ScriptBaseAll()), new string[0]);
            Proc.Plugins.Load(new NyaFsOtaPlugin());
            var Inspected = new ImageInspector(Proc.Plugins).Inspect("payload.bin", Data, "payload.bin");
            Assert.Equal("android-ota", Inspected.Format);
            Assert.Equal(new[] { "kernel", "root" }, Inspected.Children.Select(C => C.Name).ToArray());

            var Plugin = new NyaFsOtaPlugin();
            var Options = Plugin.ReadOptions(new ImageData(Data)).ToDictionary(O => O.Key, O => O.Value);
            Assert.Equal("2", Options["version"]);
            Assert.Equal("2", Options["extractable-partitions"]);
            Assert.Contains("REPLACE_XZ", Options["partition/root"]);

            var Script = new ScriptParser(new ScriptBaseAll()).ParseScript("ota", new[] { "load \"" + Path + "\"" });
            Proc.Process(Script);
            var Fs = Proc.GetFs();
            Assert.True(Fs.Loaded);
            Assert.NotNull(Fs.GetElement("regular-small"));
        }

        [Fact]
        public void Parses_Real_Delta_Payload_If_Available()
        {
            var Path = Sample("ota-delta-payload.bin");
            if (Path == null)
                return;

            var Ota = AndroidOtaImage.TryParse(File.ReadAllBytes(Path));
            Assert.NotNull(Ota);
            Assert.Equal(2ul, Ota.Version);
            Assert.Equal(6u, Ota.MinorVersion);
            Assert.Equal(2, Ota.Partitions.Length);

            var Kernel = Ota.Partitions.Single(P => P.Name == "kernel");
            Assert.False(Kernel.SelfContained);
            Assert.False(Kernel.Extractable);
            Assert.Contains(Kernel.Operations, O => O.Type == AndroidOtaImage.OperationType.BrotliBsdiff);
            Assert.Null(Ota.Extract(Kernel, out var Error));
            Assert.Contains("source partition", Error);

            var Root = Ota.Partitions.Single(P => P.Name == "root");
            Assert.True(Root.SelfContained);
            Assert.Equal("hsqs", Encoding.ASCII.GetString(Ota.Extract(Root, out var RootError), 0, 4));
            Assert.Null(RootError);

            var Plugin = new NyaFsOtaPlugin();
            var Children = Plugin.GetImages(new ImageData(File.ReadAllBytes(Path)));
            Assert.Single(Children);
            Assert.Equal("root", Children[0].Name);
        }

        [Fact]
        public void Parses_Synthetic_Payload()
        {
            var Content = Encoding.ASCII.GetBytes("0123456789abcdef");
            var Data = BuildPayload("boot", Content, AndroidOtaImage.OperationType.Replace);
            var Ota = AndroidOtaImage.TryParse(Data);
            Assert.NotNull(Ota);
            Assert.Equal(2ul, Ota.Version);
            Assert.Single(Ota.Partitions);

            var Boot = Ota.Partitions[0];
            Assert.Equal("boot", Boot.Name);
            Assert.Equal((ulong)Content.Length, Boot.Size);
            Assert.True(Boot.Extractable);
            Assert.Equal(Content, Ota.Extract(Boot, out var Error));
            Assert.Null(Error);

            var Zero = AndroidOtaImage.TryParse(BuildPayload("zero", Content, AndroidOtaImage.OperationType.Zero));
            Assert.NotNull(Zero);
            var ZeroPartition = Zero.Partitions[0];
            Assert.All(Zero.Extract(ZeroPartition, out var ZeroError), B => Assert.Equal(0, B));
            Assert.Null(ZeroError);

            var Proc = new ImageProcessor(new ScriptParser(new ScriptBaseAll()), new string[0]);
            Proc.Plugins.Load(new NyaFsOtaPlugin());
            var Root = new ImageInspector(Proc.Plugins).Inspect("payload.bin", Data, "payload.bin");
            Assert.Equal("android-ota", Root.Format);
            Assert.Single(Root.Children);
            Assert.Equal("boot", Root.Children[0].Name);
        }

        [Fact]
        public void Rejects_Random_And_Truncated()
        {
            var Random = new byte[0x1000];
            new System.Random(71).NextBytes(Random);
            Assert.False(AndroidOtaImage.Detect(Random));
            Assert.False(AndroidOtaImage.Detect(Array.Empty<byte>()));

            var Data = BuildPayload("boot", Encoding.ASCII.GetBytes("test"), AndroidOtaImage.OperationType.Replace);
            Assert.False(AndroidOtaImage.Detect(Data.Take(12).ToArray()));

            var Broken = (byte[])Data.Clone();
            Broken[0] = (byte)'X';
            Assert.False(AndroidOtaImage.Detect(Broken));
        }

        private static byte[] BuildPayload(string Partition, byte[] Content, AndroidOtaImage.OperationType Type)
        {
            var Expected = (Type == AndroidOtaImage.OperationType.Zero) ? new byte[Content.Length] : Content;
            var Info = Concat(
                FieldVarint(1, (ulong)Content.Length),
                FieldBytes(2, System.Security.Cryptography.SHA256.HashData(Expected)));

            var Extent = Concat(
                FieldVarint(1, 0),
                FieldVarint(2, 1));

            var Operation = Concat(
                FieldVarint(1, (ulong)Type),
                FieldVarint(2, 0),
                FieldVarint(3, (ulong)Content.Length),
                FieldBytes(6, Extent));

            var PartitionUpdate = Concat(
                FieldBytes(1, Encoding.UTF8.GetBytes(Partition)),
                FieldBytes(7, Info),
                FieldBytes(8, Operation));

            var Manifest = Concat(
                FieldVarint(3, 4096),
                FieldVarint(12, 0),
                FieldBytes(13, PartitionUpdate));

            return Concat(
                Encoding.ASCII.GetBytes("CrAU"),
                U64(2),
                U64((ulong)Manifest.Length),
                U32(0),
                Manifest,
                Content);
        }

        private static byte[] FieldVarint(int Field, ulong Value) =>
            Concat(Varint(((ulong)Field << 3) | 0), Varint(Value));

        private static byte[] FieldBytes(int Field, byte[] Value) =>
            Concat(Varint(((ulong)Field << 3) | 2), Varint((ulong)Value.Length), Value);

        private static byte[] Varint(ulong Value)
        {
            var Result = new System.Collections.Generic.List<byte>();
            do
            {
                var Byte = (byte)(Value & 0x7F);
                Value >>= 7;
                if (Value != 0)
                    Byte |= 0x80;
                Result.Add(Byte);
            } while (Value != 0);
            return Result.ToArray();
        }

        private static byte[] U64(ulong Value) =>
            Enumerable.Range(0, 8).Select(I => (byte)(Value >> (56 - I * 8))).ToArray();

        private static byte[] U32(uint Value) =>
            Enumerable.Range(0, 4).Select(I => (byte)(Value >> (24 - I * 8))).ToArray();

        private static byte[] Concat(params byte[][] Parts) =>
            Parts.SelectMany(P => P).ToArray();
    }
}
