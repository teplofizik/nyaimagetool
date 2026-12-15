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
    public class Dir600mTests
    {
        private static string Sample()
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
                var Path = System.IO.Path.Combine(Root, "private", "vendor-raw", "dir600m.img");
                if (System.IO.File.Exists(Path))
                    return Path;
            }
            return null;
        }

        [Fact]
        public void Parses_Real_Dir600m_If_Available()
        {
            var Path = Sample();
            if (Path == null)
                return;

            var Data = File.ReadAllBytes(Path);
            var Dir = Dir600mImage.TryParse(Data);
            Assert.NotNull(Dir);
            Assert.Equal(28, Dir.Streams.Length);
            Assert.Equal("Wed May 29 17:36:03 2019", Dir.Date);
            Assert.Equal("router.img", Dir.Name);
            Assert.Equal(0x47, Dir.HeaderSize);
            Assert.Equal(32749L, Dir.Streams[0].DecompressedSize);
            Assert.Equal(9394L, Dir.Streams[27].DecompressedSize);
            Assert.Equal(0x2AA80L, Dir.Streams[27].Offset);
            Assert.Equal(893288L, Dir.Streams.Sum(S => S.DecompressedSize));
            Assert.Contains("<html", Encoding.ASCII.GetString(Dir.Streams[0].Content));

            var Proc = new ImageProcessor(new ScriptParser(new ScriptBaseAll()), new string[0]);
            Proc.Plugins.Load(new NyaFsDir600mPlugin());
            var Root = new ImageInspector(Proc.Plugins).Inspect("dir600m.img", Data, "dir600m.img");
            Assert.Equal("dlink-dir600m", Root.Format);
            Assert.Equal(28, Root.Children.Count);
            Assert.Equal("stream00.bin", Root.Children[0].Name);
            Assert.Equal("stream27.bin", Root.Children[27].Name);

            var Options = new NyaFsDir600mPlugin().ReadOptions(new ImageData(Data))
                .ToDictionary(O => O.Key, O => O.Value);
            Assert.Equal("28", Options["streams"]);
            Assert.Equal("0x47", Options["header-size"]);
            Assert.Contains("32749", Options["stream/0"]);
        }

        [Fact]
        public void Rejects_Random_And_Truncated()
        {
            var Random = new byte[0x1000];
            new System.Random(101).NextBytes(Random);
            Assert.False(Dir600mImage.Detect(Random));
            Assert.False(Dir600mImage.Detect(Array.Empty<byte>()));

            var Path = Sample();
            if (Path == null)
                return;
            var Data = File.ReadAllBytes(Path);
            Assert.False(Dir600mImage.Detect(Data.Take(0x40).ToArray()));
        }
    }
}
