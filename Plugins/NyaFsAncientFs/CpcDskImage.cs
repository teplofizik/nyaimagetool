using System;
using System.Collections.Generic;
using System.Text;

namespace NyaFsAncientFs
{
    /// <summary>One sector record from a CPC DSK/EDSK track.</summary>
    public sealed class CpcDskSector
    {
        /// <summary>Track number stored in the 8-byte sector descriptor.</summary>
        public byte TrackNumber;
        /// <summary>Side number stored in the 8-byte sector descriptor.</summary>
        public byte HeaderSide;
        /// <summary>Sector ID (R).</summary>
        public byte Id;
        /// <summary>Sector size code (N), data length is normally 128 &lt;&lt; N.</summary>
        public byte SizeCode;
        /// <summary>FDC status register 1.</summary>
        public byte St1;
        /// <summary>FDC status register 2.</summary>
        public byte St2;
        /// <summary>Actual stored data length in bytes.</summary>
        public int Size;
        /// <summary>Sector payload.</summary>
        public byte[] Data;

        public bool HasError => ((St1 | St2) & 0x20) != 0 || St1 != 0 || St2 != 0;
    }

    /// <summary>One Track-Info block from a CPC DSK/EDSK image.</summary>
    public sealed class CpcDskTrack
    {
        public int Cylinder;
        public int Side;
        public int DataRate;
        public int RecordingMode;
        public int SectorSizeCode;
        public int Gap3;
        public int Filler;
        public readonly List<CpcDskSector> Sectors = new List<CpcDskSector>();

        public int SectorCount => Sectors.Count;

        public CpcDskSector FindSector(int Id)
        {
            foreach (var Sector in Sectors)
                if (Sector.Id == Id)
                    return Sector;
            return null;
        }
    }

    /// <summary>
    /// CPCEMU standard and Extended DSK container parser. The container stores
    /// 256-byte Disk-Info and Track-Info headers, sector descriptors with
    /// cylinder/head/ID/size/status/length and the raw sector payloads. Tracks
    /// may have mixed sector sizes and sector IDs may be interleaved; callers
    /// locate sectors by their ID inside a (cylinder, side) track.
    /// </summary>
    public sealed class CpcDskImage
    {
        public const string ExtendedMagic = "EXTENDED CPC DSK File\r\nDisk-Info\r\n";
        public const string StandardMagic = "MV - CPCEMU Disk-File\r\nDisk-Info\r\n";
        public const string TrackMagic = "Track-Info\r\n";
        public const int HeaderSize = 256;
        public const int TrackHeaderSize = 256;
        public const int CreatorOffset = 0x22;
        public const int CreatorSize = 14;
        public const int TrackTableLimit = 204;

        public bool Extended;
        public string Creator = "";
        public int Cylinders;
        public int Sides;
        /// <summary>Tracks indexed by cylinder * Sides + side; null for unformatted/missing tracks.</summary>
        public CpcDskTrack[] Tracks;

        public CpcDskTrack FindTrack(int Cylinder, int Side)
        {
            if ((Cylinder < 0) || (Cylinder >= Cylinders) ||
                (Side < 0) || (Side >= Sides))
                return null;
            return Tracks[Cylinder * Sides + Side];
        }

        public CpcDskSector FindSector(int Cylinder, int Side, int Id)
        {
            var Track = FindTrack(Cylinder, Side);
            return (Track == null) ? null : Track.FindSector(Id);
        }

        public static bool StartsWithMagic(byte[] Data)
        {
            if (Data == null)
                return false;
            return StartsWithAscii(Data, 0, ExtendedMagic) ||
                StartsWithAscii(Data, 0, StandardMagic);
        }

