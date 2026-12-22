using System;
using System.Collections.Generic;
using System.Text;

namespace NyaFsAncientFs
{
    public sealed class AdfsNewMapGeometry
    {
        public AdfsNewMapRecord Record;
        public int SecSize;
        public int Bpmb;
        public int Bpzm;
        public int NZones;
        public int IdPz;
        public int MapZone;
        public long MapAddress;
        public int MapSize;
        public int MapBits;
        public int LastZone;
        public int LastLocalEnd;

        public int ZoneBits(int Zone) =>
            (Zone == 0) ? (Bpzm - AcornAdfsNewMapFormat.Zone0HeaderBits) : Bpzm;

        public int ZoneStartBit(int Zone) =>
            (Zone == 0) ? 0 : (Zone * Bpzm - AcornAdfsNewMapFormat.Zone0HeaderBits);

        public bool TryCreateFreeSpan(int Zone, out int Start, out int Limit)
        {
            Start = 0;
            Limit = ZoneBits(Zone);
            if (Zone == 0)
                Start = Record.IdLen + 1;
            else if (Zone == MapZone)
                Start = MapBits + RootSpan;
            if (Zone == LastZone)
                Limit = LastLocalEnd;
            return Start <= Limit;
        }

        public int RootSpan;
        public int RootFragId;

        public static bool TryCreate(AdfsNewMapRecord R, out AdfsNewMapGeometry G,
            out string Error)
        {
            G = null;
            Error = null;
            if ((R == null) || !AcornAdfsNewMapFormat.IsValidSectorSize(R.SecSize) ||
                (R.Log2Bpmb < 7) || (R.Log2Bpmb > 25))
            {
                Error = "invalid disc record";
                return false;
            }
            int SecSize = R.SecSize;
            int Bpmb = R.Bpmb;
            int Bpzm = SecSize * 8 - R.ZoneSpare;
            if ((Bpzm <= 0) || (R.NZones < 2) ||
                (R.IdLen < 1) || (R.IdLen > AcornAdfsNewMapFormat.MaxIdLen))
            {
                Error = "invalid zone geometry";
                return false;
            }
            int IdPz = Bpzm / (R.IdLen + 1);
            if (IdPz <= 0)
            {
                Error = "id length too large";
                return false;
            }
            int MapZone = R.NZones / 2;
            long MapAddress = ((long)MapZone * Bpzm -
                AcornAdfsNewMapFormat.Zone0HeaderBits) * (long)Bpmb;
            if (MapAddress < 0)
            {
                Error = "negative map address";
                return false;
            }
            long MapSizeLong = (long)SecSize * R.NZones;
            if ((MapSizeLong > Int32.MaxValue) ||
                ((2 * MapSizeLong) % Bpmb) != 0)
            {
                Error = "map size/alignment";
                return false;
            }
            int MapSize = (int)MapSizeLong;
            int MapBits = (int)((2 * MapSizeLong) / Bpmb);
            if ((MapBits < R.IdLen + 1) || (MapBits > Bpzm))
            {
                Error = "map region does not fit a zone";
                return false;
            }
            ulong DiscBits = R.DiscSize / (ulong)Bpmb;
            if (DiscBits == 0)
            {
                Error = "empty disc";
                return false;
            }
            int LastZone = R.NZones - 1;
            while ((LastZone > 0) &&
                (ZoneStartBitRaw(R.NZones, SecSize, R.ZoneSpare, LastZone) >=
                 (long)DiscBits))
                LastZone--;
            long ZStart = ZoneStartBitRaw(R.NZones, SecSize, R.ZoneSpare, LastZone);
            long LocalEnd = (long)DiscBits - ZStart;
            int ZBits = (LastZone == 0) ? (Bpzm - AcornAdfsNewMapFormat.Zone0HeaderBits) : Bpzm;
            if ((LocalEnd <= 0) || (LocalEnd > ZBits))
            {
                Error = "disc size/last zone mismatch";
                return false;
            }
            int RootSpan = Math.Max(R.IdLen + 1,
                (int)((R.RootSize + (ulong)Bpmb - 1) / (ulong)Bpmb));
            if (MapBits + RootSpan > (LastZone == MapZone ? (int)LocalEnd : (Bpzm)))
            {
                Error = "root directory does not fit map zone";
                return false;
            }
            if ((R.IdLen < 1) || (R.RootSize < AcornAdfsNewMapFormat.BigDirMinSize) ||
                (R.RootSize > AcornAdfsNewMapFormat.BigDirMaxSize) ||
                ((R.RootSize % AcornAdfsNewMapFormat.BigDirMinSize) != 0))
            {
                Error = "invalid root size";
                return false;
            }
            int RootFragId = (int)(R.Root >> 8);
            if ((RootFragId >= (1 << R.IdLen)) ||
                (RootFragId != MapZone * IdPz) && (RootFragId >= IdPz * R.NZones))
            {
                Error = "invalid root fragment id";
                return false;
            }
            G = new AdfsNewMapGeometry
            {
                Record = R, SecSize = SecSize, Bpmb = Bpmb, Bpzm = Bpzm,
                NZones = R.NZones, IdPz = IdPz, MapZone = MapZone,
                MapAddress = MapAddress, MapSize = MapSize, MapBits = MapBits,
                LastZone = LastZone, LastLocalEnd = (int)LocalEnd,
                RootSpan = RootSpan, RootFragId = RootFragId
            };
            return true;
        }

