using FsDir = NyaFs.Filesystem.Universal.Items.Dir;
using FsFile = NyaFs.Filesystem.Universal.Items.File;
using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Types;
using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Elements.Fs;
using NyaFs.Processor;
using NyaFs.Processor.Scripting;
using NyaFsAncientFs;
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Xunit;

namespace NyaFsTests
{
    public class AmsdosTests
    {
        private static byte[] Fixture(string Name)
        {
            string Path = System.IO.Path.Combine(AppContext.BaseDirectory, "Fixtures",
                "amsdos", Name);
            Assert.True(File.Exists(Path), "Missing fixture " + Path);
            using var Stream = File.OpenRead(Path);
            using var Gzip = new GZipStream(Stream, CompressionMode.Decompress);
            using var Out = new MemoryStream();
            Gzip.CopyTo(Out);
            return Out.ToArray();
        }

        private static byte[] Pattern(int Length, int Mul = 37, int Add = 11) =>
            Enumerable.Range(0, Length).Select(I => (byte)((I * Mul + Add) & 0xFF)).ToArray();

        private static string Sha256Hex(byte[] Data) =>
            Convert.ToHexString(SHA256.HashData(Data)).ToLowerInvariant();

        private static FilesystemEntry Find(AmsdosReader Reader, string Path)
        {
            string Norm = Path.Trim('/');
            int Slash = Norm.LastIndexOf('/');
            string Dir = Slash < 0 ? "/" : "/" + Norm.Substring(0, Slash);
            string Name = Slash < 0 ? Norm : Norm.Substring(Slash + 1);
            return Reader.ReadDir(Dir).Single(E => E.ShortName == Name);
        }

        private static string Xattr(FilesystemEntry Entry, string Name) =>
            Entry.Xattrs != null && Entry.Xattrs.TryGetValue(Name, out byte[] Value) ?
                Encoding.ASCII.GetString(Value) : null;

        /// <summary>
        /// Build a standard (non-extended) CPCEMU DSK from the tracks of an
        /// Extended DSK fixture, to exercise the standard layout parser.
        /// </summary>
        private static byte[] ToStandardDsk(byte[] Extended)
        {
            Assert.True(CpcDskImage.TryRead(Extended, out var Parsed));
            const int TrackBlock = 256 + 9 * 512;
            var Result = new byte[256 + 40 * TrackBlock];
            byte[] Magic = Encoding.ASCII.GetBytes(CpcDskImage.StandardMagic);
            Array.Copy(Magic, 0, Result, 0, Magic.Length);
            Array.Copy(Extended, 0x22, Result, 0x22, 14);
            Result[0x30] = 40;
            Result[0x31] = 1;
            Result[0x32] = (byte)(TrackBlock & 0xFF);
            Result[0x33] = (byte)(TrackBlock >> 8);

            for (int Track = 0; Track < 40; Track++)
            {
                int Off = 256 + Track * TrackBlock;
                byte[] TrackMagic = Encoding.ASCII.GetBytes(CpcDskImage.TrackMagic);
                Array.Copy(TrackMagic, 0, Result, Off, TrackMagic.Length);
                Result[Off + 0x10] = (byte)Track;
                Result[Off + 0x11] = 0;
                Result[Off + 0x12] = 0;
                Result[Off + 0x13] = 0;
                Result[Off + 0x14] = 2;
                Result[Off + 0x15] = 9;
                Result[Off + 0x16] = 0x2A;
                Result[Off + 0x17] = 0xE5;

                var ParsedTrack = Parsed.FindTrack(Track, 0);
                Assert.NotNull(ParsedTrack);
                Assert.Equal(9, ParsedTrack.SectorCount);
                for (int I = 0; I < 9; I++)
                {
                    var Sector = ParsedTrack.Sectors[I];
                    int Rec = Off + 0x18 + I * 8;
                    Result[Rec] = (byte)Track;
                    Result[Rec + 1] = 0;
                    Result[Rec + 2] = Sector.Id;
                    Result[Rec + 3] = 2;
                    Result[Rec + 4] = 0;
                    Result[Rec + 5] = 0;
                    Result[Rec + 6] = 0;
                    Result[Rec + 7] = 2;
                    Array.Copy(Sector.Data, 0, Result,
                        Off + 0x100 + I * 512, 512);
                }
            }
            return Result;
        }

        /// <summary>
        /// Convert a uniform Extended DSK fixture into logical/raw sector
        /// streams the way a raw CPC image stores them.
        /// </summary>
        private static byte[] ToRawData(byte[] Dsk, AmsdosFormat Format,
            bool IncludeReservedTracks)
        {
            Assert.True(CpcDskImage.TryRead(Dsk, out var Image));
            var Volume = new byte[Format.Blocks * 1024];
            for (int S = 0; S < Format.Blocks * 2; S++)
            {
                int Track = Format.ReservedTracks + S / 9;
                int Id = Format.FirstSectorId + S % 9;
                var Sector = Image.FindSector(Track, 0, Id);
                Assert.NotNull(Sector);
                Array.Copy(Sector.Data, 0, Volume, S * 512, 512);
            }
            if (!IncludeReservedTracks)
                return Volume;

            var Result = new byte[40 * 9 * 512];
            Array.Fill(Result, (byte)0xE5);
            Array.Copy(Volume, 0, Result,
                Format.ReservedTracks * 9 * 512, Volume.Length);
            return Result;
        }

        /// <summary>Patch data bytes of a sector in a uniform 40x9x512 Extended DSK.</summary>
        private static void PatchSector(byte[] Dsk, int Track, int SectorId, Action<byte[]> Patch)
        {
            const int TrackBlock = 256 + 9 * 512;
            int Off = 256 + Track * TrackBlock;
            int Count = Dsk[Off + 0x15];
            int Pos = Off + 0x100;
            for (int I = 0; I < Count; I++)
            {
                int Rec = Off + 0x18 + I * 8;
                int Length = Dsk[Rec + 6] | (Dsk[Rec + 7] << 8);
                if (Dsk[Rec + 2] == SectorId)
                {
                    var Sector = new byte[Length];
                    Array.Copy(Dsk, Pos, Sector, 0, Length);
                    Patch(Sector);
                    Array.Copy(Sector, 0, Dsk, Pos, Length);
                    return;
                }
                Pos += Length;
            }
            throw new InvalidOperationException("Sector not found");
        }

