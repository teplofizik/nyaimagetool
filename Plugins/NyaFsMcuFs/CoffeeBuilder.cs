using System;
using System.Collections.Generic;
using System.Text;
using NyaFs.Filesystem.Universal;

namespace NyaFsMcuFs
{
    /// <summary>
    /// Contiki Coffee builder. Produces a fresh clean Coffee volume with flat
    /// root files stored contiguously from page 0, minimal reserved extents
    /// (ceil((length + 26) / 256) pages), and no micro logs.
    /// </summary>
    public sealed class CoffeeBuilder : IFilesystemBuilder
    {
        private sealed class Node
        {
            public string Name;
            public byte[] NameBytes;
            public byte[] Content;
        }

        private readonly long TargetSize;
        private readonly bool Physical;
        private readonly List<Node> Files = new List<Node>();
        private string Error;

        public CoffeeBuilder(long Size = 0, bool Physical = true)
        {
            TargetSize = Size;
            this.Physical = Physical;
        }

        private void Fail(string Message)
        {
            if (Error == null)
                Error = Message;
        }

        public static bool ValidateName(string Name, out byte[] Bytes, out string Error)
        {
            Bytes = null;
            Error = null;
            if (string.IsNullOrEmpty(Name))
            {
                Error = "empty Coffee file name";
                return false;
            }
            if (Name.IndexOf('/') >= 0 || Name.IndexOf('\\') >= 0 || Name.IndexOf('\0') >= 0)
            {
                Error = $"invalid Coffee file name '{Name}' (must be flat and contain no slash/NUL)";
                return false;
            }
            if ((Name == ".") || (Name == ".."))
            {
                Error = $"invalid Coffee file name '{Name}'";
                return false;
            }
            Bytes = Encoding.UTF8.GetBytes(Name);
            if ((Bytes.Length == 0) || (Bytes.Length > CoffeeImage.MaxNameBytes))
            {
                Error = $"Coffee file name '{Name}' is too long (max {CoffeeImage.MaxNameBytes} bytes)";
                return false;
            }
            return true;
        }

        public void Directory(string Path, uint User, uint Group, uint Mode)
        {
            string P = CoffeeImage.Normalize(Path);
            if (P.Length != 0)
                Fail("coffee is a flat filesystem and does not support directories");
        }

        public void File(string Path, byte[] Content, uint User, uint Group, uint Mode)
        {
            string Name = CoffeeImage.Normalize(Path);
            if (Name.IndexOf('/') >= 0)
            {
                Fail("coffee is a flat filesystem and does not support directories");
                return;
            }
            if (!ValidateName(Name, out byte[] Bytes, out string NameError))
            {
                Fail(NameError);
                return;
            }
            foreach (var Existing in Files)
                if (Existing.Name == Name)
                {
                    Fail($"duplicate Coffee file name '{Name}'");
                    return;
                }
            byte[] Data = Content ?? Array.Empty<byte>();
            if ((Data.Length > 0) && (Data[Data.Length - 1] == 0))
            {
                Fail($"Coffee cannot store file '{Name}' with trailing zero bytes (file size is computed from the last non-zero byte)");
                return;
            }
            Files.Add(new Node { Name = Name, NameBytes = Bytes, Content = Data });
        }

        public void SymLink(string Path, string Target, uint User, uint Group, uint Mode) =>
            Fail("coffee does not support symlinks");
        public void Block(string Path, uint Major, uint Minor, uint User, uint Group, uint Mode) =>
            Fail("coffee does not support block devices");
        public void Char(string Path, uint Major, uint Minor, uint User, uint Group, uint Mode) =>
            Fail("coffee does not support character devices");
        public void Fifo(string Path, uint User, uint Group, uint Mode) =>
            Fail("coffee does not support fifos");
        public void Socket(string Path, uint User, uint Group, uint Mode) =>
            Fail("coffee does not support sockets");

        private static int CompareBytes(byte[] A, byte[] B)
        {
            int Len = Math.Min(A.Length, B.Length);
            for (int I = 0; I < Len; I++)
                if (A[I] != B[I])
                    return A[I] < B[I] ? -1 : 1;
            return A.Length.CompareTo(B.Length);
        }

        private static int PageCountFor(long Size) =>
            (int)((Size + CoffeeImage.HeaderSize + CoffeeImage.PageSize - 1) / CoffeeImage.PageSize);

        public byte[] GetFilesystemImage()
        {
            if (Error != null)
                throw new InvalidOperationException(Error);
            if ((TargetSize < 0) || (TargetSize > CoffeeImage.MaxSize))
                throw new InvalidOperationException(
                    $"Coffee image size must be at most {CoffeeImage.MaxSize} bytes");

            Files.Sort((A, B) => CompareBytes(A.NameBytes, B.NameBytes));
            var FilePages = new List<int>();
            long TotalNeededPages = 0;
            foreach (var F in Files)
            {
                if (F.Content.Length > Int32.MaxValue - CoffeeImage.HeaderSize)
                    throw new InvalidOperationException("Coffee file is too large");
                int Pages = Math.Max(1, PageCountFor(F.Content.Length));
                FilePages.Add(Pages);
                TotalNeededPages += Pages;
                if (TotalNeededPages > 32767)
                    throw new InvalidOperationException("Coffee files require more than 32767 pages");
            }

            int PageCount;
            if (TargetSize > 0)
            {
                if (TargetSize % CoffeeImage.PageSize != 0)
                    throw new InvalidOperationException(
                        $"Coffee image size must be a multiple of {CoffeeImage.PageSize} bytes");
                long RequestedPages = TargetSize / CoffeeImage.PageSize;
                if (RequestedPages > 32767)
                    throw new InvalidOperationException("Coffee image has too many pages (max 32767)");
                if (RequestedPages < TotalNeededPages)
                    throw new InvalidOperationException(
                        $"filesystem contents do not fit in the Coffee image ({TargetSize} bytes)");
                PageCount = (int)RequestedPages;
            }
            else
            {
                PageCount = (int)Math.Min(32767, Math.Max(8, TotalNeededPages + 4));
            }

            byte[] Logical = new byte[PageCount * CoffeeImage.PageSize];
            int CurrentPage = 0;
            for (int I = 0; I < Files.Count; I++)
            {
                var F = Files[I];
                int Pages = FilePages[I];
                if (CurrentPage + Pages > PageCount)
                    throw new InvalidOperationException(
                        $"filesystem contents do not fit in the Coffee image ({PageCount} pages)");
                int Off = CurrentPage * CoffeeImage.PageSize;
                CoffeeImage.WriteU16(Logical, Off + 0, 0);
                CoffeeImage.WriteU16(Logical, Off + 2, 0);
                CoffeeImage.WriteU16(Logical, Off + 4, 0);
                CoffeeImage.WriteU16(Logical, Off + 6, (ushort)Pages);
                Logical[Off + 8] = 0;
                Logical[Off + 9] = CoffeeImage.FlagValid | CoffeeImage.FlagAllocated;
                Buffer.BlockCopy(F.NameBytes, 0, Logical, Off + 10, F.NameBytes.Length);
                if (F.Content.Length > 0)
                    Buffer.BlockCopy(F.Content, 0, Logical, Off + CoffeeImage.HeaderSize, F.Content.Length);
                CurrentPage += Pages;
            }

            if (!Physical)
                return Logical;
            byte[] Raw = new byte[Logical.Length];
            for (int I = 0; I < Logical.Length; I++)
                Raw[I] = (byte)(Logical[I] ^ 0xFF);
            return Raw;
        }
    }
}