        private static long ZoneStartBitRaw(int NZones, int SecSize,
            int ZoneSpare, int Zone)
        {
            int Bpzm = SecSize * 8 - ZoneSpare;
            return (Zone == 0) ? 0 : ((long)Zone * Bpzm -
                AcornAdfsNewMapFormat.Zone0HeaderBits);
        }
    }

    public sealed class AdfsNewMapFragment
    {
        public int Zone;
        public int Start;
        public int Length;
        public uint Id;
        public bool Free;
    }

    public sealed class AdfsNewMapMapData
    {
        private readonly byte[] Data;
        public readonly AdfsNewMapGeometry Geom;
        public readonly List<AdfsNewMapFragment>[] Fragments;
        public readonly HashSet<int>[] FreeStarts;
        public long FreeBytes;

        private AdfsNewMapMapData(byte[] Data, AdfsNewMapGeometry Geom)
        {
            this.Data = Data;
            this.Geom = Geom;
            Fragments = new List<AdfsNewMapFragment>[Geom.NZones];
            FreeStarts = new HashSet<int>[Geom.NZones];
        }

        public static bool TryParse(byte[] Data, AdfsNewMapGeometry Geom,
            out AdfsNewMapMapData Map, out string Error)
        {
            Map = null;
            Error = null;
            long End = Geom.MapAddress + 2L * Geom.MapSize;
            if ((Geom.MapAddress < 0) || (End > Data.Length))
            {
                Error = "map outside image";
                return false;
            }
            int A = (int)Geom.MapAddress;
            for (int I = 0; I < Geom.MapSize; I++)
                if (Data[A + I] != Data[A + Geom.MapSize + I])
                {
                    Error = "map copies differ";
                    return false;
                }
            var M = new AdfsNewMapMapData(Data, Geom);
            byte Cross = 0;
            for (int Z = 0; Z < Geom.NZones; Z++)
            {
                int SecOff = A + Z * Geom.SecSize;
                if (AcornAdfsNewMapFormat.CalcZoneCheck(Data, SecOff,
                        Geom.SecSize) != Data[SecOff])
                {
                    Error = "zone check byte at zone " + Z;
                    return false;
                }
                Cross ^= Data[SecOff + 3];
                M.Fragments[Z] = new List<AdfsNewMapFragment>();
                M.FreeStarts[Z] = new HashSet<int>();
                int Bits = Geom.ZoneBits(Z);
                int P = 0;
                while (P < Bits)
                {
                    if (P + Geom.Record.IdLen >= Bits)
                    {
                        Error = "truncated fragment in zone " + Z;
                        return false;
                    }
                    uint Id = 0;
                    for (int I = 0; I < Geom.Record.IdLen; I++)
                        if (AcornAdfsNewMapFormat.GetMapBit(Data, A, Geom.SecSize,
                                Z, P + I))
                            Id |= 1u << I;
                    int Start = P;
                    P += Geom.Record.IdLen;
                    while ((P < Bits) &&
                        !AcornAdfsNewMapFormat.GetMapBit(Data, A, Geom.SecSize, Z, P))
                        P++;
                    if (P >= Bits)
                    {
                        Error = "missing stop bit in zone " + Z;
                        return false;
                    }
                    int Length = P - Start + 1;
                    P++;
                    if (Length < Geom.Record.IdLen + 1)
                    {
                        Error = "short fragment in zone " + Z;
                        return false;
                    }
                    M.Fragments[Z].Add(new AdfsNewMapFragment
                    {
                        Zone = Z, Start = Start, Length = Length, Id = Id
                    });
                }
                // follow FreeLink chain
                ushort Raw = (ushort)(Data[SecOff + 1] |
                    (Data[SecOff + 2] << 8));
                if (Raw != 0x8000)
                {
                    int Const = 0x18 +
                        ((Z == 0) ? AcornAdfsNewMapFormat.Zone0HeaderBits : 0);
                    int Off = (Raw & 0x7FFF) - Const;
                    var Seen = new HashSet<int>();
                    while (true)
                    {
                        if ((Off < 0) || (Off >= Bits) || !Seen.Add(Off))
                        {
                            Error = "bad free chain in zone " + Z;
                            return false;
                        }
                        AdfsNewMapFragment F = M.Fragments[Z].Find(
                            X => X.Start == Off);
                        if (F == null)
                        {
                            Error = "free chain points to no fragment in zone " + Z;
                            return false;
                        }
                        F.Free = true;
                        M.FreeStarts[Z].Add(Off);
                        M.FreeBytes += (long)F.Length * Geom.Bpmb;
                        if (F.Id == 0)
                            break;
                        int Next = Off + (int)F.Id;
                        if (Next <= Off)
                        {
                            Error = "bad free fragment link in zone " + Z;
                            return false;
                        }
                        Off = Next;
                    }
                }
            }
            if (Cross != 0xFF)
            {
                Error = "map cross check";
                return false;
            }
            Map = M;
            return true;
        }