        [Fact]
        public void Reader_ReadsRealDataDisk()
        {
            byte[] Data = Fixture("robot.dsk.gz");
            Assert.Equal(194816, Data.Length);
            Assert.True(CpcDskImage.StartsWithMagic(Data));
            Assert.True(CpcDskImage.TryRead(Data, out var Dsk));
            Assert.True(Dsk.Extended);
            Assert.Equal("CPDRead v3.24", Dsk.Creator);
            Assert.Equal(40, Dsk.Cylinders);
            Assert.Equal(1, Dsk.Sides);
            Assert.Equal(0xC1, Dsk.FindSector(0, 0, 0xC1).Id);
            Assert.Equal(0xC6, Dsk.FindTrack(0, 0).Sectors[1].Id);
            Assert.Equal(512, Dsk.FindSector(0, 0, 0xC1).Size);

            Assert.True(AmsdosReader.IsAmsdos(Data, "robot.dsk"));
            var Reader = new AmsdosReader(Data, "robot.dsk");
            Assert.True(Reader.IsDskContainer);
            Assert.Equal(AmsdosFormat.Data, Reader.Format);
            Assert.Equal("data", Reader.Format.Name);
            Assert.Equal(180, Reader.BlockCount);
            Assert.Equal(0, Reader.Format.ReservedTracks);
            Assert.Equal(194816, Reader.VolumeBytes);
            Assert.Equal(180 * 1024, Reader.LogicalBytes);
            Assert.True(Reader.IsComplete);
            Assert.Equal(10, Reader.FileCount);
            Assert.True(Reader.TryGetRootFsItem(out uint User, out uint Group, out uint Mode));
            Assert.Equal(0u, User);
            Assert.Equal(0u, Group);
            Assert.Equal(0x1EDu, Mode);

            var Root = Reader.ReadDir("/");
            Assert.Equal(10, Root.Length);
            Assert.All(Root, E => Assert.Equal(FilesystemItemType.File, E.NodeType));
            Assert.DoesNotContain(Root, E => E.ShortName == "u01");
            Assert.Contains(Root, E => E.ShortName == "LARA.DOC" && E.Size == 45312);
            Assert.Contains(Root, E => E.ShortName == "LARA.BAS" && E.Size == 787);
            Assert.Contains(Root, E => E.ShortName == "LARA.BIN" && E.Size == 8448);

            var Doc = Find(Reader, "LARA.DOC");
            Assert.Equal("fa9a55ec4f9f4dca7508e27f0975b561038145f949e5a35c0f37b4d5de051916",
                Sha256Hex(Reader.Read("/LARA.DOC")));
            Assert.Equal(0x1A4u, Doc.Mode);
            Assert.Null(Doc.Xattrs);
            Assert.Equal("6db66722d0db17e3b588997843bed3aac4d0bfd3ff1f3f62490ac715574fc94c",
                Sha256Hex(Reader.Read("/DW-DESK.SRC")));
            Assert.Equal("69b5e3ed4cadd05fec5e955be7560b0dd67f498768d91859a8b479c3e2e6d23b",
                Sha256Hex(Reader.Read("/LARADASS.SRC")));

            var Bas = Find(Reader, "LARA.BAS");
            Assert.Equal(0x1A4u, Bas.Mode);
            Assert.Equal("0", Xattr(Bas, "user.amsdos.type"));
            Assert.Equal("0x0170", Xattr(Bas, "user.amsdos.load"));
            Assert.Equal("0x0000", Xattr(Bas, "user.amsdos.exec"));
            Assert.Equal("c752bb571c7117203981f9a16a8c48aa7c36c7c41cb624184cd5b233f20a58d3",
                Sha256Hex(Reader.Read("/LARA.BAS")));
            Assert.Equal(787, Reader.Read("/LARA.BAS").Length);

            var Bin = Find(Reader, "LARA.BIN");
            Assert.Equal("2", Xattr(Bin, "user.amsdos.type"));
            Assert.Equal("0x8000", Xattr(Bin, "user.amsdos.load"));
            Assert.Equal("0x8003", Xattr(Bin, "user.amsdos.exec"));
            Assert.Equal("65cda1968b550f56607e7e3074def17253b99ed006b4e4e79164e1268d513340",
                Sha256Hex(Reader.Read("/LARA.BIN")));
            Assert.Equal(8448, Reader.Read("/LARA.BIN").Length);

            // Multiple 128-byte records and one file crossing 16 KiB extents.
            var Split = Find(Reader, "LARAINC2.SRC");
            Assert.Equal(10880u, Split.Size);
            Assert.Equal("8252080626fcbc04f737cbaa2a70f26defc9efa0105efdcfcd8589f37de195c2",
                Sha256Hex(Reader.Read("/LARAINC2.SRC")));
            Assert.Null(Reader.Read("/missing"));
            Assert.Null(Reader.Read("/LARA.BAS/child"));
            Assert.Empty(Reader.ReadDir("/missing"));
            Assert.Null(Reader.ReadLink("/LARA.BIN"));
            Assert.Null(Reader.ReadDevice("/LARA.BIN"));
        }

