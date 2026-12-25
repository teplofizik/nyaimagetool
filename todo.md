# TODO / backlog

Источник идей: разбор OFRAK (2026-12-01, https://github.com/redballoonsecurity/ofrak).
Память проекта: `plans/plan-0019`, `plans/plan-0020`, `decisions/dec-0011`.

## OFRAK-производные

### P1. NAND OOB/ECC эвристики (сделано; ждёт реальных дампов)
- [x] `NyaFsNand`: классификация OOB — `ALL_FF`, `ECC_ONLY` (Linux MTD large-page:
      `[0,40)` erased, `[40,64)` = 8×3 Hamming), `TAGGED` (YAFFS2 `FF 55` + 16B LE),
      `MIXED`.
- [x] small-page OOB (≤16 байт): byte 5 = bad-block marker, строгий порог FF вне BBM.
- [x] exact Linux MTD soft-Hamming verify по 256-байтным секторам
      (`ecc_sw_hamming_calculate`) как сигнал геометрии; сверено с C-референсом.
- [x] YAFFS2 `n_bytes` sanity при выборе `(page, oob)`.
- [x] `nandinfo`: OOB class, ECC `valid/checked`.
- [x] Тесты: large-page (2048+64) valid/broken Hamming, YAFFS2 (2048+64),
      small-page (512+16); существующие NandTests (OOB=0xFF) не ломаются.
- [ ] Проверить на реальных дампах (BCH/иные layout'ы) — нужно 2-3 образца.

### P2. UF2 и Intel HEX (read-only)
- [x] `image.uf2` — 512-байтные блоки (`UF2\n`), payload, target address, family;
      сборка `firmware.bin` по адресам, пропуски `0xFF`.
- [x] `image.ihex` — записи Intel HEX (00/01/02/03/04/05), проверка CRC,
      сборка `firmware.bin`, `entry`.
- [x] Тесты `NyaFsTests/McuImageTests.cs` (UF2/IHEX round-trip, битые магии/CRC).
- [x] Пропагация в `nyaimagetool` (проект + sln + tests csproj; 1.8.8, коммит `7e8010f`).

### P3. Analyzer-атрибуты в `inspect` (сделано)
- [x] entropy / strings / magic по ресурсу: `inspect --analyze`, `--entropy`,
      `--strings`, `--magic` (`BlobAnalyzer`, сэмпл ≤16 МиБ).
- [x] Тесты `NyaFsTests/BlobAnalyzerTests.cs` (энтропия, строки, magic, CLI).

### P4. UEFI FV/FFS (read-only, при появлении корпуса)
- [ ] Firmware Volume / FFS / sections; OFRAK зовёт `uefiextract`, мы можем нативно.
- [ ] Отложено до реального образца.

Не берём: rar/7z/apk, TRX (уже `NyaFsTrx`), SquashFS (наш шире: 1.x–4.0, LE/BE,
writer), GUI/async/дизассемблеры.

## Хэши образов и файлов (верификация)
- [x] Команда `hash`:
  - [x] файл на диске / образ (потоково, буфер 1 МиБ);
  - [x] файл/каталог внутри загруженного образа (`File.Content`, raw-байты);
  - [x] алгоритмы: SHA-256 (default), MD5, SHA-1.
- [x] Вывод `<hex>  <path>` (совместим с `sha256sum`).
- [x] `hash verify <manifest>` и `hash fs verify <manifest>`; алгоритм по длине хэша.
- [x] Опционально: `sha256` в `inspect` (`--hash[=algo]`) и `ls --hash[=algo]`.
- [x] Тесты `NyaFsTests/HashTests.cs` (local/FS verify, рекурсия).
- [ ] Прогон на реальном >2 ГБ образе (стриминг уже есть; низкий приоритет).
- [x] Пропагация в `nyaimagetool` (1.8.8, коммит `7e8010f`).

## U-Boot / Android (из plan-0011)
- [x] U-Boot environment: `crc32` + NUL-separated `key=value`, read/write
      (`whats-env.bin` — реальный образец; `image.env`).
- [x] Raw ARM64/RISC-V Linux `Image` (magic `ARM\x64` @0x38) и `Image.gz`
      (`openwrt/...-imx8m-kernel.bin` — реальный образец).
- [x] Legacy uImage: standalone(1)/firmware(5)/script(6)/filesystem(7)/kernel_noload(14)
      — это отдельные payload'ы, маппинг в kernel не нужен; detect + payload работают.
      Опционально осталось чтение `.scr` как файла.
- [x] Android boot header v4 и `vendor_boot` (`VNDRBOOT`), reader + writer.
- [x] FIT: свойство `script` (FIT boot script) в `FitPlugin.GetImages`.

## Ждут образцов / корпуса
- [ ] NAND с BCH/иными layout'ами — проверить P1 на 2-3 реальных дампах.
- [ ] UEFI FV/FFS (P4) — нужен реальный BIOS/OVMF.
- [ ] i.MX NAND FCB/DBBT (plan-0017) — нужен i.MX6/7 NAND-дамп.
- [ ] Bootloader mkimage типы (plan-0012) — нужны образцы.
- [ ] DJI xV4 / Android OTA `system.new.dat.br` (plan-0016).

## Bootloaders (BB / ZYNQ)
- [x] TI MLO (`BB/ref/MLO`): GP header (`size=0x40`, `addr=0x0C`) + `CHSETTINGS`
      @0x14, second header @0x40, ARM SPL code @0x20B, U-Boot SPL strings
      @0x14CE8; `u-boot.img` — обычный legacy uImage.
- [x] `image.ti-mlo` read-only parser (GP header + CHSETTINGS + SPL payload); tests `TiMloTests.cs`; real `BB/ref/MLO` -> U-Boot SPL 2013.04, load 0x402F0400.
- [x] Xilinx Zynq `BOOT.bin`/`mtd0`: 8 ARM векторов, `0xAA995566`/`XLNX` @0x20,
      boot header, partition table @0x8C0 (0x40-байтные записи, имена
      32-бит word-swapped: `Zynq7007_miner.elf`, `u-boot.elf`).
- [x] `image.zynq-boot` read-only parser (boot header + image/partition tables, word-swapped names); tests `ZynqTests.cs`; real BOOT.bin/mtd0 -> 3 partitions.

## NAND
- [x] AM1130 `V2/.../NAND_Micron_s21_pro_2025.bin` (285 МБ): page 2048, oob 128,
      block 128K, 13 regions, Android boot @0x1200000/@0x2200000, UBI
      `config_data` (40 PEB) и `nvdada_log` (1480 PEB); bad blocks unknown,
      Linux MTD Hamming не совпал (вендорский ECC/BCH).

## WhatsMiner (survey 2026-12-03)
- [x] Контейнер `image.whatsminer` (`Whatsminer-M*x-all-*.bin`, magic `3F 0A 64 AE`):
      таблица моделей (`h6os`/`h616`/`1920`+`h3`/`h6os`/`h616`), payload'ы ленивыми окнами.
- [x] Тесты `WhatsMinerTests.cs`; реальный `Whatsminer_m2x_m3x_m5x_02_2024.bin` — 5 payload'ов.
- [x] WTY SD: `fit-image.fex/kernel@1` — gzip raw ARM64 Image (9.7 МБ), **без initramfs**;
      в ядре есть `decrypt_to_file`/`get_initd_programs`, `skcipher`, строки
      «Encrypted rootfs data is corrupted» — rootfs расшифровывается в ядре.
- [x] `rootfs.fex` — LUKS1 (aes-xts-plain64/sha256); ключа нет в U-Boot env,
      `boot-resource.fex` и `data.fex`; вероятно, в `.rodata` ядра или выводится
      из железа. Нужен разбор `decrypt_to_file`/поиск константы.
- [ ] Расшифровка payload'ов (`h6os`/`h616`/`1920-*`): entropy 8, `h6os` начинается
      `7c a5 5b 9a fe 0a 79 8c`; `upgrade-whatsminer-h6-*.bin` = тот же поток без
      4-байтного префикса. Нужен ключ/алгоритм.
- [ ] `upgrade-whatsminer-h6-*.bin` (без магии, весь зашифрован) — после расшифровки.
- [ ] SD Phoenix-образы WhatsMiner (WTY): rootfs LUKS, без ключа только метаданные.

## Прочее
- [x] Golden: инструментальный `golden.json` удалён; регрессия скипается при
      отсутствии файла, перегенерация — `NYAIMAGETOOL_REGEN=1`; dev-golden ведётся.

## 2026-12-03: bootloaders / NAND chips / WhatsMiner kernel
- [x] `image.zynq-boot` + `image.ti-mlo` plugins, 7 tests; children are lazy windows.
- [x] Amlogic `nand_flash.c`: TC58NVG1S3HBAI4 and MT29F2G08-A -> page 2048, OOB 64, block 128K, BCH8 (OOB 64).
      Toshiba no-spare dump (256 MiB) is detected as logical MTD (page 2048/oob 0, 2048 blocks).
      `MT29F2G08ABAEAWP_20250928_200111.bin` = 131072 x 2112, but only 202 written pages (test dump) -> no anchors, rejected.
- [x] WhatsMiner h6os-20220422 kernel (8 196 104 B) IDA map: base 0xffffff8008080000,
      `decrypt_to_file` 0xffffff80083fd020, `get_initd_programs` 0xffffff80083fd77c,
      `decrypt_file` 0xffffff80083fccac, `skcipher_process` 0xffffff80085e3554 (AES-256-CBC, key @0xffffff8008510100, IV @0xffffff8008610100).
- [ ] try the static key/IV against the encrypted initrd / rootfs candidates.

## 2026-12-03: WhatsMiner LUKS rootfs (solved for 0520)
- [x] Key is inside the built-in initramfs `/sbin/crypt-test`, not in /etc of the rootfs.
- [x] 0520 `crypt-test` passphrase (works): `BC4WWvxatc11fDzBBDbtXtxb#aSW@FT#XbTveCrrG%3B#v2#ABQb@aAvs14$XGDe`; `-open-old` uses `Microbt>>ant!`.
- [x] 0520 `rootfs.fex` opened with cryptsetup (LUKS1 aes-xts-plain64/sha256) and mounted read-only; no crypt refs inside.
- [x] 0422 initramfs decrypted: AES-256-CBC key @file 0x490100, IV @0x490120; blob @0x590100 size 0x1A8CA0; XZ -> 5 101 568 B cpio, contains 167 432 B static `crypt-test` (cryptsetup 2.3.5).
- [ ] 0422 passphrase differs; `crypt-test` has only `Microbt>>ant!` visible and a custom `lib/setup.c` path. Needs reversing/emulation (qemu-arm runs it).
- [ ] Full dev suite did not finish in ~35 min (interrupted); targeted Zynq/TiMlo 7/7 pass, previous baseline 651/651.

## 2026-12-03: WhatsMiner LUKS SOLVED
- [x] 0422 h6os passphrase (66 chars): `BC4WWvxatc11fDzBBDbtXtxb#aSW@FT#XbTveCrrG%3B#v2#ABQb@aAvs14$XGDelo`; rootfs opens and mounts (20220422.18.REL).
- [x] 0520 h6os passphrase = same minus trailing `lo` (64 chars); `-open-old` = `Microbt>>ant!`.
- [x] Key is in the built-in initramfs `/sbin/crypt-test`, not in /etc (mounted rootfs has no crypt/LUKS refs).
- [x] Method for unknown builds: decrypt kernel initramfs (AES key/IV in kernel), run `crypt-test` under qemu with a LUKS header patched to a huge keyslot iteration count, dump /proc/pid/mem and read the passphrase.
- [ ] M3x-h616-20240124.11 uses a different passphrase; repeat the same method if needed.

## 2026-12-03: WhatsMiner LUKS password survey
- 2019 images (H6-20190404, H3-M3-20190404): rootfs is plain ext4, no LUKS.
- h3-20200917 / h6-20210109: LUKS, password `Microbt>>ant!`.
- h6os-20210520: 64-char base; h6os-20220422: base + `lo` (66).
- h3-20220422, M3x-h616-20220729, M3x-h616-20240124: LUKS, passwords unknown; vendor AES key/IV same across kernels but initramfs blob not found in kernel/FIT.
- [ ] private plugin `NyaFsMinerCrypto`: `image.luks` (LUKS1 read-only, password/keyfile, AES-XTS+PBKDF2+AF), `fs.cpio`/`image.initramfs` (gzip/xz/newc), WhatsMiner AES-CBC wrapper with vendor key; known passwords in a private table.

## 2026-12-03: LUKS1 plugin (public)
- [x] `image.luks` in `Plugins/NyaFsLuks` (public, read-only): LUKS1 aes-xts-plain64/sha256, PBKDF2 + AF splitter + AES-XTS, payload -> `rootfs` child.
- [x] Passphrase resolution: env `NYAIMAGETOOL_LUKS_PASSPHRASE` / `NYAIMAGETOOL_LUKS_KEY_FILE`, KeyStore `luks/<uuid>`, `plugins/keys/luks/<uuid>.key|.bin|.txt`; no key -> metadata-only with UUID and `key=missing`.
- [x] AF uses the hash block index (0), not the stripe index; XTS pre-whitens the sector with the tweak (verified against cryptsetup/dm-crypt).
- [x] Fixture `NyaFsTests/Fixtures/luks/test-luks1.img` (2 MiB) + `LuksTests` 7/7; dev targeted 33/33.
- [x] Propagated to `nyaimagetool/Plugins/NyaFsLuks` (NyaFs 1.9.1); tool LuksTests 7/7, real 0520 rootfs -> ext4.
- [ ] Next: private `image.whatsminer-initramfs` (AES-256-CBC wrapper + cpio; core cpio already handles 070701).

## 2026-12-03: WhatsMiner initramfs plugin (private)
- [x] `image.whatsminer-initramfs` in `nyaimagetool_own/NyaFsWhatsMinerInitramfs` (dev copy gitignored): AES-256-CBC vendor key/IV -> XZ -> newc cpio; explicit `load ... all whatsminer-initramfs` or `.wmi`.
- [x] Locator: 16-byte aligned XZ-magic scan, XZ footer (CRC32 + YZ), core `fs.cpio`; exposes `initramfs`.
- [x] Real 0422 kernel: blob @0x590100, cpio 5 101 568 B, `sbin/crypt-test` visible; fixture/tests 3/3.
- [x] LUKS README documents inspect/load/ls/extract, env/key-file/KeyStore usage.

## 2026-12-03: WhatsMiner LUKS passphrase extractor (private tool)
- [x] `nyaimagetool_own/tools/whatsminer_luks_pass.py`: runs vendor `crypt-test` under qemu-arm with the LUKS keyslot iteration count patched to `0x7fffffff`, dumps guest memory, verifies every printable candidate against the original header (real PBKDF2 + AF merge + MK digest).
- [x] Inputs: raw ARM64 kernel (finds AES-CBC + XZ initramfs, fixes the 6-vs-16-byte XZ magic compare), newc cpio, or sysroot + `--crypt-test`; `--try` for a known passphrase, `--limit` for the scan.
- [x] h3-20220422 solved (UUID 80f7b2b6-65d7-4bc3-948f-9c4b247957b0); 0520/0422 re-verified. Passphrases imported into the KeyStore as `luks/<uuid>` and documented in `nyaimagetool_own/tools/README.md`.
- [x] M3x-h616-20240124: LUKS rootfs exists, but the FIT has no ramdisk and the kernel has no AES-CBC/XZ initramfs with the vendor key/IV (4-byte aligned scan, common magics), no dm-crypt, no crypt-test; env/DTB contain no passphrase -> not recoverable from the image.

## 2026-12-03: M3x-h616-20240124 — initramfs found, key is in efuse
- [x] The initramfs IS in the kernel Image: encrypted blob at `0x5330E0`, size `0x1A7700` (1 735 424 B), ends at the size field `0x6DA7E0` (`ldr x27, [x22, #0x7e0]` with x22=0x6da000).
- [x] Reversed the loader (0x50283C): `cbc(aes)`, IV from `0x440120`, key copied from `0x440100` only as a fallback when the secure-monitor read fails; the secure key comes from `rd_key` via SMC `0xB2000010` (wrapper at `0x251ACC`, `smc #0` at `0xE160`).
- [x] The blob does not decrypt with the built-in key (CBC/ECB/CFB/OFB/CTR, IV variants, byte/word-swapped key, every 16-aligned keystream start, ~170k candidate keys from kernel and all .fex) -> the image is encrypted with the efuse/secure key, which is not in the image.
- [x] No IKCONFIG; `rd_key`/SMC means QEMU boot cannot help (SMC fails -> fallback key -> `decompressor failed`). Next would need a device-side key dump (call `0xB2000010`) or a factory key.

## 2026-12-03: h616 SD images / 8-byte initramfs alignment
- [x] `image.whatsminer-initramfs` and the passphrase tool now scan 8-byte aligned offsets: h616-2022 stores the blob at `0x531BB8` (8 mod 16), not 16-aligned. Fixture `WhatsMiner/Tests/...initramfs-enc-off8.bin` (blob at 0x808), WMI+Luks tests 11/11.
- [x] LUKS detection through the WTY container verified on h6os-0422 and h616-2022: inspect shows `rootfs.fex [Unknown/luks]` -> ext4 child; `load <img>` + `ls /` works with KeyStore profiles.
- [x] h616-20220422 (`47d53299-...`) and h616-20220729 (`7e211839-...`) passphrases recovered; the 64-char base + 2-char suffix brute force is automated in `nyaimagetool_own/tools/whatsminer_luks_suffix.py`.
- [x] M3x-20240115 also uses the efuse `rd_key` path; 2-char suffix does not match 2024 images. 2025 h616 image encrypts the whole kernel payload (entropy 7.95, no magic).

## 2026-12-05: WhatsMiner 2026 (`.ima`, V003, encrypted kernel) — deferred
- [x] `image.ima` (CHIPSENIMA v1.0) в `Plugins/NyaFsWhatsMiner`: 26 записей,
      active `p2` / stock `p2_stock`, дети LUKS/FIT/U-Boot/eGON/env; `WhatsMinerTests` 5/5.
- [x] 2025-12-09 `.ima`: rootfs LUKS `V003` (suffix `214f`), 2024-блоб `crypt-test`
      и 39 вариантов не подошли; плагин отдаёт только LUKS-метаданные.
- [x] 2026-04-16 all-in-one: 3 payload'а (`h616`, `1011...-h616`), вендорский поток
      `7c a5 5b 9a...`, LUKS внутри нет.
- [x] FIT `kernel@1` зашифрован целиком (`data` 0x46B340): AES-128/192/256
      CBC/ECB/CTR/CFB/OFB/XTS, `rd_key`/`antiv` + производные ключи/IV, IV-префикс,
      поиск gzip/XZ/LZMA/ARM/DTB — ничего; распаковка gzip/deflate/xz/lzma/bz2/zstd
      не идёт. В U-Boot 2026 есть `smc tee decrypt with ssk` / `ssk encrypt failed`
      -> ядро идёт через TEE/SSK, а не через keybox `rd_key`.
- [x] 2026-12-24: `MSK_H616_H618_17_07.ima` (из `MSK_H616_H618_17_07.ima.zip`,
      packaged.link; 229 613 904 Б) — тот же CHIPSENIMA v1.0 (26 записей),
      отдельный плагин не нужен. Активные `rootfs`/`data` — LUKS `V003`
      (UUID `d8a042a1-…`/`21cb28a0-…`, суффиксы `!O`/`|~`) не открыты;
      `stock/rootfs` — `V002` (`4ffb58e4-…`, суффикс `ha`) **открыт**:
      `V002_BASE` (64 Б из 2024-блоба) + суффикс -> ext4 65 011 712 Б
      (`NyaFsLuks` + `NYAIMAGETOOL_LUKS_KEY_FILE`, ключ в
      `altminers/mskminer/artifacts/luks/4ffb58e4-….key`); `stock/data` — ext4.
      `boot`/`env`/`recovery` FIT `kernel@1` 4 633 408 Б зашифрован (тот же
      SHA-256 FIT, что у стока 2025-12-09; в U-Boot Oct 2025 —
      `smc tee decrypt with ssk`). Разбор/хэши:
      `altminers/mskminer/docs/whatsminer_h616_ima.md`, `scripts/whatsminer_ima.py`.
- [ ] 2026 kernel: снять расшифрованное ядро с 2026-платы (после U-Boot) или вызвать
      тот же TEE/SMC decrypt на блобе; затем достать initramfs/`crypt-test`.
- [ ] 2026 V003: получить `crypt-test` из 2026 initramfs (нужен расшифрованный
      `kernel@1`/U-Boot TEE/SSK или плата), добавить ветку V003 в
      `WhatsMinerLuksPassphrase` + `whatsminer_h616_decrypt.py`, проверить на
      `wm-h616-20251209.ima` и активных `MSK_H616_H618_17_07.ima`
      (`rootfs` `d8a042a1-…`, `data` `21cb28a0-…`).
- [ ] 2026 all-in-one payload'ы: тот же вендорский поток, ждут ключ/алгоритм.

## 2026-12-14: ext4 — остаток после 1.26.1 (оценка практической ценности)

Закрыто в 1.26: mke2fs default profile (flex_bg, sparse_super, resize_inode, orphan_file, dir_nlink/large_file/huge_file, signed hash) и htree dir_index (dx_root/dx_node/leaves, HALF_MD4, <=2 уровня, чтение и запись).

- [x] **Проверка metadata_csum в reader** (сделано 2026-12-23, NyaFs 1.35.2) — `Ext2FsReader` реализует `IReadCompleteness`: `IsComplete`, `ChecksumErrors`/`ChecksumErrorCount`, полный скан `VerifyMetadataChecksums()`; лениво проверяются superblock, GDT, bitmap'ы (с пропуском `*_UNINIT`), inode, dir/dx/extent/xattr-блоки; `ExtChecksum` дополнен примитивами. Тесты `NyaFsTests/ExtChecksumTests.cs` 14/14 (реальные mke2fs-фикстуры + порча каждого типа метаданных). Оракул e2fsprogs: формулы сверены с `csum.c`; не проверяются orphan-file блоки/бэкап-superblock, JBD2 replay по-прежнему нет.
- [x] **Файловые дыры/unwritten (sparse)** (2026-12-24, NyaFs 1.45.0) — модель `FileRange` (`Hole`/`Unwritten`, `FilesystemEntry.FileRanges`/`Items.File.FileRanges`), `IFilesystemSparseBuilder` + `BaseFsReader`/`BaseFsWriter`; ext2/3/4 reader/writer (ext4 `ee_len>32768`, XFS bit63 unwritten + holes; ext2/3 holes через нулевые block map pointers, Unwritten→Hole) и опции `ext4/ext2/ext3/xfs.sparse-files` (`auto` сохраняет, `true` генерирует Hole из нулевых блоков при отсутствии ranges, `false` пишет плотно; `inline_data` обходится для sparse). Тесты `NyaFsTests/SparseFilesTests.cs` 5/5; oracle `e2fsck -fn` и `xfs_repair -n` clean. Ограничения: ranges блочные (полный блок/последний неполный), нет частичных дыр и `fallocate`-генерации Unwritten; другие ФС пока плотные.
- [ ] **ea_inode** (ценность: низкая-средняя) — xattr больше одного внешнего блока (редкие большие/множественные атрибуты); обычные `security.selinux`/`user.*` уже влезают в один блок.
- [ ] **Случайный `s_hash_seed`, запись TEA/legacy hash** (ценность: низкая) — seed=0 и HALF_MD4 валидны и проверены e2fsck/mount; отличие только от «как у mke2fs».
- [ ] **large_dir / 3-й уровень htree (>1.5M имён)** (ценность: низкая) — на образах <2 ГиБ практически не встречается; сейчас чистый отказ.
- [ ] **lost+found и журнал 4–8 МиБ как у mke2fs** (ценность: косметическая) — e2fsck/mount не требуют; влияет только на байтовое сходство с mkfs.
- [ ] **64-bit high halves** (ценность: низкая) — образы >16 ТиБ; streaming-writer уже пишет >=2 ГиБ с high=0.
- [ ] **bigalloc, fscrypt, fsverity, casefold, project quotas** (ценность: низкая) — редкие корпоративные/шифрованные образы; fscrypt к тому же требует ключей. Делать только при появлении реального сэмпла.

Приоритет, если возвращаться: metadata_csum verify -> ea_inode; остальное — по мере появления образов.

## 2026-12-20: Journal replay для dirty-томов — вторая очередь

Сейчас журналы/логи читаются «как есть»; writer’ы создают чистые тома. Для обычных образов прошивок этого достаточно, а для live-снимков/аварийно размонтированных томов (DIRTY, log_start != log_end и т.п.) metadata может быть неконсистентной. Откладываем во вторую очередь, пока не появятся реальные dirty-образы.

- [x] **BFS** (BeOS/Haiku): сделано 2026-12-24 (плагин `NyaFsBfs`) — `BfsJournalReplay` проигрывает dirty-журнал в копию образа: `flags=DIRT`/`log_start != log_end`, `run_array` (count/max_runs/runs), multiple entries/runs, wrap кольца, валидация superblock при target block 0; `BfsReader` получил `JournalPresent/JournalDirty/JournalReplayed/JournalReplayedBlocks/JournalError`; ошибка → fallback на committed-дерево + `IsComplete=false`. Writer по-прежнему пишет чистый журнал. Синтетическая (по спеке `Journal.cpp`) dirty-фикстура `bfs-log-dirty.img.gz`, генератор `make_bfs_dirty_fixture.py`, тесты `BfsJournalTests` 4/4; Haiku `bfs_shell` проигрывает ту же фикстуру и `checkfs -c` чист.
- [x] **ext2/3/4 (JBD2)**: сделано 2026-12-23 (NyaFs 1.35.3) — replay в память через `BlockOverlayStore` перед открытием superblock, исходный файл не меняется; `JournalPresent/JournalDirty/JournalReplayed/JournalReplayedBlocks/JournalError`; внутренний журнал inode 8, V1/V2, legacy без checksum и CSUM_V3 (+64bit), теги с UUID/SAME_UUID, escape, revoke, неподтверждённый хвост игнорируется, CRC32C descriptor/tag/commit/superblock; при ошибке `IsComplete=false`. Тесты `ExtJournalTests` 7/7. Не поддержаны: CSUM_V2, fast commit, внешний журнал; backup superblock не используется.
- [x] **NTFS**: сделано 2026-12-24 (NyaFs 1.37.0) — `NtfsLogReplay` читает `$LogFile` через MFT record 2 / runlist, парсит restart page v1.1 (RSTR + MST/update-sequence), dirty-состояние (client_in_use_list/flags), RCRD pages и `LOG_RECORD`, применяет committed redo-actions в копию образа (`UpdateResidentValue`, `UpdateNonResidentValue` raw clusters, `SetNewAttributeSizes`, `UpdateMappingPairs` без resize, bitmap set/clear; MFT records через USA protect/deprotect). Свойства `NtfsReader`: `LogPresent/LogDirty/LogReplayed/LogReplayedActions/LogError` + `IsComplete`; ошибка → fallback на committed-дерево + `IsComplete=false`. Фикстуры `ntfs-log-base.img.gz` / `ntfs-log-dirty.img.gz`, генератор `make_ntfs_log_dirty_fixture.py`, тесты `NtfsLogTests` 4/4 (NTFS-набор 38/38); oracle `ntfsrecover` (WSL) проигрывает ту же фикстуру. Не поддержаны: log v2.0/fast-restart, multi-page records, undo, index-entry/attribute create/delete/resize; writer пишет clean 0xFF `$LogFile`.
- [x] **XFS**: сделано 2026-12-24 (NyaFs 1.36.0) — `XfsLogReplay` проигрывает внутренний лог в память (копия образа): v2 записи, active chain по LSN/tail, unpack cycle data, redo-items `INODE` (core, bigtime/nrext64, DATA/EXT/ADATA/AEXT/DEV) и `BUF` (dirty map, inode-buffer `di_next_unlinked`, cancel-таблица); clean unmount record без replay. `XfsReader`: `IsComplete` (`IReadCompleteness`) + `LogPresent/LogDirty/LogReplayed/LogReplayedItems/LogError`; ошибка → fallback на committed-дерево + `IsComplete=false`. Реальная dirty-фикстура `xfs-log-dirty.img.gz` (320 МиБ), генератор `make_xfs_logtree_fixture.py`, `XfsLogTests` 4/4. Writer по-прежнему пишет mkfs-style clean-unmount запись. Не поддержаны: continued ops/транзакции через записи, DBROOT/ABROOT, intent/done items, EFI/EFD/IUNLINK/ICREATE/DQUOT/quota/XMI/XMD, внешний лог, non-LE log format; CRC записей лога и LSN-skip не проверяются.
- [x] **Btrfs**: сделано 2026-12-24 (плагин `NyaFsBtrfs`) — reader проигрывает `log_root` tree log в память: inode items, DIR_LOG_INDEX/ITEM диапазоны, DIR_INDEX/ITEM, extent items (перекрытие/truncate), xattr items; свойства `LogTreePresent/LogTreeReplayed/LogTreeReplayedItems/LogTreeError`, при ошибке fallback на committed tree + `IsComplete=false`. Реальный dirty-снимок в `btrfs-logtree-dirty.img.gz`, тесты `BtrfsLogTests` 4/4. Writer по-прежнему пишет чистый снапшот. Не проигрываются: orphan cleanup, удаления xattr (если их нет в логе), quota/relocation, история снапшотов.
- [x] **F2FS**: сделано 2026-12-24 (NyaFs 1.40.0) — `F2fsRollForwardReplay` при dirty checkpoint (`CP_UMOUNT_FLAG` clear) сканирует fsync-цепочку в warm-node curseg (`cur_node_segno/blkoff`), проверяет `cp_ver` (plain/CRC/NOCRC), накладывает NAT overlay для `FSYNC_BIT` узлов и добавляет dentry из inode с `DENTRY_BIT` (`i_pino/i_name`) в `ReadDir`; self-loop/ошибка → `RollForwardError`/`IsComplete=false`/committed fallback. `F2fsFsReader` реализует `IReadCompleteness` + `RollForwardPresent/Dirty/Replayed/ReplayedNodes/Error`; `F2fsCheckpoint` парсит curseg-поля и checksum. Фикстуры base/dirty + генератор `make_f2fs_rollforward_fixture.py`, `F2fsRollForwardTests` 4/4 (F2FS filter 17/17). Oracle `fsck.f2fs -f -d 1`: `record_fsync_data` для обоих inode/data, clean. Ограничения: только warm-node chain, overlay read-only, strict UTF-8 dentry add/replace, нет rename-delete/orphan/quota/zoned; writer пишет clean checkpoint.
- [x] **JFS/JFS2**: сделано 2026-12-24 (NyaFs 1.39.0) — `JfsJournalReplay` проигрывает inline log в копию образа: `s_logpxd`, logsuper (`LOGREDONE`/`LOGMOUNT`), page header/trailer + `findEndOfLog`, обратный проход записей `lrd` до `LOG_SYNCPT`, commit-фильтр (`LOG_COMMIT`/`backchain==0`), `LOG_REDOPAGE` after-image сегменты (`LOG_INODE`/`LOG_DTREE`/`LOG_XTREE`/`LOG_BTROOT`/`LOG_DATA`), newest-first dedupe, `LOG_NOREDOPAGE`/`LOG_NOREDOINOEXT` фильтры; `LOG_UPDATEMAP` игнорируется. `JfsReader`: `IReadCompleteness`/`IsComplete` + `JournalPresent/JournalDirty/JournalReplayed/JournalReplayedBlocks/JournalError`; ошибка → committed fallback. Фикстуры base/dirty + генератор `make_jfs_journal_fixture.py`, `JfsJournalTests` 4/4 (JFS filter 17/17). Oracle `jfs_fsck --replay_journal_only` (fixed jfsutils 1.1.15: symbol collision afterdata in distro package). Ограничения: inline log only, external и allocation-map side effects (UPDATEMAP/IAG/dmap) не применяются; writer пишет clean log.
- [x] **ReiserFS 3.6**: сделано 2026-12-24 (NyaFs 1.42.0) — `ReiserfsJournalReplay` проигрывает внутренний стандартный журнал (8192 блока @block18 + header @8210): journal header fast path (last_flush/first_unflushed/mount) и скан журнала (descriptor magic `ReIsErLB`, commit `(offset+len+1)%size`, tid/len/mount, trans_max), `journal_read_transaction` с целями из desc/commit и wrap, проверка границ/reserved-зоны, запись в копию образа, re-parse superblock после replay; `ReiserfsReader`: `JournalPresent/JournalDirty/JournalReplayed/JournalReplayedBlocks/JournalError` (+`IsComplete`), ошибка → fallback. Фикстуры base/dirty + генератор `make_reiserfs_journal_fixture.py`, `ReiserfsJournalTests` 4/4 (ReiserFS filter 30/30). Oracle `reiserfsck --check -y -f`: 2 transactions replayed, No corruptions found. Ограничения: только internal standard journal, 3.5 не покрыт, image не checkpoint'ится; writer пишет clean log.
- [x] **OCFS2**: сделано 2026-12-24 (NyaFs 1.41.0) — `Jbd2JournalReplay.ReplayExternal` + `BlockOverlayStore.CopyPatchedTo` (общий JBD2 replay для ext4/OCFS2); `Ocfs2Reader` находит `journal:*` в system dir, маппит journal inode через extents, при валидном JBD2 header применяет committed-блоки в копию образа; чистый `s_start=1` с пустым block1 → clean; ошибка → `JournalError`/`IsComplete=false`/fallback. Свойства `Ocfs2Reader`: `JournalPresent/JournalDirty/JournalReplayed/JournalReplayedBlocks/JournalError`. Фикстуры base/dirty + генератор `make_ocfs2_journal_fixture.py`, `Ocfs2JournalTests` 4/4 (OCFS2 filter 29/29). Oracle `fsck.ocfs2 -fFy`: Replaying slot 0's journal, hello `OCFS2 REPLAYED!!`, other unchanged, All passes succeeded. Ограничения: только JBD2 replay (без orphan cleanup/slot-map/quota/reset), writer пишет clean journal.
- [x] **GFS2**: сделано 2026-12-24 (NyaFs 1.43.0) — `Gfs2JournalReplay` + `Gfs2Reader`: `journal0` через `jindex` и pointer tree, поиск головы (`gfs2_find_jhead`: binary search + forward scan, валидация `lh_hash`/`lh_crc`/`lh_blkno`, clean по `GFS2_LOG_HEAD_UNMOUNT`), два прохода по активной области `[lh_tail, lh_blkno)`: pass0 revoke-дескрипторы/`LB`-блоки (newest-wins, wrap), pass1 metadata (magic-проверка) и JDATA (escape → восстановление `GFS2_MAGIC`), LH внутри области валидируются/пропускаются; replay в копию `byte[]`, исходный массив не мутируется. `Gfs2Reader`: `IsComplete` + `JournalPresent/JournalDirty/JournalReplayed/JournalReplayedBlocks/JournalError`; ошибка → committed fallback + `IsComplete=false`. Исправлен writer: `lh_crc` считается после записи `lh_addr`/`lh_jinode`. Фикстуры `gfs2-journal-base.img.gz`/`gfs2-journal-dirty.img.gz`, генератор `make_gfs2_journal_fixture.py`, `Gfs2JournalTests` 4/4 (GFS2 filter 26/26). Oracle `fsck.gfs2`: dirty → `-n` видит dirty, `-y` проигрывает `2 of 2 journaled data` + `1 of 2 metadata` и проходит все pass'ы clean. Ограничения: один `journal0`, statfs/очистка журнала не пишутся; writer пишет clean журнал.
- [x] **HFS+**: сделано 2026-12-24 (NyaFs 1.38.0) — `HfsPlusJournalReplay` проигрывает in-FS журнал в копию образа: volume header Journaled bit/journalInfoBlock → JIB (BE flags/offset/size, NeedInit/external), `JNLx`/`JHDR` header (BE/LE, checksum, start/end/size/blhdr_size/jhdr_size), кольцевые `block_list_header` чанки (checksum, block_info, CHECK_CHECKSUMS, killed blocks, wrap, coalesce target offset=bnum*bsize). `HfsPlusReader`: `IReadCompleteness`/`IsComplete` + `JournalPresent/JournalDirty/JournalReplayed/JournalReplayedBlocks/JournalError`; ошибка → committed fallback. Фикстуры base/dirty + генератор `make_hfsplus_journal_fixture.py`, `HfsPlusJournalTests` 4/4 (HFS+ group 28/28). Ограничения: external журнал, старый JHDR, relocation/history; writer журнал не пишет.
- [x] **UBIFS**: сделано 2026-12-24 (NyaFs 1.44.0) — `UbifsJournalReplay` + `UbifsReader` (`IReadCompleteness`/`IsComplete`, `JournalPresent/JournalDirty/JournalReplayed/JournalReplayedBlocks/JournalError`): dirty master (`UBIFS_MST_DIRTY`), скан log-кольца от `master.log_lnum` (CS с проверкой `cmt_no`, REF-ноды → buds с проверкой `jhead/lnum/offs` и дублей, остановка на пустом LEB/старом sqnum), скан каждого bud LEB с `bud.offs` (magic/len/CRC/pad), replay-записи `INO` (nlink 0 → удаление, O_TMPFILE re-link), `DATA`, `DENT`/`XENT` (target inum 0 → удаление, match по parent+name), `TRUN` (удаление data-блоков в диапазоне), сортировка по `sqnum` и применение к in-memory дереву; ошибка → `JournalError`, committed fallback, `IsComplete=false`, исходный `byte[]` не мутируется. Фикстуры `ubifs-journal-base.img.gz` (19 LEB, 3 файла) / `ubifs-journal-dirty.img.gz` (update/add/delete/truncate, 2 bud LEB), генератор `make_ubifs_journal_fixture.py`, `UbifsJournalTests` 4/4 (Ubifs filter 16/16). Oracle: WSL kernel без `ubifs`/`ubi` модулей, `fsck.ubifs` требует `/dev/ubi` — kernel/fsck oracle недоступен, семантика сверена с `fs/ubifs/{replay.c,log.c,scan.c,recovery.c,tnc.c}`. Ограничения: read-only overlay без записи master/log/LPT/lprops/orphan/size-recovery; строгий скан без torn-tail recovery; AUTH не проверяется; несовпадающие копии master не восстанавливаются.

Общий подход: предпочтительно применять committed-записи к копии/оверлею в памяти (reader не изменяет файл), помечать `journal=dirty / not replayed` и `IsComplete=false`, если replay не выполнен или не удался; для `store` — либо явный отказ на dirty-томе, либо replay перед сборкой. Тесты: синтетические dirty-образы с одной транзакцией + фикстуры, oracle’ы (`e2fsck -p`, `ntfsfix`, `xfs_repair`, `bfs_shell checkfs` и т.п.).

## 2026-12-21: Восстановление удалённых файлов QNX EFS/ETFS — DONE (2026-12-24)

Сейчас reader'ы `fs.qnxefs` и `fs.qnxetfs` показывают только актуальное пространство имён; superseded/удалённые записи и старые версии после COW/транзакций не собираются. Идея на будущее:

- [x] **QNX EFS (F3S)**: сделано 2026-12-24 в `Plugins/NyaFsAncientFs/QnxEfsReader.cs` — recovery-режим `QnxEfsReader(data, SourceName, RecoverDeleted: true)` (свойства `RecoverDeleted`, `RecoveryIncomplete`, `RecoveredFileCount`), живое дерево не меняется без флага. Порт `qnxprobe recover_deleted`: live-used extents/файлы/каталоги, скан всех extent'ов (`ALLOC`/`DELETE`, не live), сбор директорий-записей включая supersede/next-историю, newest dirent (NO_SUPER, mtime, unit/extent), цепочки через supersede с проверкой free/live/type/overlap, атрибуция остаточных удалённых/superseded extent'ов по live/deleted directory-entry chains, цепочки по `next` в `/lost+found` подкатегорий `deleted/`, `unrecoverable/`, `old/`, `unnamed/unit<phys>_extent<idx>` (сохраняется parent path для известных каталогов, коллизии `~N`). Нерешаемая цепочка → `unrecoverable` + `RecoveryIncomplete=true`. Тесты: `QnxRecoveryTests` — synthetic `efs-le/be` (6 кандидатов, SHA-256 совпадают с `qnxprobe` `efs.known.json`: old.log, gone.bin, broken.dat, old gone.bin, old current.log, unnamed) и реальный `efs-qnx.img.gz` (2 кандидата: `deleted/this_file_is_removed` 16 Б == live `this_file_is_a_copy`, `old/this_file_is_large` 10240 Б).
- [x] **QNX ETFS**: сделано 2026-12-24 в `Plugins/NyaFsAncientFs/QnxEtfsReader.cs` — recovery-режим `QnxEtfsReader(data, SourceName, RecoverDeleted: true)` (свойства `RecoverDeleted`, `RecoveryIncomplete`, `RecoveredFileCount`). Все активные страницы сортируются по `(sequence, physical page)`, поддерживается историческая карта страниц и снимки `.filetable`; при исчезновении regular-file записи (`fid>=6`) или маркере `pfid==0xFFFF` между снимками извлекается имя/режим/родитель (по prev snapshot), контент восстанавливается из страниц fid/cluster, актуальных на момент удаления; отсутствующий кластер заполняется `0xFF` и помечается incomplete (`lost+found/deleted/...` vs `lost+found/incomplete/...`, `RecoveryIncomplete=true`). Переименования с тем же fid не считаются удалением. Реальный `etfs-test_image.bin.gz`: `lost+found/deleted/this_file_is_removed` 16 Б (историческая страница 353 до удаления на page358, live fid8 позже переиспользован под renamed); synthetic-тест с порчей transaction record исторической страницы → `lost+found/incomplete/this_file_is_removed` (16×`0xFF`, `RecoveryIncomplete=true`), живое дерево остаётся 12 записей.
- [x] Тесты: `NyaFsTests/QnxRecoveryTests.cs` 5/5 (EFS synthetic LE/BE ×2, EFS real QNX, ETFS real removed, ETFS incomplete/lost page); `QnxFlashFsTests` 15/15 (без изменений штатного дерева). Штатный `load/ls` без recovery-флага не меняется.

## 2026-12-24: VolcMiner D1 rootfs tar — DONE (read-only)

- [x] Разобран `volcminer-d1-rootfs.tar.gz` (22 118 924 Б, SHA-256 `52da6435…b632`): gzip-tar с ведущим `./`; `BOOT-NAND.bin` 2 671 088 Б (Xilinx Zynq-7000: FSBL ELF, `top.bit` 2 083 744 Б, `u-boot.elf` 466 672 Б), `devicetree.dtb` 8 087 Б, `uImage` 4 074 688 Б (`Linux-4.4.0-xilinx`), `initramfs.bin.SD` 17 709 255 Б (uImage ramdisk → gzip CPIO 42 510 336 Б, Angstrom), `runme.sh` 659 Б (`mtd0` boot, `mtd1` dtb, `mtd2` uImage, `mtd3` initramfs), `fpgabitlist` 0 Б. Без плагина `image.uboot` перехватывал поток и tar не раскрывался.
- [x] Приватный `Plugins/NyaFsVolcminer` (`image.volcminer`; aliases `volcminer`/`volcminer-fw`/`volc-fw`/`volc`, Priority 120, `DetectBeforeCompression`, read-only): детект по `BOOT-NAND.bin` + payload, дети с нормализованными именами, `ReadOptions` (`variant=rootfs-tar`, `compressed`, `files`, `boot`, `kernel`, `rootfs`, `dtb`). Реальный `inspect` → `[Unknown/volcminer]`, `load` сразу открывает CPIO rootfs, `load.sub ... initramfs.bin.SD/ramdisk` + `ls /etc` работает.
- [x] Тесты `NyaFsTests/VolcMinerTests.cs` 2/2 (tar и tar.gz, ведущий `./`, nested gzip CPIO `/etc/hello.txt`, отказ на обычный tar и tar только с `BOOT-NAND.bin`); dev сборка 0 ошибок.
- [x] Документация/скрипт/хэши: `altminers/volcminer/{README.md,docs/volcminer_formats.md,scripts/volcminer_package.py,artifacts,hashes.sha256}`.
- [ ] Быстрые наблюдения: Jasminer X4/X16 — обычный tar.gz с `uramdisk.image.gz` = gzip → ext2 83 148 800 Б (нового контейнера нет); iPollo `ipollo-*.bin` — OpenWrt sysupgrade tar (`CONTROL`, SquashFS `root`, uImage `kernel`), но ошибочно детектится `image.braiins` (принимает любой `sysupgrade-*` tar) — уточнить детект Braiins; Sealminer `seal-sd.img` — GPT + NAND/UBI/UBIFS layout, корневой UBIFS пока не собирается в `ls`.

## 2026-12-24: OpenWrt sysupgrade / Braiins / iPollo — DONE

- [x] Публичный `Plugins/NyaFsSysupgrade` (`image.sysupgrade`; aliases `sysupgrade`/`openwrt-sysupgrade`/`owrt-sysupgrade`/`openwrt`, Priority 100, `DetectBeforeCompression`, read-only): стандартный OpenWrt sysupgrade tar/tar.gz — `CONTROL` (`BOARD=`/`VERSION=`), `root`/`rootfs.img`, `kernel`/`uImage`, `dtb`/`u-boot`, `COMMAND`/`MODE`; файлы отдаются детьми (верхний `sysupgrade-<board>/` снимается), вложенные образы читаются штатно; `ReadOptions` (`variant=sysupgrade`, `board`, `version`, `compressed`, `files`, `rootfs`, `kernel`).
- [x] `NyaFsBraiins` уточнён: sysupgrade теперь требует Braiins-метаданные (`COMMAND`/`MODE`/`version.json`) помимо `CONTROL` и `root`/`rootfs.img`; остаётся Priority 110 и выигрывает у общего `image.sysupgrade`. SSH-installer без изменений.
- [x] iPollo `ipollo-g1-web.bin` / `ipollo-v1-firmware.bin` теперь `[Unknown/sysupgrade]` (не `braiins`): `board=sun8i-h2-plus-vidtoo-model-A` / `ipollo_nano-c11`, `root` SquashFS XZ, `kernel` uImage, `dtb`, `u-boot`; `Braiins` их не детектит.
- [x] Тесты `NyaFsTests/SysupgradeTests.cs` 3/3 (iPollo-подобный tar и tar.gz, Braiins приоритетнее generic, отказ на обычный tar без CONTROL); общий целевой прогон 41/41 (Sysupgrade/Braiins/Mskminer/VolcMiner/FlashLayout/Nand).
- [x] Документация: `Plugins/NyaFsSysupgrade/README.md`.

## 2026-12-24: SealMiner SD burn image — разобрано, false positives исправлены

- [x] `SEALMINER\sd\...\sd.img` (128 МиБ, SHA-256 `59a04653…fb75d3c`): GPT, `boot` @0x300000 (8 МиБ, legacy uImage `Linux-4.4.94-00520-g3cd6ee561`), `system` @0xc00000 (116 МиБ) — **ext4** burn rootfs (`XK Miner`, Buildroot) с `/burn/nand_burn.ini` и `/burn/image/{boot,kernel,devicetree,rootfs.ubi,recovery}`. `rootfs.ubi` (31 850 496 Б) — UBI/UBIFS (243 PEB × 128 КиБ), настоящий SealMiner rootfs (`bdminer`, `Welcome to Seal Miner`, Buildroot 2020.02.3); `inspect rootfs.ubi` → `[Filesystem/ubifs]`, `load` + `ls /` открывает rootfs.
- [x] Причина старого поведения: `image.flash` находил `mtdparts=nand:1M(boot),8M(kernel),40M(rootfs),-(data)` внутри файлов ext4 и считал весь `system` raw flash layout (`[Unknown/flash]`), а `image.nand` тратил 10–20 с на перебор геометрий по 116 МиБ ext4 и дробил его.
- [x] Исправлено: `Plugins/NyaFsFlashLayout/Types/FlashLayout.cs` — `TryParse` отклоняет файловые системы в начале образа (ext2/3/4 magic @0x438, SquashFS, UBI, ROMFS, JFFS2, CramFS) при отсутствии raw boot-сигнатуры; `Plugins/NyaFsNand/NyaFsNandCompositeImagePlugin.cs` — `DetectImage` пропускает GPT-диски (`EFI PART` @512) и ext4 с совпадающей геометрией (`blocks*block_size == length`). Тесты: `FlashLayoutTests` 13/13 (+отказ ext4 с mtdparts), `NandTests` 18/18 (+отказ GPT и ext4).
- [x] `inspect seal-sd.img` после правок: `boot/kernel` + `system [Filesystem/ext2]`; `load seal-sd.img` открывает ext4 burn rootfs, `ls /burn/image` показывает образы. Исследование: `altminers/sealminer/`.
- [x] Формат upgrade-пакета из `rootfs.ubi`: `Part1 tar.gz + Part2 custom script + Part3 descriptor 1024 Б + Part4 RSA/SHA-256 1024 Б`; offset/size Part2 ASCII в Part3; подпись `Part2+Part3` проверяется `/etc/upgrade_pub.key` (RSA-2048); `upgrade.php`/`preupgrade.sh`/`upgrade_info_process.sh` — записано в `altminers/sealminer/docs/sealminer_formats.md`; реального upgrade-пакета нет.
- [x] Приватный `Plugins/NyaFsSealminer` (`image.sealminer`, Priority 115, `DetectBeforeCompression`, read-only): проверяет descriptor/хвост, распаковывает Part1 tar/tar.gz (требует `checksum.txt`/`image/*`), отдаёт файлы (`image/` снимается: `rootfs.ubi`, `boot`, `kernel`, `devicetree`, `recovery`, ...) + `custom.sh`; подпись не проверяется (ключа в контейнере нет), 2-КиБ хвост отчитывается. Тесты `NyaFsTests/SealMinerTests.cs` 2/2 (tar.gz/raw tar, `rootfs.ubi`, `custom.sh`, nested `kernel`, битый descriptor/обычный tar). Синхронизирован в `nyaimagetool_own`.

## 2026-12-24: DCENT_OS / Hiveon / другие майнеры — обзор

- [x] **DCENT_OS** v0.11.0 (`DCENTOS_XIL3_S19_OTA_beta20261215.tar`, 27 504 640 Б, SHA-256 `2556156e…bf54`): OpenWrt-sysupgrade tar с `sysupgrade-am2-s19/` (`METADATA`, `MANIFEST.json`, `MANIFEST.sig`, `release_ed25519.pub`, `SHA256SUMS`, `kernel` FIT `Linux-4.4.92`/`bm3-am2`, `root` SquashFS 22 470 656 Б, `fpga_bitstream.bit` gzip). Публичный `NyaFsSysupgrade` расширен: детект DCENT-варианта (`METADATA` + `MANIFEST.json`/`SHA256SUMS` + payload), `board=am2-s19`/`version=0.11.0` из METADATA/MANIFEST, алиас `dcentos`; реальный `inspect` → `[Unknown/sysupgrade]`, `load` открывает SquashFS rootfs. `SysupgradeTests` 4/4 (+DCENT). FIT-плагин выдаёт предупреждения `Hash algo 'crc32' is not supported` при load (не блокирует rootfs). Исследование: `altminers/dcentos/`.
- [x] **Hiveon ASIC firmware** (`download.hiveos.farm/asic/listing.json`, 1152 записи; `WEB-Antminer-S19I-xilinx-Hiveon-1.05@250410-core_1.6.0.40.tar.gz`, 20 400 798 Б, SHA-256 `57a1456b…e12a`, `.run` ELF 20 184 244 Б, SHA-256 `42002c1f…2947`): внешний gzip-tar — `cert.pem`/`cert.pem.sig`, `fw.tar.gz`/`.sig`, `runme.sh`/`.sig`, `devicetree.dtb`; внутри `fw.tar.gz` — `uramdisk_19.image.gz` 19 511 001 Б (энтропия 7.99, `f7cdede0…`, не gzip/XZ/UBI/SquashFS/ELF/uImage/CPIO — вендорский формат), `update_19.image.gz`/`update_17.image.gz` 512 КиБ (ARM-код `00482de9…`), `19-17_patch_uramdisk.image.gz` (`HDIFF13&`, hpatchz), `hpatchz` ARM ELF, `uEnv.txt`, `fileinfo`, `runme.sh`, `upgrade.tar.gz` 2 Б, `rig-conf-migration.sh`.
- [x] Hiveon `update_19.image.gz` — саморасшифровывающийся ARM32-стаб: 0x190 Б стаба + Bitmain XTEA-подобный block cipher (key table = первые 16 Б relocated U-Boot `0x0ef1b000`: `ea0000b8/e59ff014/e59ff014/e59ff014`), 4 стадии: `0x190 delta 0x4811e782` → `+0x6f0 delta 0x51991c9f` → `+0xa44 delta 0x3c44e19c` → `+0x1a8 delta 0xaad12556` = 60 308 Б ARM32-кода (dec4). `update_17` имеет свои константы. Скрипт `altminers/hiveon/scripts/hiveon_update_decrypt.py`; `uramdisk_19.image.gz` расшифрован: первые 0x8000 Б — RC4 + block cipher, ключ = CRC-цепочка над первыми 0x12c4 Б кода загрузчика и U-Boot key table (`{0xa79af800,0x80f177e4,0xa63e48dc,0x4ad6cc45}`, delta `0x19a694b9`), итог — valid uImage gzip → ext2 80 МиБ; плагин `NyaFsHiveon` (`image.hiveon`), см. `altminers/hiveon/` и `docs/hiveon_formats.md`.
- [x] **Goldshell** — уже поддержан публичным `Plugins/NyaFsGoldshell` (`.cpb`/`.ius`): проверены реальные `goldshell-kabox.cpb` (IUS 2.2.9, 6 секций), `goldshell-minidoge.cpb` (IUS 2.2.7, 8 секций), `goldshell-firmware.ius` (IUS 2.2.7); `inspect` открывает uboot0×2, boot.script, ramdisk LZO CPIO ×2, kernel uImage ×2, ext4 section6, SquashFS rootfs. Нового кода не требуется; см. `altminers/goldshell/`.
- [x] **Elphapex DG1+/DG2/DG-Hydro1**: `update.img` — Rockchip `RKFW` (`rkfw`), внутри Android boot images (`ANDROID!`), ARM64 kernel gzip, ext4 initramfs; `DG1+` zip — стандартный набор; отдельных плагинов не требуется (штатные `image.rockchip`/`image.android`/`fs.ext4`).
- [x] **Innosilicon A10** `a10_20200924_120556.swu` (49 481 728 Б): обычный SWUpdate с `sw-description`, `BOOT.bin` (Zynq), `devicetree.dtb`, `uImage` (`Linux-4.14.0-xilinx`), `rootfs.ubi` (UBIFS); читается штатным `image.swupdate`.
- [x] **Jasminer** X4/X16 — стандартный tar.gz, `uramdisk.image.gz` = gzip → ext2 83 148 800 Б; **PitBit OS** `pbos\ramfs.ub` — FIT, `ramdisk@default` gzip ext2 40 МиБ, уже читается штатно.

## 2026-12-24: Hiveon uramdisk_19 расшифрован — DONE (private `image.hiveon`)

- [x] Расшифровка `uramdisk_19.image.gz`: стадия 2 `update_19.image.gz` шифрует только первые 0x8000 Б (остальное — открытый gzip): RC4(16-байтный ключ) + XTEA-подобный block cipher (32 раунда, delta `0x19a694b9`); ключ `{0xa79af800, 0x80f177e4, 0xa63e48dc, 0x4ad6cc45}` — CRC-цепочка (`0xeb31d82e`, `0xd5828281`, `0x82f63b78`, `0xedb88320`) по первым `0x12c4` Б кода стадий 0..2 и 16 Б U-Boot key table (`ea0000b8 e59ff014 e59ff014 e59ff014`); одинаков для S19i 1.03 и 1.05.
- [x] Результат — valid legacy uImage (`27051956`, type=3 RAMDisk, comp=1 gzip, `ih_hcrc/ih_dcrc` сходятся), gzip `ramdisk.image` → ext2 80 МиБ (volume `rootfs`); 1.05: uImage SHA-256 `2060c206…3712`, rootfs `016ccfed…cac5`; 1.03: uImage `8935ecd2…b786`, rootfs `b22804be…c848`. Скрипт `altminers/hiveon/scripts/hiveon_uramdisk_decrypt.py`; docs `altminers/hiveon/docs/hiveon_formats.md`.
- [x] Приватный `Plugins/NyaFsHiveon` (`image.hiveon`, aliases `hiveon`/`hiveos`/`hiveos-asic`/`hiveon-asic`/`hiveon-fw`/`hiveon-uramdisk`, Priority 120, `DetectBeforeCompression`, read-only): внешний веб-пакет (`web-package`), внутренний `fw.tar.gz` (`firmware-package`, ключ выводится из `update_19.image.gz`, fallback известный ключ), одиночный `uramdisk_19.image.gz`; `uramdisk_19.uImage` → legacy uImage → ext2 `ramdisk`. Реальные 1.05/1.03: `inspect` строит дерево до `[Filesystem/ext2] 83886080`, `load` листает реальный rootfs.
- [x] Тесты `NyaFsTests/HiveonTests.cs` 4/4 (known key round-trip + pipeline `/hello.txt`, ключ из синтетического loader + внешний/внутренний пакет, inner без loader, отказы generic tar/random/plain uImage/corrupt); полная Debug-сборка `NyaImageTool.sln` — 0 ошибок.
- [x] Синхронизировано в `nyaimagetool_own/NyaFsHiveon`; `update_17`/`uramdisk_17` и `.run` установщик не разбирались.

## 2026-12-24: LuxOS (Luxor Technology) remote-install — DONE (private `image.luxos`)

- [x] Найдены пакеты LuxOS **1.44.0** (2026-12-14) в GCS `luxor-commander-pkg/v2/installer_packages`: `xilinx` (25 669 592 Б), `xilinx-zcash` (51 600 498 Б), `amlogic` (33 486 201 Б), `bbb` (45 394 767 Б); там же JS-валидаторы `bitmain_log_parser_v1.js`/`miner_validator_v1.js`. Второй бакет `luxor-firmware-images` — 19 стоковых SD-recovery образов. Ссылка на пакеты получена из публичного `luxos-installer` 1.19.0 (в нём встроен тестовый GCS service-account; ключ в репозиторий не кладём).
- [x] Формат: remote-install ZIP → `<variant>-remote-install_.../remote-files/`: `<board>-rootfs.tar.gz` (PetaLinux 2017.4/Buildroot: `/etc/hostname=LuxOS`, `/etc/version=20241118133419`, FPGA `luxor_s19_wrapper.bit.bin` 2 083 744 Б; tar, не образ ФС — установщик распаковывает в UBIFS на mtd7/reserve2), `firmware.tar.gz` (веб-UI/CGI, `firmware/version.txt=1.44.0`, одинаков во всех пакетах), ядро (`xilinx`/`xilinx-zcash`: FIT `uImage.nand` 3 894 335 Б, `LuxOS Kernel`; `amlogic`: `Image.tar.gz` → raw ARM64 `Image` 18 582 016 Б + `luxos-amlogic.dtb`; `bbb`: legacy uImage 7 538 058 Б), `luxminer` (4 838 160 Б, UPX ARM32 ELF), `luxupdate` (3 578 492 Б, Rust ARM32 ELF), скрипты установки/утилиты. `xilinx-zcash` дополнительно: `uImage.nand.z15vanilla`, `devicetree.z15vanilla.dtb`, `image.ubi.z15vanilla` (27 131 904 Б, `[Filesystem/ubifs]`), `z15vanilla-fw.tgz`.
- [x] Приватный `Plugins/NyaFsLuxos` (`image.luxos`, aliases `luxos`/`luxor`/`luxor-firmware`/`luxos-fw`/`luxos-remote-install`/`luxor-remote-install`/`luxos-install`, Priority 115, `DetectBeforeCompression`, read-only): разбирает ZIP, снимает общий верхний каталог, отдаёт файлы детьми; rootfs → `rootfs.tar.gz` (Primary), `firmware.tar.gz`, `uImage.nand` (FIT/legacy), Amlogic `Image.tar.gz` распаковывает до `Image`, `luxos-amlogic.dtb`, `image.ubi.z15vanilla` и др. `DetectionCapabilities` только `Magic|ExplicitFormat` (без extension-shortcut; заодно убран `Extension` у `NyaFsHiveon`, чтобы generic `.tgz` не помечался как `hiveon`).
- [x] Проверено CLI на всех 4 реальных пакетах: `inspect` показывает `rootfs.tar.gz [Filesystem/tar comp=GZIP]`, FIT/legacy → `[Kernel/zimage]`, Amlogic `Image [Kernel/image]`, dtb, UBI; `load` xilinx/amlogic/bbb открывает rootfs + `/firmware` (`version.txt=1.44.0`). `NyaFsTests/LuxosTests.cs` 4/4 (xilinx synthetic, amlogic Image unwrap+dtb, bbb legacy uImage, отказы generic zip/random).
- [x] Документация/скрипты/артефакты: `altminers/luxos/{README.md,docs/luxos_formats.md,scripts/luxos_remote_extract.py,artifacts/sample_hashes.txt,artifacts/luxor-*-objects.json,hashes.sha256}`; образцы в `F:\NYAFS\temp\altminers_custom\luxos_dl\`.
- [ ] Не разбирались: пакеты автообновления из `luxor-firmware/stable` (Rust `luxupdate`), подписи (`update.tgz.auth`, `*.sig`), UPX-декомпрессия `luxminer`/`install`; для `xilinx-zcash` `load` объединяет `rootfs.tar.gz` + `image.ubi.z15vanilla` + `z15vanilla-fw.tgz` (изолированный просмотр — через дочерний узел).

## 2026-12-24: SpartaDOS / BW-DOS (.atr) — read/write DONE

- [x] Stage 1 reader: `Plugins/NyaFsAncientFs/SpartaDosReader.cs` + `SpartaDosFilesystemPlugin.cs` (`fs.spartados`, aliases spartados/sparta-dos/bwdos/bw-dos/atari-spartados): ATR 128/256/512-byte sectors, standard packed three-128-byte-boot-sector layout for 256-byte ATRs and full-slot fallback, boot sector `version @0x20` (0x11/0x20/0x21), root map, total/free sectors, bitmap (`bitmapCount` @0x0F, `bitmapFirst` @0x10, bit set=free), volume name ATASCII, sector-map chains (`next/prev`, u16 data sectors, sector 0 = sparse zeros, multi-map), 23-byte directory entries (in-use 0x08, deleted 0x10 skip, subdir 0x20, locked 0x01 -> 0444, normal 0644, dir 0755), timestamps (two-digit year 1980–2079), nested dirs, case-insensitive lookup, `IsComplete`/`IDirectoryIdentity`, `IsFreeSector`.
- [x] Fixture: `NyaFsTests/Fixtures/spartados/spartados-test.atr.gz` (720×128 B ATR, volume TESTDISK: HELLO.TXT, SPARSE.BIN with 64-byte hole via sector 0, SUB/INNER.BIN locked + deleted OLD.BIN skipped), generator `tools/make_spartados_fixture.py`.
- [x] Stage 2 writer: `SpartaDosWriter.cs` + plugin read/write + options `spartados.sector-size` (128/256/512), `spartados.sectors` (default from FsSize or 720), `spartados.name` (1..8 printable ASCII), `spartados.version` (20/21; 512 forces 21), `spartados.sparse-files` (auto/true/false; Hole/Unwritten -> sector 0 sparse). Builds fresh ATR: header paragraph count/actual image length, packed 256 layout (`16+3*128+(N-3)*256`), boot sectors, bitmap @4, sector maps, 23-byte directories (root header MAIN map 0, subdir header parent map), files/dirs only (symlinks/devices/fifo/socket rejected), 8.3 uppercase sanitize, duplicate-name rejection, timestamps zero if outside 1980–2079, locked flag when no write bits.
- [x] Tests: `NyaFsTests/SpartaDosTests.cs` 8/8 (tree read/sparse/multi-map/locked/deleted/timestamps, plugin `ReadToFs`, broken map loop -> `IsComplete=false`, bad boot/header rejects, writer round-trip nested/locked/empty/BIG multi-map/sparse, options + generated holes + import/store, 256 packed header/size + full-slot 256 read, invalid types/options + too-small disk).
- [x] Real image validated: SDX 4.50 `toolkit.atr` (`F:\NYAFS\temp\sparta\toolkit.atr`, 1,474,192 B, 5760×256 packed, volume TOOLKIT, version $21, bitmap 4×3, root map 7): 105 files, 15 dirs, 738,781 bytes content read, 0 nulls, `IsComplete=true` (BAT/BOOT/COMPAT/DLL/DRIVERS/SHELLS/UTILS tree).
- [x] Docs `docs/spartados.md`; public `nyaimagetool` plugin/test/fixture/generator/docs/todo propagation; commits (local, not pushed): public stage 2 commit follows stage 1 `f019fab`.
- [ ] Not done (limits): in-place rebuild of existing SpartaDOS ATR (writer builds fresh images only), deleted-file recovery, hidden/archive flag exposure, boot-loader generation, bitmap sector-ownership cross-check, external Atari oracle CLI (none installed; real SDX tree read used as validation).


## 2026-12-24: Tru64 / Digital UNIX AdvFS (.vdisk) — stage 1 reader DONE

- [x] Найдены материалы: `aspann/advfs-fuse` (GPL-2.0, read-only FUSE/CLI, реальные тестовые образы Tru64 v3/v4 single/clone/stripe + POSIX cksum эталоны), `mmpg-x86/AdvFS` (2026 порт: `include/advfs/ods.h`, детальные docs, `mkfs`/`fsck`/`advfsdb`/log replay — оракул для будущего writer), `TheSledgeHammer/AdvFS`. Клоны в `F:\NYAFS\temp\advfs-fuse`, `F:\NYAFS\temp\advfs-mmpg`; `advfs-tool` и `mkfs_advfs` собраны в WSL.
- [x] Реализован `Plugins/NyaFsAncientFs/AdvfsReader.cs` + `AdvfsFilesystemPlugin.cs` (`fs.advfs`, aliases advfs/tru64/tru64-advfs/digital-unix-advfs/osf-advfs, read-only): magic `0x11081953` @9564, ODS v3/v4, 8192-B pages/512-B blocks, BMT/RBMT пагинация и mcell/record walker (`bCnt` включает 4-байтный заголовок), BMT/RBMT extent maps (v3 self-bootstrap cell0; v4 RBMT cell0 + BMT cell4 через rbmt_map), domain attrs (`BSR_DMN_ATTR/MATTR/VD_ATTR`), BFSDIR tag-directory fileset enumeration (`BSR_BFS_ATTR`, first non-clone или именованный fileset через конструктор), tag-dir lookup + BMT scan fallback, extent resolution (V3 shadow с отбрасыванием primary stubs; V4 XTRA; multi-map chains), sparse/PERM_HOLE/vd_blk==0 clone stub, frag file tag1 (1 KiB slots), inline `BMTR_FS_DATA` (fast symlinks), `BMTR_FS_STAT` (mode/uid/gid/size/times/nlink/frag), 512-B directory blocks/23? variable entries (tag_num u32, entry_size u16, name_count u16, name, trailing tag), deleted skip, symlink `ReadLink`, char/block `ReadDevice` (0:0), `IDirectoryIdentity` (`advfs:<fsTag>:<tagNum>:<seq>`), root `IRootFsInfo`, `IReadCompleteness`, clone fallback one level для файлов и каталогов (v3 stub + v4 PERM_HOLE), POSIX timestamp.
- [x] Фикстуры (реальные 64 MiB Tru64 AXPbox образы из advfs-fuse GPL-2.0, gzip): `NyaFsTests/Fixtures/advfs/advfs-v3-single.vdisk.gz`, `advfs-v4-single.vdisk.gz`, `advfs-v3-clone.vdisk.gz`, `advfs-v4-clone.vdisk.gz`.
- [x] Тесты `NyaFsTests/AdvfsTests.cs` **5/5**: v3/v4 tree (`.tags` 0700, quota 0640 uid20, subdir 0755, random_1k/4k, sparse_test.bin 66560 Б) + POSIX cksum всех данных (значения Tru64 из advfs-fuse), inode/subdir timestamp, plugin Detect + `ReadToFs`, clone fallback (`clone_snap`: original_data.bin/unchanged.bin cksum v3/v4), отказы magic/version/missing fileset.
- [x] Docs `docs/advfs.md`, AGENTS.md (dev), todo dev+public; public nyaimagetool плагин+тест+фикстуры+docs+todo.
- [ ] Stage 2 (TODO): writer свежих AdvFS v3/v4 образов (domain root, BMT/RBMT, BFSDIR/fileset, tag-dir, FS_STAT/FS_DATA, frag file, SBM, FTX log) — опираться на `mmpg-x86/AdvFS/tools/mkfs` + `advfsimg-populate` как оракул; round-trip + `advfs-tool`/`fsck_advfs`.
- [ ] Ограничения stage 1: только один том (без multi-volume/stripe interleave), read-only, нет deleted recovery/xattr/ACL/quota/rdev decode/FileRanges, V4 indexed dirs линейный скан, clone fallback один уровень; `--offset`/BSD disklabel не пробрасываются.


## 2026-12-24: Tru64 / Digital UNIX AdvFS writer DONE (stage 2)

- [x] Реализован `Plugins/NyaFsAncientFs/AdvfsWriter.cs` + plugin read/write (`fs.advfs`): свежие single-volume ODS v4 образы; опции `advfs.name` (fileset 1..31 printable ASCII, default default), `advfs.size` (bytes или K/M/G suffix, auto = FsSize или >=16 MiB; явно 256..262144 pages, кратно 8192). Поддержаны regular files, папки, symlinks (цель хранится как содержимое файла, S_IFLNK); char/block/fifo/socket/dublicate/имена >255 UTF-8/`/`/NUL отклоняются.
- [x] Layout: fake-SB magic на page1+1372 (legacy Tru64); RBMT page2 (cell0 RBMT map -> block32, cell1 SBM, cell2 BFSDIR, cell3 пустой FTXLOG, cell4 BMT, cell5 MISC pages0-1, cell6 VD_ATTR/DMN_ATTR/DMN_MATTR); BMT pages (28 mcells; cell0 dummy, cell1 fileset tag-dir XTNTS -> next cell2 BFS_ATTR, cell3 tag1 frag metadata, cell4 root tag2, cell5.. nodes XTNTS+FS_STAT); BFSDIR tagdir page slot1 -> cell1; fileset tagdir pages (tag1 frag, tag2 root, tags3.. nodes; seq 0x8001 vd1); data extents contiguous (files/symlinks dense page-padded, empty file terminator-only; dirs entries 512-B blocks + free entries + trailer pageType=1, usable 8180); SBM pages bits=1 allocated + XOR. MD5? нет. Timestamps/uid/gid/mode пишутся в 88-Б Tru64 FS_STAT. Dense contiguous, без sparse/frag/inline/hardlinks, один fileset.
- [x] Тесты `NyaFsTests/AdvfsTests.cs` **8/8**: прежние reader-тесты + writer round-trip (маленький/большой/пустой файлы, symlink, вложенная и пустая папки, uid/gid/mode/timestamps, plugin options+ReadToFs), 260 файлов (multi-page directory 2 стр. + multi-page BMT 10 стр.), опции/отказы (bad name/size, dup, fifo, too-small volume, long name).
- [x] Внешняя проверка сгенерированного образа (4 MiB, fileset probevol): `advfs-tool --info/--list/--list -r` из advfs-fuse видит fileset, все файлы/папки/symlink/mode/uid/gid/size/time; отдельный C extractor на библиотеке advfs-fuse прочитал hello.txt, large.bin 25000 Б, empty.bin, link `../target`, subdir/nested.dat с корректными POSIX cksum.
- [x] Docs `docs/advfs.md` (writer/options/layout/limits, 8/8), AGENTS.md (dev), todo dev+public; public nyaimagetool плагин/тест/fixtures/docs/todo + локальный коммит.
- [ ] Ограничения writer: ODS v4 fresh single-volume, dense contiguous (без sparse/frag/inline/hardlink identity), один fileset, special nodes отклоняются; ODS v3 write и in-place нет. Reader limits без изменений (single-volume, clone fallback 1 уровень, no deleted recovery/xattr/ACL/quota/rdev/FileRanges, V4 indexed dirs linear scan).


## 2026-12-25: AdvFS — ODS v3 writer + sparse/frag writer + multi-volume reading DONE

- [x] **ODS v3 writer**: `AdvfsWriter.OdsVersion` (3/4) + plugin option `advfs.version` (4 default / 3); v3 layout: page2=BMT page0 with reserved cells 0 BMT map,1 SBM,2 BFSDIR,3 FTXLOG,4 VD/DMN/MATTR,5 MISC; fileset cells cell6 primary XTNTS -> cell7 BFS_ATTR, cell8 tag1 frag, cell9 root tag2, cell10.. nodes; BMT map from cell0 (block32..), no RBMT; BFSDIR slot1 mcid raw6; BMT page headers megaVersion=3; writer external validated with `advfs-tool --info/--list` + C extractor (all files/frag/nested/symlink cksums OK). Tests 9/9 then 11/11.
- [x] **Sparse/frag-tails writer**: options `advfs.sparse-files` (auto/true/false, `FileRanges` Hole/Unwritten -> sparse extents; Unwritten no flag so hole), `advfs.frag-tails` (true default): file/symlink tail 1..7 KiB stored in tag1 frag file 1 KiB slots (`frag_slot`/`frag_type`/`frag_page_offset`, tail >7 KiB stays dense extent); directories dense; empty file terminator-only; sparse multi-extent descriptors with `BSR_XTNTS.chain_mcid` + chained `BSR_XTRA_XTNTS` overflow cells (32 per cell; NextMcid chunk chain); frag file tag1 real XTNTS+FS_STAT data pages; reader `TryGetFragInfo` + `ReadDir` FileRanges Hole extraction from TERM/PERM_HOLE extents. External validation v4/v3 sparse+frag images: `advfs-tool` list + C extractor read frag tail files (hello 12B, large 25000B with 424B tail, empty, link, nested) and sparse_multi.bin (8 alternating pages, overflow xtra, cksum 2343797495) OK.
- [x] **Multi-volume reading**: `AdvfsReader(IReadOnlyList<byte[]> volumes, source, fileset)` (up to 8) + single-volume wrapper; attaches secondary volumes by `BSR_VD_ATTR.vd_index` after magic/ODS-version/domain-id validation, builds per-volume BMT map (v4 temp RBMT map; v3 BMT map); mcell chains/extents dispatch by vd_index; BTM scan across all volumes; stripe interleave (`BSXMT_STRIPE` shadow-column starts, segment_size, column lookup, merge contiguous runs, final terminator); `VolumeCount`/`TotalVolumeBytes`; `FileRanges` from sparse extents; multi fixture regression: real v3/v4 striped domains (stripe_test.bin cksum 617454444/2909353797, stripe_small.bin 4101904063/731383727), mixed version/domain rejected; plugin stays single-image entry.
- [x] Fixtures added: `advfs-v{3,4}-stripe-vol{1,2}.vdisk.gz` (4 real stripe images from advfs-fuse, gzip 73-379 KB). Tests `NyaFsTests/AdvfsTests.cs` **11/11** (dev+public). Docs `docs/advfs.md` updated (writer options/layout, reader multi-volume API/sparse FileRanges/limits), AGENTS.md (dev), todo dev+public.
- [x] Public nyaimagetool propagation + local commit (after fe505b9).
- [ ] Remaining limits: writer fresh ODS v3/v4 single-volume only, one fileset, no hardlinks/inline data, special nodes rejected, frag tails max 7 KiB; reader plugin single-file entry for multi-volume (API accepts volume list), no deleted recovery/xattr/ACL/quota/rdev decode, V4 indexed dirs linear scan, clone fallback one level.


## 2026-12-25: AdvFS доработки — inline, hardlinks, special nodes, multi-volume plugin DONE

- [x] Inline `BMTR_FS_DATA` writer: option `advfs.inline-data` (default true); non-empty regular files/symlinks 1..256 B without sparse ranges stored inline; <=88 B in primary XTNTS+FS_STAT mcell, 89..256 B in one chained metadata mcell (`next_mcid`, same tag); 257+ go to sparse/dense extents + optional frag tail. Reader `HasInlineData(path)`; `BMTR_FS_DATA` max 256 B writer (reader up to 264).
- [x] Hardlinks: writer deduplicates regular files sharing `HardlinkId` (first name canonical owns mcell/data/frag/tag, later names directory entries with same tag; FS_STAT nlink=number names); reader exposes shared InodeId/LinkCount. Verified both names read same content; external `advfs-tool --list` shows nlink=2.
- [x] Special nodes: writer supports char/block/fifo/socket (char/block `Major`/`Minor` from universal items, FS_STAT @12 rdev `(major<<8)|minor`, major<=0xFFFFFF minor<=255; invalid device numbers rejected); reader `ReadDevice` decodes same; external `advfs-tool --list` shows crw/brw/prw/srw types/modes.
- [x] Multi-volume plugin interface: single `byte[]` `AdvfsReader` auto-splits concatenated member volumes (each volume length from VD_ATTR.vd_blk_cnt*512; next magic required; up to 8) so `cat vol1 vol2 > domain.bin` loads via normal plugin DetectFilesystem/GetFilesystemReader; real v3/v4 stripe concatenated fixtures imported via plugin `ReadToFs` with cksums intact. List constructor remains for separate buffers.
- [x] Tests `NyaFsTests/AdvfsTests.cs` **12/12** (dev; add inline/hardlink/special for ODS v4 and v3, inline disabled/plugin option, concat volume plugin import in multi-volume test). External rich-probe validation (v4): `advfs-tool` + C extractor OK for inline/frag/sparse content cksums and special types/nlink.
- [x] Docs `docs/advfs.md` updated (writer options/layout, special/hardlinks/rdev, concatenated volumes API, tests 12, limits); AGENTS.md (dev), todo dev+public.
- [ ] Remaining limits: fresh single-volume v3/v4 writer only, one fileset, inline only non-sparse 1..256 B, frag tail <=7 KiB, no xattr/ACL/quota/deleted recovery; V4 indexed dirs linear; clone fallback one level; rdev encoding convention not verifiable via advfs-tool.


## 2026-12-25: Apple Pascal / UCSD p-System - read/write DONE

- [x] Reader/writer plugin `fs.pascal` (aliases `apple-pascal`/`ucsd`/`ucsd-pascal`/`p-system`/`pascal-fs`, Priority 10) in `Plugins/NyaFsAncientFs`: `PascalFormat.cs`, `PascalReader.cs`, `PascalWriter.cs`, `PascalFilesystemPlugin.cs`; extensions `.dsk/.do/.po`.
- [x] Layout: 512-byte blocks; blocks 0-1 boot, blocks 2-5 fixed 2048-byte directory (26-byte header + max 77 entries sorted by start block), files contiguous from block 6, no bitmap. `.dsk/.do` DOS 3.3 sector order with `[0,14,13,12,11,10,9,8,7,6,5,4,3,2,1,15]` half-block mapping; `.po` ProDOS block order. Auto-detect order from header/entry scoring at block 2; `.po` tie preference. Header/entry fields: type word low nibble (1 bad/2 code/3 text/4 info/5 data/6 graf/7 foto/8 secure dir), STRING[15] name, last-byte count, packed date (year7/day5/month4; 0..39=2000..2039, 40..99=1940..1999, 100..127=2000..2027; zero month/invalid=>MinValue). Reader exposes `VolumeName`, `TotalBlocks`, `DeclaredFileCount`/`FileCount`, `ProDosOrder`/`SectorOrder`, `VolumeModified`, `IsComplete`/`SkippedEntries`, `GetFileType`/`GetFileTypeWord`/`GetFileStartBlock`/`GetFileEndBlock`/`GetFileLastByte`; root 0755/files 0644; raw bytes (TEXT header/DLE not decoded). Malformed entries skipped with `IsComplete=false`; `last_bytes=0` on non-empty file treated as 512.
- [x] Writer fresh flat root only: regular non-empty files 1..77, names 1..15 printable ASCII (uppercased, `/`/`\` rejected, case-insensitive duplicate reject); rejects dirs/symlinks/devices/fifo/socket/empty files; sequential allocation from block 6; options `pascal.volume` (1..7 printable, upper), `pascal.blocks` (6..65535; default FsSize if valid or 280), `pascal.order` (`dos33` default/`prodos`), `pascal.type` (`auto` by `.BAD/.CODE/.TEXT/.INFO/.DATA/.GRAF/.FOTO`, else data; explicit bad/code/text/info/data/graf/foto/securdir); volume date = newest file date, access date 0; ignores permissions/uid/gid.
- [x] Fixture `NyaFsTests/Fixtures/pascal/pascal-sample.dsk.gz` (real `A2PascalExamples.zip/PASCAL08.DSK`, volume PSCAL08, 280 blocks, 23 files = 15 TEXT + 8 CODE, partial last blocks 208/282 bytes) + README. Tests `NyaFsTests/PascalTests.cs` **10/10**: real fixture read/types/dates/SHA, ProDOS-order clone + wrong extension, plugin detect/import, corrupt rejection, writer round-trip/types/dates/partial+full last block, ProDOS order + raw header + option validation, real fixture rebuild, unsupported node/name/duplicate/77/78/size rejects, corrupt entry incomplete fallback, `store ... ramfs pascal` pipeline.
- [x] Independent checker `tools/checkers/apple-pascal/pascal_tool.py` (`check`, both orders, header/directory/contiguity/names/types/SHA-256) reports OK on fixture and writer DOS/ProDOS outputs; writer outputs validated externally with `hughbe/ApplePascalVolumeReader` dumper (DOS `.dsk`: types/sizes/start/dates, extracted code/data SHA match) and `a2til.pascal` (ProDOS `.po` writer + converted fixture: names/types/blocks/sizes/SHA match). All 54 real sample images (779 files) parsed with `IsComplete=true`, 0 skipped entries.
- [x] Docs `docs/pascal.md`; AGENTS.md dev; checker README; public `nyaimagetool` plugin/tests/fixture/checker/docs/todo propagation (local commits, not pushed).
- [ ] Remaining limits: fresh images only (no in-place edit/delete/undelete/Krunch), flat root max 77 files, no empty files (Apple Pascal deletes zero last-byte entries at boot), names 1..15 ASCII, no dirs/symlinks/devices/fifo/socket/xattr/ACL/quota/hardlink identity, no TEXT/CODE decoding, date-only 1940..2039, fixed 512-byte blocks, no ProFile Manager partition wrapper or WOZ/SCP flux decoding.


## 2026-12-25: Apple SOS (Apple III) - read/write DONE

- [x] Research/validation: SOS uses the ProDOS hierarchical filesystem layout (512-B blocks, 39-B entries, 12/13 entries per block, bitmap 1=free, seedling/sapling/tree, sparse zero pointers, subdirectories). Real SOS volumes carry marker `0x75` in the volume header reserved field; `.dsk` files are DOS 3.3 sector order, `.po` ProDOS block order. Real Apple III images from apple3.org (SOS 1.0/1.3 SysUtils, SystemDemo, COBOL Demo/Boot, REVISION.A01, DrawOnThree2) downloaded; system source: Apple III SOS Reference Manual, CiderPress ProDOS notes.
- [x] Reader: `Plugins/NyaFsAncientFs/SosFormat.cs`, `SosReader.cs` (`fs.sos`, aliases `apple-sos`/`apple3`/`apple-iii`/`sos-fs`, Priority 10, read/write). Both sector orders auto-detected; SOS `IsSos` requires `0x75` marker (generic ProDOS marker-zero stays with `fs.prodos`); volume/subdir header fields; `entries_per_block` 12 (SOS 1.0) and 13 (SOS 1.2+/ProDOS) honored; recursive chained subdirectories with cycle/range checks and parent/header validation; dates/time (ProDOS/SOS packed 32-bit, year mapping, zero/invalid => MinValue); access->mode (write bit: 0644/0755 else 0444/0555); aux/type/access/storage accessors; sparse zero-block reads; sapling/tree split pointers (high bytes at +256 for both index and master); malformed/unsupported/duplicates => `IsComplete=false`/`SkippedEntries`; `IDirectoryIdentity` (`sos:<keyblock>`), `IRootFsInfo`.
- [x] Writer: `SosWriter.cs` fresh hierarchical SOS images incl. nested/empty dirs, empty files (seedling block allocated), seedling/sapling/tree, sparse (`sos.sparse-files` auto/true/false, Hole/Unwritten -> zero pointers, first block always allocated), strict SOS names (A-Z0-9. start letter 1..15 upper) & volume names, root 4 blocks fixed + auto-grown subdir chains, correct parent pointer/entry number (1-based incl. header), markers `0x75` volume / `0x76` subdir, exact free=1 bitmap, DOS-order `.dsk`/ProDOS `.po` output; options `sos.name` (SOSVOL), `sos.blocks` (8..65535 default FsSize or 280), `sos.order` (dos33 default/prodos), `sos.entries-per-block` (12/13), `sos.type` (auto extension mapping or explicit types), `sos.sparse-files`; rejects symlinks/devices/fifo/socket/invalid names/duplicates/root >capacity/insufficient blocks. Plugin option validation `TryApplyOption`.
- [x] Drive-by fixes: `ProDosReader.ReadFile`/`ProDosWriter.WriteFile` tree master index high bytes now read/write at +256 (not +128), and `ProDosWriter.WriteBitmap` now uses free=1/used=0; new `ProDosTests.ProDos_TreeFileRoundTrip` (131073-byte tree file) passes (ProDosTests 5/5).
- [x] Fixtures: `NyaFsTests/Fixtures/sos/sos-10-sysutils.dsk.gz` (real Apple 3 SOS 1.0 System Utilities, volume UTILITY, epb12, 13 files, read-only/writable, aux `$54`, zero timestamp), `sos-cobol-demo.dsk.gz` (real COBOL Demo Disk 5, volume DEMO, epb13, nested `COBOL` subdir with `FORMS2.*` 4 files, sapling+seedling). README with sources/hashes.
- [x] Tests `NyaFsTests/SosTests.cs` **9/9** (real SOS1.0, real nested COBOL, ProDOS clone + marker separation, plugin import + pipeline load, corrupt/duplicate incomplete, writer nested/sparse/tree/empty/file roundtrip, writer ProDOS order/epb12/explicit type/dense + options, rejects, store pipeline). Checker `tools/checkers/apple-sos/sos_tool.py` validates both sector orders, headers/subdirs/parent pointers/chains/seedling/sapling/tree/sparse/SHA-256/bitmap exact; OK on both real fixtures and writer `.po`/`.dsk` outputs.
- [x] External validation: AppleCommander 1.3.5.13 lists real `.po` fixtures and writer `.po` + converted DOS output (incl. nested `SUB` 16 files + `EMPTY`, dates/types/free bytes 3072 for harness tree), raw `-g` extraction SHA matches for HELLO.TEXT, READONLY.DATA, BIG.BIN, SPARSE.BIN, SPARSETREE.BIN, SUB/FILE00, SUB/FILE15; it also added ADDED.TXT and deleted BIG.BIN in a copy, and `SosReader` read the modified image complete. CLI `NyaImageTool` auto-detects writer/fixture SOS images, lists nested dirs, and still detects ProDOS corpus `samples.po` as prodos. Checker OK on 6 of 7 real apple3.org images (SystemDemo has one unreferenced allocated bitmap block 164 - stale/used bit, reader ignores bitmap).
- [x] Docs `docs/sos.md`, `docs/prodos.md` updated, AGENTS.md (dev), checker README; public `nyaimagetool` propagation (plugin/tests/fixtures/checker/docs/todo). Local commit, not pushed.
- [ ] Remaining limits: fresh writer only, reader read-only existing; no symlinks/devices/fifo/socket/hardlink identity/xattr/ACL/ownership/resource forks; GS/OS extended `0x05` and Pascal area `0x04` not decoded (mark incomplete); writer aux always 0 and type from option/extension (not preserved from reader); seconds dropped; DOS-order images require whole tracks; no WOZ/SCP flux or copy-protected volume-number validation; generic marker-zero ProDOS still handled by older `fs.prodos` (not promoted to SOS reader).
