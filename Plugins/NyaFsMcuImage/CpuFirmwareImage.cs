using NyaFs.ImageFormat;
using System;
using System.Collections.Generic;
using System.Text;

namespace NyaFsMcuImage
{
    /// <summary>
    /// Heuristic detector for raw (headerless) CPU firmware images: ARM Cortex-M
    /// vector tables, classic ARM32 vectors, AArch64 entry branches, RISC-V reset
    /// jumps / stack setup, MIPS and PowerPC reset stubs, and AVR JMP vectors.
    /// The detector is intentionally conservative: it only reports a result when
    /// the entry/vector table and its targets are genuinely plausible.
    /// </summary>
    public sealed class CpuFirmwareImage
    {
        public string Architecture { get; private set; }
        public string Cpu { get; private set; }
        public string Family { get; private set; }
        public string FamilyTag { get; private set; }
        public string Endianness { get; private set; }
        public string Evidence { get; private set; }

        /// <summary>"strong" for a validated vector table/stub, "weak" for a candidate guess.</summary>
        public string Confidence { get; private set; }
        public bool IsWeak => Confidence == "weak";

        /// <summary>Suggested load address, or -1 when it cannot be inferred.</summary>
        public long LoadAddress { get; private set; } = -1;

        /// <summary>Entry branch target offset inside the image, or -1.</summary>
        public long EntryOffset { get; private set; } = -1;

        /// <summary>Absolute entry address when <see cref="LoadAddress"/> is known.</summary>
        public ulong EntryPoint { get; private set; }

        public bool HasStackPointer { get; private set; }
        public ulong StackPointer { get; private set; }
        public bool Thumb { get; private set; }
        public int Vectors { get; private set; }

        private CpuFirmwareImage(string Architecture, string Cpu, string Family, string FamilyTag,
            string Endianness, string Evidence, string Confidence = "strong")
        {
            this.Architecture = Architecture;
            this.Cpu = Cpu;
            this.Family = Family;
            this.FamilyTag = FamilyTag;
            this.Endianness = Endianness;
            this.Evidence = Evidence;
            this.Confidence = Confidence;
        }

        public static bool Detect(byte[] Data) => TryParse(Data) != null;

        public static CpuFirmwareImage TryParse(byte[] Data) =>
            (Data == null) ? null : TryParse(new ImageData(Data));

        public static CpuFirmwareImage TryParse(ImageData Image)
        {
            if (Image == null || Image.Length < 0x40)
                return null;

            try
            {
                return TryArmCortexM(Image)
                    ?? TryArm32(Image)
                    ?? TryArm64(Image)
                    ?? TryRiscV(Image)
                    ?? TryMips(Image)
                    ?? TryPowerPc(Image)
                    ?? TryAvr(Image)
                    ?? TryArmCortexMWeak(Image)
                    ?? TryArm32Weak(Image)
                    ?? TryArm64Weak(Image)
                    ?? TryRiscVWeak(Image)
                    ?? TryMipsWeak(Image)
                    ?? TryPowerPcWeak(Image)
                    ?? TryAvrWeak(Image);
            }
            catch
            {
                return null;
            }
        }

        private static bool ClassifyCortexMBase(uint Reset, out uint Base, out string Family, out string FamilyTag)
        {
            if (Reset >= 0x08000000u && Reset < 0x09000000u)
            {
                Base = 0x08000000u;
                Family = "STM32-compatible flash @0x08000000 (GD32/AT32/APM32/CH32F)";
                FamilyTag = "stm32-compatible";
                return true;
            }
            if (Reset >= 0x10000000u && Reset < 0x14000000u)
            {
                Base = 0x10000000u;
                Family = "XIP flash @0x10000000 (RP2040 / LPC43xx SPIFI)";
                FamilyTag = "xip-flash";
                return true;
            }
            if (Reset >= 0x20000000u && Reset < 0x40000000u)
            {
                Base = 0x20000000u;
                Family = "RAM-resident Cortex-M @0x20000000";
                FamilyTag = "ram-resident";
                return true;
            }
            if (Reset < 0x00400000u)
            {
                Base = 0;
                Family = "Cortex-M flash @0x00000000 (Nordic/LPC/SAM/TI-compatible)";
                FamilyTag = "flash-zero";
                return true;
            }

            Base = 0;
            Family = null;
            FamilyTag = null;
            return false;
        }