        public List<(long Start, long Length)> FindObjectRanges(uint ObjectId)
        {
            var Result = new List<(long, long)>();
            var G = Geom;
            int StartZone = (ObjectId < (uint)(G.IdPz * G.NZones)) ?
                (int)(ObjectId / (uint)G.IdPz) : 0;
            int Z = StartZone;
            for (int CountZ = 0; CountZ < G.NZones; CountZ++)
            {
                foreach (AdfsNewMapFragment F in Fragments[Z])
                {
                    if (F.Free || (F.Id != ObjectId))
                        continue;
                    long Bit = (long)G.ZoneStartBit(Z) + F.Start;
                    long Start = Bit * G.Bpmb;
                    long Len = (long)F.Length * G.Bpmb;
                    Result.Add((Start, Len));
                }
                Z = (Z + 1) % G.NZones;
            }
            return Result;
        }

        public bool TryReadObject(uint IndDiscAddr, int Length, out byte[] Bytes,
            out string Error)
        {
            Bytes = null;
            Error = null;
            if (Length == 0)
            {
                Bytes = Array.Empty<byte>();
                return true;
            }
            uint Obj = IndDiscAddr >> 8;
            int Soff = (int)(IndDiscAddr & 0xFF);
            long Shift = (Soff > 0) ? (long)(Soff - 1) * Geom.SecSize : 0;
            long Need = (long)Length + Shift;
            if (Need > Int32.MaxValue)
            {
                Error = "object too large";
                return false;
            }
            var Ranges = FindObjectRanges(Obj);
            long Total = 0;
            foreach (var R in Ranges)
                Total += R.Length;
            if (Total < Need)
            {
                Error = "object fragments too short";
                return false;
            }
            byte[] Buf = new byte[Need];
            long Pos = 0;
            foreach (var R in Ranges)
            {
                long Take = Math.Min(R.Length, Need - Pos);
                if ((R.Start < 0) || (R.Start + Take > Data.Length))
                {
                    Error = "object extent outside image";
                    return false;
                }
                Array.Copy(Data, R.Start, Buf, Pos, Take);
                Pos += Take;
                if (Pos >= Need)
                    break;
            }
            Bytes = new byte[Length];
            Array.Copy(Buf, Shift, Bytes, 0, Length);
            return true;
        }
    }

