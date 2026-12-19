using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Plugins.Base;
using NyaFs.Processor;
using NyaFs.Processor.Scripting;
using NyaFsNovatek;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Xunit;

namespace NyaFsTests
{
    public class NvtPackTests
    {
        private static byte[] Pattern(int Length, byte Seed = 0x51)
        {
            var Data = new byte[Length];
            byte State = Seed;
            for (int I = 0; I < Length; I++)
            {
                State = (byte)(State * 43 + 7);
                Data[I] = State;
            }
            return Data;
        }

        private static void WriteLe16(byte[] Data, int Offset, ushort Value)
        {
            Data[Offset] = (byte)Value;
            Data[Offset + 1] = (byte)(Value >> 8);
        }

        private static void WriteLe32(byte[] Data, int Offset, uint Value)
        {
            Data[Offset] = (byte)Value;
            Data[Offset + 1] = (byte)(Value >> 8);
            Data[Offset + 2] = (byte)(Value >> 16);
            Data[Offset + 3] = (byte)(Value >> 24);
        }

        private static ushort Checksum16(byte[] Data, int Length, int ZeroOffset = -1)
        {
            ulong Sum = 0;
            ulong Index = 0;
            for (int I = 0; I + 2 <= Length; I += 2)
            {
                ushort W = (ushort)(Data[I] | (Data[I + 1] << 8));
                if (ZeroOffset >= 0 && I >= ZeroOffset && I < ZeroOffset + 2)
                    W = 0;
                Sum += W + Index;
                Index++;
            }
            return unchecked((ushort)(0 - (ushort)Sum));
        }

        private static byte[] BuildCksm(byte[] Payload)
        {
            var Part = new byte[0x40 + Payload.Length];
            Encoding.ASCII.GetBytes("CKSM").CopyTo(Part, 0);
            WriteLe32(Part, 0x04, 0x16040719u);
            WriteLe32(Part, 0x10, 0x40);
            WriteLe32(Part, 0x14, (uint)Payload.Length);
            WriteLe32(Part, 0x1C, 9);
            Buffer.BlockCopy(Payload, 0, Part, 0x40, Payload.Length);
            WriteLe16(Part, 0x0C, Checksum16(Part, Part.Length, 0x0C));
            return Part;
        }

        private static byte[] BuildNvtPack(byte[] RawPart, byte[] CksmPayload)
        {
            const int HeaderSize = 0x80;
            const int Part1Offset = 0x100;
            const int Part8Offset = 0x200;
            const int Part9Offset = 0x300;
            var CksmPart = BuildCksm(CksmPayload);
            int Total = Part9Offset + RawPart.Length;
            var Data = new byte[Total];

            NvtPackImage.Guid.CopyTo(Data, 0);
            WriteLe32(Data, 0x10, 0x16071515u);
            WriteLe32(Data, 0x14, HeaderSize);
            WriteLe32(Data, 0x18, 3);
            WriteLe32(Data, 0x1C, (uint)Total);
            WriteLe32(Data, 0x20, 0);
            WriteLe32(Data, 0x24, 0);

            WriteLe32(Data, HeaderSize + 0, (uint)Part1Offset);
            WriteLe32(Data, HeaderSize + 4, (uint)RawPart.Length);
            WriteLe32(Data, HeaderSize + 8, 1);
            WriteLe32(Data, HeaderSize + 12, (uint)Part8Offset);
            WriteLe32(Data, HeaderSize + 16, (uint)CksmPart.Length);
            WriteLe32(Data, HeaderSize + 20, 8);
            WriteLe32(Data, HeaderSize + 24, (uint)Part9Offset);
            WriteLe32(Data, HeaderSize + 28, (uint)RawPart.Length);
            WriteLe32(Data, HeaderSize + 32, 9);

            Buffer.BlockCopy(RawPart, 0, Data, Part1Offset, RawPart.Length);
            Buffer.BlockCopy(CksmPart, 0, Data, Part8Offset, CksmPart.Length);
            Buffer.BlockCopy(RawPart, 0, Data, Part9Offset, RawPart.Length);
            WriteLe16(Data, 0x24, Checksum16(Data, Total, 0x24));
            return Data;
        }

