using System;
using System.Collections.Generic;
using MailKit;
using MailKit.Net.Smtp;
using Microsoft.Extensions.Logging;
using MimeKit;

namespace SmtpRelay
{
    internal sealed record RejectedRecipient(
        MailboxAddress Mailbox,
        SmtpStatusCode StatusCode,
        string Response);

    internal sealed class RelaySmtpClient : SmtpClient
    {
        private readonly bool _allowPartialDelivery;
        private readonly ILogger _log;
        private readonly List<RejectedRecipient> _rejectedRecipients = new();

        public int AcceptedRecipientCount { get; private set; }
        public IReadOnlyList<RejectedRecipient> RejectedRecipients => _rejectedRecipients;

        public RelaySmtpClient(bool allowPartialDelivery, ILogger log)
        {
            _allowPartialDelivery = allowPartialDelivery;
            _log = log ?? throw new ArgumentNullException(nameof(log));
        }

        public RelaySmtpClient(IProtocolLogger protocolLogger, bool allowPartialDelivery, ILogger log)
            : base(protocolLogger)
        {
            _allowPartialDelivery = allowPartialDelivery;
            _log = log ?? throw new ArgumentNullException(nameof(log));
        }

        protected override void OnSenderAccepted(MimeMessage message, MailboxAddress mailbox, SmtpResponse response)
        {
            AcceptedRecipientCount = 0;
            _rejectedRecipients.Clear();
            base.OnSenderAccepted(message, mailbox, response);
        }

        protected override void OnRecipientAccepted(MimeMessage message, MailboxAddress mailbox, SmtpResponse response)
        {
            AcceptedRecipientCount++;
            base.OnRecipientAccepted(message, mailbox, response);
        }

        protected override void OnRecipientNotAccepted(MimeMessage message, MailboxAddress mailbox, SmtpResponse response)
        {
            // In strict mode, preserve MailKit's default all-or-nothing behavior.
            // Also never swallow 421 (ServiceNotAvailable): per RFC 5321, the server is
            // closing the transmission channel, so further commands cannot succeed and
            // propagating 421 preserves 451 retry semantics for the sender.
            if (!_allowPartialDelivery || response.StatusCode == SmtpStatusCode.ServiceNotAvailable)
            {
                base.OnRecipientNotAccepted(message, mailbox, response);
                return;
            }

            var text = string.IsNullOrWhiteSpace(response.Response)
                ? string.Empty
                : response.Response.Trim();

            _rejectedRecipients.Add(new RejectedRecipient(mailbox, response.StatusCode, text));

            _log.LogWarning(
                "Upstream server rejected recipient {Recipient} ({StatusCode}: {Response})",
                mailbox.Address,
                (int)response.StatusCode,
                text);
        }

        protected override void OnNoRecipientsAccepted(MimeMessage message)
        {
            if (_rejectedRecipients.Count == 0)
            {
                throw new SmtpCommandException(
                    SmtpErrorCode.RecipientNotAccepted,
                    SmtpStatusCode.TransactionFailed,
                    "No recipients were accepted by the upstream SMTP server.");
            }

            // If any rejection was transient (4xx), prefer a 4xx status so
            // MessageRelayStore.GetRelayFailureResponse returns 451 and the
            // sending client retries instead of permanently dropping the mail.
            var chosen = _rejectedRecipients[0];
            foreach (var rejected in _rejectedRecipients)
            {
                var code = (int)rejected.StatusCode;
                if (code >= 400 && code < 500)
                {
                    chosen = rejected;
                    break;
                }
            }

            string errorMessage;
            if (_rejectedRecipients.Count == 1)
            {
                errorMessage = chosen.Response.Length > 0
                    ? chosen.Response
                    : $"Recipient {chosen.Mailbox.Address} was rejected by the upstream SMTP server.";
            }
            else
            {
                errorMessage = chosen.Response.Length > 0
                    ? $"All {_rejectedRecipients.Count} recipients were rejected. {chosen.Response}"
                    : $"All {_rejectedRecipients.Count} recipients were rejected by the upstream SMTP server.";
            }

            throw new SmtpCommandException(
                SmtpErrorCode.RecipientNotAccepted,
                chosen.StatusCode,
                chosen.Mailbox,
                errorMessage);
        }
    }
}
