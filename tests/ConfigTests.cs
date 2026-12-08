using System.IO;
using SmtpRelay;
using Xunit;

namespace Tests
{
    public class ConfigTests
    {
        // Default is OFF. Partial delivery means accepting custody of mail we
        // may not fully deliver, so it has to be opted into rather than arriving
        // with an upgrade.
        [Fact]
        public void AllowPartialDelivery_DefaultsToFalse()
        {
            var cfg = new Config();

            Assert.False(cfg.AllowPartialDelivery);
        }

        [Fact]
        public void RoundTrip()
        {
            WithPreservedConfigFile(() =>
            {
                var cfg = new Config { SmartHost = "smtp.test" };
                cfg.Save();
                var loaded = Config.Load();
                Assert.Equal("smtp.test", loaded.SmartHost);
                Assert.False(loaded.AllowPartialDelivery);
            });
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void AllowPartialDelivery_RoundTripsThroughSaveAndLoad(bool allowPartialDelivery)
        {
            WithPreservedConfigFile(() =>
            {
                var cfg = new Config
                {
                    SmartHost = "smtp.test",
                    AllowPartialDelivery = allowPartialDelivery
                };

                cfg.Save();
                var loaded = Config.Load();

                Assert.Equal(allowPartialDelivery, loaded.AllowPartialDelivery);
            });
        }

        // An existing install upgrading to this version has no such key in its
        // config.json, and must keep behaving exactly as it did before.
        [Fact]
        public void Load_DefaultsAllowPartialDeliveryToFalse_WhenMissingFromLegacyJson()
        {
            WithPreservedConfigFile(() =>
            {
                var legacyJson = """
                    {
                      "SmartHost": "legacy.smtp.test",
                      "SmartHostPort": 25,
                      "AllowAllIPs": true
                    }
                    """;

                File.WriteAllText(Config.SharedConfigPath, legacyJson);

                var loaded = Config.Load();

                Assert.Equal("legacy.smtp.test", loaded.SmartHost);
                Assert.False(loaded.AllowPartialDelivery);
            });
        }

        [Fact]
        public void Load_ReadsExplicitAllowPartialDeliveryTrue_FromJson()
        {
            WithPreservedConfigFile(() =>
            {
                var json = """
                    {
                      "SmartHost": "partial.smtp.test",
                      "SmartHostPort": 25,
                      "AllowPartialDelivery": true
                    }
                    """;

                File.WriteAllText(Config.SharedConfigPath, json);

                var loaded = Config.Load();

                Assert.Equal("partial.smtp.test", loaded.SmartHost);
                Assert.True(loaded.AllowPartialDelivery);
            });
        }

        private static void WithPreservedConfigFile(System.Action action)
        {
            var path = Config.SharedConfigPath;
            var existed = File.Exists(path);
            var original = existed ? File.ReadAllText(path) : null;

            try
            {
                action();
            }
            finally
            {
                if (existed)
                    File.WriteAllText(path, original);
                else if (File.Exists(path))
                    File.Delete(path);
            }
        }
    }
}
