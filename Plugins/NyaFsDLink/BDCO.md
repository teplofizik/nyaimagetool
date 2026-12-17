# BDCO codec notes

Working notes on the payload codec of the D-Link/BDCOM `BDCO` container
(DI-1750, DI-2630, DI-3660). The container itself is implemented in
`BdcoImage`/`NyaFsBdcoPlugin`; this file records what is known about the body
so the next attempt does not repeat the dead ends.

## Container (confirmed)

Big-endian, validated by the plugin against the file size:

| Offset | Field |
|---|---|
| `0x00` | `BDCO` |
| `0x04` | u32 version (1) |
| `0x08` | u32 `0x00006004` |
| `0x0C` | u32 `0x00006000` |
| `0x10` | u32 payload size |
| `0x14` | u32 header size (`0x840`), payload starts here |
| `0x18` | 16-byte firmware tag, not a hash |
| `0x28` | 8 zero bytes |
| `0x30` | 2064-byte block |
| `header` | payload until EOF |

The tag decodes as `F1 <minor> <patch> <release> <build…>`:

- DI-2630 `F1 03 01 53 07 D4 00 06 …` → **1.3.1S**
- DI-1750 `F1 03 01 4C 07 D3 00 0B …` → **1.3.1L**

Both samples match their file names (`2015…_1.3.1S`, `bd3700-1.3.1L-full.bin`),
so the four leading bytes are the version, not a digest. Bytes 4.. of the tag
(`07 D4 00 06 …` / `07 D3 00 0B …`) look like build date/checksum material and
are still unidentified.

The 2064-byte block at `0x30` was analysed further: it is `256 × 8` bytes plus
`"system\0\0"` and 8 zero bytes at the end (`0x830..0x83F`). The 256 8-byte
records have bytes mostly in the `0x20..0x4F` range in even positions and
high-entropy odd positions (entropy ~7.0), so it may be a static hash/dictionary
table rather than a simple preset text dictionary. Header size `0x840` and
payload offset remain confirmed by the exact file-size equality.

Payload sizes: DI-2630 `0x5E7FC1` (6,193,089), DI-1750 `0x5A919F` (5,935,519).
Both files are exactly `header + payload`.

## What the payload looks like

- Entropy ≈ 7.4 overall; per-16-byte-position histograms are identical, so it is
  a plain byte stream, not 16-byte records.
- Literals are stored raw: readable BDROS strings survive, e.g.
  `Welcome to BDCOM!`, `System Initialization Failed: insufficie…`,
  `Processor : MPC860T(Rev…`, `GSBLK setup error`, `ISDN BRI`, `E1/RI`.
- Text runs are short (max 18 printable bytes around offset 0x800..0x20000,
  mostly 4..8), and are interrupted by 1–3 byte binary values. Some inserts
  replace nothing (`Proce 00 00 ssor`, `Processor : M 00 04 PC860T`), others
  replace characters (`memory av 10 E8 abl`). The split points differ between
  the DI-2630 and DI-1750 builds, so this is a compressor artefact and not a
  fragmented string table.
- Byte values that are multiples of 0x10 are over-represented by ~35 %
  (aligned offsets/pointers), there is a local excess of `0x79` around
  `0x580000`, and some areas behave like bitmaps/tables.

Working hypothesis: literal-preserving LZ77 (LZSS family) with 1–3 byte match
codes, most likely a vendor fork of an embedded LZO/LZSS implementation.

## Tried and rejected

Start offsets `0x30`, `0x40`, `0x840`, `0x841`–`0x850` were tried; where a
decoder has parameters they were swept as noted.

| Codec | Result |
|---|---|
| gzip / zlib / raw deflate | no stream |
| xz / LZMA alone / raw LZMA (lc 0–4, lp 0–2, pb 0–2, dict 64 KiB–64 MiB) | no stream |
| bzip2 | no stream |
| zstd | no frame magic |
| LZ4 block (raw), LZF, FastLZ level 1/2 | invalid offset within the first few tokens |
| LZJB | invalid offset after 11 bytes |
| LZNT1 (16-bit flag word, 12-bit offset, 4-bit length) | invalid offset immediately |
| classic LZSS (flag byte per 8 tokens, 8/16-bit flags, 8–14 bit offsets, 3–8 bit lengths, thresholds 0–3, LSB/MSB flag order, literal/match polarity, ring buffer and output-window variants) | no variant decodes the known strings |
| LZO1X (manual port + `NyaLZO.LZO1xDecompressor`, MiniLZO-based) | `ArgumentException: Offset is negative!` on every start offset |
| `encrpted_img`/`encimg` AES keys, plain ECB, AES-CBC blocks | not applicable: text would not survive |

The NyaLZO attempt matters: it rules out stock LZO1X (`lzo1x_decompress_safe`)
for these start offsets, so the remaining candidates are a vendor-modified LZO,
a custom LZSS with a non-standard token grammar, or a stream that starts inside
the 0x30..0x840 block rather than at 0x840.

## Ideas for the next session

1. Find a **PMON/bootloader** image for the same BD3700/BD5000 platform. The
   decompressor is normally in the boot ROM or PMON; a plain (uncompressed)
   bootloader dump would give the exact algorithm.
2. Compare **DI-3660** (`bd5000-1.3.1L-full.bin`) and the remaining 13 BDCO
   files. If a build ships uncompressed sections, alignment against the
   compressed ones reveals the literal/match grammar.
3. The 2064-byte block at `0x30` is unexplained. It may be a **preset
   dictionary**, a Huffman/code table, or the tail of a previous section. Try
   running the LZSS sweep with it as a dictionary/history prefix, and test
   whether its bytes appear as literal matches early in the payload.
4. Re-check LZO with the `17 01` **bitstream version 1** prefix that NyaLZO
   recognises, and with the payload prepended by a synthetic dictionary.
5. Look for **BDCOM GPL sources** (they publish GPL dumps for some products) and
   for the Windows upgrade tool; the packer name sometimes leaks into strings
   or into the tool's resources.
6. Keep a scoring harness: decode a candidate stream, score on Latin-word
   density plus the known anchors (`System Initialization Failed`,
   `Welcome to BDCOM!`). The current negatives were decided by invalid offsets
   rather than by score, so a partial decoder could still be ranked usefully.

## Practical workaround

`tools/bdco_strings.py` extracts readable text from any BDCO payload, tolerating
1–3 byte gaps, with payload offsets:

```
python tools/bdco_strings.py di2630.bin --min 8 --gap 3 --out strings.txt
```

That is enough to recover version banners, error messages, protocol names and
feature lists while the codec stays open.

## Samples

- `private/vendor-raw/bdco-di2630.bin` — `di1750_2630_1.3.1S.bin`, 6,195,201 bytes,
  version tag `1.3.1S`, payload `0x840+0x5E7FC1`.
- `private/vendor-raw/bdco-di1750.bin` — `bd3700-1.3.1L-full.bin`, 5,937,631 bytes,
  version tag `1.3.1L`, payload `0x840+0x5A919F`.
