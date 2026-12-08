using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MailKit.Net.Smtp;
using MailKit.Security;
using Microsoft.Extensions.Logging;
using MimeKit;
using MimeKit.Utils;

namespace SmtpRelay
{
    // Builds and sends a delivery status notification (RFC 3464) when partial
    // delivery leaves one or more recipients rejected.
    //
    // Why this exists: once we have accepted a message and delivered it to some
    // of its recipients, we have taken responsibility for it. RFC 5321 requires
    // that we tell the originator about the ones we could not deliver. Without
    // this, AllowPartialDelivery would quietly drop recipients and the sending
    // application would see nothing but a 250.
    //
    // This relay does not queue, so there is exactly one send attempt. If the
    // notification itself cannot be delivered it is logged and dropped, which is
    // where every MTA ends up with an undeliverable bounce anyway.
    internal sealed class DeliveryStatusNotifier
    {
        private readonly Config _cfg;
        private readonly ILogger _log;

        // Matches an enhanced status code such as 5.4.1 inside an SMTP response.
        private static readonly Regex EnhancedStatus =
            new(@"\b([245]\.\d{1,3}\.\d{1,3})\b", RegexOptions.Compiled);

        public DeliveryStatusNotifier(Config cfg, ILogger log)
        {
            _cfg = cfg;
            _log = log;
        }

        /// <summary>
        /// Sends a DSN to the original envelope sender listing the rejected
        /// recipients. Never throws: a notification failure must not change the
        /// outcome of a message we have already delivered.
        /// </summary>
        public async Task SendAsync(
            MimeMessage original,
            MailboxAddress envelopeSender,
            IReadOnlyList<RejectedRecipient> rejected,
            CancellationToken cancellationToken)
        {
            if (rejected == null || rejected.Count == 0)
                return;

            var addresses = new List<string>();

            // RFC 1123 5.3.3 and RFC 5321 4.5.5: a message with a null
            // reverse-path gets no notification, and notifications are
            // themselves sent with a null reverse-path. Between them that is
            // what stops two relays bouncing at each other forever.
            if (envelopeSender != null && !string.IsNullOrWhiteSpace(envelopeSender.Address))
            {
                addresses.Add(envelopeSender.Address);
            }
            else
            {
                _log.LogWarning(
                    "{Count} recipient(s) were rejected, but the message had a null reverse-path " +
                    "so the originator was not notified (RFC 1123 5.3.3). Rejected: {Recipients}",
                    rejected.Count,
                    string.Join(", ", RecipientAddresses(rejected)));
            }

            // The administrator's copy. Deliberately a separate message rather
            // than a second recipient on the same one: a sender address that
            // cannot receive mail must not stop this arriving.
            if (!string.IsNullOrWhiteSpace(_cfg.FailureNotificationAddress))
                addresses.Add(_cfg.FailureNotificationAddress.Trim());

            if (addresses.Count == 0)
            {
                _log.LogWarning(
                    "Nowhere to send a failure notification. Rejected recipients were: {Recipients}",
                    string.Join(", ", RecipientAddresses(rejected)));
                return;
            }

            try
            {
                var mode = _cfg.GetEffectiveSecurity();
                var socketOptions = mode switch
                {
                    OutboundSecurityMode.Smtps    => SecureSocketOptions.SslOnConnect,
                    OutboundSecurityMode.StartTls => SecureSocketOptions.StartTls,
                    _                             => SecureSocketOptions.None
                };

                // A plain SmtpClient on purpose. Partial delivery must never apply
                // to the notification itself: either it reaches the sender or it
                // does not, and there is nothing to partially deliver to.
                using var client = new SmtpClient
                {
                    Timeout = Config.OutboundSmtpTimeoutMilliseconds
                };

                await client.ConnectAsync(_cfg.SmartHost, _cfg.SmartHostPort, socketOptions, cancellationToken);

                if (!string.IsNullOrWhiteSpace(_cfg.Username))
                    await client.AuthenticateAsync(_cfg.Username, _cfg.Password ?? string.Empty, cancellationToken);

                foreach (var address in addresses)
                {
                    // Each recipient gets its own transaction. One failing must
                    // not take the other with it.
                    try
                    {
                        var dsn = Build(original, new MailboxAddress(string.Empty, address), rejected);

                        // MAIL FROM:<> so an undeliverable notification cannot bounce.
                        await client.SendAsync(
                            dsn,
                            new MailboxAddress(string.Empty, string.Empty),
                            new[] { new MailboxAddress(string.Empty, address) },
                            cancellationToken);

                        _log.LogInformation(
                            "Sent failure notification to {Address} for {Count} rejected recipient(s)",
                            address,
                            rejected.Count);
                    }
                    catch (Exception ex)
                    {
                        // One attempt, no queue. This is the double-bounce case:
                        // the notification is dropped and the rejected recipients
                        // survive only in this log line.
                        _log.LogError(
                            ex,
                            "Could not deliver the failure notification to {Address}. It has been dropped. " +
                            "Rejected recipients were: {Recipients}",
                            address,
                            string.Join(", ", RecipientAddresses(rejected)));
                    }
                }

                try { await client.DisconnectAsync(true, cancellationToken); } catch { /* already sent */ }
            }
            catch (Exception ex)
            {
                // Could not even reach the smart host, so none of them were sent.
                _log.LogError(
                    ex,
                    "Could not send failure notifications ({Addresses}). Rejected recipients were: {Recipients}",
                    string.Join(", ", addresses),
                    string.Join(", ", RecipientAddresses(rejected)));
            }
        }

