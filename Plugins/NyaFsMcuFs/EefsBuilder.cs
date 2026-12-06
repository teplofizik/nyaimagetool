using System;
using System.Collections.Generic;
using System.Text;
using NyaFs.Filesystem.Universal;

namespace NyaFsMcuFs
{
    /// <summary>
    /// NASA EEFS builder. Produces a fresh flat image with up to 32 files,
    /// optionally big-endian, and writes proper image/file CRC-16/ARC values.
    /// </summary>
    public sealed class EefsBuilder : IFilesystemBuilder
    {
        private sealed class Node
        {
            public string Name;
            public byte[] Content;
            public uint Attributes;
        }

        private readonly long TargetSize;
        private readonly int SpareBytes;
        private readonly bool BigEndian;
        private readonly List<Node> Files = new List<Node>();
        private string Error;

        public EefsBuilder(long Size = 0, int SpareBytes = 512, bool BigEndian = false)
        {
            TargetSize = Size;
            this.SpareBytes = SpareBytes;
            this.BigEndian = BigEndian;
        }

        public void Directory(string Path, uint User, uint Group, uint Mode) { }

        public void File(string Path, byte[] Content, uint User, uint Group, uint Mode)
        {
            var Name = Normalize(Path);
            if (Name.Length == 0)
                return;

            // EEFS is flat and stores a single 40-byte name.
            Name = Name.Replace('/', '_').Replace('\\', '_');
            if (Name.Length > EefsImage.MaxNameLength - 1)
            {
                Fail($"name '{Name}' is too long for EEFS (max {EefsImage.MaxNameLength - 1} bytes)");
                return;
            }

            foreach (var Ch in Name)
                if ((Ch < 0x20) || (Ch > 0x7E))
                {
                    Fail($"name '{Name}' contains a non-printable character");
                    return;
                }

            Files.Add(new Node
            {
                Name = Name,
                Content = Content ?? Array.Empty<byte>(),
                Attributes = (Mode & 0x92) == 0 ? 1u : 0u
            });
        }

        public void SymLink(string Path, string Target, uint User, uint Group, uint Mode) =>
            Fail("eefs does not support symlinks");
        public void Block(string Path, uint Major, uint Minor, uint User, uint Group, uint Mode) =>
            Fail("eefs does not support block devices");
        public void Char(string Path, uint Major, uint Minor, uint User, uint Group, uint Mode) =>
            Fail("eefs does not support character devices");
        public void Fifo(string Path, uint User, uint Group, uint Mode) =>
            Fail("eefs does not support fifos");
        public void Socket(string Path, uint User, uint Group, uint Mode) =>
            Fail("eefs does not support sockets");

        private void Fail(string Message) => Error = Error ?? Message;

        private static string Normalize(string Path)
        {
            if (string.IsNullOrEmpty(Path)) return "";
            Path = Path.Replace('\\', '/');
            while (Path.StartsWith("./")) Path = Path.Substring(2);
            while (Path.Contains("//")) Path = Path.Replace("//", "/");
            if (Path.StartsWith("/")) Path = Path.Substring(1);
            return Path.Trim('/');
        }

        public byte[] GetFilesystemImage()
        {
            if (Error != null)
                throw new InvalidOperationException(Error);
            if (Files.Count > EefsImage.MaxFiles)
                throw new InvalidOperationException($"EEFS supports at most {EefsImage.MaxFiles} files");
            if ((SpareBytes < 0) || (SpareBytes > 0x100000))
                throw new InvalidOperationException("EEFS spare size is out of range");

            Files.Sort((A, B) => StringComparer.Ordinal.Compare(A.Name, B.Name));

            var Offsets = new int[Files.Count];
            var MaxSizes = new int[Files.Count];
            var Used = EefsImage.FatSize;

            for (var I = 0; I < Files.Count; I++)
            {
                var MaxSize = RoundUp(Files[I].Content.Length + SpareBytes, 4);
                Offsets[I] = Used;
                MaxSizes[I] = MaxSize;
                Used += EefsImage.FileHeaderSize + MaxSize;
            }

            var Size = (TargetSize > 0) ? (int)TargetSize : Math.Max(4096, RoundUp(Used, 4096));
            if ((Size < Used) || (Size < EefsImage.FatSize) || (Size > EefsImage.MaxSize))
                throw new InvalidOperationException("EEFS image is too small for the filesystem contents");

            var Image = new byte[Size];
            EefsImage.WriteU32(Image, 4, EefsImage.Magic, BigEndian);
            EefsImage.WriteU32(Image, 8, 1, BigEndian);
            EefsImage.WriteU32(Image, 12, (uint)Used, BigEndian);
            EefsImage.WriteU32(Image, 16, (uint)(Size - Used), BigEndian);
            EefsImage.WriteU32(Image, 20, (uint)Files.Count, BigEndian);

            for (var I = 0; I < Files.Count; I++)
            {
                var File = Files[I];
                var Entry = 24 + (I * 8);
                EefsImage.WriteU32(Image, Entry, (uint)Offsets[I], BigEndian);
                EefsImage.WriteU32(Image, Entry + 4, (uint)MaxSizes[I], BigEndian);

                var Header = Offsets[I];
                EefsImage.WriteU32(Image, Header + 4, 1, BigEndian);
                EefsImage.WriteU32(Image, Header + 8, File.Attributes, BigEndian);
                EefsImage.WriteU32(Image, Header + 12, (uint)File.Content.Length, BigEndian);
                EefsImage.WriteU32(Image, Header + 16, 0, BigEndian);
                EefsImage.WriteU32(Image, Header + 20, 0, BigEndian);

                var Name = Encoding.ASCII.GetBytes(File.Name);
                Buffer.BlockCopy(Name, 0, Image, Header + 24, Name.Length);
                Buffer.BlockCopy(File.Content, 0, Image, Header + EefsImage.FileHeaderSize, File.Content.Length);

                var Crc = EefsImage.Crc16Arc(Image, Header, EefsImage.FileHeaderSize);
                Crc = EefsImage.Crc16Arc(File.Content, 0, File.Content.Length, Crc);
                EefsImage.WriteU32(Image, Header, Crc, BigEndian);
            }

            var ImageCrc = EefsImage.Crc16Arc(Image, 4, Image.Length - 4);
            EefsImage.WriteU32(Image, 0, ImageCrc, BigEndian);
            return Image;
        }

        private static int RoundUp(int Value, int Align) =>
            (Value + Align - 1) & ~(Align - 1);
    }
}
