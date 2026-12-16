using NyaFs.ImageFormat.Compressors;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace NyaFsUefi
{
    public sealed class UefiSection
    {
        public int Type;
        public string TypeName;
        public string Guid;
        public string SubGuid;
        public string Compression;
        public bool Unsupported;
        public byte[] Data;
        public List<UefiSection> Children = new List<UefiSection>();
        public UefiVolume EmbeddedVolume;
    }

    public sealed class UefiFile
    {
        public string Guid;
        public byte Type;
        public string TypeName;
        public byte Attributes;
        public byte State;
        public long Offset;
        public long Size;
        public string UiName;
        public byte[] RawData;
        public List<UefiSection> Sections = new List<UefiSection>();
        public bool Unsupported;
    }

    public sealed class UefiVolume
    {
        public long Offset;
        public long Length;
        public string FileSystemGuid;
        public string FileSystemName;
        public string ExtendedName;
        public ushort HeaderLength;
        public bool ChecksumValid;
        public ulong Attributes;
        public byte Revision;
        public string BlockMap;
        public bool Incomplete;
        public List<UefiFile> Files = new List<UefiFile>();
    }

    public sealed class UefiFsNode
    {
        public string Name;
        public bool IsDirectory;
        public byte[] Data;
        public List<UefiFsNode> Children = new List<UefiFsNode>();
    }

    /// <summary>
    /// UEFI PI Firmware Volume / FFS / section parser (read-only). Handles FV
    /// headers with checksum verification, FFS2/FFS3 files (including large
    /// files), nested sections, uncompressed compression sections, LZMA
    /// guided sections and embedded firmware volume image sections.
    /// </summary>
    public sealed class UefiFirmwareImage
    {
        public const int MaxFirmwareSize = 128 * 1024 * 1024;
        public const int MaxDecompressedSize = 128 * 1024 * 1024;
        private const int MaxDepth = 24;
        private const int MaxSections = 100000;

        private static readonly byte[] Signature = { (byte)'_', (byte)'F', (byte)'V', (byte)'H' };

        public readonly UefiVolume[] Volumes;
        public readonly bool Complete;
        public readonly int FileCount;
        public readonly int SectionCount;
        public readonly int UnsupportedSections;
        public readonly int UnsupportedFiles;

        private UefiFirmwareImage(UefiVolume[] Volumes, bool Complete, int FileCount,
            int SectionCount, int UnsupportedSections, int UnsupportedFiles)
        {
            this.Volumes = Volumes;
            this.Complete = Complete;
            this.FileCount = FileCount;
            this.SectionCount = SectionCount;
            this.UnsupportedSections = UnsupportedSections;
            this.UnsupportedFiles = UnsupportedFiles;
        }

        private sealed class ParseState
        {
            public int SectionCount;
            public int UnsupportedSections;
            public bool Incomplete;
        }

        public static bool Detect(byte[] Data) => TryParse(Data) != null;

        public static UefiFirmwareImage TryParse(byte[] Data)
        {
            if ((Data == null) || (Data.Length < 0x40) || (Data.Length > MaxFirmwareSize))
                return null;

            var Volumes = new List<UefiVolume>();
            var State = new ParseState();
            int Search = 0;
            while (Search + 4 <= Data.Length)
            {
                int Rel = Data.AsSpan(Search).IndexOf(Signature);
                if (Rel < 0)
                    break;
                int Pos = Search + Rel;
                Search = Pos + 1;
                int Start = Pos - 0x28;
                if ((Start < 0) || ((Start & 7) != 0))
                    continue;
                if (!TryValidateVolume(Data, Start, out int Length))
                    continue;

                bool Overlaps = false;
                foreach (var V in Volumes)
                    if ((Start < V.Offset + V.Length) && (V.Offset < Start + Length))
                        Overlaps = true;
                if (Overlaps)
                    continue;

                var Volume = ParseVolume(Data, Start, Length, 0, State);
                if (Volume != null)
                {
                    Volumes.Add(Volume);
                    Search = Start + Length;
                }
            }

            if (Volumes.Count == 0)
                return null;

            int Files = 0;
            int UnsupportedFiles = 0;
            foreach (var V in Volumes)
                CountVolume(V, ref Files, ref UnsupportedFiles);
            return new UefiFirmwareImage(Volumes.ToArray(), !State.Incomplete, Files,
                State.SectionCount, State.UnsupportedSections, UnsupportedFiles);
        }

        private static void CountVolume(UefiVolume Volume, ref int Files, ref int UnsupportedFiles)
        {
            if (Volume == null)
                return;
            foreach (var F in Volume.Files)
            {
                Files++;
                if (F.Unsupported)
                    UnsupportedFiles++;
                CountSections(F.Sections, ref Files, ref UnsupportedFiles);
            }
        }

        private static void CountSections(List<UefiSection> Sections, ref int Files, ref int UnsupportedFiles)
        {
            if (Sections == null)
                return;
            foreach (var S in Sections)
            {
                if (S.EmbeddedVolume != null)
                    CountVolume(S.EmbeddedVolume, ref Files, ref UnsupportedFiles);
                CountSections(S.Children, ref Files, ref UnsupportedFiles);
            }
        }

        private static bool TryValidateVolume(byte[] Data, int Start, out int Length)
        {
            Length = 0;
            if ((Start < 0) || (Start + 0x38 > Data.Length))
                return false;
            if ((Data[Start + 0x28] != (byte)'_') || (Data[Start + 0x29] != (byte)'F') ||
                (Data[Start + 0x2A] != (byte)'V') || (Data[Start + 0x2B] != (byte)'H'))
                return false;

            ulong FvLength = ReadU64(Data, Start + 0x20);
            if ((FvLength < 0x38) || (FvLength > (ulong)(Data.Length - Start)) ||
                (FvLength > MaxFirmwareSize))
                return false;
            int HeaderLength = ReadU16(Data, Start + 0x30);
            if ((HeaderLength < 0x38) || (HeaderLength > (int)FvLength) || ((HeaderLength & 1) != 0))
                return false;
            byte Revision = Data[Start + 0x37];
            if ((Revision < 1) || (Revision > 2))
                return false;

            int Checksum = 0;
            for (int I = 0; I < HeaderLength; I += 2)
                Checksum += Data[Start + I] | (Data[Start + I + 1] << 8);
            if ((Checksum & 0xFFFF) != 0)
                return false;

            bool AnyBlock = false;
            bool Terminated = false;
            for (int Pos = 0x38; Pos + 8 <= HeaderLength; Pos += 8)
            {
                uint Count = ReadU32(Data, Start + Pos);
                uint BlockSize = ReadU32(Data, Start + Pos + 4);
                if ((Count == 0) && (BlockSize == 0))
                {
                    Terminated = true;
                    break;
                }
                if ((Count == 0) || (BlockSize == 0))
                    return false;
                AnyBlock = true;
            }
            if (!AnyBlock || !Terminated)
                return false;

            Length = (int)FvLength;
            return true;
        }

        private static UefiVolume ParseVolume(byte[] Data, int Start, int Length, int Depth, ParseState State)
        {
            if ((Depth > MaxDepth) || (Start < 0) || (Start + Length > Data.Length) || (Length < 0x38))
                return null;

            var Volume = new UefiVolume
            {
                Offset = Start,
                Length = Length,
                FileSystemGuid = ReadGuid(Data, Start + 0x10),
                FileSystemName = FileSystemName(ReadGuid(Data, Start + 0x10)),
                Attributes = ReadU32(Data, Start + 0x2C),
                HeaderLength = (ushort)ReadU16(Data, Start + 0x30),
                ChecksumValid = true,
                Revision = Data[Start + 0x37]
            };

            var Maps = new List<string>();
            for (int Pos = 0x38; Pos + 8 <= Volume.HeaderLength; Pos += 8)
            {
                uint Count = ReadU32(Data, Start + Pos);
                uint BlockSize = ReadU32(Data, Start + Pos + 4);
                if ((Count == 0) && (BlockSize == 0))
                    break;
                Maps.Add($"{Count}x{BlockSize}");
            }
            Volume.BlockMap = String.Join(",", Maps);

            int ExtOffset = ReadU16(Data, Start + 0x34);
            if ((ExtOffset != 0) && (ExtOffset + 20 <= Length))
            {
                int ExtSize = (int)ReadU32(Data, Start + ExtOffset + 16);
                if ((ExtSize >= 20) && (ExtOffset + ExtSize <= Length))
                    Volume.ExtendedName = ReadGuid(Data, Start + ExtOffset);
            }

            int End = Start + Length;
            int Offset = Start + Volume.HeaderLength;
            while (Offset + 24 <= End)
            {
                bool AllFF = true;
                bool AllZero = true;
                for (int I = 0; I < 24; I++)
                {
                    byte B = Data[Offset + I];
                    if (B != 0xFF) AllFF = false;
                    if (B != 0x00) AllZero = false;
                    if (!AllFF && !AllZero) break;
                }
                if (AllFF || AllZero)
                    break;

                var Guid = ReadGuid(Data, Offset);
                int Type = Data[Offset + 18];
                int Attributes = Data[Offset + 19];
                int Size24 = Data[Offset + 20] | (Data[Offset + 21] << 8) | (Data[Offset + 22] << 16);
                byte StateByte = Data[Offset + 23];
                int HeaderSize = 24;
                ulong SizeValue = (uint)Size24;

                if (((Attributes & 0x01) != 0) && (Size24 == 0))
                {
                    if (Offset + 32 > End)
                    {
                        Volume.Incomplete = true;
                        State.Incomplete = true;
                        break;
                    }
                    SizeValue = ReadU64(Data, Offset + 24);
                    HeaderSize = 32;
                }

                if ((SizeValue < (ulong)HeaderSize) || (SizeValue > Int32.MaxValue) ||
                    ((ulong)(Offset - Start) + SizeValue > (ulong)Length))
                {
                    Volume.Incomplete = true;
                    State.Incomplete = true;
                    break;
                }
                int Size = (int)SizeValue;

                if (Type != 0xF0) // FFS_PAD
                {
                    var File = new UefiFile
                    {
                        Guid = Guid,
                        Type = (byte)Type,
                        TypeName = FileTypeName(Type),
                        Attributes = (byte)Attributes,
                        State = StateByte,
                        Offset = Offset,
                        Size = Size
                    };

                    var Payload = Slice(Data, Offset + HeaderSize, Size - HeaderSize);
                    if (Type == 0x01) // RAW file
                    {
                        File.RawData = Payload;
                    }
                    else
                    {
                        var Sections = ParseSections(Payload, Depth + 1, State);
                        if ((Sections.Count == 0) && (Payload.Length > 0))
                            File.RawData = Payload;
                        else
                            File.Sections = Sections;
                    }
                    File.UiName = FindUiName(File.Sections);
                    File.Unsupported = HasUnsupported(File.Sections);
                    Volume.Files.Add(File);
                }

                int Relative = Offset - Start;
                int NextRelative = (int)(((long)Relative + Size + 7) & ~7L);
                if (NextRelative <= Relative)
                    break;
                Offset = Start + NextRelative;
            }

            return Volume;
        }

        private static List<UefiSection> ParseSections(byte[] Data, int Depth, ParseState State)
        {
            var Result = new List<UefiSection>();
            if ((Data == null) || (Depth > MaxDepth) || (State.SectionCount > MaxSections))
            {
                State.Incomplete = true;
                return Result;
            }

            int Offset = 0;
            while (Offset + 4 <= Data.Length)
            {
                if (State.SectionCount >= MaxSections)
                {
                    State.Incomplete = true;
                    break;
                }

                uint Size24 = (uint)(Data[Offset] | (Data[Offset + 1] << 8) | (Data[Offset + 2] << 16));
                int Type = Data[Offset + 3];
                int HeaderSize = 4;
                ulong SizeValue = Size24;
                if (Size24 == 0xFFFFFF)
                {
                    if (Offset + 8 > Data.Length)
                    {
                        State.Incomplete = true;
                        break;
                    }
                    SizeValue = ReadU32(Data, Offset + 4);
                    HeaderSize = 8;
                }
                if ((SizeValue < (ulong)HeaderSize) || (SizeValue > (ulong)(Data.Length - Offset)) ||
                    (SizeValue > (ulong)Int32.MaxValue))
                {
                    State.Incomplete = true;
                    break;
                }
                int Size = (int)SizeValue;
                int BodyOffset = Offset + HeaderSize;
                int BodyLength = Size - HeaderSize;

                State.SectionCount++;
                var Section = ParseSection(Data, Offset, Size, BodyOffset, BodyLength, Type, HeaderSize, Depth, State);
                if (Section != null)
                    Result.Add(Section);

                int Next = (Offset + Size + 3) & ~3;
                if (Next <= Offset)
                    break;
                Offset = Next;
            }
            return Result;
        }

        private static UefiSection ParseSection(byte[] Data, int SectionOffset, int SectionSize,
            int BodyOffset, int BodyLength, int Type, int HeaderSize, int Depth, ParseState State)
        {
            var Section = new UefiSection
            {
                Type = Type,
                TypeName = SectionTypeName(Type)
            };

            if (Type == 0x01) // EFI_SECTION_COMPRESSION
            {
                if (BodyLength < 5)
                {
                    Section.Data = Slice(Data, BodyOffset, BodyLength);
                    Section.Compression = "truncated";
                    Section.Unsupported = true;
                    State.UnsupportedSections++;
                    State.Incomplete = true;
                    return Section;
                }
                uint UncompressedLength = ReadU32(Data, BodyOffset);
                byte CompressionType = Data[BodyOffset + 4];
                int PayloadOffset = BodyOffset + 5;
                int PayloadLength = BodyLength - 5;
                if (CompressionType == 0)
                {
                    var Inner = Slice(Data, PayloadOffset, PayloadLength);
                    var Children = ParseSections(Inner, Depth + 1, State);
                    if (Children.Count > 0)
                    {
                        Section.Children = Children;
                        Section.Compression = "none";
                    }
                    else
                    {
                        Section.Data = Inner;
                        Section.Compression = "none";
                    }
                }
                else
                {
                    Section.Data = Slice(Data, PayloadOffset, PayloadLength);
                    Section.Compression = CompressionType == 1 ? "tiano" : $"type{CompressionType}";
                    Section.Unsupported = true;
                    State.UnsupportedSections++;
                    State.Incomplete = true;
                }
                return Section;
            }

            if (Type == 0x02) // EFI_SECTION_GUID_DEFINED
            {
                if (BodyLength < 20)
                {
                    Section.Data = Slice(Data, BodyOffset, BodyLength);
                    Section.Compression = "truncated";
                    Section.Unsupported = true;
                    State.UnsupportedSections++;
                    State.Incomplete = true;
                    return Section;
                }
                var Guid = ReadGuid(Data, BodyOffset);
                int DataOffset = ReadU16(Data, BodyOffset + 16);
                int Attributes = ReadU16(Data, BodyOffset + 18);
                Section.Guid = Guid;
                int MinimumDataOffset = HeaderSize + 20;
                int AbsoluteData = DataOffset;
                if ((AbsoluteData < MinimumDataOffset) || (AbsoluteData > SectionSize))
                    AbsoluteData = MinimumDataOffset;
                int PayloadRel = AbsoluteData - HeaderSize;
                if ((PayloadRel < 20) || (PayloadRel > BodyLength))
                    PayloadRel = Math.Min(20, BodyLength);
                var Payload = Slice(Data, BodyOffset + PayloadRel, BodyLength - PayloadRel);

                var Normalized = Guid.ToLowerInvariant();
                if ((Normalized == "ee4e5898-3914-4259-9d6e-dc7bd79403cf") ||
                    (Normalized == "d42ae6bd-1352-4bfb-909a-ca72a6eae889"))
                {
                    bool F86 = Normalized.StartsWith("d42a");
                    if (F86)
                    {
                        // The x86 BCJ filter is not decoded; keep the raw payload.
                        Section.Data = Payload;
                        Section.Compression = "lzma-f86";
                        Section.Unsupported = true;
                        State.UnsupportedSections++;
                        State.Incomplete = true;
                        return Section;
                    }

                    var Inflated = DecompressLzma(Payload);
                    if (Inflated != null)
                    {
                        var Children = ParseSections(Inflated, Depth + 1, State);
                        if (Children.Count > 0)
                        {
                            Section.Children = Children;
                            Section.Compression = "lzma";
                        }
                        else
                        {
                            // The decompressed data may itself be a raw firmware
                            // volume image without a surrounding section.
                            var Volume = ParseEmbeddedVolume(Inflated, Depth + 1, State);
                            if (Volume != null)
                                Section.EmbeddedVolume = Volume;
                            else
                                Section.Data = Inflated;
                            Section.Compression = "lzma";
                        }
                    }
                    else
                    {
                        Section.Data = Payload;
                        Section.Compression = "lzma-failed";
                        Section.Unsupported = true;
                        State.UnsupportedSections++;
                        State.Incomplete = true;
                    }
                    return Section;
                }

                if (Normalized == "a31280ad-481e-4196-95be-8c57e4c9fb78")
                {
                    Section.Data = Payload;
                    Section.Compression = "tiano";
                    Section.Unsupported = true;
                    State.UnsupportedSections++;
                    State.Incomplete = true;
                    return Section;
                }

                // Unknown guided section: if processing is not required (or the
                // payload happens to be a section stream) try nested sections;
                // otherwise keep the payload opaque.
                var Nested = ParseSections(Payload, Depth + 1, State);
                if (Nested.Count > 0)
                {
                    Section.Children = Nested;
                    Section.Compression = "guid";
                    return Section;
                }

                var Embedded = ParseEmbeddedVolume(Payload, Depth + 1, State);
                if (Embedded != null)
                {
                    Section.EmbeddedVolume = Embedded;
                    Section.Compression = "guid";
                    return Section;
                }

                Section.Data = Payload;
                Section.Compression = "guid";
                if ((Attributes & 0x01) != 0)
                {
                    Section.Unsupported = true;
                    State.UnsupportedSections++;
                }
                return Section;
            }

            if (Type == 0x17) // EFI_SECTION_FIRMWARE_VOLUME_IMAGE
            {
                var Inner = Slice(Data, BodyOffset, BodyLength);
                var Volume = ParseEmbeddedVolume(Inner, Depth + 1, State);
                if (Volume != null)
                {
                    Section.EmbeddedVolume = Volume;
                    Section.Data = Inner;
                }
                else
                {
                    Section.Data = Inner;
                }
                return Section;
            }

            if ((Type == 0x18) && (BodyLength >= 16)) // EFI_SECTION_FREEFORM_SUBTYPE_GUID
            {
                Section.SubGuid = ReadGuid(Data, BodyOffset);
                Section.Data = Slice(Data, BodyOffset + 16, BodyLength - 16);
                return Section;
            }

            Section.Data = Slice(Data, BodyOffset, BodyLength);
            return Section;
        }

        private static UefiVolume ParseEmbeddedVolume(byte[] Data, int Depth, ParseState State)
        {
            if ((Data == null) || (Data.Length < 0x40) || (Depth > MaxDepth))
                return null;
            if (!TryValidateVolume(Data, 0, out int Length))
                return null;
            if (Length > Data.Length)
                return null;
            return ParseVolume(Data, 0, Length, Depth, State);
        }

        private static byte[] DecompressLzma(byte[] Payload)
        {
            if ((Payload == null) || (Payload.Length < 13))
                return null;
            ulong Size = ReadU64(Payload, 5);
            if ((Size == 0) || (Size > MaxDecompressedSize))
                return null;
            try
            {
                var Result = Lzma.Decompress(Payload);
                if ((Result == null) || (Result.Length > MaxDecompressedSize))
                    return null;
                return Result;
            }
            catch
            {
                return null;
            }
        }

        private static bool HasUnsupported(List<UefiSection> Sections)
        {
            if (Sections == null)
                return false;
            foreach (var S in Sections)
            {
                if (S.Unsupported)
                    return true;
                if (HasUnsupported(S.Children))
                    return true;
                if (S.EmbeddedVolume != null)
                    foreach (var F in S.EmbeddedVolume.Files)
                        if (HasUnsupported(F.Sections))
                            return true;
            }
            return false;
        }

        private static string FindUiName(List<UefiSection> Sections)
        {
            if (Sections == null)
                return null;
            foreach (var S in Sections)
            {
                if ((S.Type == 0x15) && (S.Data != null))
                {
                    var Name = DecodeUtf16Z(S.Data);
                    if (!String.IsNullOrEmpty(Name))
                        return Name;
                }
                var Nested = FindUiName(S.Children);
                if (!String.IsNullOrEmpty(Nested))
                    return Nested;
            }
            return null;
        }

        private static string DecodeUtf16Z(byte[] Data)
        {
            if ((Data == null) || (Data.Length < 2))
                return null;
            int End = 0;
            while (End + 1 < Data.Length)
            {
                if ((Data[End] == 0) && (Data[End + 1] == 0))
                    break;
                End += 2;
            }
            if (End == 0)
                return null;
            try
            {
                return Encoding.Unicode.GetString(Data, 0, End).Trim('\0', ' ');
            }
            catch
            {
                return null;
            }
        }

        // ------------------------------------------------------------ tree

        public UefiFsNode BuildTree()
        {
            var Root = new UefiFsNode { Name = "", IsDirectory = true };
            if (Volumes.Length == 1)
                BuildVolume(Root, Volumes[0]);
            else
            {
                for (int I = 0; I < Volumes.Length; I++)
                {
                    var Dir = new UefiFsNode { Name = "fv" + I.ToString(CultureInfo.InvariantCulture), IsDirectory = true };
                    Root.Children.Add(Dir);
                    BuildVolume(Dir, Volumes[I]);
                }
            }
            return Root;
        }

        private static void BuildVolume(UefiFsNode Dir, UefiVolume Volume)
        {
            foreach (var File in Volume.Files)
            {
                var Label = SanitizeName(File.UiName);
                if (String.IsNullOrEmpty(Label))
                    Label = File.Guid;
                var FileDir = new UefiFsNode
                {
                    Name = Unique(Dir.Children, Label, true),
                    IsDirectory = true
                };
                Dir.Children.Add(FileDir);

                if (File.RawData != null)
                {
                    AddFile(FileDir, "raw", ".bin", File.RawData);
                }
                if ((File.Sections != null) && (File.Sections.Count > 0))
                    AddSections(FileDir, File.Sections);
                if ((File.RawData == null) && ((File.Sections == null) || (File.Sections.Count == 0)))
                    AddFile(FileDir, "raw", ".bin", Array.Empty<byte>());
            }
        }

        private static void AddSections(UefiFsNode Dir, List<UefiSection> Sections)
        {
            foreach (var S in Sections)
            {
                if (S.EmbeddedVolume != null)
                {
                    var VolDir = new UefiFsNode
                    {
                        Name = Unique(Dir.Children, "firmware_volume", true),
                        IsDirectory = true
                    };
                    Dir.Children.Add(VolDir);
                    BuildVolume(VolDir, S.EmbeddedVolume);
                    continue;
                }
                if ((S.Children != null) && (S.Children.Count > 0))
                {
                    AddSections(Dir, S.Children);
                    continue;
                }

                SectionFileName(S, out var BaseName, out var Extension);
                AddFile(Dir, BaseName, Extension, S.Data ?? Array.Empty<byte>());
            }
        }

        private static void AddFile(UefiFsNode Dir, string BaseName, string Extension, byte[] Data)
        {
            var Name = Unique(Dir.Children, BaseName + Extension, false);
            Dir.Children.Add(new UefiFsNode
            {
                Name = Name,
                IsDirectory = false,
                Data = Data
            });
        }

        private static string Unique(List<UefiFsNode> Children, string Name, bool IsDirectory)
        {
            bool Exists(string Candidate)
            {
                foreach (var N in Children)
                    if (String.Equals(N.Name, Candidate, StringComparison.OrdinalIgnoreCase))
                        return true;
                return false;
            }
            if (!Exists(Name))
                return Name;
            int Dot = IsDirectory ? -1 : Name.LastIndexOf('.');
            string Stem = (Dot > 0) ? Name.Substring(0, Dot) : Name;
            string Ext = (Dot > 0) ? Name.Substring(Dot) : "";
            int Index = 2;
            while (true)
            {
                var Candidate = Stem + "_" + Index.ToString(CultureInfo.InvariantCulture) + Ext;
                if (!Exists(Candidate))
                    return Candidate;
                Index++;
            }
        }

        private static string SanitizeName(string Value)
        {
            if (String.IsNullOrWhiteSpace(Value))
                return null;
            var Builder = new StringBuilder(Value.Length);
            foreach (var Symbol in Value.Trim())
            {
                if (Char.IsLetterOrDigit(Symbol) || (Symbol == '.') || (Symbol == '_') || (Symbol == '-'))
                    Builder.Append(Symbol);
                else
                    Builder.Append('_');
            }
            var Result = Builder.ToString().Trim('.', '_');
            if (Result.Length == 0)
                return null;
            if (Result.Length > 64)
                Result = Result.Substring(0, 64).Trim('.', '_');
            return Result.Length == 0 ? null : Result;
        }

        private static void SectionFileName(UefiSection S, out string BaseName, out string Extension)
        {
            switch (S.Type)
            {
                case 0x01: BaseName = "compressed_" + SanitizeName(S.Compression ?? "raw") ?? "compressed"; Extension = ".bin"; break;
                case 0x02: BaseName = "guided_" + (S.Guid ?? "unknown"); Extension = ".bin"; break;
                case 0x10: BaseName = "pe32"; Extension = ".efi"; break;
                case 0x11: BaseName = "pic"; Extension = ".bin"; break;
                case 0x12: BaseName = "te"; Extension = ".efi"; break;
                case 0x13: BaseName = "dxe_depex"; Extension = ".bin"; break;
                case 0x14: BaseName = "version"; Extension = ".ver"; break;
                case 0x15: BaseName = "ui"; Extension = ".ui"; break;
                case 0x16: BaseName = "compat16"; Extension = ".bin"; break;
                case 0x18: BaseName = (String.IsNullOrEmpty(S.SubGuid) ? "freeform" : "freeform_" + S.SubGuid); Extension = ".bin"; break;
                case 0x19: BaseName = "raw"; Extension = ".bin"; break;
                case 0x1B: BaseName = "pei_depex"; Extension = ".bin"; break;
                case 0x1C: BaseName = "smm_depex"; Extension = ".bin"; break;
                default: BaseName = "section_" + S.Type.ToString("x2", CultureInfo.InvariantCulture); Extension = ".bin"; break;
            }
        }

        // ------------------------------------------------------------ names

        private static string FileSystemName(string Guid)
        {
            switch (Guid.ToLowerInvariant())
            {
                case "8c8ce578-8a3d-4f1c-9935-896185c32dd3": return "FFS2";
                case "5473c07a-3dcb-4dca-bd6f-1e9689e7349a": return "FFS3";
                case "fff12b8d-7696-4c8b-a985-2747075b4f50": return "NVAR";
                case "7a9354d9-0468-444a-81ce-0bf617d890df": return "FV";
                default: return "UEFI";
            }
        }

        public static string FileTypeName(int Type)
        {
            switch (Type)
            {
                case 0x00: return "ALL";
                case 0x01: return "RAW";
                case 0x02: return "FREEFORM";
                case 0x03: return "SECURITY_CORE";
                case 0x04: return "PEI_CORE";
                case 0x05: return "DXE_CORE";
                case 0x06: return "PEIM";
                case 0x07: return "DRIVER";
                case 0x08: return "COMBINED_PEIM_DRIVER";
                case 0x09: return "APPLICATION";
                case 0x0A: return "MM";
                case 0x0B: return "FIRMWARE_VOLUME_IMAGE";
                case 0x0C: return "COMBINED_MM_DXE";
                case 0x0D: return "MM_CORE";
                case 0x0E: return "MM_STANDALONE";
                case 0x0F: return "MM_CORE_STANDALONE";
                case 0xF0: return "FFS_PAD";
                default: return Type >= 0xC0 ? "OEM" : "TYPE";
            }
        }

        public static string SectionTypeName(int Type)
        {
            switch (Type)
            {
                case 0x01: return "COMPRESSION";
                case 0x02: return "GUID_DEFINED";
                case 0x03: return "DISPOSABLE";
                case 0x10: return "PE32";
                case 0x11: return "PIC";
                case 0x12: return "TE";
                case 0x13: return "DXE_DEPEX";
                case 0x14: return "VERSION";
                case 0x15: return "USER_INTERFACE";
                case 0x16: return "COMPATIBILITY16";
                case 0x17: return "FIRMWARE_VOLUME_IMAGE";
                case 0x18: return "FREEFORM_SUBTYPE_GUID";
                case 0x19: return "RAW";
                case 0x1B: return "PEI_DEPEX";
                case 0x1C: return "MM_DEPEX";
                default: return "SECTION_" + Type.ToString("X2", CultureInfo.InvariantCulture);
            }
        }

        // ------------------------------------------------------------ helpers

        internal static string ReadGuid(byte[] Data, int Offset)
        {
            if ((Offset < 0) || (Offset + 16 > Data.Length))
                return "00000000-0000-0000-0000-000000000000";
            var Bytes = new byte[16];
            Array.Copy(Data, Offset, Bytes, 0, 16);
            return new Guid(Bytes).ToString("D");
        }

        internal static byte[] Slice(byte[] Data, int Offset, int Length)
        {
            if (Length <= 0)
                return Array.Empty<byte>();
            if ((Offset < 0) || (Offset + Length > Data.Length))
                return Array.Empty<byte>();
            var Result = new byte[Length];
            Array.Copy(Data, Offset, Result, 0, Length);
            return Result;
        }

        internal static uint ReadU32(byte[] Data, int Offset) =>
            (uint)(Data[Offset] | (Data[Offset + 1] << 8) | (Data[Offset + 2] << 16) | (Data[Offset + 3] << 24));

        internal static ushort ReadU16(byte[] Data, int Offset) =>
            (ushort)(Data[Offset] | (Data[Offset + 1] << 8));

        internal static ulong ReadU64(byte[] Data, int Offset) =>
            (ulong)ReadU32(Data, Offset) | ((ulong)ReadU32(Data, Offset + 4) << 32);
    }
}
