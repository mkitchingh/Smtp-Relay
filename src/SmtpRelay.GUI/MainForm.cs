using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.ServiceProcess;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows.Forms;
using Timer = System.Windows.Forms.Timer;

namespace SmtpRelay.GUI
{
    public partial class MainForm : Form
    {
        private const string ServiceName = "SMTPRelayService";
        private readonly Timer _statusTimer = new() { Interval = 5000 };
        private readonly Label _verLabel = new();

        /* ───────── update check (GUI only; built at runtime, no Designer edits) ───────── */
        private const string ReleasesApiUrl =
            "https://api.github.com/repos/mkitchingh/Smtp-Relay/releases/latest";
        private const string ReleasesPageUrl =
            "https://github.com/mkitchingh/Smtp-Relay/releases/latest";

        private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(10) };

        private readonly CheckBox  _chkAutoUpdate   = new();
        private readonly Button    _btnCheckUpdate  = new();
        private readonly LinkLabel _lnkUpdateStatus = new();
        // Re-checks once a day for a window that is left open; the check on
        // launch is what covers normal use.
        private readonly Timer _updateTimer = new() { Interval = 24 * 60 * 60 * 1000 };
        private string? _latestReleaseUrl;

        private Config _cfg = null!;

        // Runtime Outbound Security UI (no Designer edits)
        private FlowLayoutPanel _flpOutboundSecurity = null!;
        private Label _lblOutboundSecurity = null!;
        private RadioButton _rbSecNone = null!;
        private RadioButton _rbSecStartTls = null!;
        private RadioButton _rbSecSmtps = null!;

        // Runtime Partial Delivery UI (no Designer edits)
        private readonly Label _lblPartialDelivery = new();
        private readonly GroupBox _grpPartialDelivery = new();
        private readonly CheckBox _chkAllowPartialDelivery = new();
        private readonly Button _btnPartialDeliveryInfo = new();
        private readonly Label _lblFailureAddress = new();
        private readonly TextBox _txtFailureAddress = new();
        private readonly ToolTip _toolTip = new();

        private bool _loading;
        private bool _credentialsDirty;

        // Pending selections until the window handle exists (apply config; no defaults)
        private OutboundSecurityMode? _pendingSecuritySelection;
        private bool? _pendingAllowAllIpsSelection;

        public MainForm()
        {
            InitializeComponent();

            BuildOutboundSecurityUi();
            BuildPartialDeliveryUi();
            WireCredentialDirtyTracking();
            BuildFooter();

            // Apply pending selections safely once handle exists
            this.HandleCreated += (_, _) =>
            {
                _loading = true;

                if (_pendingSecuritySelection.HasValue)
                {
                    SetSelectedSecurity(_pendingSecuritySelection.Value);
                    _pendingSecuritySelection = null;
                }

                if (_pendingAllowAllIpsSelection.HasValue)
                {
                    radioAllowAll.Checked = _pendingAllowAllIpsSelection.Value;
                    radioAllowList.Checked = !_pendingAllowAllIpsSelection.Value;
                    _pendingAllowAllIpsSelection = null;
                    ToggleIpField();
                }

                _loading = false;
            };

            LoadConfig();
            UpdateServiceStatus();

            _statusTimer.Tick += (_, _) => UpdateServiceStatus();
            _statusTimer.Start();

            // Check on launch, then once a day if the window is left open.
            // Fire-and-forget: the form must not wait on the network to show.
            if (_cfg.CheckForUpdatesAutomatically)
            {
                _updateTimer.Start();
                Shown += async (_, _) => await CheckForUpdateAsync(manual: false);
            }
        }