    public sealed class AdfsNewMapBigDirEntry
    {
        public string Name = "";
        public byte[] NameBytes = Array.Empty<byte>();
        public uint Load;
        public uint Exec;
        public uint Length;
        public uint IndDiscAddr;
        public byte Attributes;
        public bool IsDirectory => (Attributes & 0x08) != 0;
    }

    public sealed class AdfsNewMapBigDir
    {
        public string Name = "";
        public byte[] NameBytes = Array.Empty<byte>();
        public byte Sequence;
        public uint Size;
        public uint ParentId;
        public readonly List<AdfsNewMapBigDirEntry> Entries =
            new List<AdfsNewMapBigDirEntry>();

        public static bool TryParse(byte[] Data, out AdfsNewMapBigDir Dir,
            out string Error)
        {
            Dir = null;
            Error = null;
            if ((Data == null) || (Data.Length < AcornAdfsNewMapFormat.BigDirMinSize) ||
                ((Data.Length % AcornAdfsNewMapFormat.BigDirMinSize) != 0) ||
                (Data.Length > AcornAdfsNewMapFormat.BigDirMaxSize))
            {
                Error = "bad directory size";
                return false;
            }
            if ((Data[4] != (byte)'S') || (Data[5] != (byte)'B') ||
                (Data[6] != (byte)'P') || (Data[7] != (byte)'r'))
            {
                Error = "missing SBPr";
                return false;
            }
            if ((Data[1] != 0) || (Data[2] != 0) || (Data[3] != 0))
            {
                Error = "bad big directory version";
                return false;
            }
            byte Seq = Data[0];
            uint NameLen = AcornAdfsNewMapFormat.ReadU32(Data, 8);
            uint Size = AcornAdfsNewMapFormat.ReadU32(Data, 12);
            uint Count = AcornAdfsNewMapFormat.ReadU32(Data, 16);
            uint NamesSize = AcornAdfsNewMapFormat.ReadU32(Data, 20);
            uint Parent = AcornAdfsNewMapFormat.ReadU32(Data, 24);
            if (Size != (uint)Data.Length)
            {
                Error = "directory size mismatch";
                return false;
            }
            if ((NameLen == 0) || (NameLen > 255) || (28 + NameLen > Data.Length))
            {
                Error = "bad directory name length";
                return false;
            }
            int NameSpan = (int)((NameLen + 4) & ~3u);
            long EntriesOff = 28 + NameSpan;
            long HeapOff = EntriesOff + (long)Count * AcornAdfsNewMapFormat.BigDirEntrySize;
            long HeapEnd = HeapOff + NamesSize;
            if ((EntriesOff < 0) || (HeapEnd > Data.Length - 8))
            {
                Error = "directory entries/heap overflow";
                return false;
            }
            if ((Data[Data.Length - 8] != (byte)'o') ||
                (Data[Data.Length - 7] != (byte)'v') ||
                (Data[Data.Length - 6] != (byte)'e') ||
                (Data[Data.Length - 5] != (byte)'n') ||
                (Data[Data.Length - 4] != Seq))
            {
                Error = "bad directory tail marker/sequence";
                return false;
            }
            uint Acc = 0;
            int WordsEnd = (int)(HeapEnd & ~3L);
            Acc = AcornAdfsNewMapFormat.DirCheckWords(Data, 0, WordsEnd / 4, Acc);
            if (HeapEnd > WordsEnd)
                Acc = AcornAdfsNewMapFormat.DirCheckBytes(Data, WordsEnd,
                    (int)(HeapEnd - WordsEnd), Acc);
            Acc = AcornAdfsNewMapFormat.DirCheckWords(Data, Data.Length - 8, 1, Acc);
            byte[] Tail = { Seq, 0, 0 };
            Acc = AcornAdfsNewMapFormat.DirCheckBytes(Tail, 0, 3, Acc);
            if (AcornAdfsNewMapFormat.FoldCheck(Acc) != Data[Data.Length - 1])
            {
                Error = "bad directory check byte";
                return false;
            }
            byte[] NameBytes = new byte[NameLen];
            Array.Copy(Data, 28, NameBytes, 0, (int)NameLen);
            string Name;
            try { Name = AcornAdfsNewMapFormat.DecodeName(NameBytes); }
            catch { Error = "bad directory name"; return false; }
            var B = new AdfsNewMapBigDir
            {
                Name = Name, NameBytes = NameBytes, Sequence = Seq,
                Size = Size, ParentId = Parent
            };
            var Seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (uint I = 0; I < Count; I++)
            {
                int Off = (int)EntriesOff + (int)I * AcornAdfsNewMapFormat.BigDirEntrySize;
                uint Load = AcornAdfsNewMapFormat.ReadU32(Data, Off);
                uint Exec = AcornAdfsNewMapFormat.ReadU32(Data, Off + 4);
                uint Len = AcornAdfsNewMapFormat.ReadU32(Data, Off + 8);
                uint Ind = AcornAdfsNewMapFormat.ReadU32(Data, Off + 12);
                uint Attr = AcornAdfsNewMapFormat.ReadU32(Data, Off + 16);
                uint NLen = AcornAdfsNewMapFormat.ReadU32(Data, Off + 20);
                uint NPtr = AcornAdfsNewMapFormat.ReadU32(Data, Off + 24);
                if ((NLen < 1) || (NLen > 255) || (NPtr + NLen > NamesSize))
                {
                    Error = "bad entry name range";
                    return false;
                }
                byte[] NB = new byte[NLen];
                Array.Copy(Data, HeapOff + NPtr, NB, 0, (int)NLen);
                string EName;
                try { EName = AcornAdfsNewMapFormat.DecodeName(NB); }
                catch { Error = "bad entry name"; return false; }
                if (!Seen.Add(EName))
                {
                    Error = "duplicate entry name";
                    return false;
                }
                B.Entries.Add(new AdfsNewMapBigDirEntry
                {
                    Name = EName, NameBytes = NB, Load = Load, Exec = Exec,
                    Length = Len, IndDiscAddr = Ind,
                    Attributes = (byte)(Attr & 0xFF)
                });
            }
            Dir = B;
            return true;
        }

