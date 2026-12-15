using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Plugins.Base;
using NyaFsNokia;
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Xunit;

namespace NyaFsTests
{
    public class NbuTests
    {
        private static void U16(byte[] Data, int Offset, ushort Value)
        {
            Data[Offset] = (byte)Value;
            Data[Offset + 1] = (byte)(Value >> 8);
        }

        private static void U32(byte[] Data, int Offset, uint Value)
        {
            Data[Offset] = (byte)Value;
            Data[Offset + 1] = (byte)(Value >> 8);
            Data[Offset + 2] = (byte)(Value >> 16);
            Data[Offset + 3] = (byte)(Value >> 24);
        }

        private static void U64(byte[] Data, int Offset, ulong Value)
        {
            U32(Data, Offset, (uint)Value);
            U32(Data, Offset + 4, (uint)(Value >> 32));
        }

        private static int Utf16(byte[] Data, int Offset, string Value)
        {
            U16(Data, Offset, (ushort)Value.Length);
            Encoding.Unicode.GetBytes(Value).CopyTo(Data, Offset + 2);
            return Offset + 2 + Value.Length * 2;
        }

        private static byte[] BuildBinary()
        {
            var Data = new byte[0x320];
            U64(Data, 0x14, 0x100);

            var P = 0x100 + 0x14;
            var Ft = (ulong)new DateTime(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc).ToFileTimeUtc();
            U32(Data, P, (uint)(Ft >> 32));       // high dword first
            U32(Data, P + 4, (uint)Ft);
            P += 8;
            P = Utf16(Data, P, "123456789012345");
            P = Utf16(Data, P, "N95");
            P = Utf16(Data, P, "My phone");
            P = Utf16(Data, P, "20.0.1");
            P = Utf16(Data, P, "en");
            P += 0x14;
            U32(Data, P, 1);
            P += 4;

            var Guid = new byte[]
            {
                0x0E, 0x3D, 0x5F, 0x65, 0xAF, 0x22, 0x78, 0x48,
                0x93, 0x9E, 0xCD, 0x59, 0xA4, 0x5D, 0xF1, 0x29
            };
            Guid.CopyTo(Data, P);
            U64(Data, P + 16, 0x300);
            U64(Data, P + 24, 0x20);

            for (var I = 0; I < 0x20; I++)
                Data[0x300 + I] = (byte)I;

            return Data;
        }

        [Fact]
        public void Parses_Binary_Backup()
        {
            var Data = BuildBinary();
            var Nbu = NbuImage.TryParse(Data);
            Assert.NotNull(Nbu);
            Assert.False(Nbu.IsText);
            Assert.Equal("123456789012345", Nbu.Imei);
            Assert.Equal("N95", Nbu.Model);
            Assert.Equal("My phone", Nbu.PhoneName);
            Assert.Equal("20.0.1", Nbu.Firmware);
            Assert.Equal("en", Nbu.Language);
            Assert.Single(Nbu.Sections);
            Assert.Equal("Files", Nbu.Sections[0].Name);
            Assert.Equal(0x300L, Nbu.Sections[0].Offset);
            Assert.Equal(0x20L, Nbu.Sections[0].Size);

            var Plugin = new NyaFsNbuPlugin();
            Assert.True(Plugin.DetectImage(new ImageData(Data, "backup.nbu")));
            Assert.True(Plugin.DetectImage(new ImageData(Data, "")));
            Assert.False(Plugin.DetectImage(new ImageData(new byte[0x100], "")));
            Assert.True((Plugin.DetectCapabilities & DetectionCapabilities.Magic) != 0);
            Assert.DoesNotContain(".nbf", Plugin.Extensions);
            Assert.DoesNotContain(".nfc", Plugin.Extensions);
            var Children = Plugin.GetImages(new ImageData(Data, "backup.nbu"));
            Assert.Single(Children);
            Assert.Contains("section0_", Children[0].Name);
        }

        [Fact]
        public void Parses_Text_Vmsg_Backup()
        {
            var Path = TestCorpus.Resolve("private/vendor-raw/nokia-example.nbu");
            if (!File.Exists(Path)) return;

            var Data = File.ReadAllBytes(Path);
            var Nbu = NbuImage.TryParse(Data);
            Assert.NotNull(Nbu);
            Assert.True(Nbu.IsText);
            Assert.Contains("BEGIN:VMSG", Nbu.Text);
            Assert.Contains("Hello! Is there anybody out there?", Nbu.Text);

            var Plugin = new NyaFsNbuPlugin();
            Assert.True(Plugin.DetectImage(new ImageData(Data, "")));
            Assert.True((Plugin.DetectCapabilities & DetectionCapabilities.Magic) != 0);
            var Children = Plugin.GetImages(new ImageData(Data, "example.nbu"));
            Assert.Single(Children);
            Assert.Equal("messages.txt", Children[0].Name);
        }
    }
}