        /* ───────── footer ───────── */
        private void BuildFooter()
        {
            foreach (var l in Controls.OfType<Label>()
                         .Where(l => l.Text.StartsWith("Version", StringComparison.OrdinalIgnoreCase)))
                l.Visible = false;

            _verLabel.AutoSize = true;
            _verLabel.Text = $"Version {Program.AppVersion}";
            Controls.Add(_verLabel);

            int left = btnViewLogs.Left;
            int gap = 2;

            int topBase = btnClose.Bottom + 22;
            _verLabel.Location = new Point(left, topBase);
            linkRepo.Location = new Point(left, topBase + _verLabel.Height + gap);

            _verLabel.Anchor = AnchorStyles.Left | AnchorStyles.Bottom;
            linkRepo.Anchor = AnchorStyles.Left | AnchorStyles.Bottom;

            BuildUpdateControls(left, linkRepo.Bottom + 8);
        }

        /* ───────── update check UI ─────────
           Added at runtime next to the version label, following the same
           approach as the Outbound Security controls above. MainForm.Designer.cs
           is deliberately not touched: regenerating that file is how controls
           get silently dropped out of Controls.AddRange. */
        private void BuildUpdateControls(int left, int top)
        {
            _chkAutoUpdate.AutoSize = true;
            _chkAutoUpdate.Text = "Check for updates automatically";
            _chkAutoUpdate.Location = new Point(left, top);
            _chkAutoUpdate.Anchor = AnchorStyles.Left | AnchorStyles.Bottom;
            _chkAutoUpdate.CheckedChanged += ChkAutoUpdate_CheckedChanged;
            Controls.Add(_chkAutoUpdate);

            _btnCheckUpdate.AutoSize = false;
            _btnCheckUpdate.Size = new Size(190, 32);
            _btnCheckUpdate.Text = "Check for Update Now";
            _btnCheckUpdate.Location = new Point(left, _chkAutoUpdate.Bottom + 8);
            _btnCheckUpdate.Anchor = AnchorStyles.Left | AnchorStyles.Bottom;
            _btnCheckUpdate.Click += async (_, _) => await CheckForUpdateAsync(manual: true);
            Controls.Add(_btnCheckUpdate);

            _lnkUpdateStatus.AutoSize = true;
            _lnkUpdateStatus.Visible = false;
            _lnkUpdateStatus.Location = new Point(left, _btnCheckUpdate.Bottom + 8);
            _lnkUpdateStatus.Anchor = AnchorStyles.Left | AnchorStyles.Bottom;
            _lnkUpdateStatus.LinkClicked += (_, _) =>
            {
                var url = _latestReleaseUrl ?? ReleasesPageUrl;
                try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
                catch { /* nothing useful to do if no browser is registered */ }
            };
            Controls.Add(_lnkUpdateStatus);

            _updateTimer.Tick += async (_, _) =>
            {
                if (_chkAutoUpdate.Checked)
                    await CheckForUpdateAsync(manual: false);
            };
        }

        private void ChkAutoUpdate_CheckedChanged(object? sender, EventArgs e)
        {
            if (_loading) return;

            // Persisted on the spot rather than waiting for Save, because Save
            // restarts the service and this setting is of no interest to it.
            _cfg.CheckForUpdatesAutomatically = _chkAutoUpdate.Checked;
            try { _cfg.Save(); } catch { /* a preference is not worth an error dialog */ }

            if (_chkAutoUpdate.Checked)
                _updateTimer.Start();
            else
            {
                _updateTimer.Stop();
                _lnkUpdateStatus.Visible = false;
            }
        }

        /* ───────── update check ─────────
           Uses the releases/latest endpoint, which excludes drafts and
           pre-releases, so tagging a beta does not notify everyone. Never
           downloads or installs anything: it reports, and the user decides. */
        private async Task CheckForUpdateAsync(bool manual)
        {
            if (manual)
            {
                _btnCheckUpdate.Enabled = false;
                _btnCheckUpdate.Text = "Checking...";
                _lnkUpdateStatus.Visible = false;
            }

            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, ReleasesApiUrl);
                req.Headers.UserAgent.ParseAdd("SmtpRelay-UpdateCheck");
                req.Headers.Accept.ParseAdd("application/vnd.github+json");