        private static ImageNode Inspect(string Name, byte[] Data, params CompositeImagePlugin[] Plugins)
        {
            var Proc = new ImageProcessor(new ScriptParser(new ScriptBaseAll()), new string[0]);
            foreach (var Plugin in Plugins)
                Proc.Plugins.Load(Plugin);
            return new ImageInspector(Proc.Plugins).Inspect(Name, Data, Name);
        }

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
                var Full = Path.Combine(Root, "private", "vendor-raw", Name);
                if (File.Exists(Full))
                    return Full;
            }
            return null;
        }

        private static Dictionary<string, string> Options(CompositeImagePlugin Plugin, byte[] Data) =>
            Plugin.ReadOptions(new ImageData(Data)).ToDictionary(X => X.Key, X => X.Value);

        [Fact]
        public void NvtPack_Parses_Partitions_And_Strips_Cksm()
        {
            var Raw = Pattern(0x80, 0x12);
            var Payload = Pattern(0xC0, 0x34);
            var Data = BuildNvtPack(Raw, Payload);

            var Fw = NvtPackImage.TryParse(Data);
            Assert.NotNull(Fw);
            Assert.Equal(0x16071515u, Fw.Version);
            Assert.Equal(3, Fw.Partitions.Length);
            Assert.Equal(new uint[] { 1, 8, 9 }, Fw.Partitions.Select(P => P.Id).ToArray());
            Assert.False(Fw.Partitions[0].IsCksm);
            Assert.True(Fw.Partitions[1].IsCksm);
            Assert.Equal(0x40, Fw.Partitions[1].PayloadOffset - Fw.Partitions[1].Offset);
            Assert.Equal((long)Payload.Length, Fw.Partitions[1].PayloadSize);
            Assert.True(Fw.Partitions[1].ChecksumValid);

            var Plugin = new NyaFsNvtPackPlugin();
            Assert.True(Plugin.DetectImage(new ImageData(Data)));
            var Children = Plugin.GetImages(new ImageData(Data));
            Assert.Equal(3, Children.Length);
            Assert.Equal("part1.bin", Children[0].Name);
            Assert.Equal(Raw, Children[0].Open().Materialize());
            Assert.Equal("part8.bin", Children[1].Name);
            Assert.Equal(Payload, Children[1].Open().Materialize());
            Assert.Equal("part9.bin", Children[2].Name);

            var Opt = Options(Plugin, Data);
            Assert.Equal("nvtpack", Opt["format"]);
            Assert.Equal("3", Opt["partitions"]);
            Assert.Contains("id=8", Opt["partition1"]);
            Assert.Contains("cksm=", Opt["partition1"]);

            var Node = Inspect("FW.bin", Data, Plugin);
            Assert.Equal("nvtpack", Node.Format);
            Assert.Contains("NVTPACK", Node.Description);
            Assert.Equal(3, Node.Children.Count);
            Assert.Equal(Payload, Node.Children[1].Source.Materialize());
        }

        [Fact]
        public void NvtPack_Rejects_Bad_Checksum_And_Malformed_Headers()
        {
            var Data = BuildNvtPack(Pattern(0x80), Pattern(0xC0));
            Assert.NotNull(NvtPackImage.TryParse(Data));

            var BadHeader = (byte[])Data.Clone();
            BadHeader[0x30] ^= 0x01;
            Assert.Null(NvtPackImage.TryParse(BadHeader));

            var BadCksm = (byte[])Data.Clone();
            BadCksm[0x250] ^= 0x01;
            Assert.Null(NvtPackImage.TryParse(BadCksm));

            var BadGuid = (byte[])Data.Clone();
            BadGuid[0] ^= 0xFF;
            Assert.Null(NvtPackImage.TryParse(BadGuid));

            Assert.Null(NvtPackImage.TryParse(Data.Take(Data.Length - 4).ToArray()));
            Assert.Null(NvtPackImage.TryParse(new byte[0x40]));
            Assert.Null(NvtPackImage.TryParse(Pattern(0x200)));
        }

        [Fact]
        public void Real_Dashcam_NvtPack_Samples_IfAvailable()
        {
            var ViofoPath = Sample("dashcam-viofo-a119v3.bin");
            if (ViofoPath != null)
            {
                var Raw = File.ReadAllBytes(ViofoPath);
                var Fw = NvtPackImage.TryParse(Raw);
                Assert.NotNull(Fw);
                Assert.Equal(0x16071515u, Fw.Version);
                Assert.Equal(4, Fw.Partitions.Length);
                Assert.Equal(new uint[] { 1, 2, 3, 6 }, Fw.Partitions.Select(P => P.Id).ToArray());
                Assert.Equal(new long[] { 0xB0, 0xB08, 0x4FD0E8, 0x53EC50 }, Fw.Partitions.Select(P => P.Offset).ToArray());
                Assert.Equal(new long[] { 0xA58, 0x4FC5E0, 0x41B68, 0x2ADB8 }, Fw.Partitions.Select(P => P.Size).ToArray());
                Assert.All(Fw.Partitions, P => Assert.False(P.IsCksm));

                var Plugin = new NyaFsNvtPackPlugin();
                var Bcl1 = new NyaFsBcl1Plugin();
                var Node = Inspect("FWA119V3.bin", Raw, Plugin);
                Assert.Equal("nvtpack", Node.Format);
                Assert.Equal(4, Node.Children.Count);
                Assert.Equal("part2.bin", Node.Children[1].Name);
                Assert.True(Bcl1.DetectImage(Node.Children[1].Source));
                Assert.True(Bcl1.DetectImage(Node.Children[3].Source));

                var NodeWithBcl1 = Inspect("FWA119V3.bin", Raw, Plugin, Bcl1);
                Assert.Equal("nvtpack", NodeWithBcl1.Format);
                Assert.Equal("bcl1", NodeWithBcl1.Children[1].Format);
                Assert.Equal("bcl1", NodeWithBcl1.Children[3].Format);
            }

            var MaiPath = Sample("dashcam-70mai-a810s.bin");
            if (MaiPath != null)
            {
                var Raw = File.ReadAllBytes(MaiPath);
                var Fw = NvtPackImage.TryParse(Raw);
                Assert.NotNull(Fw);
                Assert.Equal(0x16071515u, Fw.Version);
                Assert.Equal(7, Fw.Partitions.Length);
                Assert.Equal(new uint[] { 1, 2, 3, 5, 8, 9, 10 }, Fw.Partitions.Select(P => P.Id).ToArray());
                Assert.Equal(new uint[] { 8, 9, 10 }, Fw.Partitions.Where(P => P.IsCksm).Select(P => P.Id).ToArray());
                Assert.All(Fw.Partitions.Where(P => P.IsCksm), P => Assert.True(P.ChecksumValid));

                var Plugin = new NyaFsNvtPackPlugin();
                var Children = Plugin.GetImages(new ImageData(Raw));
                var Part8 = Children.Single(C => C.Name == "part8.bin");
                var Part9 = Children.Single(C => C.Name == "part9.bin");
                var Part10 = Children.Single(C => C.Name == "part10.bin");
                var Head8 = Part8.Open().ReadArray(0, 4);
                var Head9 = Part9.Open().ReadArray(0, 4);
                var Head10 = Part10.Open().ReadArray(0, 4);
                Assert.Equal("BCL1", Encoding.ASCII.GetString(Head8));
                Assert.Equal("UBI#", Encoding.ASCII.GetString(Head9));
                Assert.Equal("UBI#", Encoding.ASCII.GetString(Head10));

                var Node = Inspect("FW98529A.bin", Raw, Plugin);
                Assert.Equal("nvtpack", Node.Format);
                Assert.Equal(7, Node.Children.Count);
                Assert.Contains("CKSM", Node.Description);
            }
        }
    }
}
