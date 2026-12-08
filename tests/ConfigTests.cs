using System.IO;
using SmtpRelay;
using Xunit;

namespace Tests
{
    public class ConfigTests
    {
        [Fact]
        public void AllowPartialDelivery_DefaultsToTrue()
        {
            var cfg = new Config();

            Assert.True(cfg.AllowPartialDelivery);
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
                Assert.True(loaded.AllowPartialDelivery);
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

        [Fact]
        public void Load_DefaultsAllowPartialDeliveryToTrue_WhenMissingFromLegacyJson()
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
                Assert.True(loaded.AllowPartialDelivery);
            });
        }

        [Fact]
        public void Load_ReadsExplicitAllowPartialDeliveryFalse_FromJson()
        {
            WithPreservedConfigFile(() =>
            {
                var json = """
                    {
                      "SmartHost": "strict.smtp.test",
                      "SmartHostPort": 25,
                      "AllowPartialDelivery": false
                    }
                    """;

                File.WriteAllText(Config.SharedConfigPath, json);

                var loaded = Config.Load();

                Assert.Equal("strict.smtp.test", loaded.SmartHost);
                Assert.False(loaded.AllowPartialDelivery);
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