        [Fact]
        public void Reader_ReadsRealSystemDisk()
        {
            byte[] Data = Fixture("cpm22.dsk.gz");
            Assert.Equal(194816, Data.Length);
            Assert.True(CpcDskImage.TryRead(Data, out var Dsk));
            Assert.Equal("CPCDiskXP v2.5", Dsk.Creator);
            Assert.Equal(0x41, Dsk.FindTrack(2, 0).Sectors[0].Id);
            Assert.Equal(0x46, Dsk.FindTrack(2, 0).Sectors[1].Id);
            Assert.Equal(0x2A, Dsk.FindTrack(2, 0).Gap3);

            Assert.True(AmsdosReader.IsAmsdos(Data, "cpm22.dsk"));
            var Reader = new AmsdosReader(Data, "cpm22.dsk");
            Assert.Equal(AmsdosFormat.System, Reader.Format);
            Assert.Equal("system", Reader.Format.Name);
            Assert.Equal(2, Reader.Format.ReservedTracks);
            Assert.Equal(171, Reader.BlockCount);
            Assert.Equal(171 * 1024, Reader.LogicalBytes);
            Assert.True(Reader.IsComplete);
            Assert.Equal(24, Reader.FileCount);

            // 24 entries cross the first 16-entry directory sector.
            var Root = Reader.ReadDir("/");
            Assert.Equal(24, Root.Length);
            Assert.Equal("AMSDOS.COM", Root[0].ShortName);
            Assert.Equal("LOGO2.COM", Root[2].ShortName);
            Assert.Equal("LOGO2.COM", Root[2].ShortName);
            Assert.Equal(0x1A4u, Root[0].Mode);
            for (int I = 1; I < Root.Length; I++)
                Assert.Equal(FilesystemItemType.File, Root[I].NodeType);

            Assert.Equal("ea93a7139b64dc6ed53f93f34eb3509beed3d101ce915a51be7ca8b74c7f48ba",
                Sha256Hex(Reader.Read("/AMSDOS.COM")));
            Assert.Null(Find(Reader, "DISCKIT2.COM").Xattrs);
            Assert.Equal("fff98e99988160e51f708d72a14c9eeff441f3c83811f566638ae7838a97e5fc",
                Sha256Hex(Reader.Read("/DISCKIT2.COM")));
            Assert.Equal("5750969463f16fa61afae6fe444264b1e966852346aa68ac56307edaba7b17de",
                Sha256Hex(Reader.Read("/LOGO2.COM")));
            Assert.Equal(32768, Reader.Read("/LOGO2.COM").Length);

            var Rit = Find(Reader, "RITDEMO.BIN");
            Assert.Equal(11264u, Rit.Size);
            Assert.Equal("2", Xattr(Rit, "user.amsdos.type"));
            Assert.Equal("0x6a48", Xattr(Rit, "user.amsdos.load"));
            Assert.Equal("0x0000", Xattr(Rit, "user.amsdos.exec"));
            Assert.Equal("a7ddb4f5a56bbba2389cf77e657b9c28a51c9a5078cb38d1506a08bbdcc2d061",
                Sha256Hex(Reader.Read("/RITDEMO.BIN")));

            var Rointime = Find(Reader, "ROINTIME.DEM");
            Assert.Equal("2", Xattr(Rointime, "user.amsdos.type"));
            Assert.Equal("0x2950", Xattr(Rointime, "user.amsdos.load"));
            Assert.Equal("0x2950", Xattr(Rointime, "user.amsdos.exec"));
            Assert.Equal("039bfa91f48e72d14b608afb7f9758f6325fbca9dd3cf6533e5882f3e2cebe4b",
                Sha256Hex(Reader.Read("/ROINTIME.DEM")));

            var DiscBas = Find(Reader, "DISC.BAS");
            Assert.Equal(21331u, DiscBas.Size);
            Assert.Equal("1", Xattr(DiscBas, "user.amsdos.type"));
            Assert.Equal("0x0170", Xattr(DiscBas, "user.amsdos.load"));
            Assert.Equal("8820959701dfbbc5c46fda7bfe074faeb9e2150f5cc172ce865c278e58ba5817",
                Sha256Hex(Reader.Read("/DISC.BAS")));

            Assert.Equal("817a16b595ea6de8df0dd5e808f89a49e85dea546673283d759d01e960598bed",
                Sha256Hex(Reader.Read("/XSUB.COM")));
        }

        [Fact]
        public void Reader_HandlesAttributesUserAreasAndBrokenHeaders()
        {
            // Move AMSDOS.COM to user area 5, mark it read-only (ext byte 0
            // bit 7) and hidden/system (ext byte 1 bit 7).
            byte[] Data = (byte[])Fixture("cpm22.dsk.gz").Clone();
            PatchSector(Data, 2, 0x41, Sector =>
            {
                Sector[0] = 5;          // user area
                Sector[9] |= 0x80;      // read-only
                Sector[10] |= 0x80;     // hidden/system
            });
            var Reader = new AmsdosReader(Data, "attrs.dsk");
            Assert.True(Reader.IsComplete);
            Assert.Equal(24, Reader.FileCount);
            var Root = Reader.ReadDir("/");
            Assert.Contains(Root, E => E.ShortName == "u05" &&
                E.NodeType == FilesystemItemType.Directory);
            Assert.DoesNotContain(Root, E => E.ShortName == "AMSDOS.COM");
            var U05 = Reader.ReadDir("/u05");
            Assert.Single(U05);
            Assert.Equal("AMSDOS.COM", U05[0].ShortName);
            Assert.Equal(0x124u, U05[0].Mode);
            Assert.Equal("1", Xattr(U05[0], "user.amsdos.hidden"));
            Assert.Equal("ea93a7139b64dc6ed53f93f34eb3509beed3d101ce915a51be7ca8b74c7f48ba",
                Sha256Hex(Reader.Read("/u05/AMSDOS.COM")));
            Assert.Equal("u05/AMSDOS.COM", U05[0].Path);
            // Attribute high bits must not corrupt the visible file name.
            Assert.Equal("AMSDOS.COM", U05[0].Path.Substring(U05[0].Path.LastIndexOf('/') + 1));

            // Break LARA.BIN's AMSDOS header checksum: the reader falls back to
            // exposing the raw 67-record file (8576 bytes) without header xattrs.
            byte[] Robot = (byte[])Fixture("robot.dsk.gz").Clone();
            // Block 75 starts at logical sector 150: track 16, ID 0xC1+6 = 0xC7.
            PatchSector(Robot, 16, 0xC7, Sector => Sector[67] ^= 0x01);
            var Raw = new AmsdosReader(Robot, "broken.dsk");
            Assert.True(Raw.IsComplete);
            var Bin = Find(Raw, "LARA.BIN");
            Assert.Equal(8576u, Bin.Size);
            Assert.Null(Bin.Xattrs);
            byte[] BrokenRaw = Raw.Read("/LARA.BIN");
            Assert.Equal(8576, BrokenRaw.Length);
            Assert.Equal("LARA    BIN", Encoding.ASCII.GetString(BrokenRaw, 1, 11));
            Assert.False(AmsdosHeader.TryParse(BrokenRaw, out _, out _, out _, out _));
            Assert.Equal(8448 + 128, Raw.Read("/LARA.BIN").Length);
        }

