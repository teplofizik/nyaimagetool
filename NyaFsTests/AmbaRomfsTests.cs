using NyaFs.ImageFormat;
using NyaFsAmbaRomfs;
using System;
using System.Text;
using Xunit;

namespace NyaFsTests
{
    public class AmbaRomfsTests
    {
        [Fact]
        public void Parses_And_Reads_Files()
        {
            var Data = BuildRomfs(
                ("orccode.bin", Encoding.ASCII.GetBytes("dsp-code")),
                ("calib6.bin", new byte[] { 1, 2, 3, 4, 5 }));

            var Image = AmbaRomfsImage.TryParse(Data);
            Assert.NotNull(Image);
            Assert.Equal(2, Image.Files.Length);
            Assert.Equal("orccode.bin", Image.Files[0].Name);
            Assert.Equal("dsp-code", Encoding.ASCII.GetString(Image.ReadFile("orccode.bin")));
            Assert.Equal(5, Image.ReadFile("/calib6.bin").Length);

            var Reader = new AmbaRomfsReader(Data);
            Assert.True(Reader.Correct);
            var Entries = Reader.ReadDir("/");
            Assert.Equal(2, Entries.Length);
            Assert.Empty(Reader.ReadDir("/sub"));
        }

        [Fact]
        public void Plugin_Detects_And_Rejects_Random()
        {
            var Plugin = new AmbaRomfsFilesystemPlugin();
            var Data = BuildRomfs(("test.bin", new byte[16]));

            Assert.True(Plugin.DetectFilesystem(new ImageData(Data)));

            var Random = new byte[4096];
            new Random(9).NextBytes(Random);
            Assert.False(Plugin.DetectFilesystem(new ImageData(Random)));
        }

        private static byte[] BuildRomfs(params (string Name, byte[] Data)[] Files)
        {
            var EntryEnd = AmbaRomfsImage.HeaderSize + Files.Length * AmbaRomfsImage.EntrySize;
            var DataStart = Pad(EntryEnd);

            var Offsets = new int[Files.Length];
            var Cursor = DataStart;
            for (var I = 0; I < Files.Length; I++)
            {
                Offsets[I] = Cursor;
                Cursor = Pad(Cursor + Files[I].Data.Length);
            }

            var Result = new byte[Cursor];
            for (var I = 8; I < AmbaRomfsImage.HeaderSize; I++)
                Result[I] = 0xFF;
            WriteLe32(Result, 0, (uint)Files.Length);
            WriteLe32(Result, 4, AmbaRomfsImage.HeaderMagic);

            for (var I = 0; I < Files.Length; I++)
            {
                var Base = AmbaRomfsImage.HeaderSize + I * AmbaRomfsImage.EntrySize;
                var Name = Encoding.ASCII.GetBytes(Files[I].Name);
                Buffer.BlockCopy(Name, 0, Result, Base, Math.Min(Name.Length, AmbaRomfsImage.NameSize));
                WriteLe32(Result, Base + AmbaRomfsImage.NameSize, (uint)Offsets[I]);
                WriteLe32(Result, Base + AmbaRomfsImage.NameSize + 4, (uint)Files[I].Data.Length);
                WriteLe32(Result, Base + AmbaRomfsImage.NameSize + 8, AmbaRomfsImage.EntryMagic);
                Buffer.BlockCopy(Files[I].Data, 0, Result, Offsets[I], Files[I].Data.Length);
            }

            return Result;
        }

        private static int Pad(int Value) =>
            Value + AmbaRomfsImage.Padding - (Value % AmbaRomfsImage.Padding);

        private static void WriteLe32(byte[] Data, int Offset, uint Value)
        {
            Data[Offset] = (byte)Value;
            Data[Offset + 1] = (byte)(Value >> 8);
            Data[Offset + 2] = (byte)(Value >> 16);
            Data[Offset + 3] = (byte)(Value >> 24);
        }
    }
}
