# Raw CPU firmware detection (`image.cpu-firmware`)

`image.cpu-firmware` (aliases `cpu`, `cpu-firmware`, `baremetal`,
`firmware-arch`) is implemented in `Plugins/NyaFsMcuImage`
(`CpuFirmwareImage.cs` + `NyaFsCpuFirmwarePlugin.cs`). It identifies
headerless (raw) CPU firmware by its reset vector, exception vector table or
stack-pointer setup and reports architecture, load/entry/SP hints and
endianness in `inspect`.

It is a detection-only container plugin: it exposes no children, is read-only
(the original file still passes through `store` unchanged) and runs with low
priority (`5`) so all magic-based containers are tried first. Format selection
can be forced with `load firmware.bin all cpu`.

```text
inspect firmware.fw
load firmware.bin all cpu
```

## What is detected

| Arch (`arch=`) | Signature / evidence | Hints |
|---|---|---|
| `arm-cortex-m` | 16-word Cortex-M exception vector table at offset 0: 4-byte aligned `SP` in SRAM (`0x20000000..0x3FFFFFFF` or `0x10000000..0x100FFFFC`), Thumb `reset`/NMI/HardFault pointers, all present core vectors point into the image | `load`, `entry`, `stack`, `thumb=true`, `vectors` |
| `arm32` | Classic ARM exception vector table: 8 unconditional ARM `B` instructions at offsets `0x00..0x1C`, each target inside the image and aligned | `entry-offset` |
| `arm64` | AArch64 `B` at offset 0; target inside the image followed by a typical stack-frame prologue (`STP x29,x30,[sp,#-N]!`, `MOV x29,sp`, `SUB sp,sp,#N`) | `entry-offset` |
| `riscv` | `JAL x0, target` reset jump at offset 0 with valid 16/32-bit RISC-V code at the target (and an SP setup or CSR write in the first instructions), or `LUI/AUIPC sp` + `ADDI/ORI sp,sp` startup directly at offset 0 | `entry-offset`, `stack` |
| `mips` | MIPS `LUI sp`/`ADDIU sp,sp`/`ORI sp,sp`/`DADDIU`/`LI sp` stack setup (at offset 0 or reached by a `J`/`JAL`/`B` stub), little- or big-endian | `entry-offset`, `stack` (when directly at 0) |
| `powerpc` | PowerPC reset `B` at offset 0 jumping to a stack prologue (`mflr r0`, `stwu r1,-N(r1)`, or `lis`+`ori`/`addi` pair), big- or little-endian | `entry-offset` |
| `avr` | AVR 32-bit `JMP` reset vector at offset 0, target inside the image, non-blank code | `load=0x0`, `entry` |

Cortex-M family classification by reset-vector address range:

- `0x08000000..0x08FFFFFF` → `family=stm32-compatible` (STMs and register-level
  clones: GD32/AT32/APM32/CH32F);
- `0x10000000..0x13FFFFFF` → `family=rp2040` (RP2040 XIP flash);
- `0x20000000..0x3FFFFFFF` → `family=ram-resident` (execution from RAM, e.g.
  Amazfit Bip `.fw`);
- `0x00000000..0x003FFFFF` → `family=flash-zero` (Nordic/LPC/SAM/TI-style
  flash at zero).

The detector is deliberately conservative: a non-zero vector entry must be
odd (Thumb) and point inside the image; reset/NMI/HardFault are mandatory and
at least four core vectors must be present. Random data, zero/0xFF fill, text
and resource containers (`NERES*`, `NEZK`) are rejected.

## Examples

Real sample `private/vendor-raw/amazfit-bip-mrpostman.fw` (488,356 bytes,
public `azagramac/customFirmware-AmazfitBip`):

```text
amazfit-bip-mrpostman.fw (root)  [Unknown/cpu-firmware] 488356 bytes
  ARM Cortex-M (Thumb) (RAM-resident Cortex-M @0x20000000), load=0x20000000, entry=0x200004a5, SP=0x20009800, 6 core vectors
  arch=arm-cortex-m, family=ram-resident, endian=little, load=0x20000000, entry=0x200004a5, stack=0x20009800, thumb=true, vectors=6
```

The Allwinner `B5300` eGON dump in the test corpus also starts with a genuine
RISC-V `JAL x0` bootstrap (`entry=+0x3c8` in `CpuFirmwareImage`); normal
`inspect` still reports it as `egon` because that magic plugin has priority
110. Amazfit `.res` (`NERES*`) and `.ft` (`NEZK`) resource packages are not
parsed by this plugin.

## Tests

`NyaFsTests/CpuFirmwareTests.cs`: synthetic STM32 vector table + options/tree,
RAM-resident table and malformed tables (SP alignment, even reset, NMI,
out-of-range vectors), RISC-V reset jump / direct stack setup and corrupted
code, ARM32/ARM64/MIPS/PowerPC/AVR signatures, plain-data negatives, and the
real Amazfit Bip sample when present in the corpus.
