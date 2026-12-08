# Windows SMTP Relay Service
Microsoft removed the built in SMTP relay server from Windows. This is a replacement.

Every other option I could find was no longer developed, overkill, or lacking features unless you used the paid version. 

It is actively being developed and I will always try to keep it up to to date with current technologies.

Config GUI shown below. All options are pretty basic and self explanatory. Service will continue to run when the GUI is closed.
GUI will launch after install. It may take a few seconds while Windows scans it for the first time. Start menu shortcut is named SMTP Relay Config.

This app does not phone home. No telemetry, and no external connections of any kind beyond relaying your mail, with one optional exception.

If **Check for updates automatically** is ticked in the Config GUI, the GUI asks GitHub's public releases API whether a newer version exists. It is a single anonymous request to `api.github.com`, it sends nothing about you or your configuration, and it only happens while the Config window is open. The service itself never contacts anything but your mail host. Nothing is ever downloaded or installed for you: if an update exists you are told, and you decide. Untick the box to switch it off entirely, or use **Check for Update Now** to check only when you ask.

Current release: [https://github.com/mkitchingh/Smtp-Relay/releases/latest/download/SmtpRelaySetup.exe](https://github.com/mkitchingh/Smtp-Relay/releases/latest/download/SmtpRelaySetup.exe)

**You may see Windows Defender or Unknown Publisher messages when you install. I'd prefer not to pay the code signing certificate cost, but I will if it causes a problem for people.**

<img width="909" height="794" alt="SMTP Relay Configuration GUI showing the update check options" src="docs/smtp-relay-config.png" />

## Silent / Unattended Installation

The installer supports a `/SILENT` flag and an optional `/config=` parameter for automated or mass deployment.

**Basic silent install** (GUI launches after install to complete configuration):
```
SmtpRelaySetup.exe /SILENT
```

**Silent install with a pre-built config file** (GUI will not launch):
```
SmtpRelaySetup.exe /SILENT /config="C:\path\to\config.json"
```

The config file is the same `config.json` the service uses at runtime. Take one from an existing installation at `C:\Program Files\SMTP Relay\config.json` and use it as a template for deployment.

`/config=` accepts a relative path as well as an absolute one. A relative path is looked for in the current directory, then beside the installer, then in the installer's parent folder, so deployment layouts like this work as written:

```
cd C:\deploy
assets\SmtpRelaySetup.exe /SILENT /config="assets\config.json"
```

If the file cannot be found, Setup stops instead of installing with no configuration. Under `/SILENT` it reports through the exit code and the `/LOG=` file rather than showing a dialog, so an unattended deployment never blocks on a prompt.

### Turning the update check off across a fleet

The update check is a setting in `config.json`, so a deployment template can ship it switched off and users will not see update prompts:

```json
{
  "SmartHost": "smtp.example.com",
  "SmartHostPort": 587,
  "CheckForUpdatesAutomatically": false
}
```

A config file that does not contain the setting at all leaves it enabled, so existing deployment templates keep working unchanged.

### Partial delivery (rejected recipients)

**Off by default.** If the upstream server rejects any `RCPT TO` recipient, the whole message is rejected and the sending application is told it failed on its own SMTP session: `451` for an upstream `4xx`, `554` for a `5xx`. Nobody receives the message, but the sender always finds out. This is how the relay has always behaved and it does not change when you upgrade.

Turning partial delivery on changes that trade-off. The message is delivered to the recipients the upstream server accepted, and a delivery status notification naming the rejected recipients is sent back to the address the message came from.

Enable it by ticking **Allow partial delivery (skip rejected recipients)** in the Config GUI, or in `config.json`:

```json
{
  "SmartHost": "smtp.example.com",
  "SmartHostPort": 25,
  "AllowPartialDelivery": true,
  "FailureNotificationAddress": "postmaster@example.com"
}
```

A config file without the key leaves it off, so existing installations and deployment templates are unaffected.

**Read this before enabling it.** Once the relay delivers part of a message it has taken responsibility for the whole thing, and some of what the sender used to learn in-band now arrives by other means, or not at all:

- The sending application receives a success response. It is **not** told that some recipients failed. That information goes to the message's envelope sender instead.
- This relay does not queue mail. The notification is attempted once. If it cannot be delivered it is written to the log and discarded, which is what any MTA does with an undeliverable bounce.
- Devices such as copiers and scanners often send from addresses that cannot receive mail. Set **Failure notifications to** so those failures still reach somebody. It receives its own copy of every notification, sent as a separate message so a dead sender address cannot stop it arriving. Leave it blank to notify only the sender, in which case the log is the only record.
- A message that arrives with a null reverse-path (`MAIL FROM:<>`) never gets a notification sent back to the sender, per RFC 1123 5.3.3. That is what stops two relays bouncing at each other indefinitely. The failure notification address, if set, is still told.

If **all** recipients are rejected, the message fails exactly as it does with partial delivery off, and no notification is generated because nothing was delivered.

### Logging

Protocol logging writes the full SMTP conversation to
`C:\Program Files\SMTP Relay\logs\smtp-YYYYMMDD.log`, and the service's own
events to `app-YYYYMMDD.log`. Both are pruned on startup and daily at 02:00
according to **Days Kept**.

Credentials are never written. The `AUTH` argument and any continuation lines
are replaced with `[REDACTED]`, leaving the mechanism visible because it is
useful for diagnosis and is not a secret:

```
[16:12:04 #0007] C: AUTH PLAIN [REDACTED]
[16:12:04 #0007] S: 235 2.7.0 Accepted
```

Message subjects and bodies are redacted too, so a protocol log can be
attached to a bug report without leaking mail contents.

> **Upgrading from 1.5.8 or earlier:** those versions wrote the `AUTH`
> credential to the protocol log in full. If you have ever run with logging
> enabled, treat your smart host password as disclosed: change it, and delete
> the old `smtp-*.log` files.

Each line carries the session it belongs to, so one conversation can be pulled
out of a busy log even when many are running at once:

```powershell
Select-String -Path "C:\Program Files\SMTP Relay\logs\smtp-20261208.log" -Pattern '#0007'
```
