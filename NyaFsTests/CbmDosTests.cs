using NyaFs.Processor;
using NyaFs.Processor.Scripting;
using NyaFsAncientFs;
using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Xunit;

namespace NyaFsTests
{
    public class CbmDosTests
    {
        private static string Sample(string Name)
        {
            var Root = Environment.GetEnvironmentVariable("NYAIMAGETOOL_D64_IMAGES");
            if (string.IsNullOrEmpty(Root)) Root = TestCorpus.Sample("d64_samples");
            var Path = System.IO.Path.Combine(Root, Name);
            return File.Exists(Path) ? Path : null;
        }

        [Fact]
        public void CbmDos_ReadD64()
        {
            var Path = Sample("cool.d64");
            if (Path == null)
                return;

            var Data = File.ReadAllBytes(Path);
            Assert.True(CbmDosReader.IsCbmDos(Data, "cool.d64"));

            var Reader = new CbmDosReader(Data);
            var Root = Reader.ReadDir("/");
            Assert.Contains(Root, E => E.ShortName == "WORM");
            Assert.Contains(Root, E => E.ShortName == "MENU");
            Assert.Equal(6096, Reader.Read("/WORM").Length);
            Assert.Equal("6a6232f31c75f781d25fdf9349f65eddff3460e9fe7e034c869b73d8c32bdf8f",
                Convert.ToHexString(SHA256.HashData(Reader.Read("/WORM"))).ToLowerInvariant());
            Assert.Equal(new byte[] { 0x01, 0x08 }, Reader.Read("/WORM")[0..2]);
        }

        [Fact]
        public void CbmDos_C128Disk()
        {
            var Path = Sample("c128.d64");
            if (Path == null)
                return;

            var Data = File.ReadAllBytes(Path);
            var Reader = new CbmDosReader(Data);
            var Root = Reader.ReadDir("/");
            Assert.NotEmpty(Root);
            Assert.Contains(Root, E => E.ShortName.EndsWith(".BBS"));
        }

        [Fact]
        public void CbmDos_Loads_Via_Pipeline()
        {
            var Source = Sample("cool.d64");
            if (Source == null)
                return;

            var Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "nyafs_cbm_sample.d64");
            File.Copy(Source, Path, true);
            var Previous = NyaFs.ImageFormat.Plugins.PluginHost.Current;
            try
            {
                var Parser = new ScriptParser(new ScriptBaseAll());
                var Proc = new ImageProcessor(Parser, new string[0]);
                Proc.Plugins.Load(new CbmDosFilesystemPlugin());

                Proc.Process(Parser.ParseScript("t", new[] { "load \"" + Path + "\"" }));

                var Fs = Proc.GetFs();
                Assert.NotNull(Fs);
                Assert.True(Fs.Loaded);
                Assert.Equal("cbm", Fs.FilesystemFormat);
                Assert.NotNull(Fs.GetElement("WORM"));
                Assert.Equal(6096, Fs.GetElement("WORM").Size);
            }
            finally
            {
                File.Delete(Path);
                NyaFs.ImageFormat.Plugins.PluginHost.SetCurrent(Previous);
            }
        }
        private static byte[] Fixture(string Name)
        {
            var Path = System.IO.Path.Combine(AppContext.BaseDirectory, "Fixtures", "cbm", Name);
            return File.Exists(Path) ? File.ReadAllBytes(Path) : null;
        }

        private static byte[] TrimZeros(byte[] Data)
        {
            int End = Data.Length;
            while ((End > 0) && (Data[End - 1] == 0))
                End--;
            var Result = new byte[End];
            Array.Copy(Data, Result, End);
            return Result;
        }

        private static byte[] Pattern(int Length) =>
            Enumerable.Range(0, Length).Select(I => (byte)((I * 7) & 0xFF)).ToArray();

        [Theory]
        [InlineData("d64-test.d64")]
        [InlineData("d71-test.d71")]
        [InlineData("d81-test.d81")]
        public void CbmDos_ReadsImageVariants(string Name)
        {
            var Data = Fixture(Name);
            if (Data == null)
                return;

            Assert.True(CbmDosReader.IsCbmDos(Data, Name));
            var Reader = new CbmDosReader(Data, Name);
            var Root = Reader.ReadDir("/");

            Assert.Equal(3, Root.Length);
            Assert.Contains(Root, E => E.ShortName == "HELLO");
            Assert.Contains(Root, E => E.ShortName == "DATA");
            Assert.Contains(Root, E => E.ShortName == "NOTES");

            var DataEntry = Root.First(E => E.ShortName == "DATA");
            Assert.Equal(0x124u, DataEntry.Mode); // write-protected
            Assert.Equal(1016u, DataEntry.Size);  // 4 blocks x 254 data bytes

            var Hello = Reader.Read("/HELLO");
            Assert.Equal(254u, (uint)Hello.Length);
            Assert.StartsWith("HELLO FROM CBM", Encoding.ASCII.GetString(Hello));
            Assert.Equal(Pattern(1000), TrimZeros(Reader.Read("/DATA")));
        }

        [Fact]
        public void CbmDos_Loads_D81_Via_Pipeline()
        {
            var Source = Fixture("d81-test.d81");
            if (Source == null)
                return;

            var Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "nyafs_cbm_d81.d81");
            File.WriteAllBytes(Path, Source);
            var Previous = NyaFs.ImageFormat.Plugins.PluginHost.Current;
            try
            {
                var Parser = new ScriptParser(new ScriptBaseAll());
                var Proc = new ImageProcessor(Parser, new string[0]);
                Proc.Plugins.Load(new CbmDosFilesystemPlugin());

                Proc.Process(Parser.ParseScript("t", new[] { "load \"" + Path + "\"" }));

                var Fs = Proc.GetFs();
                Assert.NotNull(Fs);
                Assert.True(Fs.Loaded);
                Assert.Equal("cbm", Fs.FilesystemFormat);
                Assert.NotNull(Fs.GetElement("DATA"));
                Assert.Equal(1016, Fs.GetElement("DATA").Size);
            }
            finally
            {
                File.Delete(Path);
                NyaFs.ImageFormat.Plugins.PluginHost.SetCurrent(Previous);
            }
        }
    }
}
