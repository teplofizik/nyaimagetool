using NyaFs.ImageFormat;
using NyaFs.Processor;
using NyaFs.Processor.Scripting;
using NyaFsDLink;
using System;
using System.IO;
using System.Linq;
using Xunit;

namespace NyaFsTests
{
    public class DlkTests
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
                var Path = System.IO.Path.Combine(Root, "private", "vendor-raw", Name);
                if (File.Exists(Path))
                    return Path;
            }
            return null;
        }

        private static ImageNode Inspect(string Name, byte[] Data)
        {
            var Proc = new ImageProcessor(new ScriptParser(new ScriptBaseAll()), new string[0]);
            Proc.Plugins.Load(new NyaFsDlkPlugin());
            return new ImageInspector(Proc.Plugins).Inspect(Name, Data, Name);
        }

        [Fact]
        public void Parses_Real_Dir640L()
        {
            var Path = Sample("dlk6-dir640l.bin");
            if (Path == null)
                return;

            var Data = File.ReadAllBytes(Path);
            var Dlk = DlkImage.TryParse(Data);
            Assert.NotNull(Dlk);
            Assert.Equal("DLK6E3213001", Dlk.Signature);
            Assert.Equal(4, Dlk.Sections.Length);
            Assert.Equal(new[] { 5, 4, 8, 5 }, Dlk.Sections.Select(S => S.Type).ToArray());
            Assert.Equal(new[] { "squashfs", "kernel", "rootfs", "squashfs" },
                Dlk.Sections.Select(S => S.Kind).ToArray());

            var Web = Dlk.Sections[0];
            Assert.True(Web.Wrapped);
            Assert.Equal(0x60, Web.PayloadOffset);
            Assert.Equal(0x74000, Web.PayloadSize);
            Assert.Equal("hsqs", System.Text.Encoding.ASCII.GetString(Data, Web.PayloadOffset, 4));

            var Root = Dlk.Sections[2];
            Assert.False(Root.Wrapped);
            Assert.Equal(0x1C43E1, Root.PayloadOffset);
            Assert.Equal(0x733000, Root.PayloadSize);
            Assert.Equal("hsqs", System.Text.Encoding.ASCII.GetString(Data, Root.PayloadOffset, 4));

            var Node = Inspect("dlk6-dir640l.bin", Data);
            Assert.Equal("dlink-dlk", Node.Format);
            Assert.Equal(4, Node.Children.Count);
            Assert.Equal("rootfs", Node.Children[2].Name);
            Assert.Equal("squashfs", Node.Children[2].Format);
            Assert.Equal("kernel", Node.Children[1].Name);
        }

        [Fact]
        public void Parses_Real_Dir506L()
        {
            var Path = Sample("dlk6-dir506l.bin");
            if (Path == null)
                return;

            var Data = File.ReadAllBytes(Path);
            var Dlk = DlkImage.TryParse(Data);
            Assert.NotNull(Dlk);
            Assert.Equal("DLK6E2114001", Dlk.Signature);
            Assert.Equal(4, Dlk.Sections.Length);
            Assert.Equal(new[] { 4, 8, 5, 5 }, Dlk.Sections.Select(S => S.Type).ToArray());

            var Kernel = Dlk.Sections[0];
            Assert.True(Kernel.Wrapped);
            Assert.Equal(0x60, Kernel.PayloadOffset);
            Assert.Equal(0x10A4F6, Kernel.PayloadSize);

            var Root = Dlk.Sections[1];
            Assert.False(Root.Wrapped);
            Assert.Equal(0x10A5A6, Root.PayloadOffset);
            Assert.Equal(0x488000, Root.PayloadSize);
            Assert.Equal("shsq", System.Text.Encoding.ASCII.GetString(Data, Root.PayloadOffset, 4));

            var Node = Inspect("dlk6-dir506l.bin", Data);
            Assert.Equal("dlink-dlk", Node.Format);
            Assert.Equal(4, Node.Children.Count);
            Assert.Equal("rootfs", Node.Children[1].Name);
            Assert.Equal("squashfs", Node.Children[1].Format);
        }

        [Fact]
        public void Parses_Real_Dir140L_And_Dir510L()
        {
            var Dir140L = Sample("dlk6-dir140l.bin");
            if (Dir140L != null)
            {
                var Dlk = DlkImage.TryParse(File.ReadAllBytes(Dir140L));
                Assert.NotNull(Dlk);
                Assert.Equal("DLK6E3214001", Dlk.Signature);
                Assert.Equal(4, Dlk.Sections.Length);
                Assert.Equal(0x1C3C4D, Dlk.Sections[2].PayloadOffset);
                Assert.Equal(0x642000, Dlk.Sections[2].PayloadSize);
            }

            var Dir510L = Sample("dlk6-dir510l.bin");
            if (Dir510L != null)
            {
                var Dlk = DlkImage.TryParse(File.ReadAllBytes(Dir510L));
                Assert.NotNull(Dlk);
                Assert.Equal("DLK6E3805001", Dlk.Signature);
                Assert.Equal(4, Dlk.Sections.Length);
                Assert.Equal(0x15C41D, Dlk.Sections[1].PayloadOffset);
                Assert.Equal(0x8B9000, Dlk.Sections[1].PayloadSize);
            }
        }

        [Fact]
        public void Parses_Real_Dwr921_V201()
        {
            var Path = Sample("dlk6-dwr921-v201.bin");
            if (Path == null)
                return;

            var Data = File.ReadAllBytes(Path);
            var Dlk = DlkImage.TryParse(Data);
            Assert.NotNull(Dlk);
            Assert.Equal("DLK6E2409003", Dlk.Signature);
            Assert.Equal(3, Dlk.Sections.Length);
            Assert.Equal(new[] { 4, 8, 5 }, Dlk.Sections.Select(S => S.Type).ToArray());
            Assert.Equal(0x105E9B, Dlk.Sections[1].PayloadOffset);
            Assert.Equal(0x2FE000, Dlk.Sections[1].PayloadSize);

            var Node = Inspect("dlk6-dwr921-v201.bin", Data);
            Assert.Equal("dlink-dlk", Node.Format);
            Assert.Equal(3, Node.Children.Count);
            Assert.Equal("rootfs", Node.Children[1].Name);
        }

        [Fact]
        public void Rejects_Random_And_Truncated()
        {
            var Random = new byte[0x10000];
            new System.Random(211).NextBytes(Random);
            Assert.False(DlkImage.Detect(Random));
            Assert.False(DlkImage.Detect(Array.Empty<byte>()));

            var Path = Sample("dlk6-dir640l.bin");
            if (Path == null)
                return;

            var Data = File.ReadAllBytes(Path);
            Assert.False(DlkImage.Detect(Data.Take(0x800).ToArray()));

            // The chain must tile the file: break one payload size.
            var Broken = (byte[])Data.Clone();
            Broken[0x2C] ^= 0x01;
            Assert.Null(DlkImage.TryParse(Broken));
        }
    }
}