                using var resp = await Http.SendAsync(req);
                resp.EnsureSuccessStatusCode();

                using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
                var root = doc.RootElement;

                var tag = root.TryGetProperty("tag_name", out var t) ? t.GetString() : null;
                _latestReleaseUrl = root.TryGetProperty("html_url", out var u)
                    ? u.GetString() : ReleasesPageUrl;

                if (!UpdateVersion.TryParse(tag, out var latest) ||
                    !UpdateVersion.TryParse(Program.AppVersion, out var current))
                    throw new FormatException($"Could not read a version from release tag '{tag}'.");

                if (latest > current)
                {
                    _lnkUpdateStatus.Text = $"Update available: {latest.ToString(3)}";
                    _lnkUpdateStatus.Visible = true;

                    if (manual)
                        MessageBox.Show(
                            $"Version {latest.ToString(3)} is available.\n\n" +
                            $"You are running {current.ToString(3)}.",
                            "SMTP Relay", MessageBoxButtons.OK, MessageBoxIcon.Information);
                }
                else
                {
                    _lnkUpdateStatus.Visible = false;

                    // Only say so when the user asked. The automatic check stays
                    // silent when there is nothing to report.
                    if (manual)
                        MessageBox.Show(
                            $"You are running the latest version ({current.ToString(3)}).",
                            "SMTP Relay", MessageBoxButtons.OK, MessageBoxIcon.Information);
                }
            }
            catch (Exception ex)
            {
                // No network, rate limited, GitHub down: never interrupt someone
                // who did not ask. Only a manual check reports a failure.
                if (manual)
                    MessageBox.Show($"Could not check for updates.\n\n{ex.Message}",
                        "SMTP Relay", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            finally
            {
                if (manual)
                {
                    _btnCheckUpdate.Enabled = true;
                    _btnCheckUpdate.Text = "Check for Update Now";
                }
            }
        }


        /* ───────── Outbound Security UI (FlowLayoutPanel; prevents clipping/truncation) ───────── */
        private void BuildOutboundSecurityUi()
        {
            // Hide old STARTTLS checkbox (legacy only)
            chkStartTls.Visible = false;
            chkStartTls.TabStop = false;

            _lblOutboundSecurity = new Label
            {
                AutoSize = true,
                Text = "Outbound Security:",
                Margin = new Padding(0, 4, 10, 0)
            };

            _rbSecNone = new RadioButton
            {
                AutoSize = true,
                Text = "None",
                Margin = new Padding(0, 2, 14, 0),
                UseVisualStyleBackColor = true
            };

            _rbSecStartTls = new RadioButton
            {
                AutoSize = true,
                Text = "STARTTLS",
                Margin = new Padding(0, 2, 14, 0),
                UseVisualStyleBackColor = true
            };

            _rbSecSmtps = new RadioButton
            {
                AutoSize = true,
                Text = "SMTPS (SSL/TLS)",
                Margin = new Padding(0, 2, 0, 0),
                UseVisualStyleBackColor = true
            };

            _rbSecNone.CheckedChanged += SecurityRadio_CheckedChanged;
            _rbSecStartTls.CheckedChanged += SecurityRadio_CheckedChanged;
            _rbSecSmtps.CheckedChanged += SecurityRadio_CheckedChanged;

            _flpOutboundSecurity = new FlowLayoutPanel
            {
                AutoSize = true,
                WrapContents = false,
                FlowDirection = FlowDirection.LeftToRight,
                Location = new Point(numPort.Right + 20, numPort.Top - 2),
                Anchor = AnchorStyles.Top | AnchorStyles.Left,
                Margin = new Padding(0),
                Padding = new Padding(0)
            };

            _flpOutboundSecurity.Controls.Add(_lblOutboundSecurity);
            _flpOutboundSecurity.Controls.Add(_rbSecNone);
            _flpOutboundSecurity.Controls.Add(_rbSecStartTls);
            _flpOutboundSecurity.Controls.Add(_rbSecSmtps);

            Controls.Add(_flpOutboundSecurity);
        }

        /* ───────── Partial Delivery row (runtime, no Designer edits) ─────────
           Laid out as one more row in the existing two-column grid: the caption
           sits in the label column at x 30 alongside Listening Port, Relay
           Restrictions and Logging, and the controls sit in the field column at
           x 180 with the same 650px width as the IP list and the password box.
           The group box is kept for the border around the two related controls,
           but its caption is empty: the row is already named on the left, and a
           captioned box would read as a section rather than a row. */
        private void BuildPartialDeliveryUi()
        {
            _lblPartialDelivery.AutoSize = true;
            _lblPartialDelivery.Text = "Partial Delivery:";
            _lblPartialDelivery.Location = new Point(30, 474);
            Controls.Add(_lblPartialDelivery);

            _grpPartialDelivery.Text = string.Empty;
            _grpPartialDelivery.Location = new Point(180, 460);
            _grpPartialDelivery.Size = new Size(650, 85);
            _grpPartialDelivery.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;

            _chkAllowPartialDelivery.AutoSize = true;
            _chkAllowPartialDelivery.Text = "Allow partial delivery (skip rejected recipients)";
            _chkAllowPartialDelivery.UseVisualStyleBackColor = true;
            _chkAllowPartialDelivery.Margin = new Padding(0, 4, 10, 0);
            _chkAllowPartialDelivery.CheckedChanged += (_, _) => UpdatePartialDeliveryEnabled();

            _toolTip.SetToolTip(
                _chkAllowPartialDelivery,
                "Off (default): if the upstream server rejects any recipient, the whole message is " +
                "rejected and the sending application is told it failed.\r\n\r\n" +
                "On: the message is delivered to the accepted recipients and a failure notification " +
                "naming the rejected ones is sent to the sender.\r\n\r\n" +
                "Click the ? before turning this on.");

            _btnPartialDeliveryInfo.Text = "?";
            _btnPartialDeliveryInfo.AutoSize = false;
            _btnPartialDeliveryInfo.Size = new Size(26, 26);
            _btnPartialDeliveryInfo.Margin = new Padding(0);
            _btnPartialDeliveryInfo.UseVisualStyleBackColor = true;
            _btnPartialDeliveryInfo.Click += (_, _) => ShowPartialDeliveryInfo();
            _toolTip.SetToolTip(_btnPartialDeliveryInfo, "What partial delivery does");

            // The checkbox and its ? sit in a flow panel rather than at hand
            // computed points. Reading _chkAllowPartialDelivery.Right to place
            // the button does not work: the checkbox is AutoSize and has not
            // measured itself yet at this point, so the button landed outside
            // the group box and was clipped to a sliver by its top border.
            // This is the same arrangement as the Outbound Security row above,
            // which lets the panel do the measuring.
            var partialRow = new FlowLayoutPanel
            {
                AutoSize = true,
                // Without this the panel keeps FlowLayoutPanel's default
                // 200x100, because GrowOnly never shrinks below the starting
                // size. It then covers the rest of the group box and hides the
                // address row behind it.
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                WrapContents = false,
                FlowDirection = FlowDirection.LeftToRight,
                Location = new Point(12, 10),
                Margin = new Padding(0),
                Padding = new Padding(0)
            };

            partialRow.Controls.Add(_chkAllowPartialDelivery);
            partialRow.Controls.Add(_btnPartialDeliveryInfo);
            _grpPartialDelivery.Controls.Add(partialRow);

            _lblFailureAddress.AutoSize = true;
            _lblFailureAddress.Text = "Failure notifications to:";
            _lblFailureAddress.Location = new Point(12, 52);
            _grpPartialDelivery.Controls.Add(_lblFailureAddress);

            _txtFailureAddress.Location = new Point(166, 48);
            _txtFailureAddress.Width = 470;
            _txtFailureAddress.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            _toolTip.SetToolTip(
                _txtFailureAddress,
                "Optional. A copy of every failure notification is also sent here.\r\n" +
                "Useful because devices such as copiers often send from addresses that " +
                "cannot receive mail, so the sender's own copy goes nowhere.\r\n" +
                "Leave blank to notify only the sender.");
            _grpPartialDelivery.Controls.Add(_txtFailureAddress);

            Controls.Add(_grpPartialDelivery);

            UpdatePartialDeliveryEnabled();
        }

        // The notification address is meaningless while partial delivery is off,
        // so it grays out rather than sitting there looking configurable.
        private void UpdatePartialDeliveryEnabled()
        {
            var on = _chkAllowPartialDelivery.Checked;
            _lblFailureAddress.Enabled = on;
            _txtFailureAddress.Enabled = on;
        }

        // The full disclaimer. Enabling partial delivery means this relay starts
        // accepting responsibility for mail it may not fully deliver, so the
        // consequences are spelled out rather than hinted at in a tooltip.
        private void ShowPartialDeliveryInfo()
        {
            const string text =
                "This setting decides what happens when a message has several recipients and " +
                "the upstream server will not accept all of them.\r\n\r\n" +

                "OFF (default)\r\n" +
                "The entire message is rejected and the sending application is told it failed. " +
                "Nobody receives it, but the sender always finds out.\r\n\r\n" +

                "ON\r\n" +
                "The message is delivered to the recipients the upstream server accepted. A failure " +
                "notification listing the rejected recipients is then sent back to the address the " +
                "message was sent from, and to the notification address below if you set one.\r\n\r\n" +

                "Worth knowing before you turn this on:\r\n\r\n" +

                "•  The sending application still receives a success response. It is not told " +
                "that some recipients failed. That goes to the message's sender address instead.\r\n\r\n" +

                "•  This relay does not queue mail. Each notification is attempted once. If it " +
                "cannot be delivered it is written to the log and discarded.\r\n\r\n" +

                "•  Devices such as copiers and scanners often send from addresses that cannot " +
                "receive mail. Set a failure notification address so those failures still reach " +
                "somebody, otherwise the only record will be the log.";

            MessageBox.Show(text, "Allow partial delivery",
                MessageBoxButtons.OK, MessageBoxIcon.Information);
        }

        private void WireCredentialDirtyTracking()
        {
            txtUsername.TextChanged += (_, _) =>
            {
                if (!_loading) _credentialsDirty = true;
            };
            txtPassword.TextChanged += (_, _) =>
            {
                if (!_loading) _credentialsDirty = true;
            };
        }

        private OutboundSecurityMode GetSelectedSecurity()
        {
            if (_rbSecSmtps.Checked) return OutboundSecurityMode.Smtps;
            if (_rbSecStartTls.Checked) return OutboundSecurityMode.StartTls;
            return OutboundSecurityMode.None;
        }

        private void SetSelectedSecurity(OutboundSecurityMode mode)
        {
            _rbSecNone.Checked = mode == OutboundSecurityMode.None;
            _rbSecStartTls.Checked = mode == OutboundSecurityMode.StartTls;
            _rbSecSmtps.Checked = mode == OutboundSecurityMode.Smtps;

            // keep legacy checkbox consistent (hidden)
            chkStartTls.Checked = mode == OutboundSecurityMode.StartTls;

            ToggleAuthFields(mode);
        }

        private void ApplySecuritySelectionSafely(OutboundSecurityMode mode)
        {
            if (!IsHandleCreated)
            {
                _pendingSecuritySelection = mode;
                return;
            }

            _loading = true;
            SetSelectedSecurity(mode);
            _loading = false;
        }

        private void ApplyRelayRestrictionSafely(bool allowAllIps)
        {
            if (!IsHandleCreated)
            {
                _pendingAllowAllIpsSelection = allowAllIps;
                return;
            }

            _loading = true;
            radioAllowAll.Checked = allowAllIps;
            radioAllowList.Checked = !allowAllIps;
            ToggleIpField();
            _loading = false;
        }

        private void SecurityRadio_CheckedChanged(object? sender, EventArgs e)
        {
            if (_loading) return;

            var mode = GetSelectedSecurity();

            _loading = true;
            chkStartTls.Checked = mode == OutboundSecurityMode.StartTls;
            _loading = false;

            // Default ports when USER changes selection
            numPort.Value = mode switch
            {
                OutboundSecurityMode.None => 25,
                OutboundSecurityMode.StartTls => 587,
                OutboundSecurityMode.Smtps => 465,
                _ => numPort.Value
            };

            ToggleAuthFields(mode);
        }

        /* ───────── config load / save (read config; no defaults) ───────── */
        private void LoadConfig()
        {
            _loading = true;

            _cfg = Config.Load();

            txtHost.Text = _cfg.SmartHost;
            numPort.Value = _cfg.SmartHostPort;

            var security = _cfg.GetEffectiveSecurity();
            ApplySecuritySelectionSafely(security);

            txtUsername.Text = _cfg.Username;
            txtPassword.Text = _cfg.Password;

            numListenPort.Value = _cfg.ListenPort;
            _chkAllowPartialDelivery.Checked = _cfg.AllowPartialDelivery;
            _txtFailureAddress.Text = _cfg.FailureNotificationAddress ?? string.Empty;
            UpdatePartialDeliveryEnabled();

            ApplyRelayRestrictionSafely(_cfg.AllowAllIPs);

            txtIpList.Lines = _cfg.AllowedIPs.ToArray();

            chkEnableLogging.Checked = _cfg.EnableLogging;
            numRetentionDays.Value = _cfg.RetentionDays;

            _chkAutoUpdate.Checked = _cfg.CheckForUpdatesAutomatically;

            _credentialsDirty = false;

            ToggleAuthFields(security);
            ToggleLoggingFields();

            _loading = false;
        }

        private void SaveConfig()
        {
            _cfg.SmartHost = txtHost.Text.Trim();
            _cfg.SmartHostPort = (int)numPort.Value;

            var mode = GetSelectedSecurity();
            _cfg.OutboundSecurity = mode;
            _cfg.UseStartTls = mode == OutboundSecurityMode.StartTls;

            // never wipe creds unless user actually edited them
            if (_credentialsDirty)
            {
                _cfg.Username = txtUsername.Text;
                _cfg.Password = txtPassword.Text;
            }

            _cfg.ListenPort = (int)numListenPort.Value;

            _cfg.AllowAllIPs = radioAllowAll.Checked;

            if (!_cfg.AllowAllIPs)
            {
                // Accept newline, comma, or space as separators so the user
                // can enter ranges in any common format.
                var entries = txtIpList.Text
                    .Split(new[] { '\r', '\n', ',', ' ' }, StringSplitOptions.RemoveEmptyEntries)
                    .Select(s => s.Trim())
                    .Where(s => s.Length > 0)
                    .ToList();

                var invalid = entries.Where(e => !Config.IsValidIpEntry(e)).ToList();
                if (invalid.Count > 0)
                {
                    MessageBox.Show(
                        $"The following entries are not valid IP addresses, CIDR ranges, or dash ranges and were not saved:\n\n{string.Join("\n", invalid)}",
                        "SMTP Relay - Invalid IP Entry",
                        MessageBoxButtons.OK,
                        MessageBoxIcon.Warning);
                    return;
                }

                // Rewrite the text box with one entry per line so it looks clean
                txtIpList.Lines = entries.ToArray();
                _cfg.AllowedIPs = entries;
            }
            else
            {
                _cfg.AllowedIPs = new System.Collections.Generic.List<string>();
            }

            _cfg.AllowPartialDelivery = _chkAllowPartialDelivery.Checked;
            _cfg.FailureNotificationAddress = _txtFailureAddress.Text.Trim();
            _cfg.EnableLogging = chkEnableLogging.Checked;
            _cfg.RetentionDays = (int)numRetentionDays.Value;
            _cfg.CheckForUpdatesAutomatically = _chkAutoUpdate.Checked;

            _cfg.Save();
            _credentialsDirty = false;
        }

        /* ───────── legacy handler kept safe ───────── */
        private void chkStartTls_CheckedChanged(object s, EventArgs e)
        {
            if (_loading) return;

            var mode = chkStartTls.Checked ? OutboundSecurityMode.StartTls : OutboundSecurityMode.None;

            _loading = true;
            ApplySecuritySelectionSafely(mode);
            _loading = false;

            numPort.Value = chkStartTls.Checked ? 587 : 25;
        }

        private void ToggleAuthFields(OutboundSecurityMode mode)
        {
            bool enable = mode != OutboundSecurityMode.None;
            txtUsername.Enabled = enable;
            txtPassword.Enabled = enable;
        }

        private void radioAllowRestrictions_CheckedChanged(object s, EventArgs e) => ToggleIpField();

        private void ToggleIpField() => txtIpList.Enabled = radioAllowList.Checked;

        private void chkEnableLogging_CheckedChanged(object s, EventArgs e) => ToggleLoggingFields();

        private void ToggleLoggingFields()
        {
            numRetentionDays.Enabled = chkEnableLogging.Checked;
            btnViewLogs.Enabled = chkEnableLogging.Checked;
        }

        /* ───────── service status ───────── */
        private void UpdateServiceStatus()
        {
            try
            {
                using var sc = new ServiceController(ServiceName);
                bool running = sc.Status == ServiceControllerStatus.Running;
                labelServiceStatus.Text = running ? "Running" : "Stopped";
                labelServiceStatus.ForeColor = running ? Color.Green : Color.Red;
            }
            catch
            {
                labelServiceStatus.Text = "Unknown";
                labelServiceStatus.ForeColor = Color.Orange;
            }
        }

        /* ───────── buttons ───────── */
        private void btnSave_Click(object s, EventArgs e)
        {
            SaveConfig();

            try
            {
                using var sc = new ServiceController(ServiceName);
                sc.Stop();
                sc.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(10));
                sc.Start();
                sc.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(10));

                MessageBox.Show("Settings saved and service restarted.", "SMTP Relay",
                    MessageBoxButtons.OK, MessageBoxIcon.Information);

                UpdateServiceStatus();
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Failed to restart service:\n{ex.Message}", "SMTP Relay",
                    MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        private void btnViewLogs_Click(object s, EventArgs e)
        {
            var dir = Config.SharedLogDir;
            Directory.CreateDirectory(dir);
            Process.Start("explorer.exe", dir);
        }

        private void btnClose_Click(object s, EventArgs e) => Close();

        private void linkRepo_LinkClicked(object s, LinkLabelLinkClickedEventArgs e) =>
            Process.Start(new ProcessStartInfo(linkRepo.Text) { UseShellExecute = true });

        /* ───────── single-instance activation ───────── */
        protected override void WndProc(ref Message m)
        {
            if (m.Msg == Program.NativeMethods.WM_SHOWME)
            {
                if (WindowState == FormWindowState.Minimized)
                    WindowState = FormWindowState.Normal;

                Activate();
            }

            base.WndProc(ref m);
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            _statusTimer.Stop();
            _statusTimer.Dispose();
            _updateTimer.Stop();
            _updateTimer.Dispose();
            _toolTip.Dispose();
            base.OnFormClosed(e);
        }
    }
}
