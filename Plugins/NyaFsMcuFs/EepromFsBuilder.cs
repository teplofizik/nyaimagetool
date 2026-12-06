using System;
using System.Collections.Generic;
using System.Text;
using NyaFs.Filesystem.Universal;

namespace NyaFsMcuFs
{
    /// <summary>
    /// EepromFS builder. Writes a fresh slot image; all slots have the same size.
    /// </summary>
    public sealed class EepromFsBuilder : IFilesystemBuilder
    {
        private sealed class Node
        {
            public string Name;
            public byte[] Content;
        }

        private readonly long TargetSize;
        private readonly int Slots;
        private readonly List<Node> Files = new List<Node>();
        private string Error;

        public EepromFsBuilder(long Size = 0, int Slots = 8)
        {
            TargetSize = Size;
            this.Slots = Slots;
        }

        public void Directory(string Path, uint User, uint Group, uint Mode) { }

        public void File(string Path, byte[] Content, uint User, uint Group, uint Mode)
        {
            var Name = Normalize(Path);
            if (Name.Length == 0)
                return;

            Name = Name.Replace('/', '_').Replace('\\', '_');
            if (Name.Length > EepromFsImage.MaxNameLength)
            {
                Fail($"name '{Name}' is too long for EepromFS (max {EepromFsImage.MaxNameLength})");
                return;
            }

            foreach (var Ch in Name)
                if ((Ch < 0x20) || (Ch > 0x7E))
                {
                    Fail($"name '{Name}' contains a non-printable character");
                    return;
                }

            Files.Add(new Node { Name = Name, Content = Content ?? Array.Empty<byte>() });
        }

        public void SymLink(string Path, string Target, uint User, uint Group, uint Mode) =>
            Fail("eepromfs does not support symlinks");
        public void Block(string Path, uint Major, uint Minor, uint User, uint Group, uint Mode) =>
            Fail("eepromfs does not support block devices");
        public void Char(string Path, uint Major, uint Minor, uint User, uint Group, uint Mode) =>
            Fail("eepromfs does not support character devices");
        public void Fifo(string Path, uint User, uint Group, uint Mode) =>
            Fail("eepromfs does not support fifos");
        public void Socket(string Path, uint User, uint Group, uint Mode) =>
            Fail("eepromfs does not support sockets");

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
            if ((Slots < 1) || (Slots > EepromFsImage.MaxSlots))
                throw new InvalidOperationException("EEpromFS slot count must be 1..255");
            if (Files.Count > Slots)
                throw new InvalidOperationException($"EepromFS has {Slots} slots but {Files.Count} files");

            Files.Sort((A, B) => StringComparer.Ordinal.Compare(A.Name, B.Name));

            var MaxContent = 0;
            foreach (var File in Files)
                MaxContent = Math.Max(MaxContent, File.Content.Length);

            if (TargetSize > EepromFsImage.MaxSize)
                throw new InvalidOperationException("EEpromFS image size is out of range");

            var Size = (TargetSize > 0) ? (int)TargetSize : Math.Max(4096,
                EepromFsImage.HeaderSize + Slots * (MaxContent + EepromFsImage.FileHeaderSize));
            if ((Size > EepromFsImage.MaxSize) || (Size <= EepromFsImage.HeaderSize))
                throw new InvalidOperationException("EEpromFS image size is out of range");

            var SlotSize = (EepromFsImage.StorageSizeFor(Size) - EepromFsImage.HeaderSize) / Slots;
            var MaxFileSize = SlotSize - EepromFsImage.FileHeaderSize;
            if (MaxFileSize <= 0)
                throw new InvalidOperationException("EEpromFS slots are too small");
            if (MaxContent > MaxFileSize)
                throw new InvalidOperationException($"file is {MaxContent} bytes; slot allows at most {MaxFileSize}");

            var Image = new byte[Size];
            Image[0] = EepromFsImage.Magic;
            Image[1] = (byte)Slots;

            for (var I = 0; I < Files.Count; I++)
            {
                var Offset = EepromFsImage.HeaderSize + (I * SlotSize);
                var File = Files[I];
                var Name = Encoding.ASCII.GetBytes(File.Name);
                Buffer.BlockCopy(Name, 0, Image, Offset, Name.Length);
                Image[Offset + 13] = (byte)(File.Content.Length & 0xFF);
                Image[Offset + 14] = (byte)(File.Content.Length >> 8);
                Buffer.BlockCopy(File.Content, 0, Image, Offset + EepromFsImage.FileHeaderSize,
                    File.Content.Length);
            }

            return Image;
        }
    }
}
