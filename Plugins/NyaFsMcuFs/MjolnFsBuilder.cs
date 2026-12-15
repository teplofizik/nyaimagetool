using System;
using System.Collections.Generic;
using System.Text;
using NyaFs.Filesystem.Universal;

namespace NyaFsMcuFs
{
    /// <summary>
    /// MjolnFS builder. Writes a fresh image for one of the supported AT24C
    /// sizes (512, 1024, 2048, 4096, 8192, 16384, 32768, 65536 bytes).
    /// </summary>
    public sealed class MjolnFsBuilder : IFilesystemBuilder
    {
        private sealed class Node
        {
            public string Name;
            public byte[] Content;
        }

        private readonly long TargetSize;
        private readonly List<Node> Files = new List<Node>();
        private string Error;

        public MjolnFsBuilder(long Size = 0)
        {
            TargetSize = Size;
        }

        public void Directory(string Path, uint User, uint Group, uint Mode) { }

        public void File(string Path, byte[] Content, uint User, uint Group, uint Mode)
        {
            var Name = Normalize(Path);
            if (Name.Length == 0)
                return;

            Name = Name.Replace('/', '_').Replace('\\', '_');
            if (Name.Length > MjolnFsImage.NameLength)
            {
                Fail($"name '{Name}' is too long for MjolnFS (max {MjolnFsImage.NameLength})");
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
            Fail("mjolnfs does not support symlinks");
        public void Block(string Path, uint Major, uint Minor, uint User, uint Group, uint Mode) =>
            Fail("mjolnfs does not support block devices");
        public void Char(string Path, uint Major, uint Minor, uint User, uint Group, uint Mode) =>
            Fail("mjolnfs does not support character devices");
        public void Fifo(string Path, uint User, uint Group, uint Mode) =>
            Fail("mjolnfs does not support fifos");
        public void Socket(string Path, uint User, uint Group, uint Mode) =>
            Fail("mjolnfs does not support sockets");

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

            Files.Sort((A, B) => StringComparer.Ordinal.Compare(A.Name, B.Name));

            if (Files.Count > MjolnFsImage.MaxFiles)
                throw new InvalidOperationException(
                    $"MjolnFS supports at most {MjolnFsImage.MaxFiles} files (got {Files.Count})");

            var Size = (TargetSize > 0) ? (int)TargetSize : 4096;
            var Reserved = MjolnFsImage.ReservedForSize(Size);
            if (!Reserved.HasValue)
                throw new InvalidOperationException(
                    "MjolnFS size must be one of 512, 1024, 2048, 4096, 8192, 16384, 32768, 65536 bytes");

            var DataStart = Reserved.Value;
            var Total = 0;
            foreach (var File in Files)
            {
                if ((long)Total + File.Content.Length > Size - DataStart)
                    throw new InvalidOperationException(
                        $"files use more than the {Size - DataStart} data bytes available in a {Size}-byte MjolnFS image");
                Total += File.Content.Length;
            }

            var Image = new byte[Size];
            for (var I = 0; I < Image.Length; I++)
                Image[I] = 0xFF;

            var Signature = Encoding.ASCII.GetBytes("MjolnFS");
            Buffer.BlockCopy(Signature, 0, Image, 0, Signature.Length);
            Image[7] = 0; // NUL terminator, part of the 8-byte signature field
            Image[8] = 2; // version
            MjolnFsImage.WriteU24(Image, 9, DataStart + Total);
            Image[12] = 64; // page size reported by the reference format()
            Image[13] = (byte)(Files.Count & 0xFF);
            Image[14] = (byte)((Files.Count >> 8) & 0xFF);
            Image[15] = 0; // deleted
            Image[16] = (byte)(Total & 0xFF);
            Image[17] = (byte)((Total >> 8) & 0xFF);
            Image[18] = (byte)((Total >> 16) & 0xFF);
            Image[19] = (byte)((Total >> 24) & 0xFF);

            var Position = DataStart;
            for (var I = 0; I < Files.Count; I++)
            {
                var File = Files[I];
                var Offset = MjolnFsImage.BootSize + ((I + 1) * MjolnFsImage.FatEntrySize);
                MjolnFsImage.WriteU24(Image, Offset, Position);
                MjolnFsImage.WriteU24(Image, Offset + 3, File.Content.Length);

                var Name = Encoding.ASCII.GetBytes(File.Name);
                for (var J = 0; J < MjolnFsImage.NameLength; J++)
                    Image[Offset + 6 + J] = 0;
                Buffer.BlockCopy(Name, 0, Image, Offset + 6, Name.Length);
                Image[Offset + 14] = 1; // status: used
                Image[Offset + 15] = 0; // padding

                Buffer.BlockCopy(File.Content, 0, Image, Position, File.Content.Length);
                Position += File.Content.Length;
            }

            return Image;
        }
    }
}