        private static bool IsCortexMSp(uint Sp) =>
            ((Sp & 3) == 0) &&
            ((Sp >= 0x20000000u && Sp <= 0x3FFFFFFCu) ||
             (Sp >= 0x10000000u && Sp <= 0x100FFFFCu));

        private static CpuFirmwareImage TryArmCortexM(ImageData Image)
        {
            long Len = Image.Length;
            if (Len < 0x40)
                return null;

            uint Sp = Image.ReadUInt32(0);
            uint Reset = Image.ReadUInt32(4);
            if (!IsCortexMSp(Sp))
                return null;

            if ((Reset & 1) == 0)
                return null;

            if (!ClassifyCortexMBase(Reset, out uint Base, out string Family, out string FamilyTag))
                return null;

            long EntryOffset = (long)(Reset & ~1u) - Base;
            if (EntryOffset < 0x20 || EntryOffset + 4 > Len)
                return null;

            byte[] EntryCode = Image.ReadArray(EntryOffset, Math.Min(8, Len - EntryOffset));
            bool AnyNonBlank = false;
            foreach (var B in EntryCode)
                if (B != 0 && B != 0xFF) { AnyNonBlank = true; break; }
            if (!AnyNonBlank)
                return null;

            int ValidVectors = 0;
            for (int I = 1; I < 16; I++)
            {
                if (I == 7 || I == 8 || I == 9 || I == 10 || I == 12 || I == 13)
                    continue;

                uint Vector = Image.ReadUInt32(I * 4);
                if (Vector == 0)
                {
                    // Reset, NMI and HardFault are mandatory.
                    if (I <= 3)
                        return null;
                    continue;
                }

                if ((Vector & 1) == 0)
                    return null;

                uint Target = Vector & ~1u;
                if (Target < Base)
                    return null;

                long Offset = (long)Target - Base;
                if (Offset < 0x20 || Offset + 2 > Len)
                    return null;

                ValidVectors++;
            }

            if (ValidVectors < 4)
                return null;

            return new CpuFirmwareImage("arm-cortex-m", "ARM Cortex-M (Thumb)", Family, FamilyTag,
                "little", "ARM Cortex-M exception vector table (SP + reset/NMI/HardFault)")
            {
                LoadAddress = Base,
                EntryOffset = EntryOffset,
                EntryPoint = Reset,
                HasStackPointer = true,
                StackPointer = Sp,
                Thumb = true,
                Vectors = ValidVectors
            };
        }

        private static CpuFirmwareImage TryArm32(ImageData Image)
        {
            long Len = Image.Length;
            if (Len < 0x40)
                return null;

            foreach (var BigEndian in new[] { false, true })
            {
                bool Ok = true;
                long FirstTarget = 0;
                for (int I = 0; I < 8; I++)
                {
                    uint W = Read32(Image, I * 4, BigEndian);
                    if ((W >> 24) != 0xEAu)
                    {
                        Ok = false;
                        break;
                    }

                    int Imm = (int)(W & 0xFFFFFFu);
                    if ((Imm & 0x800000) != 0)
                        Imm |= unchecked((int)0xFF000000);

                    long Target = (long)Imm * 4 + 8;
                    if (Target < 0x20 || Target + 4 > Len || (Target & 3) != 0)
                    {
                        Ok = false;
                        break;
                    }

                    uint Code = Read32(Image, Target, BigEndian);
                    if (Code == 0 || Code == 0xFFFFFFFFu)
                    {
                        Ok = false;
                        break;
                    }

                    if (I == 0)
                        FirstTarget = Target;
                }

                if (!Ok)
                    continue;

                return new CpuFirmwareImage("arm32", "ARM32 (A/R profile)", "Classic ARM exception vectors",
                    "arm-classic", BigEndian ? "big" : "little", "8 unconditional ARM branches at offsets 0x00..0x1C")
                {
                    EntryOffset = FirstTarget
                };
            }

            return null;
        }

