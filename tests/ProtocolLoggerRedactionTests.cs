using System;
using System.IO;
using System.Text.RegularExpressions;
using System.Linq;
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

        // Counts are taken from the buffer, never hand computed: a wrong
        // count silently truncates the line and the test then proves nothing.
        private static void Client(RedactingSmtpProtocolLogger log, string s)
        {
            var b = Encoding.ASCII.GetBytes(s);
            log.LogClient(b, 0, b.Length);
        }

        private static void Server(RedactingSmtpProtocolLogger log, string s)
        {
            var b = Encoding.ASCII.GetBytes(s);
            log.LogServer(b, 0, b.Length);
        }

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
                Client(log, $"AUTH PLAIN {secret}\r\n");
                Server(log, "235 2.7.0 Accepted\r\n");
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
                Client(log, "AUTH LOGIN\r\n");
                Server(log, "334 VXNlcm5hbWU6\r\n");
                Client(log, $"{user}\r\n");
                Server(log, "334 UGFzc3dvcmQ6\r\n");
                Client(log, $"{pass}\r\n");
                Server(log, "235 2.7.0 Accepted\r\n");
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
                Client(log, "AUTH PLAIN AAAA\r\n");
                Server(log, "235 2.7.0 Accepted\r\n");
                Client(log, "MAIL FROM:<sender@example.com>\r\n");
                Client(log, "RCPT TO:<rcpt@example.com>\r\n");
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
                Client(log, $"AUTH PLAIN {secret}\r\n");
                Server(log, "535 5.7.8 Username and Password not accepted\r\n");
                Client(log, "QUIT\r\n");
            }

            var text = Read();
            Assert.DoesNotContain(secret, text);
            Assert.Contains("535 5.7.8", text);
            Assert.Contains("QUIT", text);
        }

        [Fact]
        public void EachSessionGetsItsOwnTag_SoConcurrentLogsCanBeSeparated()
        {
            // Two loggers are two connections. Interleaved writes are expected;
            // what matters is that each line says which conversation it is from.
            using (var a = NewLogger())
            using (var b = NewLogger())
            {
                Client(a, "EHLO session-a\r\n");
                Client(b, "EHLO session-b\r\n");
                Client(a, "MAIL FROM:<a@example.com>\r\n");
                Client(b, "MAIL FROM:<b@example.com>\r\n");
            }

            var lines = Read().Split('\n')
                              .Select(l => l.TrimEnd('\r'))
                              .Where(l => l.Length > 0)
                              .ToArray();

            var tag = new Regex(@"^\[\d{2}:\d{2}:\d{2} #(\d+)\] ");
            Assert.All(lines, l => Assert.Matches(tag, l));

            var tagOf = lines.ToDictionary(l => l, l => tag.Match(l).Groups[1].Value);
            var aTag = tagOf.First(kv => kv.Key.Contains("session-a")).Value;
            var bTag = tagOf.First(kv => kv.Key.Contains("session-b")).Value;

            Assert.NotEqual(aTag, bTag);

            // The tag has to stay with the session across later lines, or it
            // cannot be used to follow one conversation through the file.
            Assert.Equal(aTag, tagOf.First(kv => kv.Key.Contains("a@example.com")).Value);
            Assert.Equal(bTag, tagOf.First(kv => kv.Key.Contains("b@example.com")).Value);
        }

        [Fact]
        public void BodyAndSubjectAreStillRedacted()
        {
            using (var log = NewLogger())
            {
                Client(log, "DATA\r\n");
                Server(log, "354 Go ahead\r\n");
                Client(log, "Subject: quarterly numbers\r\n");
                Client(log, "\r\n");
                Client(log, "the confidential body\r\n");
                Client(log, ".\r\n");
            }

            var text = Read();
            Assert.DoesNotContain("quarterly numbers", text);
            Assert.DoesNotContain("the confidential body", text);
            Assert.Contains("Subject: [REDACTED]", text);
            Assert.Contains("[REDACTED BODY]", text);
        }
    }
}