        public static bool TryRead(byte[] Data, out CpcDskImage Image)
        {
            Image = null;
            if ((Data == null) || (Data.Length < HeaderSize))
                return false;

            bool Extended;
            if (StartsWithAscii(Data, 0, ExtendedMagic))
                Extended = true;
            else if (StartsWithAscii(Data, 0, StandardMagic))
                Extended = false;
            else
                return false;

            int Cylinders = Data[0x30];
            int Sides = Data[0x31];
            if (Cylinders <= 0)
                return false;
            if (Sides == 0)
                Sides = 1;
            if (Sides <= 0)
                return false;

            long TotalTracksLong = (long)Cylinders * Sides;
            if (TotalTracksLong > TrackTableLimit)
                return false;
            int TotalTracks = (int)TotalTracksLong;

            var TrackSizes = new int[TotalTracks];
            if (Extended)
            {
                for (int I = 0; I < TotalTracks; I++)
                {
                    int Units = Data[0x34 + I];
                    TrackSizes[I] = Units * 256;
                }
            }
            else
            {
                int TrackSize = Data[0x32] | (Data[0x33] << 8);
                if (TrackSize < TrackHeaderSize)
                    return false;
                for (int I = 0; I < TotalTracks; I++)
                    TrackSizes[I] = TrackSize;
            }

            var Result = new CpcDskImage
            {
                Extended = Extended,
                Creator = Encoding.Latin1.GetString(Data, CreatorOffset, CreatorSize)
                    .TrimEnd('\0', ' '),
                Cylinders = Cylinders,
                Sides = Sides,
                Tracks = new CpcDskTrack[Cylinders * Sides]
            };

            long Offset = HeaderSize;
            for (int I = 0; I < TotalTracks; I++)
            {
                int BlockSize = TrackSizes[I];
                if (BlockSize == 0)
                    continue;

                if (BlockSize < TrackHeaderSize)
                    return false;
                if ((Offset < 0) || (Offset + BlockSize > Data.Length))
                    return false;

                int Block = (int)Offset;
                if (!StartsWithAscii(Data, Block, TrackMagic))
                    return false;

                int Cylinder = Data[Block + 0x10];
                int Side = Data[Block + 0x11];
                if ((Cylinder >= Cylinders) || (Side >= Sides))
                    return false;

                int SectorSizeCode = Data[Block + 0x14];
                int SectorCount = Data[Block + 0x15];
                int MaxSectors = (TrackHeaderSize - 0x18) / 8;
                if ((SectorCount < 0) || (SectorCount > MaxSectors))
                    return false;

                var Track = new CpcDskTrack
                {
                    Cylinder = Cylinder,
                    Side = Side,
                    DataRate = Data[Block + 0x12],
                    RecordingMode = Data[Block + 0x13],
                    SectorSizeCode = SectorSizeCode,
                    Gap3 = Data[Block + 0x16],
                    Filler = Data[Block + 0x17]
                };

                int DataPos = Block + TrackHeaderSize;
                int BlockEnd = Block + BlockSize;
                for (int S = 0; S < SectorCount; S++)
                {
                    int Record = Block + 0x18 + S * 8;
                    int SizeCode = Data[Record + 3];
                    if (SizeCode > 7)
                        return false;

                    int Nominal = 128 << SizeCode;
                    int StoredLength = Data[Record + 6] | (Data[Record + 7] << 8);
                    int Length;
                    if (Extended)
                        Length = (StoredLength != 0) ? StoredLength : Nominal;
                    else
                        Length = Nominal;

                    if ((Length < 0) || (DataPos + Length > BlockEnd))
                        return false;

                    var Payload = new byte[Length];
                    Array.Copy(Data, DataPos, Payload, 0, Length);
                    DataPos += Length;

                    Track.Sectors.Add(new CpcDskSector
                    {
                        TrackNumber = Data[Record + 0],
                        HeaderSide = Data[Record + 1],
                        Id = Data[Record + 2],
                        SizeCode = (byte)SizeCode,
                        St1 = Data[Record + 4],
                        St2 = Data[Record + 5],
                        Size = Length,
                        Data = Payload
                    });
                }

                int Index = Cylinder * Sides + Side;
                if (Result.Tracks[Index] != null)
                    return false;
                Result.Tracks[Index] = Track;
                Offset += BlockSize;
            }

            Image = Result;
            return true;
        }

        private static bool StartsWithAscii(byte[] Data, int Offset, string Text)
        {
            if ((Offset < 0) || (Offset + Text.Length > Data.Length))
                return false;
            for (int I = 0; I < Text.Length; I++)
                if (Data[Offset + I] != (byte)Text[I])
                    return false;
            return true;
        }
    }
}