        private MimeMessage Build(
            MimeMessage original,
            MailboxAddress envelopeSender,
            IReadOnlyList<RejectedRecipient> rejected)
        {
            var host = ReportingMta();

            var report = new MultipartReport("delivery-status");
            report.Add(new TextPart("plain") { Text = HumanReadable(original, rejected, host) });
            report.Add(PerRecipientStatus(rejected, host));

            var dsn = new MimeMessage
            {
                Subject = "Undelivered Mail Returned to Sender",
                Body = report
            };

            dsn.From.Add(new MailboxAddress("Mail Delivery System", $"postmaster@{host}"));
            dsn.To.Add(envelopeSender);

            // RFC 3834: mark it machine-generated so auto-responders stay quiet.
            dsn.Headers.Add("Auto-Submitted", "auto-replied");

            if (!string.IsNullOrWhiteSpace(original.MessageId))
                dsn.InReplyTo = original.MessageId;

            return dsn;
        }

        private static string HumanReadable(
            MimeMessage original,
            IReadOnlyList<RejectedRecipient> rejected,
            string host)
        {
            var sb = new StringBuilder();
            sb.AppendLine($"This is the mail system at {host}.");
            sb.AppendLine();
            sb.AppendLine("Your message could not be delivered to one or more recipients.");
            sb.AppendLine("It was delivered to the remaining recipients.");
            sb.AppendLine();
            sb.AppendLine("The following addresses were rejected by the upstream mail server:");
            sb.AppendLine();

            foreach (var r in rejected)
            {
                sb.AppendLine($"  <{r.Mailbox.Address}>");
                sb.AppendLine($"    upstream server said: {(int)r.StatusCode} {r.Response}");
                sb.AppendLine();
            }

            sb.AppendLine("No further delivery attempt will be made for those addresses.");
            sb.AppendLine();
            sb.AppendLine("----- Original message details -----");
            if (!string.IsNullOrWhiteSpace(original.Subject))
                sb.AppendLine($"Subject:    {original.Subject}");
            sb.AppendLine($"Date:       {original.Date:R}");
            if (!string.IsNullOrWhiteSpace(original.MessageId))
                sb.AppendLine($"Message-ID: <{original.MessageId}>");

            return sb.ToString();
        }

        private static MessageDeliveryStatus PerRecipientStatus(
            IReadOnlyList<RejectedRecipient> rejected,
            string host)
        {
            var status = new MessageDeliveryStatus();

            // First group describes the report itself, the rest describe one
            // recipient each. That ordering is required by RFC 3464.
            var perMessage = new HeaderList
            {
                { "Reporting-MTA", $"dns; {host}" },
                { "Arrival-Date", DateUtils.FormatDate(DateTimeOffset.Now) }
            };
            status.StatusGroups.Add(perMessage);

            foreach (var r in rejected)
            {
                var code = (int)r.StatusCode;
                var group = new HeaderList
                {
                    { "Final-Recipient", $"rfc822; {r.Mailbox.Address}" },
                    { "Action", code >= 400 && code < 500 ? "delayed" : "failed" },
                    { "Status", EnhancedFor(r) },
                    { "Diagnostic-Code", $"smtp; {code} {Flatten(r.Response)}" },
                    { "Remote-MTA", $"dns; {host}" }
                };
                status.StatusGroups.Add(group);
            }

            return status;
        }

        // Prefer the enhanced code the upstream actually sent (such as 5.4.1).
        // Fall back to a generic one derived from the reply code so the field is
        // always well-formed.
        private static string EnhancedFor(RejectedRecipient r)
        {
            var match = EnhancedStatus.Match(r.Response ?? string.Empty);
            if (match.Success)
                return match.Groups[1].Value;

            var code = (int)r.StatusCode;
            return code >= 400 && code < 500 ? "4.0.0" : "5.0.0";
        }

        // Diagnostic-Code is a single header, so the upstream text has to be
        // collapsed onto one line.
        private static string Flatten(string? text)
        {
            if (string.IsNullOrWhiteSpace(text)) return string.Empty;
            return Regex.Replace(text, @"\s+", " ").Trim();
        }

        private static IEnumerable<string> RecipientAddresses(IReadOnlyList<RejectedRecipient> rejected)
        {
            foreach (var r in rejected)
                yield return r.Mailbox.Address;
        }

        private static string ReportingMta()
        {
            try
            {
                var name = System.Net.Dns.GetHostName();
                return string.IsNullOrWhiteSpace(name) ? Environment.MachineName : name;
            }
            catch
            {
                return Environment.MachineName;
            }
        }
    }
}