        private static CpuFirmwareImage TryArm64(ImageData Image)
        {
            long Len = Image.Length;
            if (Len < 0x40)
                return null;

            uint W0 = Image.ReadUInt32(0);
            if ((W0 & 0xFC000000u) != 0x14000000u)
                return null;

            int Imm = (int)(W0 & 0x03FFFFFFu);
            if ((Imm & 0x02000000) != 0)
                Imm |= unchecked((int)0xFC000000);

            long Target = (long)Imm * 4;
            if (Target < 0x20 || Target + 16 > Len || (Target & 3) != 0)
                return null;

            bool Prologue = false;
            int Words = (int)Math.Min(12, (Len - Target) / 4);
            for (int I = 0; I < Words; I++)
            {
                uint W = Image.ReadUInt32(Target + I * 4);
                // STP xN, xM, [sp, #-imm]! (64-bit pre-index)
                if ((W & 0xFFC00000u) == 0xA9800000u)
                    Prologue = true;
                // MOV x29, sp
                if (W == 0x910003FDu)
                    Prologue = true;
                // SUB sp, sp, #imm
                if ((W & 0xFFC003FFu) == 0xD10003FFu)
                    Prologue = true;
            }

            if (!Prologue)
                return null;

            return new CpuFirmwareImage("arm64", "ARM64 (AArch64)", "AArch64 raw firmware",
                "aarch64", "little", "AArch64 branch at 0x0 followed by a stack-frame prologue")
            {
                EntryOffset = Target
            };
        }

        private static CpuFirmwareImage TryRiscV(ImageData Image)
        {
            long Len = Image.Length;
            if (Len < 0x40)
                return null;

            foreach (var BigEndian in new[] { false, true })
            {
                uint W0 = Read32(Image, 0, BigEndian);
                string Endian = BigEndian ? "big" : "little";

                // JAL x0, offset (reset jump)
                if ((W0 & 0x7Fu) == 0x6Fu && ((W0 >> 7) & 0x1Fu) == 0)
                {
                    int Imm = DecodeRiscVJImm(W0);
                    if (Imm >= 4 && (Imm & 1) == 0 && Imm + 32 <= Len)
                    {
                        long Target = Imm;
                        if (ScanRiscVStartup(Image, Target, BigEndian, out bool HasStartup) && HasStartup)
                        {
                            var Result = new CpuFirmwareImage("riscv", "RISC-V", "RISC-V bare-metal",
                                "riscv-baremetal", Endian, "RISC-V reset jump (JAL x0) at offset 0")
                            {
                                EntryOffset = Target
                            };
                            if (TryDecodeRiscVStack(Image, Target, BigEndian, out uint Sp))
                            {
                                Result.HasStackPointer = true;
                                Result.StackPointer = Sp;
                            }
                            return Result;
                        }
                    }
                }

                // LUI sp, hi ; ADDI/ORI sp, sp, lo
                if (((W0 & 0xFFFu) == 0x137u || (W0 & 0xFFFu) == 0x117u) && Len >= 0x40)
                {
                    uint W1 = Read32(Image, 4, BigEndian);
                    bool Addi = (W1 & 0x000FFFFFu) == 0x00010113u;
                    bool Ori = (W1 & 0x000FFFFFu) == 0x00016113u;
                    bool Auipc = (W0 & 0xFFFu) == 0x117u;
                    if ((Addi || Ori) && ValidateRiscVCode(Image, 8, 8, BigEndian, out _))
                    {
                        var Result = new CpuFirmwareImage("riscv", "RISC-V", "RISC-V bare-metal",
                            "riscv-baremetal", Endian, "RISC-V stack-pointer setup at offset 0")
                        {
                            EntryOffset = 0
                        };

                        if (!Auipc)
                        {
                            uint Hi = W0 & 0xFFFFF000u;
                            int Lo = Ori ? (int)((W1 >> 20) & 0xFFFu) : SignExtend12((W1 >> 20) & 0xFFFu);
                            uint Sp = unchecked(Hi + (uint)Lo);
                            if (Sp != 0)
                            {
                                Result.HasStackPointer = true;
                                Result.StackPointer = Sp;
                            }
                        }
                        return Result;
                    }
                }
            }

            return null;
        }

        private static bool TryDecodeRiscVStack(ImageData Image, long Pos, bool BigEndian, out uint Sp)
        {
            Sp = 0;
            if (Pos + 8 > Image.Length)
                return false;

            uint W0 = Read32(Image, Pos, BigEndian);
            if ((W0 & 0xFFFu) != 0x137u)
                return false;

            uint W1 = Read32(Image, Pos + 4, BigEndian);
            bool Addi = (W1 & 0x000FFFFFu) == 0x00010113u;
            bool Ori = (W1 & 0x000FFFFFu) == 0x00016113u;
            if (!Addi && !Ori)
                return false;

            uint Hi = W0 & 0xFFFFF000u;
            int Lo = Ori ? (int)((W1 >> 20) & 0xFFFu) : SignExtend12((W1 >> 20) & 0xFFFu);
            Sp = unchecked(Hi + (uint)Lo);
            return Sp != 0;
        }

