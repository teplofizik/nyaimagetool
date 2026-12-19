using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Plugins.Base;
using NyaFs.Processor;
using NyaFs.Processor.Scripting;
using NyaFsMcuImage;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Xunit;

namespace NyaFsTests
{
    public class CpuFirmwareTests
    {
        private static byte[] Pattern(int Length, byte Seed = 0x5B)
        {
            var Data = new byte[Length];
            byte State = Seed;
            for (int I = 0; I < Length; I++)
            {
                State = (byte)(State * 37 + 11);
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

        private static void WriteBe32(byte[] Data, int Offset, uint Value)
        {
            Data[Offset] = (byte)(Value >> 24);
            Data[Offset + 1] = (byte)(Value >> 16);
            Data[Offset + 2] = (byte)(Value >> 8);
            Data[Offset + 3] = (byte)Value;
        }

        private static ImageNode Inspect(string Name, byte[] Data, CompositeImagePlugin Plugin)
        {
            var Proc = new ImageProcessor(new ScriptParser(new ScriptBaseAll()), new string[0]);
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
        public void CortexM_Stm32_Vector_Table_Is_Detected()
        {
            var Image = new byte[0x400];
            WriteLe32(Image, 0, 0x20001000);
            WriteLe32(Image, 4, 0x08000101); // reset
            WriteLe32(Image, 8, 0x08000111); // NMI
            WriteLe32(Image, 12, 0x08000121); // HardFault
            WriteLe32(Image, 0x2C, 0x08000131); // SVCall (vector 11)
            WriteLe32(Image, 0x38, 0x08000141); // PendSV (vector 14)
            WriteLe32(Image, 0x3C, 0x08000151); // SysTick (vector 15)
            for (int Off = 0x100; Off < 0x160; Off += 0x10)
            {
                Image[Off] = 0x70;
                Image[Off + 1] = 0x47;
            }

            var Firmware = CpuFirmwareImage.TryParse(Image);
            Assert.NotNull(Firmware);
            Assert.Equal("strong", Firmware.Confidence);
            Assert.Equal("arm-cortex-m", Firmware.Architecture);
            Assert.Equal("stm32-compatible", Firmware.FamilyTag);
            Assert.Equal("little", Firmware.Endianness);
            Assert.Equal(0x08000000, Firmware.LoadAddress);
            Assert.Equal(0x08000101ul, Firmware.EntryPoint);
            Assert.Equal(0x100, Firmware.EntryOffset);
            Assert.Equal(0x20001000ul, Firmware.StackPointer);
            Assert.True(Firmware.Thumb);
            Assert.Equal(6, Firmware.Vectors);

            var Plugin = new NyaFsCpuFirmwarePlugin();
            Assert.True(Plugin.DetectImage(new ImageData(Image)));
            Assert.Empty(Plugin.GetImages(new ImageData(Image)));

            var Opt = Options(Plugin, Image);
            Assert.Equal("strong", Opt["confidence"]);
            Assert.Equal("arm-cortex-m", Opt["arch"]);
            Assert.Equal("stm32-compatible", Opt["family"]);
            Assert.Equal("0x8000000", Opt["load"]);
            Assert.Equal("0x8000101", Opt["entry"]);
            Assert.Equal("0x20001000", Opt["stack"]);
            Assert.Equal("true", Opt["thumb"]);
            Assert.Equal("6", Opt["vectors"]);

            var Node = Inspect("firmware.bin", Image, Plugin);
            Assert.Equal("cpu-firmware", Node.Format);
            Assert.Contains("ARM Cortex-M", Node.Description);
            Assert.Contains("STM32-compatible", Node.Description);
            Assert.Empty(Node.Children);
        }

        [Fact]
        public void CortexM_Ram_Resident_And_Rejects_Invalid_Tables()
        {
            var Image = new byte[0x600];
            WriteLe32(Image, 0, 0x20009800);
            WriteLe32(Image, 4, 0x200004A5);
            WriteLe32(Image, 8, 0x200004AD);
            WriteLe32(Image, 12, 0x200004C5);
            WriteLe32(Image, 0x2C, 0x200004DD);
            WriteLe32(Image, 0x38, 0x200004F5);
            WriteLe32(Image, 0x3C, 0x200004F7);
            Image[0x4A4] = 0x05;

            var Firmware = CpuFirmwareImage.TryParse(Image);
            Assert.NotNull(Firmware);
            Assert.Equal("ram-resident", Firmware.FamilyTag);
            Assert.Equal(0x20000000, Firmware.LoadAddress);
            Assert.Equal(0x200004A5ul, Firmware.EntryPoint);
            Assert.Equal(0x4A4, Firmware.EntryOffset);
            Assert.Equal(0x20009800ul, Firmware.StackPointer);
            Assert.Equal(6, Firmware.Vectors);

            // Misaligned SP: not even a weak candidate.
            var Bad = (byte[])Image.Clone();
            WriteLe32(Bad, 0, 0x20009802);
            Assert.Null(CpuFirmwareImage.TryParse(Bad));

            // Reset vector without Thumb bit: weak candidate.
            Bad = (byte[])Image.Clone();
            WriteLe32(Bad, 4, 0x200004A4);
            var WeakReset = CpuFirmwareImage.TryParse(Bad);
            Assert.NotNull(WeakReset);
            Assert.Equal("weak", WeakReset.Confidence);
            Assert.False(WeakReset.Thumb);

            // Reset target outside the image: still a weak candidate.
            Bad = (byte[])Image.Clone();
            WriteLe32(Bad, 4, 0x200104A5);
            var WeakTarget = CpuFirmwareImage.TryParse(Bad);
            Assert.NotNull(WeakTarget);
            Assert.Equal("weak", WeakTarget.Confidence);
            Assert.Equal(0x104A4, WeakTarget.EntryOffset);

            // Missing mandatory NMI vector: weak candidate.
            Bad = (byte[])Image.Clone();
            WriteLe32(Bad, 8, 0);
            var WeakNmi = CpuFirmwareImage.TryParse(Bad);
            Assert.NotNull(WeakNmi);
            Assert.Equal("weak", WeakNmi.Confidence);

            // Present vector pointing outside the image: weak candidate.
            Bad = (byte[])Image.Clone();
            WriteLe32(Bad, 0x2C, 0x200704DD);
            var WeakVector = CpuFirmwareImage.TryParse(Bad);
            Assert.NotNull(WeakVector);
            Assert.Equal("weak", WeakVector.Confidence);
        }

        [Fact]
        public void RiscV_Reset_Jump_And_Stack_Setup_Are_Detected()
        {
            // JAL x0, +0x40
            var Jump = new byte[0x100];
            WriteLe32(Jump, 0, 0x0400006Fu);
            WriteLe32(Jump, 0x40, 0x80000137u); // lui sp, 0x80000
            WriteLe32(Jump, 0x44, 0xFF010113u); // addi sp, sp, -16
            for (int I = 0; I < 6; I++)
                WriteLe32(Jump, 0x48 + I * 4, 0x00000013u); // nop

            var Firmware = CpuFirmwareImage.TryParse(Jump);
            Assert.NotNull(Firmware);
            Assert.Equal("riscv", Firmware.Architecture);
            Assert.Equal("little", Firmware.Endianness);
            Assert.Equal(0x40, Firmware.EntryOffset);
            Assert.Equal(-1, Firmware.LoadAddress);
            Assert.True(Firmware.HasStackPointer);
            Assert.Equal(0x7FFFFFF0ul, Firmware.StackPointer);

            var Plugin = new NyaFsCpuFirmwarePlugin();
            var Opt = Options(Plugin, Jump);
            Assert.Equal("riscv", Opt["arch"]);
            Assert.Equal("0x40", Opt["entry-offset"]);
            Assert.Equal("0x7ffffff0", Opt["stack"]);

            // Reset starts with stack setup directly.
            var Direct = new byte[0x100];
            WriteLe32(Direct, 0, 0x20000137u); // lui sp, 0x20000
            WriteLe32(Direct, 4, 0x10010113u); // addi sp, sp, 0x100
            for (int I = 0; I < 8; I++)
                WriteLe32(Direct, 8 + I * 4, 0x00000013u);

            var DirectFirmware = CpuFirmwareImage.TryParse(Direct);
            Assert.NotNull(DirectFirmware);
            Assert.Equal("riscv", DirectFirmware.Architecture);
            Assert.Equal(0, DirectFirmware.EntryOffset);
            Assert.Equal(0x20000100ul, DirectFirmware.StackPointer);

            // Corrupted RISC-V code after the jump is rejected.
            var Bad = (byte[])Jump.Clone();
            for (int I = 0; I < 8; I++)
                WriteLe32(Bad, 0x40 + I * 4, 0xFFFFFFFFu);
            Assert.Null(CpuFirmwareImage.TryParse(Bad));
        }

        [Fact]
        public void Arm32_Arm64_Mips_PowerPc_Avr_Are_Detected()
        {
            // Classic ARM exception vector table: 8 B instructions.
            var Arm32 = new byte[0x100];
            for (int I = 0; I < 8; I++)
            {
                WriteLe32(Arm32, I * 4, 0xEA00000Eu + (uint)I);
                WriteLe32(Arm32, 0x40 + I * 4, 0xE1A00000u);
            }
            var Arm32Firmware = CpuFirmwareImage.TryParse(Arm32);
            Assert.NotNull(Arm32Firmware);
            Assert.Equal("arm32", Arm32Firmware.Architecture);
            Assert.Equal("little", Arm32Firmware.Endianness);
            Assert.Equal(0x40, Arm32Firmware.EntryOffset);

            // AArch64: B start + stack prologue.
            var Arm64 = new byte[0x100];
            WriteLe32(Arm64, 0, 0x14000010u);
            WriteLe32(Arm64, 0x40, 0xA9BF7BFDu);
            WriteLe32(Arm64, 0x44, 0x910003FDu);
            WriteLe32(Arm64, 0x48, 0xD10043FFu);
            var Arm64Firmware = CpuFirmwareImage.TryParse(Arm64);
            Assert.NotNull(Arm64Firmware);
            Assert.Equal("arm64", Arm64Firmware.Architecture);
            Assert.Equal(0x40, Arm64Firmware.EntryOffset);

            // MIPS BE: lui sp / addiu sp.
            var Mips = new byte[0x100];
            WriteBe32(Mips, 0, 0x3C1D8001u);
            WriteBe32(Mips, 4, 0x27BDFF00u);
            var MipsFirmware = CpuFirmwareImage.TryParse(Mips);
            Assert.NotNull(MipsFirmware);
            Assert.Equal("mips", MipsFirmware.Architecture);
            Assert.Equal("big", MipsFirmware.Endianness);
            Assert.Equal(0x8000FF00ul, MipsFirmware.StackPointer);

            // PowerPC BE: B start + mflr/stwu prologue.
            var Ppc = new byte[0x100];
            WriteBe32(Ppc, 0, 0x48000040u);
            WriteBe32(Ppc, 0x40, 0x7C0802A6u);
            WriteBe32(Ppc, 0x44, 0x9421FFE0u);
            var PpcFirmware = CpuFirmwareImage.TryParse(Ppc);
            Assert.NotNull(PpcFirmware);
            Assert.Equal("powerpc", PpcFirmware.Architecture);
            Assert.Equal("big", PpcFirmware.Endianness);
            Assert.Equal(0x40, PpcFirmware.EntryOffset);

            // AVR: JMP reset vector.
            var Avr = new byte[0x100];
            WriteLe16(Avr, 0, 0x940C);
            WriteLe16(Avr, 2, 0x0020);
            Avr[0x40] = 0x78;
            Avr[0x41] = 0xD8;
            Avr[0x42] = 0xA2;
            Avr[0x43] = 0xFF;
            var AvrFirmware = CpuFirmwareImage.TryParse(Avr);
            Assert.NotNull(AvrFirmware);
            Assert.Equal("avr", AvrFirmware.Architecture);
            Assert.Equal(0x40, AvrFirmware.EntryOffset);
            Assert.Equal(0x40ul, AvrFirmware.EntryPoint);
        }

        [Fact]
        public void Plain_Data_Is_Not_Detected()
        {
            Assert.Null(CpuFirmwareImage.TryParse(new byte[0]));
            Assert.Null(CpuFirmwareImage.TryParse(new byte[0x200]));
            Assert.Null(CpuFirmwareImage.TryParse(Enumerable.Repeat((byte)0xFF, 0x200).ToArray()));

            var Text = Encoding.ASCII.GetBytes("hello, this is not raw cpu firmware\n" + new string('x', 200));
            Assert.Null(CpuFirmwareImage.TryParse(Text));

            for (byte Seed = 1; Seed <= 20; Seed++)
                Assert.Null(CpuFirmwareImage.TryParse(Pattern(0x200, Seed)));

            // Resource container magic (old Amazfit Bip .res/.ft) is not raw code.
            var Res = new byte[0x200];
            Encoding.ASCII.GetBytes("NERES*").CopyTo(Res, 0);
            Assert.Null(CpuFirmwareImage.TryParse(Res));
            Encoding.ASCII.GetBytes("NEZK").CopyTo(Res, 0);
            Assert.Null(CpuFirmwareImage.TryParse(Res));

            var Plugin = new NyaFsCpuFirmwarePlugin();
            Assert.False(Plugin.DetectImage(new ImageData(new byte[0x200])));
        }

        [Fact]
        public void Weak_Candidates_Are_Reported_With_Low_Confidence()
        {
            var Plugin = new NyaFsCpuFirmwarePlugin();

            // Cortex-M: valid SP + reset target, but mandatory NMI vector is missing.
            var CortexM = new byte[0x400];
            WriteLe32(CortexM, 0, 0x20001000);
            WriteLe32(CortexM, 4, 0x08000101);
            WriteLe32(CortexM, 0x2C, 0x08000131);
            CortexM[0x100] = 0x70;
            CortexM[0x101] = 0x47;
            var WeakCortexM = CpuFirmwareImage.TryParse(CortexM);
            Assert.NotNull(WeakCortexM);
            Assert.Equal("weak", WeakCortexM.Confidence);
            Assert.Equal("arm-cortex-m", WeakCortexM.Architecture);
            Assert.Equal("stm32-compatible", WeakCortexM.FamilyTag);
            Assert.Equal(0x08000101ul, WeakCortexM.EntryPoint);

            var WeakOpt = Options(Plugin, CortexM);
            Assert.Equal("weak", WeakOpt["confidence"]);
            Assert.Equal("arm-cortex-m", WeakOpt["arch"]);
            var WeakNode = Inspect("candidate.bin", CortexM, Plugin);
            Assert.Equal("cpu-firmware", WeakNode.Format);
            Assert.Contains("Candidate", WeakNode.Description);

            // RISC-V: JAL x0 to a target whose code is not a valid startup block.
            var RiscV = new byte[0x100];
            WriteLe32(RiscV, 0, 0x0400006Fu);
            WriteLe16(RiscV, 0x40, 0x0001);
            var WeakRiscV = CpuFirmwareImage.TryParse(RiscV);
            Assert.NotNull(WeakRiscV);
            Assert.Equal("weak", WeakRiscV.Confidence);
            Assert.Equal("riscv", WeakRiscV.Architecture);
            Assert.Equal(0x40, WeakRiscV.EntryOffset);

            // AArch64: reset branch to plausible code without a recognized prologue.
            var Arm64 = new byte[0x100];
            WriteLe32(Arm64, 0, 0x14000010u);
            WriteLe32(Arm64, 0x40, 0x12345678u);
            var WeakArm64 = CpuFirmwareImage.TryParse(Arm64);
            Assert.NotNull(WeakArm64);
            Assert.Equal("weak", WeakArm64.Confidence);
            Assert.Equal("arm64", WeakArm64.Architecture);

            // MIPS: only one SP setup instruction (strong requires two).
            var Mips = new byte[0x100];
            WriteBe32(Mips, 0, 0x3C1D2000u);
            var WeakMips = CpuFirmwareImage.TryParse(Mips);
            Assert.NotNull(WeakMips);
            Assert.Equal("weak", WeakMips.Confidence);
            Assert.Equal("mips", WeakMips.Architecture);

            // PowerPC: reset branch to code without a recognized prologue.
            var Ppc = new byte[0x100];
            WriteBe32(Ppc, 0, 0x48000040u);
            WriteBe32(Ppc, 0x40, 0x60000000u);
            var WeakPpc = CpuFirmwareImage.TryParse(Ppc);
            Assert.NotNull(WeakPpc);
            Assert.Equal("weak", WeakPpc.Confidence);
            Assert.Equal("powerpc", WeakPpc.Architecture);

            // AVR: JMP vector pointing outside the supplied file.
            var Avr = new byte[0x100];
            WriteLe16(Avr, 0, 0x940C);
            WriteLe16(Avr, 2, 0x2000);
            var WeakAvr = CpuFirmwareImage.TryParse(Avr);
            Assert.NotNull(WeakAvr);
            Assert.Equal("weak", WeakAvr.Confidence);
            Assert.Equal("avr", WeakAvr.Architecture);
            Assert.Equal(0x4000, WeakAvr.EntryOffset);
        }

        [Fact]
        public void Real_AmazfitBip_Firmware_IfAvailable()
        {
            var PathName = Sample("amazfit-bip-mrpostman.fw");
            if (PathName == null)
                return;

            var Raw = File.ReadAllBytes(PathName);
            var Firmware = CpuFirmwareImage.TryParse(Raw);
            Assert.NotNull(Firmware);
            Assert.Equal("arm-cortex-m", Firmware.Architecture);
            Assert.Equal("ram-resident", Firmware.FamilyTag);
            Assert.Equal(0x20000000, Firmware.LoadAddress);
            Assert.Equal(0x20009800ul, Firmware.StackPointer);
            Assert.Equal(0x200004A5ul, Firmware.EntryPoint);
            Assert.Equal(0x4A4, Firmware.EntryOffset);
            Assert.True(Firmware.Thumb);
            Assert.Equal(6, Firmware.Vectors);

            var Plugin = new NyaFsCpuFirmwarePlugin();
            var Node = Inspect("firmware.fw", Raw, Plugin);
            Assert.Equal("cpu-firmware", Node.Format);
            Assert.Contains("RAM-resident", Node.Description);
        }
    }
}