        [Fact]
        public void Reader_AcceptsRawImagesAndStandardDsk()
        {
            byte[] Robot = Fixture("robot.dsk.gz");
            byte[] Cpm = Fixture("cpm22.dsk.gz");

            // Raw DATA volume/disk (184320 bytes, no DSK header).
            byte[] RawData = ToRawData(Robot, AmsdosFormat.Data, false);
            Assert.Equal(184320, RawData.Length);
            Assert.True(AmsdosReader.IsAmsdos(RawData, "raw-data.dsk"));
            var DataReader = new AmsdosReader(RawData, "raw-data.dsk");
            Assert.False(DataReader.IsDskContainer);
            Assert.Equal(AmsdosFormat.Data, DataReader.Format);
            Assert.Equal(10, DataReader.FileCount);
            Assert.Equal("65cda1968b550f56607e7e3074def17253b99ed006b4e4e79164e1268d513340",
                Sha256Hex(DataReader.Read("/LARA.BIN")));

            // Raw logical SYSTEM volume (171 KiB, no reserved tracks).
            byte[] RawSystemVolume = ToRawData(Cpm, AmsdosFormat.System, false);
            Assert.Equal(171 * 1024, RawSystemVolume.Length);
            Assert.True(AmsdosReader.IsAmsdos(RawSystemVolume, "raw-system.dsk"));
            var SysVolume = new AmsdosReader(RawSystemVolume, "raw-system.dsk");
            Assert.False(SysVolume.IsDskContainer);
            Assert.Equal(AmsdosFormat.System, SysVolume.Format);
            Assert.Equal(24, SysVolume.FileCount);
            Assert.Equal("fff98e99988160e51f708d72a14c9eeff441f3c83811f566638ae7838a97e5fc",
                Sha256Hex(SysVolume.Read("/DISCKIT2.COM")));

            // Full raw CPC disk shape with two reserved tracks.
            byte[] RawSystemDisk = ToRawData(Cpm, AmsdosFormat.System, true);
            Assert.Equal(184320, RawSystemDisk.Length);
            Assert.True(AmsdosReader.IsAmsdos(RawSystemDisk, "raw-system-disk.dsk"));
            var SysDisk = new AmsdosReader(RawSystemDisk, "raw-system-disk.dsk");
            Assert.Equal(AmsdosFormat.System, SysDisk.Format);
            Assert.Equal(24, SysDisk.FileCount);
            Assert.Equal("a7ddb4f5a56bbba2389cf77e657b9c28a51c9a5078cb38d1506a08bbdcc2d061",
                Sha256Hex(SysDisk.Read("/RITDEMO.BIN")));

            // Standard CPCEMU DSK container.
            byte[] Standard = ToStandardDsk(Robot);
            Assert.Equal(CpcDskImage.StandardMagic, Encoding.ASCII.GetString(Standard, 0, 34));
            Assert.True(CpcDskImage.TryRead(Standard, out var StdDsk));
            Assert.False(StdDsk.Extended);
            Assert.True(AmsdosReader.IsAmsdos(Standard, "standard.dsk"));
            var StdReader = new AmsdosReader(Standard, "standard.dsk");
            Assert.True(StdReader.IsDskContainer);
            Assert.False(StdReader.Container.Extended);
            Assert.Equal(AmsdosFormat.Data, StdReader.Format);
            Assert.True(StdReader.IsComplete);
            Assert.Equal(10, StdReader.FileCount);
            Assert.Equal("65cda1968b550f56607e7e3074def17253b99ed006b4e4e79164e1268d513340",
                Sha256Hex(StdReader.Read("/LARA.BIN")));
        }

        [Fact]
        public void Reader_RejectsInvalidImages()
        {
            Assert.False(AmsdosReader.IsAmsdos(null));
            Assert.False(AmsdosReader.IsAmsdos(Array.Empty<byte>()));
            Assert.False(AmsdosReader.IsAmsdos(new byte[4096]));
            Assert.False(AmsdosReader.IsAmsdos(new byte[184320]));
            Assert.False(AmsdosReader.IsAmsdos(Encoding.ASCII.GetBytes("not a disk image")));
            Assert.Throws<InvalidOperationException>(() => new AmsdosReader(new byte[4096]));

            byte[] Robot = Fixture("robot.dsk.gz");
            byte[] Truncated = Robot.Take(Robot.Length - 512).ToArray();
            Assert.False(AmsdosReader.IsAmsdos(Truncated));
            Assert.Throws<InvalidOperationException>(() => new AmsdosReader(Truncated));

            byte[] BadMagic = (byte[])Robot.Clone();
            BadMagic[0] = (byte)'X';
            Assert.False(AmsdosReader.IsAmsdos(BadMagic));

            // Corrupted Track-Info header inside an otherwise complete file.
            byte[] BadTrack = (byte[])Robot.Clone();
            BadTrack[256] = (byte)'X';
            Assert.False(CpcDskImage.TryRead(BadTrack, out _));
            Assert.False(AmsdosReader.IsAmsdos(BadTrack));

            // Duplicate sector ID removes the AMSDOS geometry match.
            byte[] BadId = (byte[])Robot.Clone();
            PatchSectorHeaderId(BadId, 0, 0xC6, 0xC1);
            Assert.False(AmsdosReader.IsAmsdos(BadId));

            // Valid DSK container with non-AMSDOS sector IDs (0x01..0x09).
            byte[] Foreign = (byte[])Robot.Clone();
            for (int Track = 0; Track < 40; Track++)
                for (int Sector = 0; Sector < 9; Sector++)
                {
                    int Off = 256 + Track * 4864 + 0x18 + Sector * 8;
                    Foreign[Off + 2] = (byte)(1 + (Foreign[Off + 2] - 0xC1));
                }
            Assert.True(CpcDskImage.TryRead(Foreign, out _));
            Assert.False(AmsdosReader.IsAmsdos(Foreign));

            // A raw 180 KiB image with no plausible catalog is not detected.
            byte[] Garbage = new byte[184320];
            new Random(1234).NextBytes(Garbage);
            Assert.False(AmsdosReader.IsAmsdos(Garbage));
        }