        private static int DecodeRiscVJImm(uint W)
        {
            int Imm = (int)(((W >> 31) & 1u) << 20)
                    | (int)(((W >> 12) & 0xFFu) << 12)
                    | (int)(((W >> 20) & 1u) << 11)
                    | (int)(((W >> 21) & 0x3FFu) << 1);
            if ((Imm & 0x100000) != 0)
                Imm |= unchecked((int)0xFFE00000);
            return Imm;
        }

        private static bool ScanRiscVStartup(ImageData Image, long Start, bool BigEndian, out bool HasStartup)
        {
            HasStartup = false;
            long Pos = Start;
            int Valid = 0;

            for (int I = 0; I < 16; I++)
            {
                if (Pos + 2 > Image.Length)
                    break;

                uint H = BigEndian ? Image.ReadUInt16BE(Pos) : Image.ReadUInt16(Pos);
                uint Low = H & 3u;
                if (Low == 0)
                    break;

                if (Low == 1u || Low == 2u)
                {
                    // Compressed instruction: C.ADDI16SP / C.LUI (rd = sp/x2) are startup hints.
                    uint Q = H >> 13;
                    uint Crd = 8u + ((H >> 2) & 7u);
                    if (Q == 3u && Crd == 2u) // c.addi16sp
                        HasStartup = true;
                    if (Q == 3u && ((H >> 7) & 0x1Fu) == 2u && ((H >> 12) & 1u) != 0) // c.lui sp
                        HasStartup = true;
                    Valid++;
                    Pos += 2;
                    continue;
                }

                if (Pos + 4 > Image.Length)
                    break;

                uint W = Read32(Image, Pos, BigEndian);
                if ((W & 0x1Fu) == 0x1Fu)
                    break;

                uint Op = W & 0x7Fu;
                uint Rd = (W >> 7) & 0x1Fu;
                uint Func3 = (W >> 12) & 7u;
                // LUI/AUIPC sp, ... or ADDI/ORI/ANDI sp, ...
                if ((Op == 0x37u || Op == 0x17u) && Rd == 2)
                    HasStartup = true;
                if (Op == 0x13u && Rd == 2 && (Func3 == 0u || Func3 == 6u || Func3 == 7u))
                    HasStartup = true;
                // CSR write (csrrw/csrrs/csrrc) is typical early boot code (e.g. mtvec setup).
                if (Op == 0x73u && Func3 != 0u && Func3 != 4u)
                    HasStartup = true;

                Valid++;
                Pos += 4;
            }

            return Valid >= 8;
        }

        private static bool ValidateRiscVCode(ImageData Image, long Start, int Instructions, bool BigEndian, out long End)
        {
            End = Start;
            long Pos = Start;
            for (int I = 0; I < Instructions; I++)
            {
                if (Pos + 2 > Image.Length)
                    return false;

                uint H = BigEndian ? Image.ReadUInt16BE(Pos) : Image.ReadUInt16(Pos);
                uint Low = H & 3u;
                if (Low == 3u)
                {
                    if (Pos + 4 > Image.Length)
                        return false;
                    uint W = Read32(Image, Pos, BigEndian);
                    if ((W & 0x1Fu) == 0x1Fu) // reserved >32-bit encoding
                        return false;
                    Pos += 4;
                }
                else if (Low == 1u || Low == 2u)
                {
                    Pos += 2;
                }
                else
                {
                    return false;
                }
            }

            End = Pos;
            return true;
        }

