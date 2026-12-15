using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Plugins;
using NyaFs.Keys;

namespace NyaFsLuks
{
    /// <summary>
    /// Resolves LUKS passphrases without embedding any secret in the public plugin:
    ///   1. explicit override (tests / embedding API);
    ///   2. NYAIMAGETOOL_LUKS_PASSPHRASE;
    ///   3. NYAIMAGETOOL_LUKS_KEY_FILE;
    ///   4. KeyStore profile `luks/&lt;uuid&gt;` (symmetric secret);
    ///   5. plugins/keys/luks/&lt;uuid&gt;.key|.bin|.txt.
    ///
    /// Unknown containers are not an error: the plugin exposes the header metadata
    /// and the UUID, so the user can import the matching key and reload.
    /// </summary>
    public static class LuksKeyResolver
    {
        private static readonly object Sync = new object();
        private static byte[] PassphraseOverride;
        private static IKeyStore StoreOverride;
        private static string DirectoryOverride;

        public static void SetPassphrase(byte[] Passphrase)
        {
            lock (Sync)
                PassphraseOverride = (Passphrase == null) ? null : (byte[])Passphrase.Clone();
        }

        public static void SetStore(IKeyStore Store)
        {
            lock (Sync)
                StoreOverride = Store;
        }

        public static void SetKeyDirectory(string Path)
        {
            lock (Sync)
                DirectoryOverride = Path;
        }

        public static void Reset()
        {
            lock (Sync)
            {
                PassphraseOverride = null;
                StoreOverride = null;
                DirectoryOverride = null;
            }
        }

        public static List<byte[]> Candidates(Luks1Image Luks)
        {
            var Result = new List<byte[]>();
            var Seen = new HashSet<string>(StringComparer.Ordinal);

            void Add(byte[] Value)
            {
                if ((Value == null) || (Value.Length == 0))
                    return;

                if (Seen.Add(Convert.ToBase64String(Value)))
                    Result.Add(Value);
            }

            lock (Sync)
                Add(PassphraseOverride);

            Add(EnvironmentBytes("NYAIMAGETOOL_LUKS_PASSPHRASE"));
            Add(ReadFile(Environment.GetEnvironmentVariable("NYAIMAGETOOL_LUKS_KEY_FILE")));

            var Store = StoreOverride ?? PluginHost.Current?.KeyStore;
            if (Store != null)
            {
                foreach (var Id in ProfileIds(Luks.Uuid))
                {
                    var Record = SafeFind(Store, Id);
                    if (Record != null)
                        Add(SafeSecret(Store, Record));
                }
            }

            var Directory = KeyDirectory;
            if (!String.IsNullOrEmpty(Directory))
            {
                foreach (var Extension in new[] { ".key", ".bin", ".txt" })
                {
                    var PathValue = System.IO.Path.Combine(Directory, SafeName(Luks.Uuid) + Extension);
                    var Value = ReadFile(PathValue);
                    if ((Value != null) && Extension.Equals(".txt", StringComparison.OrdinalIgnoreCase))
                        Value = TrimLineEnding(Value);
                    Add(Value);
                }
            }

            return Result;
        }

        private static IEnumerable<string> ProfileIds(string Uuid)
        {
            if (String.IsNullOrEmpty(Uuid))
                yield break;

            yield return "luks/" + Uuid;
            yield return "luks/" + Uuid + "/passphrase";
            yield return "luks-" + Uuid;
        }

        private static KeyRecord SafeFind(IKeyStore Store, string Id)
        {
            try { return Store.Find(Id); } catch { return null; }
        }

        private static byte[] SafeSecret(IKeyStore Store, KeyRecord Record)
        {
            try { return Store.GetSymmetricSecret(Record); } catch { return null; }
        }

        private static string KeyDirectory
        {
            get
            {
                string Override;
                lock (Sync)
                    Override = DirectoryOverride;

                if (!String.IsNullOrEmpty(Override))
                    return Override;

                var Base = AppContext.BaseDirectory;
                var Candidates = new[]
                {
                    System.IO.Path.Combine(Base, "plugins", "keys", "luks"),
                    System.IO.Path.Combine(Base, "keys", "luks"),
                    System.IO.Path.Combine(Directory.GetCurrentDirectory(), "plugins", "keys", "luks"),
                    System.IO.Path.Combine(Directory.GetCurrentDirectory(), "keys", "luks")
                };

                foreach (var Candidate in Candidates)
                    if (Directory.Exists(Candidate))
                        return Candidate;

                return null;
            }
        }

        private static byte[] EnvironmentBytes(string Name)
        {
            var Value = Environment.GetEnvironmentVariable(Name);
            return String.IsNullOrEmpty(Value) ? null : Encoding.UTF8.GetBytes(Value);
        }

        private static byte[] ReadFile(string PathValue)
        {
            if (String.IsNullOrEmpty(PathValue))
                return null;

            try
            {
                return File.Exists(PathValue) ? File.ReadAllBytes(PathValue) : null;
            }
            catch
            {
                return null;
            }
        }

        private static byte[] TrimLineEnding(byte[] Value)
        {
            int Length = Value.Length;
            if ((Length > 0) && (Value[Length - 1] == (byte)'\n'))
                Length--;

            if ((Length > 0) && (Value[Length - 1] == (byte)'\r'))
                Length--;

            if (Length == Value.Length)
                return Value;

            var Result = new byte[Length];
            Array.Copy(Value, Result, Length);
            return Result;
        }

        private static string SafeName(string Name)
        {
            var Builder = new StringBuilder();
            foreach (var C in Name ?? "")
                Builder.Append(Char.IsLetterOrDigit(C) || (C == '-') || (C == '_') || (C == '.') ? C : '_');
            return Builder.Length > 0 ? Builder.ToString() : "uuid";
        }
    }
}