        private static void PatchSectorHeaderId(byte[] Dsk, int Track, int FromId, int ToId)
        {
            const int TrackBlock = 256 + 9 * 512;
            int Off = 256 + Track * TrackBlock;
            int Count = Dsk[Off + 0x15];
            for (int I = 0; I < Count; I++)
            {
                int Rec = Off + 0x18 + I * 8;
                if (Dsk[Rec + 2] == FromId)
                {
                    Dsk[Rec + 2] = (byte)ToId;
                    return;
                }
            }
            throw new InvalidOperationException("Sector ID not found");
        }

        [Fact]
        public void Plugin_ImportsRealDisks()
        {
            var Plugin = new AmsdosFilesystemPlugin();
            Assert.Equal("amsdos", Plugin.Format);
            Assert.True(Plugin.SupportRead);
            Assert.True(Plugin.SupportWrite);
            Assert.Contains("cpc", Plugin.Aliases);
            Assert.Contains(Plugin.Options, O => O.Name == "format" &&
                O.Type == NyaFs.ImageFormat.Plugins.Base.FilesystemOptionType.Enum);

            byte[] Robot = Fixture("robot.dsk.gz");
            Assert.True(Plugin.DetectFilesystem(new ImageData(Robot, "robot.dsk")));
            Assert.False(Plugin.DetectFilesystem(new ImageData(new byte[4096], "bad.dsk")));

            var Fs = new LinuxFilesystem();
            Plugin.GetFilesystemReader(Robot).ReadToFs(Fs);
            Assert.True(Fs.ReadComplete);
            Assert.Equal(10, Fs.Fs.Root.Items.Count);
            var Bin = (FsFile)Fs.Fs.Root.Items.Single(I => I.ShortFilename == "LARA.BIN");
            Assert.Equal(8448, Bin.Content.Length);
            Assert.Equal("2", Encoding.ASCII.GetString(Bin.Xattrs["user.amsdos.type"]));
            Assert.Equal("0x8000", Encoding.ASCII.GetString(Bin.Xattrs["user.amsdos.load"]));
            Assert.Equal("65cda1968b550f56607e7e3074def17253b99ed006b4e4e79164e1268d513340",
                Sha256Hex(Bin.Content));
            Assert.Equal(0x1A4u, Bin.Mode);

            byte[] Cpm = Fixture("cpm22.dsk.gz");
            var SysFs = new LinuxFilesystem();
            Plugin.GetFilesystemReader(Cpm).ReadToFs(SysFs);
            Assert.True(SysFs.ReadComplete);
            Assert.Equal(24, SysFs.Fs.Root.Items.Count);
            var Disc = (FsFile)SysFs.Fs.Root.Items.Single(I => I.ShortFilename == "DISC.BAS");
            Assert.Equal(21331, Disc.Content.Length);
            Assert.Equal("1", Encoding.ASCII.GetString(Disc.Xattrs["user.amsdos.type"]));

            Assert.Throws<InvalidOperationException>(() =>
                new AmsdosReader(new byte[4096]));
        }

        private static LinuxFilesystem SampleTree()
        {
            var Fs = new LinuxFilesystem();
            Fs.Fs.Root.Mode = 0x1ED;
            Fs.SetFilesystemOption("amsdos", "format", "data");

            var Hello = new FsFile("hello.txt", 0, 0, 0x1A4,
                Encoding.ASCII.GetBytes("hello amsdos\n"));
            Fs.Fs.Root.Items.Add(Hello);

            var Check = new FsFile("check.bin", 0, 0, 0x1A4, Pattern(5000, 13, 7));
            Check.Xattrs["user.amsdos.type"] = Encoding.ASCII.GetBytes("2");
            Check.Xattrs["user.amsdos.load"] = Encoding.ASCII.GetBytes("0x4000");
            Check.Xattrs["user.amsdos.exec"] = Encoding.ASCII.GetBytes("0x4003");
            Fs.Fs.Root.Items.Add(Check);

            // Header-bearing BASIC file crossing the 16 KiB extent boundary.
            var Program = new FsFile("prog.bas", 0, 0, 0x1A4, Pattern(20000, 29, 3));
            Program.Xattrs["user.amsdos.type"] = Encoding.ASCII.GetBytes("0");
            Program.Xattrs["user.amsdos.load"] = Encoding.ASCII.GetBytes("0x0170");
            Program.Xattrs["user.amsdos.exec"] = Encoding.ASCII.GetBytes("0");
            Fs.Fs.Root.Items.Add(Program);

            var Locked = new FsFile("locked.bin", 0, 0, 0x124, Pattern(300, 5, 9));
            Locked.Xattrs["user.amsdos.hidden"] = Encoding.ASCII.GetBytes("1");
            Fs.Fs.Root.Items.Add(Locked);

            Fs.Fs.Root.Items.Add(new FsFile("big.dat", 0, 0, 0x1A4,
                Pattern(70000, 37, 11)));
            return Fs;
        }

