using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using MailKit;

namespace SmtpRelay
{
    internal sealed class RedactingSmtpProtocolLogger : IProtocolLogger, IDisposable
    {
        private sealed class DummyDetector : IAuthenticationSecretDetector
        {
            public bool IsSecret(string text) => false;

            public IList<AuthenticationSecret> DetectSecrets(byte[] buffer, int offset, int count)
            {
                return Array.Empty<AuthenticationSecret>();
            }
        }

        // One writer for the whole process, shared by every session.
        //
        // Each instance used to open its own FileStream on the same dated file
        // and guard it with a per-instance lock, which serialised nothing between
        // concurrent sessions. FileMode.Append fixes the write position when the
        // handle is opened, so two sessions relaying at once wrote over each
        // other: lines came out torn and some were lost entirely (issue #37).
        //
        // The per-session state below (the DATA tracking and chunk buffers) stays
        // per-instance on purpose. It is what decides whether a line is written
        // verbatim or replaced with [REDACTED BODY], so sharing it across
        // sessions would leak message bodies into the log.
        // Writes are serialised process-wide and the file is opened, appended to
        // and closed for each line. Holding one handle open for the life of the
        // service would be fewer syscalls, but it would also mean the retention
        // purge could no longer delete the file it is holding, and it would add
        // a midnight-rollover path that does not otherwise need to exist. The
        // handle lifetime here stays close to what it was before.
        private static readonly object FileLock = new();

        // Honours append:false exactly once per path, so a caller that asks for
        // a fresh file still gets one without every line truncating it.
        private static readonly HashSet<string> Truncated =
            new(StringComparer.OrdinalIgnoreCase);

        private readonly string _filePath;
        private readonly bool _append;
        private bool _disposed;

        private readonly StringBuilder _clientBuf = new();
        private readonly StringBuilder _serverBuf = new();

        private bool _sawData;
        private bool _inData;
        private bool _pastBlankLine;
        private bool _wroteBodyRedaction;

        public IAuthenticationSecretDetector AuthenticationSecretDetector { get; set; } = new DummyDetector();

        public RedactingSmtpProtocolLogger(string filePath, bool append = true)
        {
            // The file is opened lazily on the first write. Opening it here meant
            // a logging problem (locked file, full disk, permissions) threw out of
            // the constructor, inside the relay's try block, and the message was
            // rejected. Logging must never decide whether mail gets delivered.
            _filePath = filePath;
            _append = append;
        }

        public void LogConnect(Uri uri)
        {
            WriteLine("-------------------------------------");
            WriteLine($"CONNECT {uri}");
        }

        public void LogClient(byte[] buffer, int offset, int count)
        {
            if (count <= 0) return;
            var text = Encoding.ASCII.GetString(buffer, offset, count);
            ProcessChunk(text, isClient: true);
        }

        public void LogServer(byte[] buffer, int offset, int count)
        {
            if (count <= 0) return;
            var text = Encoding.ASCII.GetString(buffer, offset, count);
            ProcessChunk(text, isClient: false);
        }

        public void LogDisconnect(Uri uri)
        {
            WriteLine($"DISCONNECT {uri}");
            WriteLine("-------------------------------------");
        }

        private void ProcessChunk(string chunk, bool isClient)
        {
            var sb = isClient ? _clientBuf : _serverBuf;
            sb.Append(chunk);

            while (true)
            {
                var s = sb.ToString();
                var idx = s.IndexOf('\n');
                if (idx < 0) break;

                var line = s.Substring(0, idx + 1);
                sb.Clear();
                sb.Append(s.Substring(idx + 1));

                HandleLine(line, isClient);
            }
        }

        private void HandleLine(string rawLine, bool isClient)
        {
            var line = rawLine.TrimEnd('\r', '\n');

            if (isClient)
            {
                if (!_inData && line.Equals("DATA", StringComparison.OrdinalIgnoreCase))
                {
                    _sawData = true;
                    WriteLine("C: DATA");
                    return;
                }

                if (_inData)
                {
                    if (line == ".")
                    {
                        WriteLine("C: .");
                        ExitData();
                        return;
                    }

                    // headers until blank line
                    if (!_pastBlankLine)
                    {
                        if (line.StartsWith("Subject:", StringComparison.OrdinalIgnoreCase))
                            WriteLine("C: Subject: [REDACTED]");
                        else
                            WriteLine("C: " + line);

                        if (line.Length == 0)
                            _pastBlankLine = true;

                        return;
                    }

                    // body redaction
                    if (!_wroteBodyRedaction)
                    {
                        WriteLine("C: [REDACTED BODY]");
                        _wroteBodyRedaction = true;
                    }

                    return;
                }

                WriteLine("C: " + line);
                return;
            }

            // server
            WriteLine("S: " + line);

            // enter DATA mode after server 354
            if (_sawData && !_inData && line.StartsWith("354", StringComparison.Ordinal))
                EnterData();
        }

        private void EnterData()
        {
            _inData = true;
            _sawData = false;
            _pastBlankLine = false;
            _wroteBodyRedaction = false;
        }

        private void ExitData()
        {
            _inData = false;
            _sawData = false;
            _pastBlankLine = false;
            _wroteBodyRedaction = false;
        }

        private void WriteLine(string msg)
        {
            if (_disposed) return;
            WriteShared(_filePath, _append, $"[{DateTime.Now:HH:mm:ss}] {msg}");
        }

        // Serialises every write in the process. One lock, one line at a time,
        // so no two sessions can ever be mid-write on the same file.
        private static void WriteShared(string path, bool append, string line)
        {
            lock (FileLock)
            {
                try
                {
                    var dir = Path.GetDirectoryName(path);
                    if (!string.IsNullOrEmpty(dir))
                        Directory.CreateDirectory(dir);

                    var mode = (!append && Truncated.Add(path))
                        ? FileMode.Create
                        : FileMode.Append;

                    using var stream = new FileStream(
                        path, mode, FileAccess.Write,
                        FileShare.ReadWrite | FileShare.Delete);

                    using var writer = new StreamWriter(stream, Encoding.UTF8);
                    writer.WriteLine(line);
                }
                catch
                {
                    // A logging failure must never reach the relay and decide
                    // whether mail gets delivered. Drop the line and carry on;
                    // the next one retries from scratch.
                }
            }
        }

        // Nothing to release: each line opens and closes its own handle, so one
        // session finishing never disturbs another that is still writing.
        public void Dispose()
        {
            _disposed = true;
        }
    }
}