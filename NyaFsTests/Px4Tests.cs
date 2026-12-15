using NyaFs.ImageFormat;
using NyaFs.Processor;
using NyaFs.Processor.Scripting;
using NyaFsPx4;
using System;
using System.IO;
using System.Linq;
using System.Text;
using Xunit;

namespace NyaFsTests
{
    public class Px4Tests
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
                var Path = System.IO.Path.Combine(Root, "private", "vendor-raw", "px4-voxl2io.px4");
                if (File.Exists(Path))
                    return Path;
            }
            return null;
        }

        private static ImageNode Inspect(byte[] Data)
        {
            var Proc = new ImageProcessor(new ScriptParser(new ScriptBaseAll()), new string[0]);
            Proc.Plugins.Load(new NyaFsPx4Plugin());
            return new ImageInspector(Proc.Plugins).Inspect("fw.px4", Data, "fw.px4");
        }

        [Fact]
        public void Parses_Real_Voxl2Io()
        {
            var Path = Sample();
            if (Path == null)
                return;

            var Data = File.ReadAllBytes(Path);
            var Px4 = Px4Image.TryParse(Data);
            Assert.NotNull(Px4);
            Assert.Equal("PX4FWv2", Px4.MagicName);
            Assert.Equal(41777, Px4.BoardId);
            Assert.Equal("voxl2io", Px4.Summary);
            Assert.Equal("2.0", Px4.Version);
            Assert.Equal(40688, Px4.ImageSize);
            Assert.Equal(61440, Px4.ImageMaxSize);
            Assert.Equal(40688, Px4.Image.Length);

            var Parameters = Encoding.ASCII.GetString(Px4.ParameterXml);
            Assert.StartsWith("<parameters>", Parameters);
            Assert.Equal(55210, Parameters.Length);

            var Airframe = Encoding.ASCII.GetString(Px4.AirframeXml);
            Assert.StartsWith("<airframes>", Airframe);

            var Node = Inspect(Data);
            Assert.Equal("px4", Node.Format);
            Assert.Equal(3, Node.Children.Count);
            Assert.Equal("image", Node.Children[0].Name);
            Assert.Equal("parameters.xml", Node.Children[1].Name);
            Assert.Equal("airframe.xml", Node.Children[2].Name);
            Assert.Equal(40688, Node.Children[0].Size);
        }

        [Fact]
        public void Rejects_Random_And_Broken()
        {
            var Random = new byte[0x1000];
            new System.Random(733).NextBytes(Random);
            Assert.False(Px4Image.Detect(Random));
            Assert.False(Px4Image.Detect(Array.Empty<byte>()));

            var Plain = Encoding.ASCII.GetBytes("{\"magic\":\"OTHER\",\"image\":\"AAAA\"}");
            Assert.False(Px4Image.Detect(Plain));

            var Broken = Encoding.ASCII.GetBytes("{\"magic\":\"PX4FWv2\",\"image\":\"!!!notbase64\"}");
            Assert.Null(Px4Image.TryParse(Broken));

            var Path = Sample();
            if (Path == null)
                return;
            var Data = File.ReadAllBytes(Path);
            Assert.False(Px4Image.Detect(Data.Take(16).ToArray()));
        }
    }
}
