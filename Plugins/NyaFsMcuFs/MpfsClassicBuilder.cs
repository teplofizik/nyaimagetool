using System;
using System.Collections.Generic;
using System.Text;
using NyaFs.Filesystem.Universal;

namespace NyaFsMcuFs
{
    /// <summary>
    /// Microchip MPFS Classic (BIN) builder. Flat root files with 12-byte
    /// uppercase space-padded names, a 17-byte-entry FAT ending in the
    /// "END OF FAT  " ETX record and DLE-escaped file streams terminated by
    /// ETX plus four 0xFF bytes.
    /// </summary>
    public sealed class MpfsClassicBuilder : IFilesystemBuilder
    {
        public const string EndOfFatName = MpfsClassicImage.EndOfFatName;

        private sealed class Node
        {
            public string Name;
            public byte[] NameBytes;
            public byte[] Content;
            public byte[] Encoded;
        }

        private readonly long TargetSize;
        private readonly int Reserve;
        private readonly List<Node> Files = new List<Node>();
        private string Error;

        public MpfsClassicBuilder(long Size = 0, int Reserve = 0)
        {
            TargetSize = Size;
            this.Reserve = Reserve;
        }

        private void Fail(string Message)
        {
            if (Error == null)
                Error = Message;
        }

        public static bool ValidateName(string Name, out string StoredName, out byte[] Bytes, out string Error)
        {
            StoredName = null;
            Bytes = null;
            Error = null;
            if (string.IsNullOrEmpty(Name))
            {
                Error = "empty MPFS classic file name";
                return false;
            }
            if ((Name == ".") || (Name == ".."))
            {
                Error = $"invalid MPFS classic file name '{Name}'";
                return false;
            }
            foreach (char C in Name)
            {
                if ((C < 0x20) || (C > 0x7E) || (C == '/') || (C == '\\'))
                {
                    Error = $"invalid MPFS classic file name '{Name}' (ASCII without slash/backslash, max 12 chars)";
                    return false;
                }
            }
            if ((Name[0] == ' ') || (Name[Name.Length - 1] == ' '))
            {
                Error = $"invalid MPFS classic file name '{Name}' (leading/trailing spaces)";
                return false;
            }
            string Upper = Name.ToUpperInvariant();
            byte[] Raw = Encoding.ASCII.GetBytes(Upper);
            if ((Raw.Length == 0) || (Raw.Length > MpfsClassicImage.MaxNameLength))
            {
                Error = $"MPFS classic file name '{Name}' is too long (max {MpfsClassicImage.MaxNameLength} characters)";
                return false;
            }
            var Padded = new byte[MpfsClassicImage.MaxNameLength];
            for (int I = 0; I < Padded.Length; I++)
                Padded[I] = (I < Raw.Length) ? Raw[I] : (byte)' ';
            StoredName = Upper;
            Bytes = Padded;
            return true;
        }

        public void Directory(string Path, uint User, uint Group, uint Mode)
        {
            string P = MpfsClassicImage.NormalizePath(Path);
            if (P.Length != 0)
                Fail("MPFS classic is a flat filesystem and does not support directories");
        }

        public void File(string Path, byte[] Content, uint User, uint Group, uint Mode)
        {
            string P = MpfsClassicImage.NormalizePath(Path);
            if (P.IndexOf('/') >= 0)
            {
                Fail("MPFS classic is a flat filesystem and does not support nested paths");
                return;
            }
            if (!ValidateName(P, out string Stored, out byte[] NameBytes, out string NameError))
            {
                Fail(NameError);
                return;
            }
            foreach (var Existing in Files)
                if (string.Equals(Existing.Name, Stored, StringComparison.OrdinalIgnoreCase))
                {
                    Fail($"duplicate MPFS classic file name '{Stored}'");
                    return;
                }
            Files.Add(new Node
            {
                Name = Stored,
                NameBytes = NameBytes,
                Content = Content ?? Array.Empty<byte>()
            });
        }

        public void SymLink(string Path, string Target, uint User, uint Group, uint Mode) =>
            Fail("MPFS classic does not support symlinks");
        public void Block(string Path, uint Major, uint Minor, uint User, uint Group, uint Mode) =>
            Fail("MPFS classic does not support block devices");
        public void Char(string Path, uint Major, uint Minor, uint User, uint Group, uint Mode) =>
            Fail("MPFS classic does not support character devices");
        public void Fifo(string Path, uint User, uint Group, uint Mode) =>
            Fail("MPFS classic does not support fifos");
        public void Socket(string Path, uint User, uint Group, uint Mode) =>
            Fail("MPFS classic does not support sockets");

