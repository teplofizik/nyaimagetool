using System;
using System.Collections.Generic;
using System.Globalization;
using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Items;
using NyaFs.Filesystem.Universal.Types;
using NyaFs.ImageFormat.Elements.Fs;
using NyaFs.Processor;
using NyaFs.Processor.Scripting.Helper;

namespace NyaFsFiles.Commands.Gen
{
    /// <summary>
    /// Shared helpers for the gen.* commands: bulk filesystem item generation
    /// (mostly for stress tests of writers and packers).
    /// </summary>
    internal static class GenHelper
    {
        internal const uint MaxCount = 1_000_000;

        internal const uint DefaultDirMode = 0x1ED;  // 0755
        internal const uint DefaultFileMode = 0x1A4; // 0644
        internal const uint DefaultLinkMode = 0x1FF; // 0777

        internal static bool TryParseCount(string Text, out uint Count, out string Error)
        {
            Error = null;

            if (!UInt32.TryParse(Text, NumberStyles.None, CultureInfo.InvariantCulture, out Count))
            {
                Error = $"Invalid count '{Text}'";
                return false;
            }

            if ((Count == 0) || (Count > MaxCount))
            {
                Error = $"Count must be in 1..{MaxCount}";
                return false;
            }

            return true;
        }

        /// <summary>
        /// Resolve (and create, like mkdir -p) the directory that will hold generated items.
        /// </summary>
        internal static bool TryResolveContainer(ImageProcessor Processor, string Path, out LinuxFilesystem Fs, out Dir Container, out string Error)
        {
            Fs = Processor.GetFs();
            Container = null;
            Error = null;

            if (Fs == null)
            {
                Error = "Filesystem is not loaded";
                return false;
            }

            if (!TrySplitPath(Path, out var Parts, out Error))
                return false;

            var Current = "/";
            foreach (var Part in Parts)
            {
                var Child = FsHelper.CombinePath(Current, Part);

                if (Fs.Exists(Child))
                {
                    var Item = Fs.GetElement(Child);
                    if (Item.ItemType != FilesystemItemType.Directory)
                    {
                        Error = $"{Child} is not dir";
                        return false;
                    }
                }
                else
                {
                    var Parent = Fs.GetDirectory(Current);
                    Parent.Items.Add(new Dir(Child, 0, 0, DefaultDirMode));
                }

                Current = Child;
            }

            Container = Fs.GetDirectory(Current);
            if (Container == null)
            {
                Error = $"{Path} is not dir";
                return false;
            }

            return true;
        }

        internal static bool TrySplitPath(string Path, out string[] Parts, out string Error)
        {
            Parts = null;
            Error = null;

            if (string.IsNullOrWhiteSpace(Path))
            {
                Error = "Path is empty";
                return false;
            }

            var Result = new List<string>();
            foreach (var Part in Path.Trim().Trim('/').Split('/'))
            {
                if (Part.Length == 0)
                    continue;

                if ((Part == ".") || (Part == ".."))
                {
                    Error = $"Path '{Path}' must not contain '.' or '..'";
                    return false;
                }

                Result.Add(Part);
            }

            Parts = Result.ToArray();
            return true;
        }

        internal static bool TryFormatName(string Format, uint Index, out string Name, out string Error)
        {
            Name = null;
            Error = null;

            if (string.IsNullOrEmpty(Format))
            {
                Error = "Name format is empty";
                return false;
            }

            try
            {
                Name = string.Format(CultureInfo.InvariantCulture, Format, Index);
            }
            catch (FormatException)
            {
                Error = $"Invalid name format '{Format}'";
                return false;
            }

            if ((Name.Length == 0) || Name.Contains("/") || Name.Contains("\\") || (Name == ".") || (Name == ".."))
            {
                Error = $"Name '{Name}' is not a valid filesystem name";
                return false;
            }

            return true;
        }

        /// <summary>
        /// Validate the format before touching the filesystem: with more than one item
        /// consecutive indexes must produce different names (i.e. the format uses {0}).
        /// </summary>
        internal static bool TryValidateNameFormat(string Format, uint Total, out string Error)
        {
            if (!TryFormatName(Format, 0, out var First, out Error))
                return false;

            if (Total > 1)
            {
                if (!TryFormatName(Format, 1, out var Second, out Error))
                    return false;

                if (First == Second)
                {
                    Error = $"Name format '{Format}' produces the same name for every index; use {{0}}";
                    return false;
                }
            }

            return true;
        }

        internal static string GetPath(Dir Container, string Name) => FsHelper.CombinePath(Container.Filename, Name);
    }
}