        private static CpuFirmwareImage TryMips(ImageData Image)
        {
            long Len = Image.Length;
            if (Len < 0x40)
                return null;

            foreach (var BigEndian in new[] { true, false })
            {
                long Start = 0;
                uint W0 = Read32(Image, 0, BigEndian);

                if (IsMipsSpSetup(W0))
                {
                    Start = 0;
                }
                else if ((W0 >> 26) == 2u || (W0 >> 26) == 3u) // J / JAL
                {
                    long Target = (long)((W0 & 0x03FFFFFFu) << 2);
                    if (Target < 0x20 || Target + 16 > Len || (Target & 3) != 0)
                        continue;
                    Start = Target;
                }
                else if ((W0 & 0xFFFF0000u) == 0x10000000u) // B (BEQ $0,$0,imm)
                {
                    int Off = (short)(W0 & 0xFFFFu);
                    long Target = 4 + (long)Off * 4;
                    if (Target < 0x20 || Target + 16 > Len || (Target & 3) != 0)
                        continue;
                    Start = Target;
                }
                else
                    continue;

                int SpOps = 0;
                int Words = (int)Math.Min(8, (Len - Start) / 4);
                for (int I = 0; I < Words; I++)
                {
                    uint W = Read32(Image, Start + I * 4, BigEndian);
                    if (IsMipsSpSetup(W))
                        SpOps++;
                }

                if (SpOps < 2)
                    continue;

                var Result = new CpuFirmwareImage("mips", BigEndian ? "MIPS (big-endian)" : "MIPS (little-endian)",
                    "MIPS bare-metal", "mips-baremetal", BigEndian ? "big" : "little",
                    "MIPS stack-pointer setup sequence")
                {
                    EntryOffset = Start
                };

                if (Start == 0 && TryDecodeMipsStack(Image, BigEndian, out uint Sp))
                {
                    Result.HasStackPointer = true;
                    Result.StackPointer = Sp;
                }

                return Result;
            }

            return null;
        }

        private static bool IsMipsSpSetup(uint W)
        {
            uint Op = W >> 26;
            uint Rs = (W >> 21) & 0x1Fu;
            uint Rt = (W >> 16) & 0x1Fu;

            // LUI sp, imm
            if (Op == 0x0Fu && Rs == 0 && Rt == 29)
                return true;
            // ADDIU / ORI sp, sp, imm
            if ((Op == 0x09u || Op == 0x0Du) && Rs == 29 && Rt == 29)
                return true;
            // DADDIU sp, sp, imm (MIPS64)
            if (Op == 0x19u && Rs == 29 && Rt == 29)
                return true;
            // LI sp, imm (ADDIU sp, zero, imm)
            if (Op == 0x09u && Rs == 0 && Rt == 29)
                return true;
            return false;
        }

        private static bool TryDecodeMipsStack(ImageData Image, bool BigEndian, out uint Sp)
        {
            Sp = 0;
            if (Image.Length < 8)
                return false;

            uint W0 = Read32(Image, 0, BigEndian);
            uint W1 = Read32(Image, 4, BigEndian);
            if ((W0 >> 26) != 0x0Fu || ((W0 >> 21) & 0x1Fu) != 0 || ((W0 >> 16) & 0x1Fu) != 29)
                return false;

            uint Op1 = W1 >> 26;
            uint Rs1 = (W1 >> 21) & 0x1Fu;
            uint Rt1 = (W1 >> 16) & 0x1Fu;
            if (!((Op1 == 0x09u || Op1 == 0x0Du) && Rs1 == 29 && Rt1 == 29))
                return false;

            uint Hi = (W0 & 0xFFFFu) << 16;
            int Lo = (short)(W1 & 0xFFFFu);
            Sp = unchecked(Hi + (uint)Lo);
            return Sp != 0;
        }