        [Fact]
        public void Writer_RoundTripsDataDisk()
        {
            var Fs = SampleTree();
            var Plugin = new AmsdosFilesystemPlugin();
            Assert.True(Plugin.CheckFilesystem(Fs));
            var Writer = Plugin.GetFilesystemWriter(Fs);
            Assert.True(Writer.CheckFilesystem(Fs));
            Writer.WriteFs(Fs);
            byte[] Image = Writer.RawStream;
            Assert.NotNull(Image);
            Assert.Equal(194816, Image.Length);
            Assert.Equal(CpcDskImage.ExtendedMagic, Encoding.ASCII.GetString(Image, 0, 34));
            Assert.True(CpcDskImage.TryRead(Image, out var Dsk));
            Assert.True(Dsk.Extended);
            Assert.Equal("NyaImageTool", Dsk.Creator);
            Assert.Equal(40, Dsk.Cylinders);
            Assert.Equal(1, Dsk.Sides);
            Assert.Equal(0x52, Dsk.FindTrack(0, 0).Gap3);
            Assert.Equal(9, Dsk.FindTrack(0, 0).SectorCount);
            Assert.Equal(new byte[] { 0xC1, 0xC6, 0xC2, 0xC7, 0xC3, 0xC8, 0xC4, 0xC9, 0xC5 },
                Dsk.FindTrack(0, 0).Sectors.Select(S => S.Id).ToArray());

            Assert.True(AmsdosReader.IsAmsdos(Image, "written.dsk"));
            var Reader = new AmsdosReader(Image, "written.dsk");
            Assert.Equal(AmsdosFormat.Data, Reader.Format);
            Assert.True(Reader.IsComplete);
            Assert.Equal(5, Reader.FileCount);
            Assert.Equal(0x52, Reader.Container.FindTrack(0, 0).Gap3);

            var Root = Reader.ReadDir("/");
            Assert.Equal(new[] { "HELLO.TXT", "CHECK.BIN", "PROG.BAS", "LOCKED.BIN", "BIG.DAT" },
                Root.Select(E => E.ShortName).ToArray());

            var Hello = Find(Reader, "/HELLO.TXT");
            Assert.Equal(128u, Hello.Size);
            Assert.Equal(0x1A4u, Hello.Mode);
            Assert.Null(Hello.Xattrs);
            byte[] HelloData = Reader.Read("/HELLO.TXT");
            Assert.Equal("hello amsdos\n", Encoding.ASCII.GetString(HelloData, 0, 13));
            Assert.All(HelloData.Skip(13), B => Assert.Equal((byte)0x1A, B));

            Assert.Equal(Pattern(5000, 13, 7), Reader.Read("/CHECK.BIN"));
            var Check = Find(Reader, "/CHECK.BIN");
            Assert.Equal(5000u, Check.Size);
            Assert.Equal("2", Xattr(Check, "user.amsdos.type"));
            Assert.Equal("0x4000", Xattr(Check, "user.amsdos.load"));
            Assert.Equal("0x4003", Xattr(Check, "user.amsdos.exec"));

            // Header (128) + 20000 bytes needs two directory extents.
            Assert.Equal(Pattern(20000, 29, 3), Reader.Read("/PROG.BAS"));
            var Prog = Find(Reader, "/PROG.BAS");
            Assert.Equal(20000u, Prog.Size);
            Assert.Equal("0", Xattr(Prog, "user.amsdos.type"));
            Assert.Equal("0x0170", Xattr(Prog, "user.amsdos.load"));
            Assert.Equal("0x0000", Xattr(Prog, "user.amsdos.exec"));

            var Locked = Find(Reader, "/LOCKED.BIN");
            Assert.Equal(0x124u, Locked.Mode);
            Assert.Equal("1", Xattr(Locked, "user.amsdos.hidden"));
            byte[] LockedData = Reader.Read("/LOCKED.BIN");
            Assert.Equal(384, LockedData.Length);
            Assert.Equal(Pattern(300, 5, 9), LockedData.Take(300).ToArray());
            Assert.All(LockedData.Skip(300), B => Assert.Equal((byte)0x1A, B));

            byte[] BigData = Reader.Read("/BIG.DAT");
            Assert.Equal(70016, BigData.Length);
            Assert.Equal(Pattern(70000, 37, 11), BigData.Take(70000).ToArray());
            Assert.All(BigData.Skip(70000), B => Assert.Equal((byte)0x1A, B));
            Assert.Equal(70016u, Find(Reader, "/BIG.DAT").Size);

            // Import through the plugin to verify xattrs survive the universal model.
            var Imported = new LinuxFilesystem();
            Plugin.GetFilesystemReader(Image).ReadToFs(Imported);
            Assert.True(Imported.ReadComplete);
            Assert.Equal(5, Imported.Fs.Root.Items.Count);
            var ImpBin = (FsFile)Imported.Fs.Root.Items.Single(I => I.ShortFilename == "PROG.BAS");
            Assert.Equal("0x0170", Encoding.ASCII.GetString(ImpBin.Xattrs["user.amsdos.load"]));
            Assert.Equal(Pattern(20000, 29, 3), ImpBin.Content);
        }

