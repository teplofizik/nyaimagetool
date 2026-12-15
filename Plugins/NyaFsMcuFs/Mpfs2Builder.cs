using System;
using System.Collections.Generic;
using System.Text;
using NyaFs.Filesystem.Universal;

namespace NyaFsMcuFs
{
    /// <summary>
    /// MPFS2 builder. Writes an uncompressed MPFS2 image from a filesystem tree;
    /// directories are represented implicitly by path components. Output size is
    /// exact (header + hashes + records + strings + data).
    /// </summary>
    public sealed class Mpfs2Builder : IFilesystemBuilder
    {
        private sealed class Node
        {
            public string Name;
            public byte[] Content;
        }

        private readonly List<Node> Files = new List<Node>();
        private string Error;

        public void Directory(string Path, uint User, uint Group, uint Mode) { }

        public void File(string Path, byte[] Content, uint User, uint Group, uint Mode)
        {
            var Name = Normalize(Path);
            if (Name.Length == 0)
                return;

            if (Name.Length > 63)
            {
                Fail($"path '{Name}' is too long for MPFS2 (max 63 bytes)");
                return;
            }

            foreach (var Ch in Name)
                if ((Ch < 0x20) || (Ch > 0x7E))
                {
                    Fail($"path '{Name}' contains a non-printable character");
                    return;
                }

            Files.Add(new Node { Name = Name, Content = Content ?? Array.Empty<byte>() });
        }

        public void SymLink(string Path, string Target, uint User, uint Group, uint Mode) =>
            Fail("mpfs2 does not support symlinks");
        public void Block(string Path, uint Major, uint Minor, uint User, uint Group, uint Mode) =>
            Fail("mpfs2 does not support block devices");
        public void Char(string Path, uint Major, uint Minor, uint User, uint Group, uint Mode) =>
            Fail("mpfs2 does not support character devices");
        public void Fifo(string Path, uint User, uint Group, uint Mode) =>
            Fail("mpfs2 does not support fifos");
        public void Socket(string Path, uint User, uint Group, uint Mode) =>
            Fail("mpfs2 does not support sockets");

        private void Fail(string Message) => Error = Error ?? Message;

        public static string Normalize(string Path)
        {
            if (string.IsNullOrEmpty(Path)) return "";
            Path = Path.Replace('\\', '/');
            while (Path.StartsWith("./")) Path = Path.Substring(2);
            while (Path.Contains("//")) Path = Path.Replace("//", "/");
            if (Path.StartsWith("/")) Path = Path.Substring(1);
            return Path.TrimEnd('/');
        }

        public byte[] GetFilesystemImage()
        {
            if (Error != null)
                throw new InvalidOperationException(Error);

            Files.Sort((A, B) => StringComparer.Ordinal.Compare(A.Name, B.Name));
            if (Files.Count > 4096)
                throw new InvalidOperationException("mpfs2 supports at most 4096 files");

            var Count = Files.Count;
            var HeaderSize = 8 + (Count * 2) + (Count * Mpfs2Image.RecordSize);

            var StringBytes = 0;
            foreach (var File in Files)
                StringBytes += Encoding.ASCII.GetByteCount(File.Name) + 1;

            var DataBytes = 0;
            foreach (var File in Files)
                DataBytes += File.Content.Length;

            var Image = new byte[HeaderSize + StringBytes + DataBytes];
            Encoding.ASCII.GetBytes("MPFS").CopyTo(Image, 0);
            Image[4] = 2;
            Image[5] = 1;
            WriteU16(Image, 6, (ushort)Count);

            var HashOffset = 8;
            var RecordOffset = 8 + (Count * 2);
            var StringOffset = HeaderSize;
            var DataOffset = HeaderSize + StringBytes;

            for (var I = 0; I < Count; I++)
            {
                var File = Files[I];
                WriteU16(Image, HashOffset + (I * 2), Mpfs2Image.NameHash(File.Name));

                var Record = RecordOffset + (I * Mpfs2Image.RecordSize);
                WriteU32(Image, Record + 0, (uint)StringOffset);
                WriteU32(Image, Record + 4, (uint)DataOffset);
                WriteU32(Image, Record + 8, (uint)File.Content.Length);
                WriteU32(Image, Record + 12, 0);
                WriteU32(Image, Record + 16, 0);
                WriteU16(Image, Record + 20, 0);

                var Name = Encoding.ASCII.GetBytes(File.Name);
                Name.CopyTo(Image, StringOffset);
                StringOffset += Name.Length + 1;

                File.Content.CopyTo(Image, DataOffset);
                DataOffset += File.Content.Length;
            }

            return Image;
        }

        private static void WriteU16(byte[] Data, int Offset, ushort Value)
        {
            Data[Offset] = (byte)Value;
            Data[Offset + 1] = (byte)(Value >> 8);
        }

        private static void WriteU32(byte[] Data, int Offset, uint Value)
        {
            Data[Offset] = (byte)Value;
            Data[Offset + 1] = (byte)(Value >> 8);
            Data[Offset + 2] = (byte)(Value >> 16);
            Data[Offset + 3] = (byte)(Value >> 24);
        }
    }
}