        private static byte[] EncodeContent(byte[] Content)
        {
            int Extra = 0;
            foreach (byte B in Content)
                if ((B == MpfsClassicImage.FlagDle) || (B == MpfsClassicImage.FlagEtx))
                    Extra++;
            var Out = new byte[Content.Length + Extra + 5];
            int Pos = 0;
            foreach (byte B in Content)
            {
                if ((B == MpfsClassicImage.FlagDle) || (B == MpfsClassicImage.FlagEtx))
                    Out[Pos++] = MpfsClassicImage.FlagDle;
                Out[Pos++] = B;
            }
            Out[Pos++] = MpfsClassicImage.FlagEtx;
            Out[Pos++] = 0xFF;
            Out[Pos++] = 0xFF;
            Out[Pos++] = 0xFF;
            Out[Pos++] = 0xFF;
            return Out;
        }

        private static int CompareName(Node A, Node B) =>
            string.CompareOrdinal(A.Name, B.Name);

        public byte[] GetFilesystemImage()
        {
            if (Error != null)
                throw new InvalidOperationException(Error);
            if ((Reserve < 0) || (Reserve > MpfsClassicImage.MaxSize - MpfsClassicImage.EntrySize))
                throw new InvalidOperationException("MPFS classic reserve offset is out of range");
            if ((TargetSize < 0) || (TargetSize > MpfsClassicImage.MaxSize))
                throw new InvalidOperationException(
                    $"MPFS classic image size must be at most {MpfsClassicImage.MaxSize} bytes");

            Files.Sort(CompareName);
            long FatBytes = (long)(Files.Count + 1) * MpfsClassicImage.EntrySize;
            long FirstAddress = (long)Reserve + FatBytes;
            if (FirstAddress > uint.MaxValue)
                throw new InvalidOperationException("MPFS classic image address space is too large");

            long DataPos = FirstAddress;
            foreach (var F in Files)
            {
                F.Encoded = EncodeContent(F.Content);
                DataPos += F.Encoded.Length;
                if (DataPos > MpfsClassicImage.MaxSize || DataPos > uint.MaxValue)
                    throw new InvalidOperationException("MPFS classic image is too large");
            }
            long Needed = DataPos;
            long FinalSize;
            if (TargetSize > 0)
            {
                if (TargetSize < Needed)
                    throw new InvalidOperationException(
                        $"MPFS classic filesystem contents do not fit in the image size ({TargetSize} bytes)");
                FinalSize = TargetSize;
            }
            else
            {
                FinalSize = Needed;
            }
            if ((FinalSize > MpfsClassicImage.MaxSize) || (FinalSize > int.MaxValue))
                throw new InvalidOperationException("MPFS classic image is too large");

            byte[] Raw = new byte[(int)FinalSize];
            for (int I = 0; I < Raw.Length; I++)
                Raw[I] = 0xFF;

            // FAT entries.
            long Addr = FirstAddress;
            int FatPos = Reserve;
            foreach (var F in Files)
            {
                Raw[FatPos] = MpfsClassicImage.FlagData;
                MpfsClassicImage.WriteU32(Raw, FatPos + 1, (uint)Addr);
                Buffer.BlockCopy(F.NameBytes, 0, Raw, FatPos + 5, MpfsClassicImage.MaxNameLength);
                FatPos += MpfsClassicImage.EntrySize;
                Addr += F.Encoded.Length;
            }
            // Terminating ETX entry "END OF FAT  ".
            Raw[FatPos] = MpfsClassicImage.FlagEtx;
            MpfsClassicImage.WriteU32(Raw, FatPos + 1, MpfsClassicImage.InvalidAddress);
            byte[] EndBytes = Encoding.ASCII.GetBytes(EndOfFatName);
            Buffer.BlockCopy(EndBytes, 0, Raw, FatPos + 5, MpfsClassicImage.MaxNameLength);

            // File data streams.
            Addr = FirstAddress;
            foreach (var F in Files)
            {
                Buffer.BlockCopy(F.Encoded, 0, Raw, (int)Addr, F.Encoded.Length);
                Addr += F.Encoded.Length;
            }
            return Raw;
        }
    }
}
