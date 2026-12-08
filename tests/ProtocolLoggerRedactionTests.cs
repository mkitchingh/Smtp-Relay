using System;
using System.IO;
using System.Text;
using SmtpRelay;
using Xunit;

namespace Tests
{
    // The protocol log is written to disk and routinely pasted into issues,
    // so anything secret that reaches it is a disclosure. A real run leaked
    // a Gmail app password here: AUTH PLAIN carries user and password as one
    // base64 argument, and nothing in the logger was looking for it.
    public class ProtocolLoggerRedactionTests : IDisposable
    {
        private readonly string _path =
            Path.Combine(Path.GetTempPath(), $"smtp-redact-{Guid.NewGuid():N}.log");

        private static byte[] Bytes(string s) => Encoding.ASCII.GetBytes(s);

        private string Read()
        {
            // The logger opens, appends and closes per line, so nothing is held.
            return File.Exists(_path) ? File.ReadAllText(_path) : string.Empty;
        }

        private RedactingSmtpProtocolLogger NewLogger() =>
            new RedactingSmtpProtocolLogger(_path, append: true);

        public void Dispose()
        {
            try { if (File.Exists(_path)) File.Delete(_path); } catch { }
        }

        [Fact]
        public void AuthPlan_CredentialArgumentIsNeverWritten()
        {
            // "\0user@example.com\0hunter2" base64 encoded, the shape Gmail gets.
            const string secret = "AHVzZXJAZXhhbXBsZS5jb20AaHVudGVyMg==";

            using (var log = NewLogger())
            {
                log.LogClient(Bytes($"AUTH PLAIN {secret}\r\n"), 0, 18 + secret.Length);
                log.LogServer(Bytes("235 2.7.0 Accepted\r\n"), 0, 20);
            }

            var text = Read();
            Assert.DoesNotContain(secret, text);
            Assert.Contains("AUTH PLAIN [REDACTED]", text);
            // The mechanism is useful for debugging and is not a secret.
            Assert.Contains("235 2.7.0 Accepted", text);
        }

        [Fact]
        public void AuthLogin_ContinuationLinesAreNeverWritten()
        {
            const string user = "dXNlckBleGFtcGxlLmNvbQ==";
            const string pass = "aHVudGVyMg==";

            using (var log = NewLogger())
            {
                log.LogClient(Bytes("AUTH LOGIN\r\n"), 0, 12);
                log.LogServer(Bytes("334 VXNlcm5hbWU6\r\n"), 0, 18);
                log.LogClient(Bytes($"{user}\r\n"), 0, user.Length + 2);
                log.LogServer(Bytes("334 UGFzc3dvcmQ6\r\n"), 0, 18);
                log.LogClient(Bytes($"{pass}\r\n"), 0, pass.Length + 2);
                log.LogServer(Bytes("235 2.7.0 Accepted\r\n"), 0, 20);
            }

            var text = Read();
            Assert.DoesNotContain(user, text);
            Assert.DoesNotContain(pass, text);
            Assert.Contains("AUTH LOGIN [REDACTED]", text);
        }

        [Fact]
        public void AfterAuthCompletes_OrdinaryCommandsAreLoggedAgain()
        {
            // The redaction must stop when the exchange does, or the log
            // becomes useless for diagnosing anything after the login.
            using (var log = NewLogger())
            {
                log.LogClient(Bytes("AUTH PLAIN AAAA\r\n"), 0, 17);
                log.LogServer(Bytes("235 2.7.0 Accepted\r\n"), 0, 20);
                log.LogClient(Bytes("MAIL FROM:<sender@example.com>\r\n"), 0, 31);
                log.LogClient(Bytes("RCPT TO:<rcpt@example.com>\r\n"), 0, 27);
            }

            var text = Read();
            Assert.Contains("MAIL FROM:<sender@example.com>", text);
            Assert.Contains("RCPT TO:<rcpt@example.com>", text);
        }

        [Fact]
        public void FailedAuth_AlsoEndsRedaction_AndKeepsNoSecret()
        {
            const string secret = "AHVzZXIAd3Jvbmc=";

            using (var log = NewLogger())
            {
                log.LogClient(Bytes($"AUTH PLAIN {secret}\r\n"), 0, 13 + secret.Length);
                log.LogServer(Bytes("535 5.7.8 Username and Password not accepted\r\n"), 0, 46);
                log.LogClient(Bytes("QUIT\r\n"), 0, 6);
            }

            var text = Read();
            Assert.DoesNotContain(secret, text);
            Assert.Contains("535 5.7.8", text);
            Assert.Contains("QUIT", text);
        }

        [Fact]
        public void BodyAndSubjectAreStillRedacted()
        {
            using (var log = NewLogger())
            {
                log.LogClient(Bytes("DATA\r\n"), 0, 6);
                log.LogServer(Bytes("354 Go ahead\r\n"), 0, 14);
                log.LogClient(Bytes("Subject: quarterly numbers\r\n"), 0, 28);
                log.LogClient(Bytes("\r\n"), 0, 2);
                log.LogClient(Bytes("the confidential body\r\n"), 0, 23);
                log.LogClient(Bytes(".\r\n"), 0, 3);
            }

            var text = Read();
            Assert.DoesNotContain("quarterly numbers", text);
            Assert.DoesNotContain("the confidential body", text);
            Assert.Contains("Subject: [REDACTED]", text);
            Assert.Contains("[REDACTED BODY]", text);
        }
    }
}
