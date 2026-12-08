using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using MailKit.Net.Smtp;
using MailKit.Security;
using Microsoft.Extensions.Logging;
using MimeKit;
using SmtpServer;
using SmtpServer.Protocol;
using SmtpServer.Storage;
using SmtpResponse = SmtpServer.Protocol.SmtpResponse;

namespace SmtpRelay
{
    public sealed class MessageRelayStore : IMessageStore
    {
        private readonly Config _cfg;
        private readonly ILogger _log;

        // Represents MAIL FROM:<> — an empty reverse-path per RFC 5321
        private static readonly MailboxAddress EmptySender = new MailboxAddress(string.Empty, string.Empty);

        public MessageRelayStore(Config cfg, ILogger log)
        {
            _cfg = cfg;
            _log = log;
        }

        public async Task<SmtpResponse> SaveAsync(
            ISessionContext context,
            IMessageTransaction transaction,
            ReadOnlySequence<byte> buffer,
            CancellationToken cancellationToken)
        {
            var clientIp = GetClientIp(context) ?? "unknown";

            if (!_cfg.IsIPAllowed(clientIp))
            {
                _log.LogWarning("Rejected relay request from {IP}", clientIp);
                return new SmtpResponse(SmtpReplyCode.MailboxUnavailable, "Relay access denied");
            }

            try
            {
                await using var stream = new MemoryStream();
                foreach (var seg in buffer)
                    stream.Write(seg.Span);

                stream.Position = 0;
                var message = await MimeMessage.LoadAsync(stream, cancellationToken);

                var mode = _cfg.GetEffectiveSecurity();
                var socketOptions = mode switch
                {
                    OutboundSecurityMode.Smtps    => SecureSocketOptions.SslOnConnect,
                    OutboundSecurityMode.StartTls => SecureSocketOptions.StartTls,
                    _                             => SecureSocketOptions.None
                };

                _log.LogInformation(
                    "Connecting to {Host}:{Port} (Security=\"{Security}\", SocketOptions=\"{Options}\")",
                    _cfg.SmartHost,
                    _cfg.SmartHostPort,
                    mode,
                    socketOptions);

                RelaySmtpClient client;
                if (_cfg.EnableLogging)
                {
                    Directory.CreateDirectory(Config.SharedLogDir);
                    var protoPath = Path.Combine(Config.SharedLogDir, $"smtp-{DateTime.Now:yyyyMMdd}.log");

                    // IMPORTANT: do not open/append to the file separately.
                    // The protocol logger owns the file handle for the duration of the SMTP session.
                    var proto = new RedactingSmtpProtocolLogger(protoPath, append: true);

                    client = new RelaySmtpClient(proto, _cfg.AllowPartialDelivery, _log)
                    {
                        Timeout = Config.OutboundSmtpTimeoutMilliseconds
                    };
                }
                else
                {
                    client = new RelaySmtpClient(_cfg.AllowPartialDelivery, _log)
                    {
                        Timeout = Config.OutboundSmtpTimeoutMilliseconds
                    };
                }

                using (client)
                {
                    await SendWithClientAsync(client, message, transaction, socketOptions, cancellationToken);

                    if (client.RejectedRecipients.Count > 0)
                    {
                        _log.LogWarning(
                            "Relayed mail from {IP} with partial delivery: {Accepted} recipient(s) accepted, {Rejected} recipient(s) rejected",
                            clientIp,
                            client.AcceptedRecipientCount,
                            client.RejectedRecipients.Count);

                        // We accepted this message and delivered part of it, so we owe
                        // the originator a notification about the rest (RFC 5321 6.1).
                        // Sent before we answer the client so the notification is on its
                        // way before the sender is told the message was accepted.
                        // Never throws: a failed notification must not turn a message we
                        // already delivered into a failure the sender would retry.
                        await new DeliveryStatusNotifier(_cfg, _log).SendAsync(
                            message,
                            GetEnvelopeSender(transaction),
                            client.RejectedRecipients,
                            cancellationToken);
                    }
                    else
                    {
                        _log.LogInformation("Relayed mail from {IP}", clientIp);
                    }
                }

                return SmtpResponse.Ok;
            }
            catch (Exception ex)
            {
                _log.LogError(ex, "Relay failure");
                return GetRelayFailureResponse(ex);
            }
        }

