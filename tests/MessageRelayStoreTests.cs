using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MailKit.Net.Smtp;
using Microsoft.Extensions.Logging;
using SmtpRelay;
using SmtpServer;
using SmtpServer.Authentication;
using SmtpServer.IO;
using SmtpServer.Mail;
using SmtpServer.Net;
using SmtpServer.Protocol;
using Xunit;
using SmtpResponse = SmtpServer.Protocol.SmtpResponse;

namespace Tests
{
    public class MessageRelayStoreTests
    {
        [Fact]
        public void GetRelayFailureResponse_ReturnsTemporaryFailure_ForDirectTimeout()
        {
            var exception = new TimeoutException("Operation timed out");

            var response = MessageRelayStore.GetRelayFailureResponse(exception);

            Assert.Equal(SmtpReplyCode.Aborted, response.ReplyCode);
            Assert.Equal("Relay operation timed out", response.Message);
        }

        [Fact]
        public void GetRelayFailureResponse_ReturnsTemporaryFailure_ForWrappedTimeout()
        {
            var exception = new IOException(
                "The read operation failed, see inner exception.",
                new TimeoutException(
                    "Operation timed out",
                    new TaskCanceledException("A task was canceled.")));

            var response = MessageRelayStore.GetRelayFailureResponse(exception);

            Assert.Equal(SmtpReplyCode.Aborted, response.ReplyCode);
            Assert.Equal("Relay operation timed out", response.Message);
        }

        [Fact]
        public void GetRelayFailureResponse_ReturnsPermanentFailure_ForOtherErrors()
        {
            var response = MessageRelayStore.GetRelayFailureResponse(new IOException("Relay failed"));

            Assert.Equal(SmtpReplyCode.TransactionFailed, response.ReplyCode);
        }

        [Fact]
        public void GetRelayFailureResponse_ReturnsTemporaryFailure_ForUpstream4xxResponse()
        {
            var exception = new SmtpCommandException(SmtpErrorCode.RecipientNotAccepted,
                SmtpStatusCode.ServiceNotAvailable, "Upstream 4xx");

            var response = MessageRelayStore.GetRelayFailureResponse(exception);

            Assert.Equal(SmtpReplyCode.Aborted, response.ReplyCode);
            Assert.Contains("421", response.Message);
        }