        private static CpuFirmwareImage TryPowerPc(ImageData Image)
        {
            long Len = Image.Length;
            if (Len < 0x40)
                return null;

            foreach (var BigEndian in new[] { true, false })
            {
                uint W0 = Read32(Image, 0, BigEndian);
                if ((W0 >> 26) != 18u) // B / BL
                    continue;
                if ((W0 & 2u) != 0) // absolute branch (AA) is not a normal reset vector
                    continue;

                int Li = (int)(W0 & 0x03FFFFFCu);
                if ((Li & 0x02000000) != 0)
                    Li |= unchecked((int)0xFC000000);

                long Target = Li;
                if (Target < 0x20 || Target + 16 > Len || (Target & 3) != 0)
                    continue;

                bool Prologue = false;
                int Words = (int)Math.Min(12, (Len - Target) / 4);
                for (int I = 0; I < Words && !Prologue; I++)
                {
                    uint W = Read32(Image, Target + I * 4, BigEndian);
                    if (W == 0x7C0802A6u) // mflr r0
                        Prologue = true;
                    else if ((W & 0xFFFF0000u) == 0x94210000u) // stwu r1, -N(r1)
                        Prologue = true;
                    else if ((W & 0xFFFF0000u) == 0x3C000000u) // lis rD, imm (rA = 0)
                    {
                        uint Rd = (W >> 16) & 0x1Fu;
                        for (int J = I + 1; J < Math.Min(Words, I + 5); J++)
                        {
                            uint W2 = Read32(Image, Target + J * 4, BigEndian);
                            uint Op2 = W2 >> 26;
                            uint Ra2 = (W2 >> 16) & 0x1Fu;
                            uint Rs2 = (W2 >> 21) & 0x1Fu;
                            if ((Op2 == 24u || Op2 == 14u) && Ra2 == Rd && (Op2 == 24u || Rs2 == Rd))
                            {
                                Prologue = true;
                                break;
                            }
                        }
                    }
                }

                if (!Prologue)
                    continue;

                return new CpuFirmwareImage("powerpc", BigEndian ? "PowerPC (big-endian)" : "PowerPC (little-endian)",
                    "PowerPC bare-metal", "powerpc-baremetal", BigEndian ? "big" : "little",
                    "PowerPC reset branch followed by a stack-frame prologue")
                {
                    EntryOffset = Target
                };
            }

            return null;
        }

        private static CpuFirmwareImage TryAvr(ImageData Image)
        {
            long Len = Image.Length;
            if (Len < 0x40)
                return null;

            uint W0 = Image.ReadUInt16(0);
            if ((W0 & 0xFE0Eu) != 0x940Cu) // JMP
                return null;

            uint W1 = Image.ReadUInt16(2);
            uint WordAddress = ((W0 & 0x1F0u) << 13) | ((W0 & 1u) << 16) | W1;
            long Target = (long)WordAddress * 2;
            if (Target < 4 || Target + 2 > Len)
                return null;

            byte[] Code = Image.ReadArray(Target, Math.Min(4, Len - Target));
            bool AnyNonBlank = false;
            foreach (var B in Code)
                if (B != 0 && B != 0xFF) { AnyNonBlank = true; break; }
            if (!AnyNonBlank)
                return null;

            return new CpuFirmwareImage("avr", "AVR 8-bit", "AVR (ATmega/ATtiny)", "avr",
                "little", "AVR reset JMP vector at offset 0")
            {
                LoadAddress = 0,
                EntryOffset = Target,
                EntryPoint = (ulong)Target
            };
        }

        private static CpuFirmwareImage TryArmCortexMWeak(ImageData Image)
        {
            long Len = Image.Length;
            if (Len < 0x20)
                return null;

            uint Sp = Image.ReadUInt32(0);
            uint Reset = Image.ReadUInt32(4);
            if (!IsCortexMSp(Sp))
                return null;

            if (!ClassifyCortexMBase(Reset, out uint Base, out string Family, out string FamilyTag))
                return null;

            if (Reset < 0x20)
                return null;

            long EntryOffset = (long)(Reset & ~1u) - Base;
            bool EntryInFile = EntryOffset >= 0x20 && EntryOffset + 2 <= Len;

            int ValidVectors = 0;
            int Words = (int)Math.Min(16, Len / 4);
            for (int I = 1; I < Words; I++)
            {
                if (I == 7 || I == 8 || I == 9 || I == 10 || I == 12 || I == 13)
                    continue;

                uint Vector = Image.ReadUInt32(I * 4);
                if (Vector == 0 || (Vector & 1) == 0)
                    continue;

                uint Target = Vector & ~1u;
                if (Target < Base)
                    continue;

                long Offset = (long)Target - Base;
                if (Offset >= 0 && Offset + 2 <= Len)
                    ValidVectors++;
            }

            if (!EntryInFile && ValidVectors == 0)
                return null;

            return new CpuFirmwareImage("arm-cortex-m", "ARM Cortex-M (Thumb)", Family, FamilyTag,
                "little", "weak ARM Cortex-M candidate (SP + reset address range)", "weak")
            {
                LoadAddress = Base,
                EntryOffset = EntryOffset,
                EntryPoint = Reset,
                HasStackPointer = true,
                StackPointer = Sp,
                Thumb = (Reset & 1) != 0,
                Vectors = ValidVectors
            };
        }