        [Fact]
        public void Writer_RebuildsRealSystemDisk()
        {
            byte[] Original = Fixture("cpm22.dsk.gz");
            var OriginalReader = new AmsdosReader(Original, "cpm22.dsk");
            var Plugin = new AmsdosFilesystemPlugin();
            var Fs = new LinuxFilesystem();
            Plugin.GetFilesystemReader(Original).ReadToFs(Fs);
            Assert.True(Fs.ReadComplete);
            Assert.Equal(24, Fs.Fs.Root.Items.Count);
            Fs.SetFilesystemOption("amsdos", "format", "system");
            Assert.True(Plugin.CheckFilesystem(Fs));

            var Writer = Plugin.GetFilesystemWriter(Fs);
            Writer.WriteFs(Fs);
            byte[] Image = Writer.RawStream;
            Assert.Equal(194816, Image.Length);
            Assert.True(CpcDskImage.TryRead(Image, out var Dsk));
            Assert.Equal(0x2A, Dsk.FindTrack(0, 0).Gap3);
            Assert.Equal(new byte[] { 0x41, 0x46, 0x42, 0x47, 0x43, 0x48, 0x44, 0x49, 0x45 },
                Dsk.FindTrack(0, 0).Sectors.Select(S => S.Id).ToArray());
            // Reserved tracks 0-1 are formatted but blank.
            for (int Track = 0; Track < 2; Track++)
                foreach (var Sector in Dsk.FindTrack(Track, 0).Sectors)
                    Assert.All(Sector.Data, B => Assert.Equal((byte)0xE5, B));

            var Reader = new AmsdosReader(Image, "rebuilt-system.dsk");
            Assert.Equal(AmsdosFormat.System, Reader.Format);
            Assert.Equal(2, Reader.Format.ReservedTracks);
            Assert.Equal(171, Reader.BlockCount);
            Assert.True(Reader.IsComplete);
            Assert.Equal(24, Reader.FileCount);
            Assert.Equal(OriginalReader.FileCount, Reader.FileCount);

            var OrigRoot = OriginalReader.ReadDir("/");
            var NewRoot = Reader.ReadDir("/");
            Assert.Equal(OrigRoot.Select(E => E.ShortName).ToArray(),
                NewRoot.Select(E => E.ShortName).ToArray());
            foreach (var Entry in OrigRoot)
            {
                string Path = "/" + Entry.ShortName;
                byte[] OrigBytes = OriginalReader.Read(Path);
                byte[] NewBytes = Reader.Read(Path);
                Assert.Equal(OrigBytes.Length, NewBytes.Length);
                Assert.Equal(Sha256Hex(OrigBytes), Sha256Hex(NewBytes));
                var OrigEntry = Find(OriginalReader, Path);
                var NewEntry = Find(Reader, Path);
                Assert.Equal(OrigEntry.Mode, NewEntry.Mode);
                if (OrigEntry.Xattrs != null)
                    foreach (var X in OrigEntry.Xattrs)
                        Assert.Equal(Encoding.ASCII.GetString(X.Value), Xattr(NewEntry, X.Key));
            }
            var Rit = Find(Reader, "/RITDEMO.BIN");
            Assert.Equal("0x6a48", Xattr(Rit, "user.amsdos.load"));
            var Disc = Find(Reader, "/DISC.BAS");
            Assert.Equal("1", Xattr(Disc, "user.amsdos.type"));
            Assert.Equal("8820959701dfbbc5c46fda7bfe074faeb9e2150f5cc172ce865c278e58ba5817",
                Sha256Hex(Reader.Read("/DISC.BAS")));
        }

        [Fact]
        public void Writer_HandlesBlankDisksAndLimits()
        {
            var Plugin = new AmsdosFilesystemPlugin();
            var Writer = new AmsdosWriter();

            // Empty root is a valid formatted blank disk.
            var Blank = new LinuxFilesystem();
            Assert.True(Plugin.CheckFilesystem(Blank));
            Writer.WriteFs(Blank);
            Assert.Equal(194816, Writer.RawStream.Length);
            var BlankReader = new AmsdosReader(Writer.RawStream, "blank.dsk");
            Assert.True(BlankReader.IsComplete);
            Assert.Equal(0, BlankReader.FileCount);
            Assert.Empty(BlankReader.ReadDir("/"));

            // 64 single-block files fit exactly in the directory.
            var Full = new LinuxFilesystem();
            for (int I = 0; I < 64; I++)
                Full.Fs.Root.Items.Add(new FsFile($"f{I:D2}.txt", 0, 0, 0x1A4,
                    new[] { (byte)I }));
            Assert.True(Plugin.CheckFilesystem(Full));
            Writer.WriteFs(Full);
            var FullReader = new AmsdosReader(Writer.RawStream, "full.dsk");
            Assert.True(FullReader.IsComplete);
            Assert.Equal(64, FullReader.FileCount);
            Assert.Equal(64, FullReader.ReadDir("/").Length);

            var TooMany = new LinuxFilesystem();
            for (int I = 0; I < 65; I++)
                TooMany.Fs.Root.Items.Add(new FsFile($"f{I:D2}.txt", 0, 0, 0x1A4,
                    new[] { (byte)I }));
            Assert.False(Plugin.CheckFilesystem(TooMany));
            Assert.Throws<InvalidOperationException>(() => new AmsdosWriter().WriteFs(TooMany));

            // 178 data blocks fit DATA (180 incl. directory blocks); 179 do not.
            var Fit = new LinuxFilesystem();
            Fit.Fs.Root.Items.Add(new FsFile("fit.bin", 0, 0, 0x1A4, new byte[178 * 1024]));
            Assert.True(Plugin.CheckFilesystem(Fit));
            Writer.WriteFs(Fit);
            var FitReader = new AmsdosReader(Writer.RawStream, "fit.dsk");
            Assert.Equal(178 * 1024, FitReader.Read("/FIT.BIN").Length);

            var Overflow = new LinuxFilesystem();
            Overflow.Fs.Root.Items.Add(new FsFile("over.bin", 0, 0, 0x1A4,
                new byte[179 * 1024]));
            Assert.False(Plugin.CheckFilesystem(Overflow));

            // SYSTEM loses two data blocks (169 free) because of reserved tracks.
            var System = new LinuxFilesystem();
            System.SetFilesystemOption("amsdos", "format", "system");
            System.Fs.Root.Items.Add(new FsFile("data.bin", 0, 0, 0x1A4,
                new byte[169 * 1024]));
            Assert.True(Plugin.CheckFilesystem(System));
            var TooBigForSystem = new LinuxFilesystem();
            TooBigForSystem.SetFilesystemOption("amsdos", "format", "system");
            TooBigForSystem.Fs.Root.Items.Add(new FsFile("data.bin", 0, 0, 0x1A4,
                new byte[170 * 1024]));
            Assert.False(Plugin.CheckFilesystem(TooBigForSystem));
            // The same file fits the DATA layout.
            var FitsData = new LinuxFilesystem();
            FitsData.Fs.Root.Items.Add(new FsFile("data.bin", 0, 0, 0x1A4,
                new byte[170 * 1024]));
            Assert.True(Plugin.CheckFilesystem(FitsData));
        }

