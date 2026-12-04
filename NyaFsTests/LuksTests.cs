using System;
using System.IO;
using System.Linq;
using System.Text;
using NyaFs.ImageFormat;
using NyaFs.Keys;
using NyaFsLuks;
using Xunit;

namespace NyaFsTests
{
    public class LuksTests
    {
        private const string Passphrase = "TestPass123";
        private const string FixtureUuid = "0e7e59b3-b940-42f6-b063-6cf710af95ff";
        private const string FixtureMasterKey = "020fa17186c5d78272d9badfb728c7695ad64ca49cb42b29760ed9da5c887202";
        private const string PayloadPrefix = "NYAFS_LUKS_TEST_0123456789";

        private static string FixturePath =>
            Path.Combine(AppContext.BaseDirectory, "Fixtures", "luks", "test-luks1.img");

        private static ImageData LoadFixture() =>
            new ImageData(File.ReadAllBytes(FixturePath), "test-luks1.img");

        [Fact]
        public void Parses_Luks1_Header()
        {
            var Luks = Luks1Image.TryParse(LoadFixture());

            Assert.NotNull(Luks);
            Assert.Equal("aes", Luks.Cipher);
            Assert.Equal("xts-plain64", Luks.Mode);
            Assert.Equal("sha256", Luks.Hash);
            Assert.Equal(2560u, Luks.PayloadOffset);
            Assert.Equal(32u, Luks.KeyBytes);
            Assert.Equal(FixtureUuid, Luks.Uuid);
            Assert.Equal(1, Luks.ActiveKeyslots);
        }

        [Fact]
        public void Unlocks_And_Decrypts_Payload()
        {
            var Luks = Luks1Image.TryParse(LoadFixture());
            Assert.NotNull(Luks);

            Assert.True(Luks.TryUnlock(Encoding.ASCII.GetBytes(Passphrase), out var MasterKey));
            Assert.Equal(FixtureMasterKey, Convert.ToHexString(MasterKey).ToLowerInvariant());

            var Data = Luks.DecryptPayload(MasterKey);
            Assert.Equal(PayloadPrefix, Encoding.ASCII.GetString(Data, 0, PayloadPrefix.Length));
        }

        [Fact]
        public void Rejects_Wrong_Passphrase()
        {
            var Luks = Luks1Image.TryParse(LoadFixture());
            Assert.NotNull(Luks);
            Assert.False(Luks.TryUnlock(Encoding.ASCII.GetBytes("wrong"), out _));
        }

        [Fact]
        public void Plugin_Opens_With_Environment_Passphrase()
        {
            var Previous = Environment.GetEnvironmentVariable("NYAIMAGETOOL_LUKS_PASSPHRASE");
            LuksKeyResolver.Reset();

            try
            {
                Environment.SetEnvironmentVariable("NYAIMAGETOOL_LUKS_PASSPHRASE", Passphrase);

                var Plugin = new NyaFsLuksPlugin();
                var Image = LoadFixture();

                Assert.True(Plugin.DetectImage(Image));

                var Luks = Luks1Image.TryParse(Image);
                var Candidates = LuksKeyResolver.Candidates(Luks);
                Assert.NotEmpty(Candidates);
                Assert.True(Luks.TryUnlock(Candidates[0], out _));

                var Children = Plugin.GetImages(Image);

                Assert.Single(Children);
                Assert.Equal("rootfs", Children[0].Name);
                Assert.Equal(PayloadPrefix,
                    Encoding.ASCII.GetString(Children[0].Open().ReadArray(0, PayloadPrefix.Length)));

                var Options = Plugin.ReadOptions(Image).ToDictionary(X => X.Key, X => X.Value);
                Assert.Equal("provided", Options["key"]);
                Assert.Equal(FixtureUuid, Options["uuid"]);
            }
            finally
            {
                Environment.SetEnvironmentVariable("NYAIMAGETOOL_LUKS_PASSPHRASE", Previous);
                LuksKeyResolver.Reset();
            }
        }

        [Fact]
        public void Plugin_Without_Key_Is_Metadata_Only()
        {
            var Root = Path.Combine(Path.GetTempPath(), "nyafs-luks-empty-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Root);

            try
            {
                LuksKeyResolver.Reset();
                LuksKeyResolver.SetStore(new FileKeyStore(Root));
                LuksKeyResolver.SetKeyDirectory(Root);

                var Plugin = new NyaFsLuksPlugin();
                var Image = LoadFixture();

                Assert.True(Plugin.DetectImage(Image));
                Assert.Empty(Plugin.GetImages(Image));

                var Options = Plugin.ReadOptions(Image).ToDictionary(X => X.Key, X => X.Value);
                Assert.Equal("missing", Options["key"]);
                Assert.Equal(FixtureUuid, Options["uuid"]);
                Assert.Equal("1", Options["keyslots"]);
            }
            finally
            {
                LuksKeyResolver.Reset();
                try { Directory.Delete(Root, true); } catch { }
            }
        }

        [Fact]
        public void Plugin_Opens_With_KeyStore_Profile()
        {
            var Root = Path.Combine(Path.GetTempPath(), "nyafs-luks-store-" + Guid.NewGuid().ToString("N"));

            try
            {
                LuksKeyResolver.Reset();
                var Store = new FileKeyStore(Root);
                var Record = new KeyRecord
                {
                    Id = "luks/" + FixtureUuid,
                    Name = "test LUKS",
                    Kind = KeyKind.Symmetric,
                    Usage = KeyUsage.Decrypt,
                    ProtectedSecret = FileKeyStore.Protect(Encoding.ASCII.GetBytes(Passphrase))
                };

                Assert.True(Store.Save(Record, out var Error), Error);
                LuksKeyResolver.SetStore(Store);

                var Plugin = new NyaFsLuksPlugin();
                var Image = LoadFixture();

                var Children = Plugin.GetImages(Image);
                Assert.Single(Children);
                Assert.Equal(PayloadPrefix,
                    Encoding.ASCII.GetString(Children[0].Open().ReadArray(0, PayloadPrefix.Length)));
            }
            finally
            {
                LuksKeyResolver.Reset();
                try { Directory.Delete(Root, true); } catch { }
            }
        }

        [Fact]
        public void Rejects_Non_Luks_Data()
        {
            var Data = new byte[0x400];
            var Image = new ImageData(Data, "random.bin");

            Assert.False(Luks1Image.Detect(Image));
            Assert.Null(Luks1Image.TryParse(Image));
            Assert.False(new NyaFsLuksPlugin().DetectImage(Image));
        }
    }
}

