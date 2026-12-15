# NyaFsNokia

Nokia NBU backup files.

- `image.nbu` (aliases `nbu`, `nokia-nbu`, `nokia-backup`) — read-only.
  Binary backups expose every TOC section as `sectionN_<name>` (contacts,
  messages, files, settings, …) using lazy windows; the contents can be
  arbitrary, so each section is extracted as-is. UTF-16LE VMSG message backups
  are exposed as `messages.txt` (UTF-8).
- Detection: the text form is recognised by its UTF-16LE `BEGIN:VMSG` marker;
  the binary form is recognised structurally (TOC pointers, metadata strings)
  and by the `.nbu` extension.
- Nokia `NBF` (ZIP archive) and `NFB`/`NFC` (text phonebook/messages) are
  different formats and are not parsed by this plugin.

```text
inspect backup.nbu            # IMEI, model, firmware, backup time, sections
load backup.nbu
extract <file> section0_Internal_files out.bin
extract <file> messages.txt out.txt
```

## Samples

- Text VMSG backup: `radiand/nbu-analyzer` `example.nbu` (2 406 B), corpus
  `private/vendor-raw/nokia-example.nbu`.
- Binary NBU: format from `jdsn/nbuexplorer` (`FormMain.OpenFile.cs`) and
  `tbvdm/nbu-export` (`nbu.c`). No public binary NBU sample yet; the parser is
  covered by a synthetic fixture in `NyaFsTests/NbuTests.cs`.
- Tests: `NyaFsTests/NbuTests.cs`.