        [Fact]
        public void GetRelayFailureResponse_ReturnsTemporaryFailure_ForSocketException()
        {
            var exception = new SocketException(11001); // No such host is known

            var response = MessageRelayStore.GetRelayFailureResponse(exception);

            Assert.Equal(SmtpReplyCode.Aborted, response.ReplyCode);
            Assert.Contains("retry", response.Message, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public void GetRelayFailureResponse_ReturnsTemporaryFailure_ForWrappedSocketException()
        {
            var exception = new IOException(
                "Network error",
                new SocketException(10061)); // Connection refused

            var response = MessageRelayStore.GetRelayFailureResponse(exception);

            Assert.Equal(SmtpReplyCode.Aborted, response.ReplyCode);
        }

        [Fact]
        public void GetRelayFailureResponse_ReturnsPermanentFailure_WithUpstreamDetails_For5xxResponse()
        {
            var exception = new SmtpCommandException(SmtpErrorCode.MessageNotAccepted,
                SmtpStatusCode.MailboxUnavailable, "5.7.1 Message Rejected");

            var response = MessageRelayStore.GetRelayFailureResponse(exception);

            Assert.Equal(SmtpReplyCode.TransactionFailed, response.ReplyCode);
            Assert.Contains("550", response.Message);
            Assert.Contains("5.7.1 Message Rejected", response.Message);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task SaveAsync_PartialDeliveryEnabled_DeliversToAcceptedRecipientsAndLogsWarnings(bool advertisePipelining)
        {
            await using var upstream = new FakeUpstreamSmtpServer(
                advertisePipelining,
                rcpt => rcpt.Equals("bad@example.com", StringComparison.OrdinalIgnoreCase)
                    ? (550, "5.4.1 Recipient address rejected: Access denied")
                    : (250, "2.1.5 Recipient OK"));

            var logger = new TestLogger();
            var cfg = CreateTestConfig(upstream.Port, allowPartialDelivery: true);
            var store = new MessageRelayStore(cfg, logger);

            var response = await RelaySampleMessageAsync(
                store,
                "sender@example.com",
                new[] { "good1@example.com", "bad@example.com", "good2@example.com" });

            Assert.Equal(SmtpReplyCode.Ok, response.ReplyCode);
            Assert.True(upstream.DataReceived);
            Assert.False(upstream.ResetReceived);
            Assert.Equal(new[] { "good1@example.com", "good2@example.com" }, upstream.AcceptedRecipients);
            Assert.Equal(new[] { "bad@example.com" }, upstream.RejectedRecipients);
            Assert.Contains("Hello partial delivery", upstream.ReceivedBody);

            Assert.Contains(logger.Entries, e =>
                e.Level == LogLevel.Warning &&
                e.Message.Contains("bad@example.com") &&
                e.Message.Contains("550"));

            Assert.Contains(logger.Entries, e =>
                e.Level == LogLevel.Warning &&
                e.Message.Contains("partial delivery", StringComparison.OrdinalIgnoreCase) &&
                e.Message.Contains("2 recipient(s) accepted") &&
                e.Message.Contains("1 recipient(s) rejected"));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task SaveAsync_PartialDeliveryDisabled_FailsEntireMessageOnRejectedRecipient(bool advertisePipelining)
        {
            await using var upstream = new FakeUpstreamSmtpServer(
                advertisePipelining,
                rcpt => rcpt.Equals("bad@example.com", StringComparison.OrdinalIgnoreCase)
                    ? (550, "5.4.1 Recipient address rejected: Access denied")
                    : (250, "2.1.5 Recipient OK"));

            var logger = new TestLogger();
            var cfg = CreateTestConfig(upstream.Port, allowPartialDelivery: false);
            var store = new MessageRelayStore(cfg, logger);

            var response = await RelaySampleMessageAsync(
                store,
                "sender@example.com",
                new[] { "good1@example.com", "bad@example.com", "good2@example.com" });

            Assert.Equal(SmtpReplyCode.TransactionFailed, response.ReplyCode);
            Assert.Contains("550", response.Message);
            Assert.Contains("5.4.1 Recipient address rejected", response.Message);
            Assert.False(upstream.DataReceived);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task SaveAsync_PartialDeliveryEnabled_AllRecipientsRejectedWith5xx_Returns554(bool advertisePipelining)
        {
            await using var upstream = new FakeUpstreamSmtpServer(
                advertisePipelining,
                _ => (550, "5.4.1 Recipient address rejected: Access denied"));

            var logger = new TestLogger();
            var cfg = CreateTestConfig(upstream.Port, allowPartialDelivery: true);
            var store = new MessageRelayStore(cfg, logger);

            var response = await RelaySampleMessageAsync(
                store,
                "sender@example.com",
                new[] { "bad1@example.com", "bad2@example.com" });

            Assert.Equal(SmtpReplyCode.TransactionFailed, response.ReplyCode);
            Assert.Contains("550", response.Message);
            Assert.Contains("5.4.1 Recipient address rejected", response.Message);
            Assert.False(upstream.DataReceived);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task SaveAsync_PartialDeliveryEnabled_AllRecipientsRejectedWith4xx_Returns451(bool advertisePipelining)
        {
            await using var upstream = new FakeUpstreamSmtpServer(
                advertisePipelining,
                _ => (450, "4.2.0 Mailbox temporarily unavailable"));

            var logger = new TestLogger();
            var cfg = CreateTestConfig(upstream.Port, allowPartialDelivery: true);
            var store = new MessageRelayStore(cfg, logger);

            var response = await RelaySampleMessageAsync(
                store,
                "sender@example.com",
                new[] { "temp1@example.com", "temp2@example.com" });

            Assert.Equal(SmtpReplyCode.Aborted, response.ReplyCode);
            Assert.Contains("450", response.Message);
            Assert.Contains("Mailbox temporarily unavailable", response.Message);
            Assert.False(upstream.DataReceived);
        }

        [Fact]
        public async Task SaveAsync_PartialDeliveryEnabled_AllRecipientsRejectedMixed5xxAnd4xx_Preserves451ForRetry()
        {
            await using var upstream = new FakeUpstreamSmtpServer(
                advertisePipelining: true,
                rcpt => rcpt.Equals("perm@example.com", StringComparison.OrdinalIgnoreCase)
                    ? (550, "5.1.1 User unknown")
                    : (450, "4.2.1 Try again later"));

            var logger = new TestLogger();
            var cfg = CreateTestConfig(upstream.Port, allowPartialDelivery: true);
            var store = new MessageRelayStore(cfg, logger);

            var response = await RelaySampleMessageAsync(
                store,
                "sender@example.com",
                new[] { "perm@example.com", "temp@example.com" });

            Assert.Equal(SmtpReplyCode.Aborted, response.ReplyCode);
            Assert.Contains("450", response.Message);
            Assert.Contains("Try again later", response.Message);
            Assert.False(upstream.DataReceived);
        }

        [Fact]
        public async Task SaveAsync_PartialDeliveryEnabled_SingleRecipientRejectedWith550_Returns554()
        {
            await using var upstream = new FakeUpstreamSmtpServer(
                advertisePipelining: false,
                _ => (550, "5.1.1 User unknown"));

            var logger = new TestLogger();
            var cfg = CreateTestConfig(upstream.Port, allowPartialDelivery: true);
            var store = new MessageRelayStore(cfg, logger);

            var response = await RelaySampleMessageAsync(
                store,
                "sender@example.com",
                new[] { "nobody@example.com" });

            Assert.Equal(SmtpReplyCode.TransactionFailed, response.ReplyCode);
            Assert.Contains("550", response.Message);
            Assert.Contains("5.1.1 User unknown", response.Message);
            Assert.False(upstream.DataReceived);
        }

        [Fact]
        public async Task SaveAsync_PartialDeliveryEnabled_AllRecipientsAccepted_LogsNormalInformation()
        {
            await using var upstream = new FakeUpstreamSmtpServer(
                advertisePipelining: true,
                _ => (250, "2.1.5 Recipient OK"));

            var logger = new TestLogger();
            var cfg = CreateTestConfig(upstream.Port, allowPartialDelivery: true);
            var store = new MessageRelayStore(cfg, logger);

            var response = await RelaySampleMessageAsync(
                store,
                "sender@example.com",
                new[] { "good1@example.com", "good2@example.com" });

            Assert.Equal(SmtpReplyCode.Ok, response.ReplyCode);
            Assert.True(upstream.DataReceived);
            Assert.Equal(new[] { "good1@example.com", "good2@example.com" }, upstream.AcceptedRecipients);
            Assert.DoesNotContain(logger.Entries, e => e.Level == LogLevel.Warning);
            Assert.Contains(logger.Entries, e =>
                e.Level == LogLevel.Information &&
                e.Message.Contains("Relayed mail from"));
        }

        [Fact]
        public async Task SaveAsync_PartialDeliveryEnabled_Upstream421OnRcpt_Returns451()
        {
            await using var upstream = new FakeUpstreamSmtpServer(
                advertisePipelining: false,
                rcpt => rcpt.Equals("drop@example.com", StringComparison.OrdinalIgnoreCase)
                    ? (421, "4.7.0 Closing connection due to throttling")
                    : (250, "2.1.5 Recipient OK"),
                closeAfter421: true);

            var logger = new TestLogger();
            var cfg = CreateTestConfig(upstream.Port, allowPartialDelivery: true);
            var store = new MessageRelayStore(cfg, logger);

            var response = await RelaySampleMessageAsync(
                store,
                "sender@example.com",
                new[] { "good@example.com", "drop@example.com" });

            Assert.Equal(SmtpReplyCode.Aborted, response.ReplyCode);
            Assert.Contains("421", response.Message);
            Assert.False(upstream.DataReceived);
        }

        [Fact]
        public async Task SaveAsync_PartialDeliveryEnabled_WithProtocolLoggingAnd50RecipientsPipelined_DeliversTo49Valid()
        {
            var recipients = Enumerable.Range(1, 50)
                .Select(i => i == 42 ? "invalid42@example.com" : $"valid{i}@example.com")
                .ToList();

            await using var upstream = new FakeUpstreamSmtpServer(
                advertisePipelining: true,
                rcpt => rcpt.Equals("invalid42@example.com", StringComparison.OrdinalIgnoreCase)
                    ? (550, "5.4.1 Recipient address rejected: Access denied")
                    : (250, "2.1.5 Recipient OK"));

            var logger = new TestLogger();
            var cfg = CreateTestConfig(upstream.Port, allowPartialDelivery: true);
            cfg.EnableLogging = true;
            var store = new MessageRelayStore(cfg, logger);

            var logPath = Path.Combine(Config.SharedLogDir, $"smtp-{DateTime.Now:yyyyMMdd}.log");
            var logDirExisted = Directory.Exists(Config.SharedLogDir);
            var logFileExisted = File.Exists(logPath);

            try
            {
                var response = await RelaySampleMessageAsync(store, "sender@example.com", recipients);

                Assert.Equal(SmtpReplyCode.Ok, response.ReplyCode);
                Assert.True(upstream.DataReceived);
                Assert.False(upstream.ResetReceived);
                Assert.Equal(49, upstream.AcceptedRecipients.Count);
                Assert.Equal(new[] { "invalid42@example.com" }, upstream.RejectedRecipients);

                Assert.Contains(logger.Entries, e =>
                    e.Level == LogLevel.Warning &&
                    e.Message.Contains("49 recipient(s) accepted") &&
                    e.Message.Contains("1 recipient(s) rejected"));
            }
            finally
            {
                if (!logFileExisted && File.Exists(logPath))
                    File.Delete(logPath);
                if (!logDirExisted && Directory.Exists(Config.SharedLogDir) && !Directory.EnumerateFileSystemEntries(Config.SharedLogDir).Any())
                    Directory.Delete(Config.SharedLogDir);
            }
        }

        private static Config CreateTestConfig(int port, bool allowPartialDelivery) => new()
        {
            SmartHost = IPAddress.Loopback.ToString(),
            SmartHostPort = port,
            OutboundSecurity = OutboundSecurityMode.None,
            AllowAllIPs = true,
            EnableLogging = false,
            AllowPartialDelivery = allowPartialDelivery
        };

        private static async Task<SmtpResponse> RelaySampleMessageAsync(
            MessageRelayStore store,
            string from,
            IEnumerable<string> recipients)
        {
            var rawMessage =
                $"From: {from}\r\n" +
                $"To: {string.Join(", ", recipients)}\r\n" +
                "Subject: Test\r\n" +
                "\r\n" +
                "Hello partial delivery\r\n";

            var buffer = new ReadOnlySequence<byte>(Encoding.UTF8.GetBytes(rawMessage));
            var context = new FakeSessionContext(IPAddress.Loopback);
            var transaction = new FakeMessageTransaction(from, recipients);

            return await store.SaveAsync(context, transaction, buffer, CancellationToken.None);
        }

        private sealed class TestLogger : ILogger
        {
            public ConcurrentQueue<(LogLevel Level, string Message)> Entries { get; } = new();

            public IDisposable BeginScope<TState>(TState state) where TState : notnull => NullScope.Instance;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(
                LogLevel logLevel,
                EventId eventId,
                TState state,
                Exception exception,
                Func<TState, Exception, string> formatter)
            {
                Entries.Enqueue((logLevel, formatter(state, exception)));
            }

            private sealed class NullScope : IDisposable
            {
                public static readonly NullScope Instance = new();
                public void Dispose() { }
            }
        }

        private sealed class FakeSessionContext : ISessionContext
        {
            public FakeSessionContext(IPAddress remoteIp)
            {
                Properties["RemoteEndPoint"] = new IPEndPoint(remoteIp, 12345);
            }

            public event EventHandler<SmtpCommandEventArgs> CommandExecuting { add { } remove { } }
            public event EventHandler<SmtpCommandEventArgs> CommandExecuted { add { } remove { } }
            public event EventHandler<SmtpResponseExceptionEventArgs> ResponseException { add { } remove { } }
            public event EventHandler<EventArgs> SessionAuthenticated { add { } remove { } }

            public IServiceProvider ServiceProvider => null!;
            public ISmtpServerOptions ServerOptions => null!;
            public IEndpointDefinition EndpointDefinition => null!;
            public ISecurableDuplexPipe Pipe => null!;
            public AuthenticationContext Authentication => null!;
            public IDictionary<string, object> Properties { get; } = new Dictionary<string, object>();
        }

        private sealed class FakeMessageTransaction : IMessageTransaction
        {
            public FakeMessageTransaction(string from, IEnumerable<string> to)
            {
                From = new Mailbox(from);
                To = to.Select(address => (IMailbox)new Mailbox(address)).ToList();
            }

            public IMailbox From { get; set; }
            public IList<IMailbox> To { get; }
            public IReadOnlyDictionary<string, string> Parameters { get; } = new Dictionary<string, string>();
        }

        private sealed class FakeUpstreamSmtpServer : IAsyncDisposable
        {
            private readonly TcpListener _listener;
            private readonly CancellationTokenSource _cts = new();
            private readonly Task _acceptTask;
            private readonly bool _advertisePipelining;
            private readonly Func<string, (int Code, string Message)> _rcptHandler;
            private readonly bool _closeAfter421;

            public int Port { get; }
            public List<string> AcceptedRecipients { get; } = new();
            public List<string> RejectedRecipients { get; } = new();
            public bool DataReceived { get; private set; }
            public bool ResetReceived { get; private set; }
            public string ReceivedBody { get; private set; } = string.Empty;

            public FakeUpstreamSmtpServer(
                bool advertisePipelining,
                Func<string, (int Code, string Message)> rcptHandler,
                bool closeAfter421 = false)
            {
                _advertisePipelining = advertisePipelining;
                _rcptHandler = rcptHandler;
                _closeAfter421 = closeAfter421;

                _listener = new TcpListener(IPAddress.Loopback, 0);
                _listener.Start();
                Port = ((IPEndPoint)_listener.LocalEndpoint).Port;

                _acceptTask = Task.Run(() => RunAsync(_cts.Token));
            }

            private async Task RunAsync(CancellationToken ct)
            {
                try
                {
                    using var tcpClient = await _listener.AcceptTcpClientAsync(ct);
                    using var stream = tcpClient.GetStream();
                    using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
                    using var writer = new StreamWriter(stream, Encoding.ASCII, leaveOpen: true)
                    {
                        NewLine = "\r\n",
                        AutoFlush = true
                    };

                    await writer.WriteLineAsync("220 fake-upstream.test ESMTP");

                    while (!ct.IsCancellationRequested)
                    {
                        var line = await reader.ReadLineAsync(ct);
                        if (line == null) break;

                        if (line.StartsWith("EHLO", StringComparison.OrdinalIgnoreCase))
                        {
                            if (_advertisePipelining)
                            {
                                await writer.WriteLineAsync("250-fake-upstream.test");
                                await writer.WriteLineAsync("250-PIPELINING");
                                await writer.WriteLineAsync("250 8BITMIME");
                            }
                            else
                            {
                                await writer.WriteLineAsync("250-fake-upstream.test");
                                await writer.WriteLineAsync("250 8BITMIME");
                            }
                        }
                        else if (line.StartsWith("HELO", StringComparison.OrdinalIgnoreCase))
                        {
                            await writer.WriteLineAsync("250 fake-upstream.test");
                        }
                        else if (line.StartsWith("MAIL FROM:", StringComparison.OrdinalIgnoreCase))
                        {
                            await writer.WriteLineAsync("250 2.1.0 Sender OK");
                        }
                        else if (line.StartsWith("RCPT TO:", StringComparison.OrdinalIgnoreCase))
                        {
                            var rcpt = ExtractAddress(line);
                            var (code, message) = _rcptHandler(rcpt);
                            if (code >= 200 && code < 300)
                                AcceptedRecipients.Add(rcpt);
                            else
                                RejectedRecipients.Add(rcpt);

                            await writer.WriteLineAsync($"{code} {message}");

                            if (code == 421 && _closeAfter421)
                                break;
                        }
                        else if (line.Equals("DATA", StringComparison.OrdinalIgnoreCase))
                        {
                            DataReceived = true;
                            await writer.WriteLineAsync("354 Start mail input; end with <CRLF>.<CRLF>");

                            var sb = new StringBuilder();
                            while (true)
                            {
                                var dataLine = await reader.ReadLineAsync(ct);
                                if (dataLine == null || dataLine == ".")
                                    break;
                                sb.AppendLine(dataLine);
                            }

                            ReceivedBody = sb.ToString();
                            await writer.WriteLineAsync("250 2.0.0 OK");
                        }
                        else if (line.Equals("RSET", StringComparison.OrdinalIgnoreCase))
                        {
                            ResetReceived = true;
                            await writer.WriteLineAsync("250 2.0.0 Reset");
                        }
                        else if (line.Equals("QUIT", StringComparison.OrdinalIgnoreCase))
                        {
                            await writer.WriteLineAsync("221 2.0.0 Bye");
                            break;
                        }
                        else
                        {
                            await writer.WriteLineAsync("500 Command not recognized");
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                }
                catch (ObjectDisposedException)
                {
                }
                catch (IOException)
                {
                }
            }

            private static string ExtractAddress(string rcptLine)
            {
                var lt = rcptLine.IndexOf('<');
                var gt = rcptLine.IndexOf('>');
                if (lt >= 0 && gt > lt)
                    return rcptLine.Substring(lt + 1, gt - lt - 1).Trim();
                return rcptLine.Substring("RCPT TO:".Length).Trim();
            }

            public async ValueTask DisposeAsync()
            {
                _cts.Cancel();
                _listener.Stop();
                try { await _acceptTask; } catch { }
                _cts.Dispose();
            }
        }
    }
}