        public static int ComputeSize(byte[] NameBytes,
            List<byte[]> EntryNames, out string Error)
        {
            Error = null;
            if ((NameBytes == null) || (NameBytes.Length < 1) ||
                (NameBytes.Length > 255))
            {
                Error = "invalid directory name";
                return 0;
            }
            int NameSpan = (NameBytes.Length + 4) & ~3;
            int Heap = 0;
            foreach (byte[] N in EntryNames)
            {
                if ((N == null) || (N.Length < 1) || (N.Length > 255))
                {
                    Error = "invalid entry name";
                    return 0;
                }
                Heap += N.Length + 1;
            }
            Heap = (Heap + 3) & ~3;
            long Used = 28 + NameSpan + (long)EntryNames.Count *
                AcornAdfsNewMapFormat.BigDirEntrySize + Heap + 8;
            long Size = Math.Max(AcornAdfsNewMapFormat.BigDirMinSize,
                ((Used + AcornAdfsNewMapFormat.BigDirMinSize - 1) /
                 AcornAdfsNewMapFormat.BigDirMinSize) *
                AcornAdfsNewMapFormat.BigDirMinSize);
            if (Size > AcornAdfsNewMapFormat.BigDirMaxSize)
            {
                Error = "directory too large";
                return 0;
            }
            return (int)Size;
        }