        // Returns 451 (temporary failure) for timeouts, socket errors, and upstream 4xx responses so the sending client retries.
        // Returns 554 (permanent failure) for upstream 5xx rejections and all other errors.
        // Upstream status codes and messages are included in the response so senders can diagnose failures.
        // Contributed by mustinherit (Vincent) — github.com/mustinherit
        internal static SmtpResponse GetRelayFailureResponse(Exception exception)
        {
            if (exception is SmtpCommandException smtpEx)
            {
                var code = (int)smtpEx.StatusCode;
                var text = string.IsNullOrWhiteSpace(smtpEx.Message) ? string.Empty : smtpEx.Message.Trim();

                // 4xx: transient — return 451 so the sender retries.
                if (code >= 400 && code < 500)
                    return new SmtpResponse(SmtpReplyCode.Aborted,
                        $"Upstream temporary failure ({code}){(text.Length > 0 ? ": " + text : string.Empty)}");

                // 5xx: permanent — return 554 but include the upstream code and message.
                if (code >= 500)
                    return new SmtpResponse(SmtpReplyCode.TransactionFailed,
                        $"Upstream permanent failure ({code}){(text.Length > 0 ? ": " + text : string.Empty)}");
            }

            if (ContainsTimeoutException(exception))
                return new SmtpResponse(SmtpReplyCode.Aborted, "Relay operation timed out");

            // Socket errors (DNS failure, connection refused, network unreachable, etc.) are infrastructure
            // problems, not message problems — return 451 so the sender retries rather than bouncing.
            if (ContainsSocketException(exception))
                return new SmtpResponse(SmtpReplyCode.Aborted, "Relay connection failed, please retry");

            return SmtpResponse.TransactionFailed;
        }

        private static bool ContainsTimeoutException(Exception exception)
        {
            for (Exception? current = exception; current is not null; current = current.InnerException)
            {
                if (current is TimeoutException)
                    return true;
            }
            return false;
        }

        private static bool ContainsSocketException(Exception exception)
        {
            for (Exception? current = exception; current is not null; current = current.InnerException)
            {
                if (current is System.Net.Sockets.SocketException)
                    return true;
            }
            return false;
        }

        // Envelope sender (reverse-path) for the transaction. EmptySender gives
        // MAIL FROM:<>, which some senders legitimately use (Home Assistant
        // notifications, and any notification message per RFC 5321 4.5.5).
        private static MailboxAddress GetEnvelopeSender(IMessageTransaction transaction)
        {
            return string.IsNullOrWhiteSpace(transaction.From.User)
                ? EmptySender
                : new MailboxAddress(string.Empty, $"{transaction.From.User}@{transaction.From.Host}");
        }

        private async Task SendWithClientAsync(
            SmtpClient client,
            MimeMessage message,
            IMessageTransaction transaction,
            SecureSocketOptions socketOptions,
            CancellationToken cancellationToken)
        {
            await client.ConnectAsync(_cfg.SmartHost, _cfg.SmartHostPort, socketOptions, cancellationToken);

            if (!string.IsNullOrWhiteSpace(_cfg.Username))
                await client.AuthenticateAsync(_cfg.Username, _cfg.Password ?? string.Empty, cancellationToken);

            var sender = GetEnvelopeSender(transaction);

            var recipients = new List<MailboxAddress>();
            foreach (var recipient in transaction.To)
                recipients.Add(new MailboxAddress(string.Empty, $"{recipient.User}@{recipient.Host}"));

            await client.SendAsync(message, sender, recipients, cancellationToken);

            // Disconnect after the message has been accepted upstream. A timeout here
            // is logged as a warning only — the message was already delivered, so we
            // must not report failure (which would cause the sender to retry and
            // potentially produce a duplicate).
            try
            {
                await client.DisconnectAsync(true, cancellationToken);
            }
            catch (Exception ex) when (ContainsTimeoutException(ex))
            {
                _log.LogWarning(ex, "Timed out while disconnecting after the message was relayed");
            }
        }

        private static string? GetClientIp(ISessionContext ctx)
        {
            static bool IsReal(IPEndPoint ep) =>
                !ep.Address.Equals(IPAddress.Any) && !ep.Address.Equals(IPAddress.IPv6Any);

            const BindingFlags BF = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

            foreach (var p in ctx.GetType().GetProperties(BF))
            {
                if (typeof(EndPoint).IsAssignableFrom(p.PropertyType) &&
                    p.GetValue(ctx) is IPEndPoint ep && IsReal(ep))
                    return ep.Address.ToString();
            }

            if (ctx.Properties.TryGetValue("RemoteEndPoint", out var o1) && o1 is IPEndPoint ep1 && IsReal(ep1))
                return ep1.Address.ToString();

            if (ctx.Properties.TryGetValue("SessionRemoteEndPoint", out var o2) && o2 is IPEndPoint ep2 && IsReal(ep2))
                return ep2.Address.ToString();

            foreach (var v in ctx.Properties.Values)
            {
                if (v is IPEndPoint ep3 && IsReal(ep3))
                    return ep3.Address.ToString();

                if (v is EndPoint ep4 && ep4 is IPEndPoint ipEp && IsReal(ipEp))
                    return ipEp.Address.ToString();

                if (v is string s && IPAddress.TryParse(s, out var ip) && IsReal(new IPEndPoint(ip, 0)))
                    return ip.ToString();
            }

            return null;
        }
    }
}
