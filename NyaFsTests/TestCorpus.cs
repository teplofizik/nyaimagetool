using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace NyaFsTests
{
    /// <summary>
    /// Single entry point for test data locations. The corpus root can be supplied by
    /// NYAIMAGETOOL_TEST_ROOT (preferred) or the legacy NYAIMAGETOOL_IMAGES variable.
    /// </summary>
    internal static class TestCorpus
    {
        public static string Root
        {
            get
            {
                var Value = Environment.GetEnvironmentVariable("NYAIMAGETOOL_TEST_ROOT");
                if (string.IsNullOrEmpty(Value))
                    Value = Environment.GetEnvironmentVariable("NYAIMAGETOOL_IMAGES");
                if (string.IsNullOrEmpty(Value))
                    Value = @"F:\NYAFS\Images";
                return Value;
            }
        }

        public static string Corpus(params string[] Parts) => Combine(Root, Parts);

        private static readonly HashSet<string> PublicCategories = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "tests", "devtree", "kernel", "mcu", "fit", "ramfs", "openwrt", "avalon"
        };

        private static readonly HashSet<string> PrivateCategories = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "android", "bmu", "disk", "innosilicon", "nand", "router-quirks", "vendor-raw", "sony"
        };

        /// <summary>Resolve an old-style category path ("ramfs/...") under public/private.</summary>
        public static string Resolve(string Relative)
        {
            var Normalized = (Relative ?? "").Replace('\\', '/').TrimStart('/');
            if (!Normalized.StartsWith("public/", StringComparison.OrdinalIgnoreCase) &&
                !Normalized.StartsWith("private/", StringComparison.OrdinalIgnoreCase) &&
                !Normalized.StartsWith("test/", StringComparison.OrdinalIgnoreCase))
            {
                var Category = Normalized.Split('/')[0];
                if (PublicCategories.Contains(Category))
                    Normalized = "public/" + Normalized;
                else if (PrivateCategories.Contains(Category))
                    Normalized = "private/" + Normalized;
            }

            return Path.Combine(Root, Normalized.Replace('/', Path.DirectorySeparatorChar));
        }

        public static string Sample(params string[] Parts)
        {
            var Current = Combine(Root, new[] { "test" }.Concat(Parts).ToArray());
            if (File.Exists(Current) || Directory.Exists(Current))
                return Current;

            // Compatibility with the pre-reorganisation layout.
            var Legacy = Combine(@"F:\NYAFS", Parts);
            if (File.Exists(Legacy) || Directory.Exists(Legacy))
                return Legacy;

            return Current;
        }

        public static string BmuDatabase =>
            Environment.GetEnvironmentVariable("NYAIMAGETOOL_BMU_DATABASE") ??
            @"G:\Projects\Асик конфиг\BMU\DATABASE";

        private static string Combine(string Base, string[] Parts) =>
            Path.Combine(new[] { Base }.Concat(Parts).ToArray());
    }
}