        public static byte[] Build(byte[] NameBytes, byte Seq, uint ParentId,
            List<AdfsNewMapBigDirEntry> Entries, int Size)
        {
            int NameSpan = (NameBytes.Length + 4) & ~3;
            var Heap = new List<byte>();
            var Ptrs = new int[Entries.Count];
            for (int I = 0; I < Entries.Count; I++)
            {
                Ptrs[I] = Heap.Count;
                Heap.AddRange(Entries[I].NameBytes);
                Heap.Add(0x0D);
            }
            while ((Heap.Count % 4) != 0)
                Heap.Add(0);
            byte[] Out = new byte[Size];
            Out[0] = Seq;
            Out[4] = (byte)'S'; Out[5] = (byte)'B';
            Out[6] = (byte)'P'; Out[7] = (byte)'r';
            AcornAdfsNewMapFormat.WriteU32(Out, 8, (uint)NameBytes.Length);
            AcornAdfsNewMapFormat.WriteU32(Out, 12, (uint)Size);
            AcornAdfsNewMapFormat.WriteU32(Out, 16, (uint)Entries.Count);
            AcornAdfsNewMapFormat.WriteU32(Out, 20, (uint)Heap.Count);
            AcornAdfsNewMapFormat.WriteU32(Out, 24, ParentId);
            Array.Copy(NameBytes, 0, Out, 28, NameBytes.Length);
            if (NameBytes.Length < NameSpan)
                Out[28 + NameBytes.Length] = 0x0D;
            int Off = 28 + NameSpan;
            for (int I = 0; I < Entries.Count; I++)
            {
                AdfsNewMapBigDirEntry E = Entries[I];
                AcornAdfsNewMapFormat.WriteU32(Out, Off, E.Load);
                AcornAdfsNewMapFormat.WriteU32(Out, Off + 4, E.Exec);
                AcornAdfsNewMapFormat.WriteU32(Out, Off + 8, E.Length);
                AcornAdfsNewMapFormat.WriteU32(Out, Off + 12, E.IndDiscAddr);
                AcornAdfsNewMapFormat.WriteU32(Out, Off + 16, E.Attributes);
                AcornAdfsNewMapFormat.WriteU32(Out, Off + 20,
                    (uint)E.NameBytes.Length);
                AcornAdfsNewMapFormat.WriteU32(Out, Off + 24, (uint)Ptrs[I]);
                Off += AcornAdfsNewMapFormat.BigDirEntrySize;
            }
            Heap.CopyTo(Out, Off);
            int HeapEnd = Off + Heap.Count;
            int Tail = Size - 8;
            Out[Tail] = (byte)'o'; Out[Tail + 1] = (byte)'v';
            Out[Tail + 2] = (byte)'e'; Out[Tail + 3] = (byte)'n';
            Out[Tail + 4] = Seq;
            uint Acc = AcornAdfsNewMapFormat.DirCheckWords(Out, 0, HeapEnd / 4, 0);
            if (HeapEnd > (HeapEnd & ~3))
                Acc = AcornAdfsNewMapFormat.DirCheckBytes(Out, HeapEnd & ~3,
                    HeapEnd & 3, Acc);
            Acc = AcornAdfsNewMapFormat.DirCheckWords(Out, Tail, 1, Acc);
            byte[] TailSeq = { Seq, 0, 0 };
            Acc = AcornAdfsNewMapFormat.DirCheckBytes(TailSeq, 0, 3, Acc);
            Out[Tail + 7] = AcornAdfsNewMapFormat.FoldCheck(Acc);
            return Out;
        }
    }
}