        private static CpuFirmwareImage TryArm32Weak(ImageData Image)
        {
            long Len = Image.Length;
            if (Len < 0x20)
                return null;

            foreach (var BigEndian in new[] { false, true })
            {
                uint W = Read32(Image, 0, BigEndian);
                if ((W >> 24) != 0xEAu)
                    continue;

                int Imm = (int)(W & 0xFFFFFFu);
                if ((Imm & 0x800000) != 0)
                    Imm |= unchecked((int)0xFF000000);

                long Target = (long)Imm * 4 + 8;
                if (Target < 0x10 || Target + 4 > Len || (Target & 3) != 0)
                    continue;

                uint Code = Read32(Image, Target, BigEndian);
                if (Code == 0 || Code == 0xFFFFFFFFu)
                    continue;

                return new CpuFirmwareImage("arm32", "ARM32 (A/R profile)", "Classic ARM exception vectors",
                    "arm-classic", BigEndian ? "big" : "little",
                    "weak ARM32 candidate (reset B to plausible code)", "weak")
                {
                    EntryOffset = Target
                };
            }

            return null;
        }

        private static CpuFirmwareImage TryArm64Weak(ImageData Image)
        {
            long Len = Image.Length;
            if (Len < 0x20)
                return null;

            uint W0 = Image.ReadUInt32(0);
            if ((W0 & 0xFC000000u) != 0x14000000u)
                return null;

            int Imm = (int)(W0 & 0x03FFFFFFu);
            if ((Imm & 0x02000000) != 0)
                Imm |= unchecked((int)0xFC000000);

            long Target = (long)Imm * 4;
            if (Target < 0x10 || Target + 4 > Len || (Target & 3) != 0)
                return null;

            uint Code = Image.ReadUInt32(Target);
            if (Code == 0 || Code == 0xFFFFFFFFu)
                return null;

            return new CpuFirmwareImage("arm64", "ARM64 (AArch64)", "AArch64 raw firmware",
                "aarch64", "little", "weak AArch64 candidate (reset branch to plausible code)", "weak")
            {
                EntryOffset = Target
            };
        }

        private static CpuFirmwareImage TryRiscVWeak(ImageData Image)
        {
            long Len = Image.Length;
            if (Len < 0x20)
                return null;

            foreach (var BigEndian in new[] { false, true })
            {
                string Endian = BigEndian ? "big" : "little";
                uint W0 = Read32(Image, 0, BigEndian);

                if ((W0 & 0x7Fu) == 0x6Fu)
                {
                    uint Rd = (W0 >> 7) & 0x1Fu;
                    if (Rd == 0 || Rd == 1)
                    {
                        int Imm = DecodeRiscVJImm(W0);
                        if (Imm >= 4 && (Imm & 1) == 0 && Imm + 2 <= Len)
                        {
                            uint H = BigEndian ? Image.ReadUInt16BE(Imm) : Image.ReadUInt16(Imm);
                            if ((H & 3u) != 0 && H != 0xFFFFu)
                            {
                                return new CpuFirmwareImage("riscv", "RISC-V", "RISC-V bare-metal",
                                    "riscv-baremetal", Endian, "weak RISC-V candidate (JAL reset jump)", "weak")
                                {
                                    EntryOffset = Imm
                                };
                            }
                        }
                    }
                }

                if ((W0 & 0xFFFu) == 0x137u || (W0 & 0xFFFu) == 0x117u)
                {
                    uint H1 = BigEndian ? Image.ReadUInt16BE(4) : Image.ReadUInt16(4);
                    if ((H1 & 3u) != 0 && H1 != 0xFFFFu)
                    {
                        var Result = new CpuFirmwareImage("riscv", "RISC-V", "RISC-V bare-metal",
                            "riscv-baremetal", Endian, "weak RISC-V candidate (SP setup at offset 0)", "weak")
                        {
                            EntryOffset = 0
                        };
                        if (TryDecodeRiscVStack(Image, 0, BigEndian, out uint Sp))
                        {
                            Result.HasStackPointer = true;
                            Result.StackPointer = Sp;
                        }
                        return Result;
                    }
                }
            }

            return null;
        }

        private static bool TryMipsEntryTarget(uint W0, long Len, out long Target)
        {
            Target = 0;
            if ((W0 >> 26) == 2u || (W0 >> 26) == 3u)
            {
                Target = (long)((W0 & 0x03FFFFFFu) << 2);
                return Target >= 0x10 && Target + 4 <= Len && (Target & 3) == 0;
            }
            if ((W0 & 0xFFFF0000u) == 0x10000000u)
            {
                int Off = (short)(W0 & 0xFFFFu);
                Target = 4 + (long)Off * 4;
                return Target >= 0x10 && Target + 4 <= Len && (Target & 3) == 0;
            }
            return false;
        }

