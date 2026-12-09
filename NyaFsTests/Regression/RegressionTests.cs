using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using Xunit;
using Xunit.Abstractions;

namespace NyaFsTests.Regression
{
    /// <summary>
    /// Characterization ("golden") regression over the collected image corpus.
    ///
    /// It loads every image from the corpus through the same pipeline as NyaImageTool
    /// and snapshots a content-based signature (file hashes/modes/owners, kernel hash,
    /// canonical DTB hash). Timestamps and compression specifics are intentionally NOT
    /// part of the signature.
    ///
    /// Environment variables:
    ///   NYAIMAGETOOL_TEST_ROOT / NYAIMAGETOOL_IMAGES - corpus root (default: F:\NYAFS\Images)
    ///   NYAIMAGETOOL_GOLDEN  - golden file path (default: &lt;this dir&gt;\golden.json);
    ///                          a missing file skips the regression
    ///   NYAIMAGETOOL_REGEN   - set to "1" to (re)write the golden file instead of asserting
    /// </summary>
    public class RegressionTests
    {
        private readonly ITestOutputHelper Output;

        public RegressionTests(ITestOutputHelper output)
        {
            Output = output;
        }

        private static readonly JsonSerializerOptions Pretty = new JsonSerializerOptions
        {
            WriteIndented = true,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
        };

        private static readonly JsonSerializerOptions Compact = new JsonSerializerOptions
        {
            WriteIndented = false,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
        };

        private static string ThisDir([CallerFilePath] string path = null) => Path.GetDirectoryName(path);

        private static string ImagesRoot() => TestCorpus.Root;

        private static string GoldenPath()
        {
            var env = Environment.GetEnvironmentVariable("NYAIMAGETOOL_GOLDEN");
            if (!string.IsNullOrEmpty(env)) return env;
            return Path.Combine(ThisDir(), "golden.json");
        }

        private static SortedDictionary<string, ImageSignature> Collect(string root)
        {
            var res = new SortedDictionary<string, ImageSignature>(StringComparer.Ordinal);

            foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
            {
                var rel = Path.GetRelativePath(root, file);
                var dir = rel.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)[0];

                if (dir.Equals("scripts", StringComparison.OrdinalIgnoreCase)) continue;
                if (dir.Equals("test", StringComparison.OrdinalIgnoreCase)) continue;

                var name = Path.GetFileName(file);
                if (name.Equals("README.md", StringComparison.OrdinalIgnoreCase)) continue;
                if (name.Equals("manifest.csv", StringComparison.OrdinalIgnoreCase)) continue;
                if (name.Equals("corpus.json", StringComparison.OrdinalIgnoreCase)) continue;
                if (name.StartsWith("golden", StringComparison.OrdinalIgnoreCase) && name.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) continue;

                var key = rel.Replace('\\', '/');
                res[key] = RegressionSupport.Build(file);
            }

            return res;
        }

        [Fact]
        public void Images_Match_Golden()
        {
            var root = ImagesRoot();
            if (!Directory.Exists(root))
            {
                Output.WriteLine($"Corpus not found at '{root}', skipping regression.");
                return;
            }

            var current = Collect(root);
            Output.WriteLine($"Collected {current.Count} image signatures from {root}.");

            var goldenPath = GoldenPath();

            if (Environment.GetEnvironmentVariable("NYAIMAGETOOL_REGEN") == "1")
            {
                File.WriteAllText(goldenPath, JsonSerializer.Serialize(current, Pretty));
                Output.WriteLine($"Golden file written: {goldenPath}");
                return;
            }

            if (!File.Exists(goldenPath))
            {
                // The golden file is a local, git-ignored artefact, so a clean
                // checkout has none.  Skip instead of failing the suite.
                Output.WriteLine($"Golden file not found: {goldenPath}, skipping regression. Run with NYAIMAGETOOL_REGEN=1 to create it.");
                return;
            }

            var golden = JsonSerializer.Deserialize<SortedDictionary<string, ImageSignature>>(
                File.ReadAllText(goldenPath));

            var failures = new List<string>();

            foreach (var kv in current)
            {
                if (!golden.ContainsKey(kv.Key))
                {
                    failures.Add($"[new] {kv.Key}");
                    continue;
                }

                var Difference = DescribeDifference(golden[kv.Key], kv.Value);
                if (Difference != null)
                    failures.Add($"[changed] {kv.Key}\n{Difference}");
            }

            foreach (var key in golden.Keys)
                if (!current.ContainsKey(key))
                    failures.Add($"[missing] {key}");

            if (failures.Count > 0)
            {
                Output.WriteLine($"{failures.Count} differences:");
                foreach (var f in failures) Output.WriteLine(f);
                Assert.Fail($"{failures.Count} image signature(s) differ from golden. See test output.");
            }
        }

