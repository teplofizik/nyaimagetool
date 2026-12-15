using System;
using System.IO;
using System.Text;
using NyaFs.ImageFormat;
using NyaFs.Processor;
using NyaFs.Processor.Scripting;
using NyaFs.Processor.Scripting.Helper;
using Xunit;

namespace NyaFsTests
{
    public class BlobAnalyzerTests
    {
        private static string RunScript(ImageProcessor Processor, params string[] Lines)
        {
            var Old = Console.Out;
            var Writer = new StringWriter();

            Console.SetOut(Writer);
            try
            {
                Processor.Process(Processor.Parser.ParseScript("test", Lines));
            }
            finally
            {
                Console.SetOut(Old);
            }

            return Writer.ToString();
        }

        [Fact]
        public void Constants_Have_Zero_Entropy()
        {
            var Stats = BlobAnalyzer.Analyze(new ImageData(new byte[4096]));

            Assert.Equal(0.0, Stats.Entropy, 3);
            Assert.Equal(0, Stats.Strings);
            Assert.Equal(0.0, Stats.Printable, 3);
        }

        [Fact]
        public void Uniform_Byte_Histogram_Has_Eight_Bits()
        {
            var Data = new byte[4096];
            for (int I = 0; I < Data.Length; I++)
                Data[I] = (byte)(I & 0xFF);

            var Stats = BlobAnalyzer.Analyze(new ImageData(Data));

            Assert.Equal(8.0, Stats.Entropy, 3);
            Assert.Equal(4096, Stats.Sampled);
        }

        [Fact]
        public void Counts_Printable_Strings_And_Magic()
        {
            var Data = Encoding.ASCII.GetBytes("hello world\0abc\0test\0");
            var Stats = BlobAnalyzer.Analyze(new ImageData(Data));

            Assert.Equal(2, Stats.Strings);
            Assert.Equal(18.0 / 21.0, Stats.Printable, 3);
            Assert.StartsWith("68656c6c6f20776f726c6400", Stats.Magic);
        }

        [Fact]
        public void Inspect_Analyze_Prints_Statistics()
        {
            var Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(),
                "nyafs-analyze-" + Guid.NewGuid().ToString("N") + ".bin");

            try
            {
                System.IO.File.WriteAllBytes(Path, Encoding.ASCII.GetBytes("inspect analyze test data\n"));

                var Processor = new ImageProcessor(new ScriptParser(new ScriptBaseAll()), new string[0]);
                var Output = RunScript(Processor, "inspect " + Path + " --analyze");

                Assert.Contains("entropy=", Output);
                Assert.Contains("strings=", Output);
                Assert.Contains("magic=", Output);
            }
            finally
            {
                if (System.IO.File.Exists(Path))
                    System.IO.File.Delete(Path);
            }
        }
    }
}