        private static CpuFirmwareImage TryMipsWeak(ImageData Image)
        {
            long Len = Image.Length;
            if (Len < 0x20)
                return null;

            foreach (var BigEndian in new[] { true, false })
            {
                long Start;
                uint W0 = Read32(Image, 0, BigEndian);
                if (IsMipsSpSetup(W0))
                    Start = 0;
                else if (!TryMipsEntryTarget(W0, Len, out Start))
                    continue;

                bool AnySp = false;
                int Words = (int)Math.Min(8, (Len - Start) / 4);
                for (int I = 0; I < Words; I++)
                {
                    if (IsMipsSpSetup(Read32(Image, Start + I * 4, BigEndian)))
                    {
                        AnySp = true;
                        break;
                    }
                }
                if (!AnySp)
                    continue;

                var Result = new CpuFirmwareImage("mips",
                    BigEndian ? "MIPS (big-endian)" : "MIPS (little-endian)",
                    "MIPS bare-metal", "mips-baremetal", BigEndian ? "big" : "little",
                    "weak MIPS candidate (single SP setup or reset stub)", "weak")
                {
                    EntryOffset = Start
                };

                if (Start == 0 && TryDecodeMipsStack(Image, BigEndian, out uint Sp))
                {
                    Result.HasStackPointer = true;
                    Result.StackPointer = Sp;
                }
                return Result;
            }

            return null;
        }

        private static CpuFirmwareImage TryPowerPcWeak(ImageData Image)
        {
            long Len = Image.Length;
            if (Len < 0x20)
                return null;

            foreach (var BigEndian in new[] { true, false })
            {
                uint W0 = Read32(Image, 0, BigEndian);
                if ((W0 >> 26) != 18u || (W0 & 2u) != 0)
                    continue;

                int Li = (int)(W0 & 0x03FFFFFCu);
                if ((Li & 0x02000000) != 0)
                    Li |= unchecked((int)0xFC000000);

                long Target = Li;
                if (Target < 0x10 || Target + 4 > Len || (Target & 3) != 0)
                    continue;

                uint Code = Read32(Image, Target, BigEndian);
                if (Code == 0 || Code == 0xFFFFFFFFu)
                    continue;

                return new CpuFirmwareImage("powerpc",
                    BigEndian ? "PowerPC (big-endian)" : "PowerPC (little-endian)",
                    "PowerPC bare-metal", "powerpc-baremetal", BigEndian ? "big" : "little",
                    "weak PowerPC candidate (reset branch to plausible code)", "weak")
                {
                    EntryOffset = Target
                };
            }

            return null;
        }

        private static CpuFirmwareImage TryAvrWeak(ImageData Image)
        {
            long Len = Image.Length;
            if (Len < 0x10)
                return null;

            uint W0 = Image.ReadUInt16(0);
            if ((W0 & 0xFE0Eu) != 0x940Cu)
                return null;

            uint W1 = Image.ReadUInt16(2);
            uint WordAddress = ((W0 & 0x1F0u) << 13) | ((W0 & 1u) << 16) | W1;
            long Target = (long)WordAddress * 2;

            return new CpuFirmwareImage("avr", "AVR 8-bit", "AVR (ATmega/ATtiny)", "avr",
                "little", "weak AVR candidate (reset JMP vector)", "weak")
            {
                LoadAddress = 0,
                EntryOffset = Target,
                EntryPoint = (ulong)Target
            };
        }

        private static uint Read32(ImageData Image, long Offset, bool BigEndian) =>
            BigEndian ? Image.ReadUInt32BE(Offset) : Image.ReadUInt32(Offset);

        private static int SignExtend12(uint Value)
        {
            int Res = (int)(Value & 0xFFFu);
            if ((Res & 0x800) != 0)
                Res |= unchecked((int)0xFFFFF000);
            return Res;
        }

        public override string ToString()
        {
            var Sb = new StringBuilder();
            Sb.Append(Cpu);
            if (!String.IsNullOrEmpty(Family))
                Sb.Append(" — ").Append(Family);
            return Sb.ToString();
        }
    }
}
