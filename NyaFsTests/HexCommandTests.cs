using NyaFs.ImageFormat;
using NyaFs.Processor;
using NyaFs.Processor.Scripting;
using NyaFsMcuImage;
using System;
using System.IO;
using Xunit;

namespace NyaFsTests
{
    public class HexCommandTests
    {
        [Fact]
        public void ToHex_Writes_Intel_Hex()
        {
            var Input = Path.Combine(Path.GetTempPath(), "nyafs-hex-" + Guid.NewGuid().ToString("N") + ".bin");
            var Output = Path.Combine(Path.GetTempPath(), "nyafs-hex-" + Guid.NewGuid().ToString("N") + ".hex");
            var Data = new byte[40];
            for (var I = 0; I < Data.Length; I++)
                Data[I] = (byte)(I * 7 + 3);
            File.WriteAllBytes(Input, Data);

            try
            {
                var Parser = new ScriptParser(new ScriptBaseAll());
                var Proc = new ImageProcessor(Parser, new string[0]);
                Proc.Plugins.Load(new HexCommandPlugin());

                var Result = new ToHexCommand().Get(new ScriptArgs(1,
                    new[] { Input, Output, "0x10000" })).Exec(Proc);
                Assert.Equal(ScriptStepStatus.Ok, Result.Status);

                var Text = File.ReadAllText(Output);
                Assert.Contains(":020000040001F9", Text);
                Assert.EndsWith(":00000001FF\r\n", Text);

                var Hex = IhexImage.TryParse(new ImageData(File.ReadAllBytes(Output), "out.hex"));
                Assert.NotNull(Hex);
                Assert.Equal(0x10000u, Hex.Base);
                Assert.Equal(Data.Length, Hex.Data.Length);
                Assert.Equal(Data, Hex.Data);
            }
            finally
            {
                if (File.Exists(Input)) File.Delete(Input);
                if (File.Exists(Output)) File.Delete(Output);
            }
        }

        [Fact]
        public void ToHex_Uses_16_Byte_Records()
        {
            var Input = Path.Combine(Path.GetTempPath(), "nyafs-hex-" + Guid.NewGuid().ToString("N") + ".bin");
            var Output = Path.Combine(Path.GetTempPath(), "nyafs-hex-" + Guid.NewGuid().ToString("N") + ".hex");
            File.WriteAllBytes(Input, new byte[17]);

            try
            {
                var Parser = new ScriptParser(new ScriptBaseAll());
                var Proc = new ImageProcessor(Parser, new string[0]);
                Proc.Plugins.Load(new HexCommandPlugin());

                var Result = new ToHexCommand().Get(new ScriptArgs(1,
                    new[] { Input, Output })).Exec(Proc);
                Assert.Equal(ScriptStepStatus.Ok, Result.Status);

                var Lines = File.ReadAllText(Output).Split(new[] { "\r\n" }, StringSplitOptions.RemoveEmptyEntries);
                Assert.Equal(3, Lines.Length); // 16 + 1 data, EOF (no type 04 at base 0)
                Assert.StartsWith(":10000000", Lines[0]);
                Assert.StartsWith(":01001000", Lines[1]);
                Assert.Equal(":00000001FF", Lines[2]);
            }
            finally
            {
                if (File.Exists(Input)) File.Delete(Input);
                if (File.Exists(Output)) File.Delete(Output);
            }
        }
    }
}