        [Fact]
        public void Writer_RejectsInvalidInput()
        {
            var Plugin = new AmsdosFilesystemPlugin();

            var EmptyFile = new LinuxFilesystem();
            EmptyFile.Fs.Root.Items.Add(new FsFile("empty.txt", 0, 0, 0x1A4,
                Array.Empty<byte>()));
            Assert.False(Plugin.CheckFilesystem(EmptyFile));
            Assert.Throws<InvalidOperationException>(() => new AmsdosWriter().WriteFs(EmptyFile));

            var SubDir = new LinuxFilesystem();
            var Dir = new FsDir("sub", 0, 0, 0x1ED);
            Dir.Items.Add(new FsFile("a.txt", 0, 0, 0x1A4, new byte[] { 1 }));
            SubDir.Fs.Root.Items.Add(Dir);
            Assert.False(Plugin.CheckFilesystem(SubDir));

            var Link = new LinuxFilesystem();
            Link.Fs.Root.Items.Add(new NyaFs.Filesystem.Universal.Items.SymLink(
                "link", 0, 0, 0x1FF, "target"));
            Assert.False(Plugin.CheckFilesystem(Link));

            var LongBase = new LinuxFilesystem();
            LongBase.Fs.Root.Items.Add(new FsFile("abcdefghi.txt", 0, 0, 0x1A4,
                new byte[] { 1 }));
            Assert.False(Plugin.CheckFilesystem(LongBase));

            var LongExt = new LinuxFilesystem();
            LongExt.Fs.Root.Items.Add(new FsFile("name.text", 0, 0, 0x1A4,
                new byte[] { 1 }));
            Assert.False(Plugin.CheckFilesystem(LongExt));

            var Duplicate = new LinuxFilesystem();
            Duplicate.Fs.Root.Items.Add(new FsFile("readme.txt", 0, 0, 0x1A4,
                new byte[] { 1 }));
            Duplicate.Fs.Root.Items.Add(new FsFile("README.TXT", 0, 0, 0x1A4,
                new byte[] { 2 }));
            Assert.False(Plugin.CheckFilesystem(Duplicate));

            var BadType = new LinuxFilesystem();
            var BadFile = new FsFile("bad.bin", 0, 0, 0x1A4, new byte[] { 1 });
            BadFile.Xattrs["user.amsdos.type"] = Encoding.ASCII.GetBytes("binary");
            BadType.Fs.Root.Items.Add(BadFile);
            Assert.False(Plugin.CheckFilesystem(BadType));

            var BadLoad = new LinuxFilesystem();
            var BadLoadFile = new FsFile("bad.bin", 0, 0, 0x1A4, new byte[] { 1 });
            BadLoadFile.Xattrs["user.amsdos.type"] = Encoding.ASCII.GetBytes("2");
            BadLoadFile.Xattrs["user.amsdos.load"] = Encoding.ASCII.GetBytes("0x10000");
            BadLoad.Fs.Root.Items.Add(BadLoadFile);
            Assert.False(Plugin.CheckFilesystem(BadLoad));

            var BadFormat = new LinuxFilesystem();
            BadFormat.SetFilesystemOption("amsdos", "format", "bogus");
            BadFormat.Fs.Root.Items.Add(new FsFile("a.txt", 0, 0, 0x1A4,
                new byte[] { 1 }));
            Assert.False(Plugin.CheckFilesystem(BadFormat));
        }

        [Fact]
        public void Plugin_LoadsAndStoresViaPipeline()
        {
            byte[] Robot = Fixture("robot.dsk.gz");
            string Input = System.IO.Path.Combine(System.IO.Path.GetTempPath(),
                "nyafs_amsdos_input.dsk");
            string Output = System.IO.Path.Combine(System.IO.Path.GetTempPath(),
                "nyafs_amsdos_output.dsk");
            var Previous = NyaFs.ImageFormat.Plugins.PluginHost.Current;
            try
            {
                File.WriteAllBytes(Input, Robot);
                var Parser = new ScriptParser(new ScriptBaseAll());
                var Proc = new ImageProcessor(Parser, new string[0]);
                Proc.Plugins.Load(new AmsdosFilesystemPlugin());

                Proc.Process(Parser.ParseScript("load-amsdos",
                    new[] { "load \"" + Input + "\"" }));
                var Fs = Proc.GetFs();
                Assert.NotNull(Fs);
                Assert.True(Fs.Loaded);
                Assert.Equal("amsdos", Fs.FilesystemFormat);
                Assert.Equal(10, Fs.Fs.Root.Items.Count);
                Assert.Equal(8448, Fs.GetElement("LARA.BIN").Size);
                Assert.Equal(787, Fs.GetElement("LARA.BAS").Size);

                // Store the imported tree back as a SYSTEM disk through the
                // regular store command.
                Fs.SetFilesystemOption("amsdos", "format", "system");
                Proc.Process(Parser.ParseScript("store-amsdos", new[]
                {
                    "set ramfs amsdos.format system",
                    "store \"" + Output + "\" ramfs amsdos"
                }));
                Assert.True(File.Exists(Output));
                byte[] Stored = File.ReadAllBytes(Output);
                var Reader = new AmsdosReader(Stored, Output);
                Assert.Equal(AmsdosFormat.System, Reader.Format);
                Assert.Equal(10, Reader.FileCount);
                Assert.Equal("65cda1968b550f56607e7e3074def17253b99ed006b4e4e79164e1268d513340",
                    Sha256Hex(Reader.Read("/LARA.BIN")));
                Assert.Equal("c752bb571c7117203981f9a16a8c48aa7c36c7c41cb624184cd5b233f20a58d3",
                    Sha256Hex(Reader.Read("/LARA.BAS")));
            }
            finally
            {
                NyaFs.ImageFormat.Plugins.PluginHost.SetCurrent(Previous);
                if (File.Exists(Input))
                    File.Delete(Input);
                if (File.Exists(Output))
                    File.Delete(Output);
            }
        }
    }
}
