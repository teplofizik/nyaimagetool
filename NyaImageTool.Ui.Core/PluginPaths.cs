using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace NyaImageTool.Ui.Core
{
    /// <summary>
    /// Locates the plugin directory for a GUI process. Published builds carry
    /// <c>plugins</c> next to the executable; development builds reuse the
    /// <c>NyaImageTool/bin/&lt;config&gt;/net10.0/plugins</c> output of the solution.
    /// </summary>
    public static class PluginPaths
    {
        public const string EnvironmentVariable = "NYAIMAGETOOL_PLUGINS";

        public static string ResolvePluginDirectory()
        {
            foreach (var Candidate in GetCandidates())
            {
                try
                {
                    if (Directory.Exists(Candidate) && Directory.EnumerateFiles(Candidate, "NyaFs*.dll").Any())
                        return Path.GetFullPath(Candidate);
                }
                catch
                {
                    // ignore unreadable candidates
                }
            }

            return null;
        }

        public static string[] GetCandidates()
        {
            var Result = new List<string>();

            void Add(string Path)
            {
                if (String.IsNullOrWhiteSpace(Path))
                    return;
                try
                {
                    if (!Result.Contains(Path, StringComparer.OrdinalIgnoreCase))
                        Result.Add(Path);
                }
                catch
                {
                    // ignore invalid path
                }
            }

            var Env = Environment.GetEnvironmentVariable(EnvironmentVariable);
            if (!String.IsNullOrWhiteSpace(Env))
            {
                foreach (var Part in Env.Split(new[] { Path.PathSeparator }, StringSplitOptions.RemoveEmptyEntries))
                    Add(Part.Trim());
            }

            var Base = AppContext.BaseDirectory;
            Add(Path.Combine(Base, "plugins"));
            Add(Path.Combine(Base, "..", "plugins"));

#if DEBUG
            const string Config = "Debug";
#else
            const string Config = "Release";
#endif
            // Development layout: <repo>/NyaImageTool.Gui/bin/<config>/net10.0/
            // -> <repo>/NyaImageTool/bin/<config>/net10.0/plugins
            var Current = new DirectoryInfo(Base);
            for (int i = 0; (i < 8) && (Current != null); i++, Current = Current.Parent)
            {
                Add(Path.Combine(Current.FullName, "NyaImageTool", "bin", Config, "net10.0", "plugins"));
                Add(Path.Combine(Current.FullName, "NyaImageTool", "bin", "Release", "net10.0", "plugins"));
                Add(Path.Combine(Current.FullName, "NyaImageTool", "bin", "Debug", "net10.0", "plugins"));
            }

            Add(Path.Combine(Environment.CurrentDirectory, "plugins"));
            Add(Path.Combine(Environment.CurrentDirectory, "NyaImageTool", "bin", Config, "net10.0", "plugins"));

            return Result.ToArray();
        }
    }

    public sealed class WorkspaceOptions
    {
        /// <summary>Explicit plugin directory; null means auto-discovery.</summary>
        public string PluginDirectory { get; set; }

        /// <summary>Do not search the file system for plugins (used by tests / embedded hosts).</summary>
        public bool DisablePluginDiscovery { get; set; }
    }
}
