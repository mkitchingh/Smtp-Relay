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

By default (`"AllowPartialDelivery": true`), if an upstream SMTP server rejects one or more `RCPT TO` recipients on a multi-recipient message while accepting at least one other recipient, the relay logs each rejected recipient as a warning and continues delivering the message to the accepted recipients. If **all** recipients are rejected, the relay still fails the message and returns `451` (temporary failure) for upstream `4xx` rejections or `554` (permanent failure) for upstream `5xx` rejections.

To enforce strict all-or-nothing delivery where any rejected recipient fails the entire message, uncheck **Allow partial delivery (skip rejected recipients)** in the Config GUI and click **Save**, or set it in `config.json`:

```json
{
  "SmartHost": "smtp.example.com",
  "SmartHostPort": 25,
  "AllowPartialDelivery": false
}
```

A config file that does not contain `AllowPartialDelivery` leaves it enabled (`true`), so existing installations and deployment templates work without changes.
