using System;
using System.Collections.Generic;
using System.Text;
using NyaFs.Filesystem.Universal;

namespace NyaFsMcuFs
{
    /// <summary>
    /// OSFS builder. Writes a fresh linked list of file headers followed by data.
    /// Addresses are 16-bit, so the image must be at most 65535 bytes.
    /// </summary>
    public sealed class OsfsBuilder : IFilesystemBuilder
    {
        private sealed class Node
        {
            public string Name;
            public byte[] Content;
        }

        private readonly long TargetSize;
        private readonly List<Node> Files = new List<Node>();
        private string Error;

        public OsfsBuilder(long Size = 0)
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
            if (Name.Length > OsfsImage.NameLength)
            {
                Fail($"name '{Name}' is too long for OSFS (max {OsfsImage.NameLength})");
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
            Fail("osfs does not support symlinks");
        public void Block(string Path, uint Major, uint Minor, uint User, uint Group, uint Mode) =>
            Fail("osfs does not support block devices");
        public void Char(string Path, uint Major, uint Minor, uint User, uint Group, uint Mode) =>
            Fail("osfs does not support character devices");
        public void Fifo(string Path, uint User, uint Group, uint Mode) =>
            Fail("osfs does not support fifos");
        public void Socket(string Path, uint User, uint Group, uint Mode) =>
            Fail("osfs does not support sockets");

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

            var Size = (TargetSize > 0) ? (int)TargetSize : 1024;
            if ((Size < OsfsImage.FsInfoSize + OsfsImage.HeaderSize) || (Size > OsfsImage.MaxSize))
                throw new InvalidOperationException(
                    $"OSFS image size must be {OsfsImage.FsInfoSize + OsfsImage.HeaderSize}..{OsfsImage.MaxSize} bytes");

            var Total = OsfsImage.FsInfoSize;
            foreach (var File in Files)
                Total += OsfsImage.HeaderSize + File.Content.Length;
            if (Total > Size)
                throw new InvalidOperationException(
                    $"files need {Total} bytes; the {Size}-byte OSFS image has no room for them");

            var Image = new byte[Size];
            var Magic = Encoding.ASCII.GetBytes("OSFS");
            Buffer.BlockCopy(Magic, 0, Image, 0, Magic.Length);
            Image[4] = 2; // version, little-endian
            Image[5] = 0;

            if (Files.Count == 0)
            {
                OsfsImage.EncodeName("", Image, OsfsImage.FirstHeader);
                return Image;
            }

            var Address = OsfsImage.FirstHeader;
            for (var I = 0; I < Files.Count; I++)
            {
                var File = Files[I];
                var NextAddress = Address + OsfsImage.HeaderSize + File.Content.Length;

                OsfsImage.EncodeName(File.Name, Image, Address);
                Image[Address + 11] = (byte)(File.Content.Length & 0xFF);
                Image[Address + 12] = (byte)((File.Content.Length >> 8) & 0xFF);
                var Next = (I + 1 < Files.Count) ? NextAddress : 0;
                Image[Address + 13] = (byte)(Next & 0xFF);
                Image[Address + 14] = (byte)((Next >> 8) & 0xFF);
                Image[Address + 15] = 0;

                if (File.Content.Length > 0)
                    Buffer.BlockCopy(File.Content, 0, Image, Address + OsfsImage.HeaderSize, File.Content.Length);

                Address = NextAddress;
            }

            return Image;
        }
    }
}