        private static string DescribeDifference(ImageSignature Golden, ImageSignature Current)
        {
            var Parts = new List<string>();
            void Add(string Name, object A, object B)
            {
                if (!Equals(A, B))
                    Parts.Add($"  {Name}: {Short(A)} -> {Short(B)}");
            }

            Add("Status", Golden.Status, Current.Status);
            Add("Detected", Golden.Detected, Current.Detected);
            Add("Size", Golden.Size, Current.Size);
            Add("Sha256", Golden.Sha256, Current.Sha256);
            Add("Error", Golden.Error, Current.Error);
            Add("Kernel", KernelText(Golden.Kernel), KernelText(Current.Kernel));
            Add("Dtb", DtbText(Golden.Dtb), DtbText(Current.Dtb));

            var GoldenFs = Golden.Fs ?? new List<FsEntry>();
            var CurrentFs = Current.Fs ?? new List<FsEntry>();
            if (GoldenFs.Count != CurrentFs.Count)
                Parts.Add($"  Fs count: {GoldenFs.Count} -> {CurrentFs.Count}");

            var GoldenMap = new Dictionary<string, FsEntry>(StringComparer.Ordinal);
            var CurrentMap = new Dictionary<string, FsEntry>(StringComparer.Ordinal);
            foreach (var Entry in GoldenFs) GoldenMap[Entry.Path] = Entry;
            foreach (var Entry in CurrentFs) CurrentMap[Entry.Path] = Entry;

            var Missing = 0;
            var Extra = 0;
            var Changed = 0;
            var Examples = new List<string>();

            foreach (var Entry in GoldenMap.Values)
            {
                if (!CurrentMap.TryGetValue(Entry.Path, out var Other))
                {
                    Missing++;
                    if (Examples.Count < 8) Examples.Add($"  - {Entry.Path}");
                }
                else if (!SameFs(Entry, Other))
                {
                    Changed++;
                    if (Examples.Count < 8) Examples.Add($"  * {Entry.Path}");
                }
            }

            foreach (var Path in CurrentMap.Keys)
            {
                if (!GoldenMap.ContainsKey(Path))
                {
                    Extra++;
                    if (Examples.Count < 8) Examples.Add($"  + {Path}");
                }
            }

            if (Missing > 0) Parts.Add($"  Fs missing: {Missing}");
            if (Extra > 0) Parts.Add($"  Fs extra: {Extra}");
            if (Changed > 0) Parts.Add($"  Fs changed: {Changed}");
            if (Examples.Count > 0) Parts.AddRange(Examples);

            return Parts.Count == 0 ? null : String.Join("\n", Parts);
        }

        private static string KernelText(KernelSig Kernel) =>
            (Kernel == null) ? "null" : $"{Kernel.Size}/{Kernel.Sha}";

        private static string DtbText(DtbSig Dtb) =>
            (Dtb == null) ? "null" : $"{Dtb.Nodes}/{Dtb.Properties}/{Dtb.Sha}";

        private static string Short(object Value)
        {
            var Text = (Value == null) ? "null" : Value.ToString();
            return (Text.Length <= 200) ? Text : Text.Substring(0, 200) + "...";
        }

        private static bool SameFs(FsEntry A, FsEntry B) =>
            (A.Path == B.Path) && (A.Type == B.Type) && (A.Uid == B.Uid) && (A.Gid == B.Gid) &&
            (A.Mode == B.Mode) && (A.Size == B.Size) && (A.Sha == B.Sha) &&
            (A.DevMajor == B.DevMajor) && (A.DevMinor == B.DevMinor) && (A.Link == B.Link);
    }
}
