using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using SmtpRelay;

namespace LogConcurrency
{
    // Drives many RedactingSmtpProtocolLogger instances at once against one
    // dated log file, the way concurrent relays do, and then checks the file.
    //
    // Guards two separate things:
    //
    //   1. Tearing. Before the fix each instance opened its own append handle
    //      on the same path, so sessions overwrote each other and lines came
    //      out spliced together and partly lost (issue #37).
    //
    //   2. Redaction. The DATA state machine is per instance on purpose. If it
    //      is ever made static to "fix" the tearing, concurrent DATA phases
    //      corrupt each other and message bodies reach the log in the clear.
    //      That would be far worse than the bug being fixed, so it is asserted
    //      here rather than left to review.
    internal static class Program
    {
        private const int Sessions        = 32;
        private const int LinesPerSession = 16;

        private const string SubjectSecret = "SUBJECT-MUST-NOT-APPEAR";
        private const string BodySecret    = "BODY-MUST-NOT-APPEAR";

        // Lines carry a per-session id now: [HH:mm:ss #0007]
        private static readonly Regex Stamp =
            new(@"\[\d{2}:\d{2}:\d{2} #\d+\]", RegexOptions.Compiled);

        private static int Main()
        {
            var dir = Path.Combine(Path.GetTempPath(), "smtprelay-logtest-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            var path = Path.Combine(dir, "smtp-test.log");

            Console.WriteLine($"Sessions: {Sessions}, expected lines: {Sessions * LinesPerSession}");
            Console.WriteLine($"Log: {path}");

            Parallel.For(0, Sessions, i => RunSession(path, i));

            // Open with ReadWrite|Delete sharing rather than File.ReadAllText,
            // which asks for FileShare.Read and therefore refuses to open a file
            // any writer still holds. The test should be reading the log the way
            // a tool on a live server would.
            string text;
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read,
                                           FileShare.ReadWrite | FileShare.Delete))
            using (var sr = new StreamReader(fs, Encoding.UTF8))
                text = sr.ReadToEnd();
            var lines = text.Split('\n')
                            .Select(l => l.TrimEnd('\r'))
                            .Where(l => l.Length > 0)
                            .ToList();

            var failures = new List<string>();

            // --- 1. every line is whole -------------------------------------
            var torn = lines.Where(l => Stamp.Matches(l).Count != 1).ToList();
            if (torn.Count > 0)
            {
                failures.Add($"{torn.Count} torn line(s), each holding more or less than one timestamp:");
                foreach (var l in torn.Take(5))
                    failures.Add("    " + (l.Length > 110 ? l[..110] + "..." : l));
            }

            var malformed = lines.Where(l => !l.StartsWith('[')).ToList();
            if (malformed.Count > 0)
                failures.Add($"{malformed.Count} line(s) do not begin with a timestamp");

            // --- 2. nothing was lost ----------------------------------------
            var expected = Sessions * LinesPerSession;
            if (lines.Count != expected)
                failures.Add($"expected {expected} lines, found {lines.Count} ({expected - lines.Count} lost)");

            // --- 3. redaction survived concurrency --------------------------
            if (text.Contains(SubjectSecret, StringComparison.Ordinal))
                failures.Add("SUBJECT LEAKED: a Subject header reached the log unredacted");

            if (text.Contains(BodySecret, StringComparison.Ordinal))
                failures.Add("BODY LEAKED: message body content reached the log unredacted");

            var redactions = lines.Count(l => l.EndsWith("C: [REDACTED BODY]", StringComparison.Ordinal));
            if (redactions != Sessions)
                failures.Add($"expected {Sessions} [REDACTED BODY] markers, found {redactions}");

            var subjects = lines.Count(l => l.EndsWith("C: Subject: [REDACTED]", StringComparison.Ordinal));
            if (subjects != Sessions)
                failures.Add($"expected {Sessions} redacted Subject lines, found {subjects}");

            try { Directory.Delete(dir, true); } catch { /* best effort */ }

            if (failures.Count > 0)
            {
                Console.WriteLine();
                Console.WriteLine("FAIL");
                foreach (var f in failures) Console.WriteLine("  " + f);
                return 1;
            }

            Console.WriteLine();
            Console.WriteLine($"PASS: {lines.Count} lines, none torn, none lost, redaction intact.");
            return 0;
        }

        // One SMTP conversation. The chunk boundaries deliberately do not line
        // up with line boundaries, so the buffering path is exercised too.
        private static void RunSession(string path, int n)
        {
            using var log = new RedactingSmtpProtocolLogger(path, append: true);

            log.LogConnect(new Uri($"smtps://mail{n}.example.com:465/"));   // 2 lines

            Server(log, "220 mail.example.com ESMTP\r\n");                  // 1
            Client(log, "EHLO relay-" + n + "\r\n");                        // 1
            Server(log, "250-mail.example.com\r\n250 OK\r\n");              // 2
            Client(log, "MAIL FROM:<s" + n + "@example.com>\r\n");          // 1
            Server(log, "250 Sender OK\r\n");                               // 1
            Client(log, "DATA\r\n");                                        // 1
            Server(log, "354 Start input\r\n");                             // 1

            Client(log, "Subject: " + SubjectSecret + "\r\n");              // 1 -> [REDACTED]
            Client(log, "\r\n");                                            // 1 -> blank
            Client(log, BodySecret + " one\r\n" + BodySecret + " two\r\n"); // 1 -> [REDACTED BODY]
            Client(log, ".\r\n");                                           // 1

            log.LogDisconnect(new Uri($"smtps://mail{n}.example.com:465/")); // 2 lines
        }

        private static void Client(RedactingSmtpProtocolLogger l, string s)
        {
            var b = Encoding.ASCII.GetBytes(s);
            l.LogClient(b, 0, b.Length);
        }

        private static void Server(RedactingSmtpProtocolLogger l, string s)
        {
            var b = Encoding.ASCII.GetBytes(s);
            l.LogServer(b, 0, b.Length);
        }
    }
}
