// MultiHeadphone - QR Code & Multi-Phone Wi-Fi Audio manager dialog (C# 5 compatible).
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Net.NetworkInformation;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace MultiHeadphone
{
    internal sealed class PhoneQrDialog : Form
    {
        readonly PhoneStreamServer server;
        readonly Action settingsChanged;

        Label hdr;
        ActionButton qrPowerBtn;
        ComboBox adapterCombo;
        Label keyLbl;
        TextBox keywordBox;
        ActionButton newKeywordBtn;
        CheckBox safeHttpsChk;
        Label tunnelLbl;
        ComboBox tunnelCombo;
        Panel qrCard;
        PictureBox qrBox;
        Label qrOffLbl;
        QrReadyBadge qrReadyBadge;
        Label urlLbl;
        ActionButton copyBtn;
        Label countLbl;
        CheckBox selectAllChk;
        ListBox clientsList;
        ActionButton syncOneBtn;
        ActionButton syncAllBtn;
        List<PhoneClientInfo> displayedClients = new List<PhoneClientInfo>();
        readonly HashSet<string> checkedClientIds = new HashSet<string>(StringComparer.Ordinal);
        bool suppressSelectAll;
        Label eqLbl;
        ComboBox eqCombo;
        Label bufLbl;
        ComboBox bufCombo;
        Label offLbl;
        DarkSlider offsetSlider;
        Label offsetValLbl;
        ActionButton firewallBtn;
        ActionButton hotspotBtn;
        ActionButton disconnectAllBtn;
        CheckBox allowPhoneMicChk;
        Label noteLbl;
        System.Windows.Forms.Timer refreshTimer;
        int timerTickCount;
        bool suppressEvents;
        string lastAdapterSig = "";
        string lastClientsSig = "";
        string activeIp = "";
        bool hadHotspotIp;

        sealed class AdapterChoice
        {
            public string Label;
            public string Ip;
            public override string ToString() { return Label; }
        }

        sealed class QrReadyBadge : Control
        {
            public bool Ready;
            public string StatusText = "Not Ready";

            public QrReadyBadge()
            {
                SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint, true);
                BackColor = Theme.Bg;
                Font = Theme.Font(8.25f, FontStyle.Bold);
            }

            protected override void OnPaint(PaintEventArgs e)
            {
                Graphics g = e.Graphics;
                g.SmoothingMode = SmoothingMode.AntiAlias;
                using (SolidBrush bg = new SolidBrush(Theme.Bg))
                    g.FillRectangle(bg, ClientRectangle);

                string txt = string.IsNullOrEmpty(StatusText) ? (Ready ? "QR Ready" : "Not Ready") : StatusText;
                Color dotColor = Ready ? Theme.Good : Theme.StopBg;
                Color txtColor = Ready ? Theme.Good : Theme.Warn;

                Size sz = TextRenderer.MeasureText(txt, Font);
                int totalW = Math.Min(Width, 14 + sz.Width);
                int startX = Math.Max(0, Width - totalW);
                int dotY = (Height - 10) / 2;

                using (SolidBrush dotBr = new SolidBrush(dotColor))
                    g.FillEllipse(dotBr, startX, dotY, 10, 10);

                TextRenderer.DrawText(g, txt, Font,
                    new Rectangle(startX + 14, 0, Math.Max(10, Width - startX - 14), Height),
                    txtColor, TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
            }
        }

        public PhoneQrDialog(PhoneStreamServer phoneServer, Action onSettingsChanged)
        {
            server = phoneServer;
            settingsChanged = onSettingsChanged;

            Text = "Connect 20+ Phones via QR Code";
            BackColor = Theme.Bg;
            ForeColor = Theme.Text;
            Font = Theme.Font(9.25f, FontStyle.Regular);
            FormBorderStyle = FormBorderStyle.Sizable;
            MaximizeBox = true;
            MinimizeBox = true;
            MinimumSize = new Size(470, 730);
            StartPosition = FormStartPosition.CenterParent;
            ClientSize = new Size(530, 815);
            DoubleBuffered = true;

            HandleCreated += delegate { Theme.ApplyTitleBar(Handle); };

            BuildLayout();
            PopulateAdapters();
            UpdateQrPowerUi();
            RefreshClients();
            UpdateFirewallButtonState();

            NetworkChange.NetworkAddressChanged += OnNetworkChanged;
            server.SafeHttpsChanged += OnSafeHttpsChanged;
            server.ServerStateChanged += OnServerStateChanged;

            refreshTimer = new System.Windows.Forms.Timer();
            refreshTimer.Interval = 350;
            refreshTimer.Tick += delegate
            {
                timerTickCount++;
                if (timerTickCount % 3 == 0) CheckNetworkChanged();
                RefreshClients();
            };
            refreshTimer.Start();
        }

        void BuildLayout()
        {
            hdr = new Label();
            hdr.Text = "NETWORK / WI-FI / HOTSPOT (SAME QR FOR ALL PHONES)";
            hdr.AutoSize = false;
            hdr.AutoEllipsis = true;
            hdr.TextAlign = ContentAlignment.MiddleLeft;
            hdr.ForeColor = Theme.Muted;
            hdr.BackColor = Theme.Bg;
            hdr.Font = Theme.Font(8.25f, FontStyle.Bold);

            qrPowerBtn = new ActionButton();
            qrPowerBtn.Text = server.IsRunning ? "QR: ON" : "QR: OFF";
            qrPowerBtn.Radius = 2;
            qrPowerBtn.FontSize = 8.25f;
            qrPowerBtn.TextStyle = FontStyle.Bold;
            qrPowerBtn.Click += delegate
            {
                bool targetOn = !server.IsRunning;
                server.SetQrEnabled(targetOn);
                UpdateQrPowerUi();
                UpdateQr();
                RefreshClients();
                if (settingsChanged != null) settingsChanged();
                noteLbl.ForeColor = server.IsRunning ? Theme.Good : Theme.Warn;
                noteLbl.Text = server.IsRunning
                    ? "QR Phone sharing turned ON - phones can scan to connect."
                    : "QR Phone sharing turned OFF (server stopped & phones disconnected).";
            };

            adapterCombo = new ComboBox();
            adapterCombo.DropDownStyle = ComboBoxStyle.DropDownList;
            adapterCombo.BackColor = Theme.WindowBg;
            adapterCombo.ForeColor = Theme.Text;
            adapterCombo.Font = Theme.Font(9.25f, FontStyle.Regular);
            adapterCombo.SelectedIndexChanged += delegate { UpdateQr(); };

            keyLbl = new Label();
            keyLbl.Text = "Keyword:";
            keyLbl.AutoSize = false;
            keyLbl.TextAlign = ContentAlignment.MiddleLeft;
            keyLbl.ForeColor = Theme.Muted;
            keyLbl.BackColor = Theme.Bg;
            keyLbl.Font = Theme.Font(8.5f, FontStyle.Bold);

            keywordBox = new TextBox();
            keywordBox.Text = server.RoomKeyword ?? "multiheadphone";
            keywordBox.MaxLength = 24;
            keywordBox.BackColor = Theme.WindowBg;
            keywordBox.ForeColor = Theme.Accent;
            keywordBox.BorderStyle = BorderStyle.FixedSingle;
            keywordBox.Font = Theme.Font(8.75f, FontStyle.Bold);
            keywordBox.Leave += delegate { CommitKeywordChange(); };
            keywordBox.KeyDown += delegate(object ks, KeyEventArgs ke)
            {
                if (ke.KeyCode == Keys.Enter)
                {
                    ke.SuppressKeyPress = true;
                    CommitKeywordChange();
                }
            };

            newKeywordBtn = new ActionButton();
            newKeywordBtn.Text = "New";
            newKeywordBtn.FillColor = Theme.InputBg;
            newKeywordBtn.HoverColor = Theme.InputHover;
            newKeywordBtn.TextColor = Theme.Text;
            newKeywordBtn.BorderColor = Theme.CardBorder;
            newKeywordBtn.Radius = 2;
            newKeywordBtn.FontSize = 8.25f;
            newKeywordBtn.Click += delegate
            {
                string kw = PhoneStreamServer.GenerateRoomKeyword();
                keywordBox.Text = kw;
                server.SetRoomKeyword(kw);
                UpdateQr();
                if (settingsChanged != null) settingsChanged();
                noteLbl.ForeColor = Theme.Good;
                noteLbl.Text = "New shared keyword '" + kw + "' ready for everyone!";
            };

            safeHttpsChk = new CheckBox();
            safeHttpsChk.Text = "Safe HTTPS";
            safeHttpsChk.AutoSize = false;
            safeHttpsChk.ForeColor = Theme.Good;
            safeHttpsChk.BackColor = Theme.Bg;
            safeHttpsChk.Font = Theme.Font(8.5f, FontStyle.Bold);
            suppressEvents = true;
            safeHttpsChk.Checked = server.SafeHttpsEnabled;
            suppressEvents = false;
            safeHttpsChk.CheckedChanged += delegate
            {
                if (suppressEvents) return;
                server.SetSafeHttpsEnabled(safeHttpsChk.Checked);
                UpdateQr();
                if (settingsChanged != null) settingsChanged();
                noteLbl.ForeColor = Theme.Accent;
                noteLbl.Text = safeHttpsChk.Checked
                    ? ("Starting Safe HTTPS (ready in ~3s): " + (server.SafeHttpsStatus ?? "Connecting..."))
                    : "Using local Wi-Fi HTTP QR (keyword: http://" + server.RoomKeyword + ".local:" + server.Port + ")";
            };

            tunnelLbl = new Label();
            tunnelLbl.Text = "Online Server:";
            tunnelLbl.AutoSize = false;
            tunnelLbl.TextAlign = ContentAlignment.MiddleLeft;
            tunnelLbl.ForeColor = Theme.Muted;
            tunnelLbl.BackColor = Theme.Bg;
            tunnelLbl.Font = Theme.Font(8.5f, FontStyle.Bold);

            tunnelCombo = new ComboBox();
            tunnelCombo.DropDownStyle = ComboBoxStyle.DropDownList;
            tunnelCombo.FlatStyle = FlatStyle.Flat;
            tunnelCombo.BackColor = Theme.InputBg;
            tunnelCombo.ForeColor = Theme.Text;
            tunnelCombo.Font = Theme.Font(8.75f, FontStyle.Regular);
            tunnelCombo.Items.AddRange(new object[]
            {
                "Fast Instant (~2s \u2022 Works Anywhere)",
                "localhost.run (~3s \u2022 SSH Fallback)",
                "Cloudflare (~45s \u2022 No Prompt)"
            });
            int tMode = server.TunnelProviderMode;
            if (tMode < 0 || tMode >= tunnelCombo.Items.Count) tMode = 0;
            suppressEvents = true;
            tunnelCombo.SelectedIndex = tMode;
            suppressEvents = false;
            tunnelCombo.SelectedIndexChanged += delegate
            {
                if (suppressEvents) return;
                server.SetTunnelProvider(tunnelCombo.SelectedIndex);
                UpdateQr();
                if (settingsChanged != null) settingsChanged();
                noteLbl.ForeColor = Theme.Accent;
                noteLbl.Text = server.SafeHttpsEnabled
                    ? ("Switching Safe HTTPS server (" + (server.SafeHttpsStatus ?? "Connecting...") + ")")
                    : "Server preference saved (enable Safe HTTPS above to go online).";
            };

            qrCard = new Panel();
            qrCard.BackColor = Color.White;

            qrBox = new PictureBox();
            qrBox.SizeMode = PictureBoxSizeMode.Zoom;
            qrBox.BackColor = Color.White;
            qrCard.Controls.Add(qrBox);

            qrOffLbl = new Label();
            qrOffLbl.Dock = DockStyle.Fill;
            qrOffLbl.Text = "QR Code is OFF\r\nClick 'QR: OFF' at the top to enable";
            qrOffLbl.TextAlign = ContentAlignment.MiddleCenter;
            qrOffLbl.ForeColor = Theme.Muted;
            qrOffLbl.BackColor = Theme.Card;
            qrOffLbl.Font = Theme.Font(9.5f, FontStyle.Bold);
            qrOffLbl.Visible = false;
            qrCard.Controls.Add(qrOffLbl);

            qrReadyBadge = new QrReadyBadge();

            urlLbl = new Label();
            urlLbl.AutoSize = false;
            urlLbl.TextAlign = ContentAlignment.MiddleLeft;
            urlLbl.ForeColor = Theme.Accent;
            urlLbl.BackColor = Theme.Bg;
            urlLbl.Font = Theme.Font(9.5f, FontStyle.Bold);

            copyBtn = new ActionButton();
            copyBtn.Text = "Copy Link";
            copyBtn.FillColor = Theme.InputBg;
            copyBtn.HoverColor = Theme.InputHover;
            copyBtn.TextColor = Theme.Text;
            copyBtn.BorderColor = Theme.CardBorder;
            copyBtn.Radius = 2;
            copyBtn.FontSize = 8.75f;
            copyBtn.Click += delegate
            {
                if (!string.IsNullOrEmpty(urlLbl.Text))
                {
                    try
                    {
                        Clipboard.SetText(urlLbl.Text);
                        noteLbl.ForeColor = Theme.Good;
                        noteLbl.Text = "Link copied! All 20+ phones scan this same QR code.";
                    }
                    catch { }
                }
            };

            countLbl = new Label();
            countLbl.AutoSize = false;
            countLbl.ForeColor = Theme.Good;
            countLbl.BackColor = Theme.Bg;
            countLbl.Font = Theme.Font(9.0f, FontStyle.Bold);

            selectAllChk = new CheckBox();
            selectAllChk.Text = "Select All";
            selectAllChk.AutoSize = false;
            selectAllChk.CheckAlign = ContentAlignment.MiddleLeft;
            selectAllChk.ForeColor = Theme.Text;
            selectAllChk.BackColor = Theme.Bg;
            selectAllChk.Font = Theme.Font(8.5f, FontStyle.Bold);
            selectAllChk.CheckedChanged += delegate
            {
                if (suppressSelectAll) return;
                if (selectAllChk.Checked)
                {
                    for (int i = 0; i < displayedClients.Count; i++)
                        checkedClientIds.Add(displayedClients[i].Id);
                }
                else
                {
                    checkedClientIds.Clear();
                }
                UpdateSyncSelectedButtonText();
                clientsList.Invalidate();
            };

            clientsList = new ListBox();
            clientsList.BackColor = Theme.Card;
            clientsList.ForeColor = Theme.Text;
            clientsList.BorderStyle = BorderStyle.FixedSingle;
            clientsList.Font = Theme.Font(8.75f, FontStyle.Regular);
            clientsList.DrawMode = DrawMode.OwnerDrawFixed;
            clientsList.ItemHeight = 30;
            clientsList.DrawItem += DrawClientListItem;
            clientsList.MouseDown += OnClientsListMouseDown;

            syncOneBtn = new ActionButton();
            syncOneBtn.Text = "Sync Selected";
            syncOneBtn.FillColor = Theme.InputBg;
            syncOneBtn.HoverColor = Theme.InputHover;
            syncOneBtn.TextColor = Theme.Accent;
            syncOneBtn.BorderColor = Theme.CardBorder;
            syncOneBtn.Radius = 2;
            syncOneBtn.FontSize = 8.75f;
            syncOneBtn.TextStyle = FontStyle.Bold;
            syncOneBtn.Click += delegate
            {
                List<PhoneClientInfo> chosenList = new List<PhoneClientInfo>();
                for (int i = 0; i < displayedClients.Count; i++)
                {
                    if (checkedClientIds.Contains(displayedClients[i].Id))
                        chosenList.Add(displayedClients[i]);
                }

                if (chosenList.Count > 0)
                {
                    if (chosenList.Count == displayedClients.Count)
                    {
                        server.TriggerClientResync(null);
                    }
                    else
                    {
                        for (int i = 0; i < chosenList.Count; i++)
                            server.TriggerClientResync(chosenList[i].Id);
                    }
                    noteLbl.ForeColor = Theme.Good;
                    noteLbl.Text = (chosenList.Count == 1)
                        ? ("Syncing Phone " + chosenList[0].SlotNumber + " (" + (chosenList[0].DeviceName ?? chosenList[0].RemoteIp) + ")...")
                        : ("Syncing " + chosenList.Count + " selected phone(s)...");
                    return;
                }

                int idx = clientsList.SelectedIndex;
                if (idx >= 0 && idx < displayedClients.Count)
                {
                    PhoneClientInfo chosen = displayedClients[idx];
                    server.TriggerClientResync(chosen.Id);
                    noteLbl.ForeColor = Theme.Good;
                    noteLbl.Text = "Syncing Phone " + chosen.SlotNumber + " (" + (chosen.DeviceName ?? chosen.RemoteIp) + ")...";
                }
                else
                {
                    noteLbl.ForeColor = Theme.Warn;
                    noteLbl.Text = "Tick one or more phones (or click Select All) to sync.";
                }
            };

            syncAllBtn = new ActionButton();
            syncAllBtn.Text = "Sync All Phones";
            syncAllBtn.FillColor = Theme.InputBg;
            syncAllBtn.HoverColor = Theme.InputHover;
            syncAllBtn.TextColor = Theme.Good;
            syncAllBtn.BorderColor = Theme.CardBorder;
            syncAllBtn.Radius = 2;
            syncAllBtn.FontSize = 8.75f;
            syncAllBtn.TextStyle = FontStyle.Bold;
            syncAllBtn.Click += delegate
            {
                for (int i = 0; i < displayedClients.Count; i++)
                    checkedClientIds.Add(displayedClients[i].Id);
                SyncSelectAllCheckState();
                UpdateSyncSelectedButtonText();
                clientsList.Invalidate();
                server.TriggerClientResync(null);
                noteLbl.ForeColor = Theme.Good;
                noteLbl.Text = "Syncing all connected phones (" + displayedClients.Count + ")...";
            };

            // Default Phone EQ
            eqLbl = new Label();
            eqLbl.Text = "Default Phone EQ";
            eqLbl.ForeColor = Theme.Muted;
            eqLbl.BackColor = Theme.Bg;
            eqLbl.Font = Theme.Font(8.75f, FontStyle.Regular);

            eqCombo = new ComboBox();
            eqCombo.DropDownStyle = ComboBoxStyle.DropDownList;
            eqCombo.BackColor = Theme.WindowBg;
            eqCombo.ForeColor = Theme.Text;
            eqCombo.Font = Theme.Font(9.0f, FontStyle.Regular);
            eqCombo.Items.AddRange(new object[]
            {
                "Normal",
                "Bass (Marshall / MacBook)",
                "Treble (Crisp & Airy)",
                "Vocal (Clear Dialogue)",
                "Club / Party",
                "Warm / Acoustic",
                "Movie / Cinema"
            });

            // Wi-Fi Buffer
            bufLbl = new Label();
            bufLbl.Text = "Wi-Fi Buffer";
            bufLbl.ForeColor = Theme.Muted;
            bufLbl.BackColor = Theme.Bg;
            bufLbl.Font = Theme.Font(8.75f, FontStyle.Regular);

            bufCombo = new ComboBox();
            bufCombo.DropDownStyle = ComboBoxStyle.DropDownList;
            bufCombo.BackColor = Theme.WindowBg;
            bufCombo.ForeColor = Theme.Text;
            bufCombo.Font = Theme.Font(9.0f, FontStyle.Regular);
            bufCombo.Items.AddRange(new object[]
            {
                "140 ms (Fast LAN)",
                "200 ms (Balanced / iPhone)",
                "280 ms (Crowded Event)"
            });

            // Phone Sync Offset
            offLbl = new Label();
            offLbl.Text = "Phone Sync Offset";
            offLbl.ForeColor = Theme.Muted;
            offLbl.BackColor = Theme.Bg;
            offLbl.Font = Theme.Font(8.75f, FontStyle.Regular);

            offsetValLbl = new Label();
            offsetValLbl.TextAlign = ContentAlignment.MiddleRight;
            offsetValLbl.ForeColor = Theme.Text;
            offsetValLbl.BackColor = Theme.Bg;
            offsetValLbl.Font = Theme.Font(8.75f, FontStyle.Regular);

            offsetSlider = new DarkSlider();
            offsetSlider.Minimum = -200;
            offsetSlider.Maximum = 200;

            suppressEvents = true;
            int eqIdx = Math.Max(0, Math.Min(eqCombo.Items.Count - 1, server.DefaultToneMode));
            eqCombo.SelectedIndex = eqIdx;

            int curBuf = server.TargetBufferMs;
            if (curBuf <= 155) bufCombo.SelectedIndex = 0;
            else if (curBuf >= 240) bufCombo.SelectedIndex = 2;
            else bufCombo.SelectedIndex = 1;

            int curOff = Math.Max(-200, Math.Min(200, server.SyncOffsetMs));
            offsetSlider.Value = curOff;
            offsetValLbl.Text = curOff + " ms";
            suppressEvents = false;

            eqCombo.SelectedIndexChanged += delegate
            {
                if (suppressEvents) return;
                server.DefaultToneMode = Math.Max(0, eqCombo.SelectedIndex);
                server.BroadcastConfigUpdate();
                if (settingsChanged != null) settingsChanged();
            };

            bufCombo.SelectedIndexChanged += delegate
            {
                if (suppressEvents) return;
                int b = 200;
                if (bufCombo.SelectedIndex == 0) b = 140;
                else if (bufCombo.SelectedIndex == 2) b = 280;
                server.TargetBufferMs = b;
                server.BroadcastConfigUpdate();
                if (settingsChanged != null) settingsChanged();
            };

            offsetSlider.ValueChanged += delegate
            {
                offsetValLbl.Text = offsetSlider.Value + " ms";
                if (suppressEvents) return;
                server.SyncOffsetMs = offsetSlider.Value;
                server.BroadcastConfigUpdate();
                if (settingsChanged != null) settingsChanged();
            };

            allowPhoneMicChk = new CheckBox();
            allowPhoneMicChk.Text = "Allow All Phone Mics (or toggle 'Mic' per phone above)";
            allowPhoneMicChk.AutoSize = false;
            allowPhoneMicChk.ForeColor = Theme.Text;
            allowPhoneMicChk.BackColor = Theme.Bg;
            allowPhoneMicChk.Font = Theme.Font(8.75f, FontStyle.Bold);
            suppressEvents = true;
            allowPhoneMicChk.Checked = server.AllowPhoneMics;
            suppressEvents = false;
            allowPhoneMicChk.CheckedChanged += delegate
            {
                if (suppressEvents) return;
                server.SetAllowPhoneMics(allowPhoneMicChk.Checked);
                if (settingsChanged != null) settingsChanged();
                if (allowPhoneMicChk.Checked)
                {
                    noteLbl.ForeColor = Theme.Good;
                    noteLbl.Text = !string.IsNullOrEmpty(server.SafeHttpsUrl)
                        ? "Phone Mics ALLOWED over Safe HTTPS (same QR, zero warnings)."
                        : "Phone Mics ALLOWED. Enable Safe HTTPS above for phone browser mics.";
                }
                else
                {
                    noteLbl.ForeColor = Theme.Muted;
                    noteLbl.Text = "Phone Mics muted by host (QR link unchanged).";
                }
            };

            firewallBtn = new ActionButton();
            firewallBtn.Text = "Allow Firewall (Admin)";
            firewallBtn.FillColor = Theme.InputBg;
            firewallBtn.HoverColor = Theme.InputHover;
            firewallBtn.TextColor = Theme.Text;
            firewallBtn.BorderColor = Theme.CardBorder;
            firewallBtn.Radius = 2;
            firewallBtn.FontSize = 8.75f;
            firewallBtn.Click += delegate
            {
                string err;
                if (PhoneStreamServer.TryAddFirewallRule(server.Port, out err))
                {
                    SetFirewallAllowedUi(true);
                    noteLbl.ForeColor = Theme.Good;
                    noteLbl.Text = "Firewall allowed for all Wi-Fi networks, routers, and Hotspot.";
                }
                else
                {
                    UpdateFirewallButtonState();
                    noteLbl.ForeColor = Theme.Warn;
                    noteLbl.Text = "Firewall setup canceled or failed: " + (err ?? "unknown");
                }
            };

            hotspotBtn = new ActionButton();
            hotspotBtn.Text = "Laptop Hotspot";
            hotspotBtn.FillColor = Theme.InputBg;
            hotspotBtn.HoverColor = Theme.InputHover;
            hotspotBtn.TextColor = Theme.Accent;
            hotspotBtn.BorderColor = Theme.CardBorder;
            hotspotBtn.Radius = 2;
            hotspotBtn.FontSize = 8.75f;
            hotspotBtn.Click += delegate
            {
                try
                {
                    Process.Start("ms-settings:network-mobilehotspot");
                    noteLbl.ForeColor = Theme.Good;
                    noteLbl.Text = "Turn ON Mobile Hotspot, then phones can scan this QR directly!";
                }
                catch
                {
                    noteLbl.ForeColor = Theme.Warn;
                    noteLbl.Text = "Open Windows Settings -> Network -> Mobile Hotspot to share from this PC.";
                }
            };

            disconnectAllBtn = new ActionButton();
            disconnectAllBtn.Text = "Disconnect All Phones (0)";
            disconnectAllBtn.FillColor = Theme.InputBg;
            disconnectAllBtn.HoverColor = Theme.StopHover;
            disconnectAllBtn.TextColor = Theme.Muted;
            disconnectAllBtn.BorderColor = Theme.CardBorder;
            disconnectAllBtn.Radius = 2;
            disconnectAllBtn.FontSize = 8.75f;
            disconnectAllBtn.TextStyle = FontStyle.Bold;
            disconnectAllBtn.Enabled = false;
            disconnectAllBtn.Click += delegate
            {
                int kicked = server.DisconnectAllClients();
                checkedClientIds.Clear();
                RefreshClients();
                if (kicked > 0)
                {
                    noteLbl.ForeColor = Theme.Warn;
                    noteLbl.Text = "Disconnected all " + kicked + " phone(s) at once.";
                }
            };

            noteLbl = new Label();
            noteLbl.AutoSize = false;
            noteLbl.AutoEllipsis = true;
            noteLbl.ForeColor = Theme.Muted;
            noteLbl.BackColor = Theme.Bg;
            noteLbl.Font = Theme.Font(8.25f, FontStyle.Regular);
            noteLbl.Text = "Works on any Wi-Fi or Laptop Hotspot (click Allow Firewall once).";

            Controls.AddRange(new Control[]
            {
                hdr, qrPowerBtn, adapterCombo, keyLbl, keywordBox, newKeywordBtn, safeHttpsChk,
                tunnelLbl, tunnelCombo,
                qrCard, qrReadyBadge, urlLbl, copyBtn,
                countLbl, selectAllChk, clientsList, syncOneBtn, syncAllBtn,
                eqLbl, eqCombo,
                bufLbl, bufCombo,
                offLbl, offsetSlider, offsetValLbl,
                allowPhoneMicChk, firewallBtn, hotspotBtn, disconnectAllBtn, noteLbl
            });

            LayoutControls();
        }

        void CommitKeywordChange()
        {
            string clean = PhoneStreamServer.SanitizeKeyword(keywordBox.Text);
            keywordBox.Text = clean;
            if (!string.Equals(clean, server.RoomKeyword, StringComparison.Ordinal))
            {
                server.SetRoomKeyword(clean);
                UpdateQr();
                if (settingsChanged != null) settingsChanged();
                noteLbl.ForeColor = Theme.Good;
                noteLbl.Text = "Shared keyword updated: " + clean;
            }
        }

        void LayoutControls()
        {
            if (qrCard == null || ClientSize.Width <= 0 || ClientSize.Height <= 0) return;

            const int pad = 18;
            int innerW = Math.Max(320, ClientSize.Width - pad * 2);

            hdr.Bounds = new Rectangle(pad, 10, Math.Max(180, innerW - 96), 20);
            qrPowerBtn.Bounds = new Rectangle(pad + innerW - 88, 7, 88, 24);
            adapterCombo.Bounds = new Rectangle(pad, 34, innerW, 26);

            keyLbl.Bounds = new Rectangle(pad, 66, 62, 22);
            int safeW = Math.Max(96, Math.Min(116, innerW - 246));
            int kwW = Math.Max(104, innerW - 64 - 48 - safeW - 10);
            keywordBox.Bounds = new Rectangle(pad + 64, 65, kwW, 22);
            newKeywordBtn.Bounds = new Rectangle(pad + 64 + kwW + 6, 65, 46, 22);
            safeHttpsChk.Bounds = new Rectangle(pad + innerW - safeW, 66, safeW, 22);

            tunnelLbl.Bounds = new Rectangle(pad, 94, 96, 22);
            tunnelCombo.Bounds = new Rectangle(pad + 98, 93, innerW - 98, 24);

            // Fixed vertical budget outside QR & clientsList = 476px
            int availFlex = Math.Max(190, ClientSize.Height - 476);
            int qrSide = Math.Max(136, Math.Min(innerW - 24, (int)Math.Round(availFlex * 0.64)));
            if (availFlex - qrSide < 72) qrSide = Math.Max(136, availFlex - 72);
            int listH = Math.Max(72, availFlex - qrSide);

            int y = 126;
            qrCard.Bounds = new Rectangle((ClientSize.Width - qrSide) / 2, y, qrSide, qrSide);
            qrBox.Bounds = new Rectangle(6, 6, Math.Max(32, qrSide - 12), Math.Max(32, qrSide - 12));
            y += qrSide + 4;

            qrReadyBadge.Bounds = new Rectangle(pad + innerW - 140, y, 140, 18);
            y += 22;

            urlLbl.Bounds = new Rectangle(pad, y, innerW - 96, 26);
            copyBtn.Bounds = new Rectangle(pad + innerW - 88, y - 1, 88, 28);
            y += 32;

            countLbl.Bounds = new Rectangle(pad, y, innerW - 92, 20);
            selectAllChk.Bounds = new Rectangle(pad + innerW - 88, y, 88, 20);
            y += 24;

            clientsList.Bounds = new Rectangle(pad, y, innerW, listH);
            y += listH + 8;

            int halfBtn = (innerW - 8) / 2;
            syncOneBtn.Bounds = new Rectangle(pad, y, halfBtn, 28);
            syncAllBtn.Bounds = new Rectangle(pad + halfBtn + 8, y, innerW - halfBtn - 8, 28);
            y += 36;

            eqLbl.Bounds = new Rectangle(pad, y + 4, 126, 20);
            eqCombo.Bounds = new Rectangle(pad + 132, y, innerW - 132, 26);
            y += 32;

            bufLbl.Bounds = new Rectangle(pad, y + 4, 126, 20);
            bufCombo.Bounds = new Rectangle(pad + 132, y, innerW - 132, 26);
            y += 32;

            offLbl.Bounds = new Rectangle(pad, y + 2, 126, 20);
            offsetValLbl.Bounds = new Rectangle(pad + innerW - 64, y, 64, 22);
            offsetSlider.Bounds = new Rectangle(pad + 132, y, innerW - 200, 22);
            y += 30;

            allowPhoneMicChk.Bounds = new Rectangle(pad, y, innerW, 22);
            y += 28;

            int fwW = Math.Min(196, (innerW - 8) * 58 / 100);
            firewallBtn.Bounds = new Rectangle(pad, y, fwW, 28);
            hotspotBtn.Bounds = new Rectangle(pad + fwW + 8, y, Math.Max(110, innerW - fwW - 8), 28);
            y += 34;

            disconnectAllBtn.Bounds = new Rectangle(pad, y, innerW, 28);
            y += 34;

            noteLbl.Bounds = new Rectangle(pad, y, innerW, 22);
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            LayoutControls();
        }

        void OnNetworkChanged(object sender, EventArgs e)
        {
            if (IsDisposed || !IsHandleCreated) return;
            try
            {
                BeginInvoke(new Action(delegate { CheckNetworkChanged(); }));
            }
            catch { }
        }

        void CheckNetworkChanged()
        {
            if (IsDisposed) return;
            List<KeyValuePair<string, string>> ips = PhoneStreamServer.GetLocalIPv4Addresses();
            string sig = BuildAdapterSig(ips);
            if (!string.Equals(sig, lastAdapterSig, StringComparison.Ordinal))
            {
                PopulateAdaptersFromList(ips, sig, false);
                if (server.IsRunning && server.SafeHttpsEnabled)
                    server.RestartSafeHttpsTunnel();
                noteLbl.ForeColor = Theme.Good;
                if (!string.IsNullOrEmpty(activeIp) && activeIp.StartsWith("192.168.137.", StringComparison.Ordinal))
                    noteLbl.Text = "Laptop Hotspot active - QR updated automatically!";
                else
                    noteLbl.Text = "Wi-Fi changed - QR code updated automatically!";
            }
        }

        static string BuildAdapterSig(List<KeyValuePair<string, string>> ips)
        {
            StringBuilder sb = new StringBuilder();
            foreach (KeyValuePair<string, string> kv in ips)
                sb.Append(kv.Key).Append('|').Append(kv.Value).Append(';');
            return sb.ToString();
        }

        void PopulateAdapters()
        {
            List<KeyValuePair<string, string>> ips = PhoneStreamServer.GetLocalIPv4Addresses();
            PopulateAdaptersFromList(ips, BuildAdapterSig(ips), true);
        }

        void PopulateAdaptersFromList(List<KeyValuePair<string, string>> ips, string sig, bool isInitialLoad)
        {
            lastAdapterSig = sig;
            suppressEvents = true;
            adapterCombo.Items.Clear();
            int keepIdx = -1;
            int hotspotIdx = -1;
            foreach (KeyValuePair<string, string> kv in ips)
            {
                AdapterChoice ac = new AdapterChoice();
                ac.Label = kv.Key;
                ac.Ip = kv.Value;
                int idx = adapterCombo.Items.Add(ac);
                if (hotspotIdx < 0 && ac.Ip.StartsWith("192.168.137.", StringComparison.Ordinal))
                    hotspotIdx = idx;
                if (!string.IsNullOrEmpty(activeIp) && string.Equals(ac.Ip, activeIp, StringComparison.Ordinal))
                    keepIdx = idx;
            }
            suppressEvents = false;

            bool newlyActivatedHotspot = (!isInitialLoad && hotspotIdx >= 0 && !hadHotspotIp);
            hadHotspotIp = (hotspotIdx >= 0);

            if (adapterCombo.Items.Count > 0)
            {
                if (isInitialLoad)
                    adapterCombo.SelectedIndex = 0;
                else if (newlyActivatedHotspot)
                    adapterCombo.SelectedIndex = hotspotIdx;
                else if (keepIdx >= 0)
                    adapterCombo.SelectedIndex = keepIdx;
                else
                    adapterCombo.SelectedIndex = 0;
                UpdateQr();
            }
        }

        void OnSafeHttpsChanged()
        {
            if (IsDisposed || !IsHandleCreated) return;
            try
            {
                BeginInvoke(new Action(delegate
                {
                    if (IsDisposed) return;
                    UpdateQr();
                    if (!string.IsNullOrEmpty(server.SafeHttpsUrl))
                    {
                        noteLbl.ForeColor = Theme.Good;
                        bool isPinggy = server.SafeHttpsUrl.IndexOf("pinggy", StringComparison.OrdinalIgnoreCase) >= 0;
                        noteLbl.Text = isPinggy
                            ? "Fast HTTPS Ready! If phone shows a security banner, tap Continue once."
                            : "Safe HTTPS ready! Single QR works from any Wi-Fi or mobile network + phone mics.";
                    }
                    else if (safeHttpsChk != null && safeHttpsChk.Checked && !string.IsNullOrEmpty(server.SafeHttpsStatus))
                    {
                        noteLbl.ForeColor = Theme.Accent;
                        noteLbl.Text = server.SafeHttpsStatus;
                    }
                }));
            }
            catch { }
        }

        string BuildQrUrl(string ip)
        {
            string safe = server.SafeHttpsUrl;
            if (safeHttpsChk != null && safeHttpsChk.Checked && !string.IsNullOrEmpty(safe))
            {
                string kw = PhoneStreamServer.SanitizeKeyword(server.RoomKeyword);
                string full = safe + "/" + kw;
                return (full.Length <= 76) ? full : safe;
            }
            return "http://" + ip + ":" + server.Port;
        }

        void OnServerStateChanged()
        {
            if (IsDisposed || !IsHandleCreated) return;
            try
            {
                BeginInvoke(new Action(delegate
                {
                    if (IsDisposed) return;
                    UpdateQrPowerUi();
                    UpdateQr();
                    RefreshClients();
                }));
            }
            catch { }
        }

        void UpdateQrPowerUi()
        {
            bool on = server.IsRunning;
            bool ready = server.IsQrReady;
            if (qrPowerBtn != null)
            {
                if (on)
                {
                    qrPowerBtn.Text = "QR: ON";
                    qrPowerBtn.FillColor = Theme.TestActiveBg;
                    qrPowerBtn.HoverColor = Theme.Good;
                    qrPowerBtn.TextColor = Color.White;
                    qrPowerBtn.BorderColor = Color.Transparent;
                }
                else
                {
                    qrPowerBtn.Text = "QR: OFF";
                    qrPowerBtn.FillColor = Theme.StopBg;
                    qrPowerBtn.HoverColor = Theme.StopHover;
                    qrPowerBtn.TextColor = Color.White;
                    qrPowerBtn.BorderColor = Color.Transparent;
                }
                qrPowerBtn.Invalidate();
            }
            if (qrCard != null) qrCard.BackColor = (on && ready) ? Color.White : Theme.Card;
            if (qrBox != null) qrBox.Visible = (on && ready);
            if (qrOffLbl != null)
            {
                qrOffLbl.Visible = !(on && ready);
                qrOffLbl.Text = !on
                    ? "QR Code is OFF\r\nClick 'QR: OFF' at the top to enable"
                    : "Starting Safe HTTPS server...\r\nWait for the green dot below before scanning";
            }
            if (copyBtn != null) copyBtn.Enabled = (on && ready);
            if (qrReadyBadge != null)
            {
                qrReadyBadge.Ready = ready;
                qrReadyBadge.StatusText = !on ? "Server OFF" : (ready ? "QR Ready" : "Not Ready");
                qrReadyBadge.Invalidate();
            }
        }

        void UpdateQr()
        {
            if (!server.IsRunning)
            {
                urlLbl.Text = "QR Phone server is OFF";
                UpdateQrPowerUi();
                return;
            }
            UpdateQrPowerUi();
            if (!server.IsQrReady)
            {
                urlLbl.Text = server.SafeHttpsStatus ?? "Connecting Safe HTTPS...";
                noteLbl.ForeColor = Theme.Accent;
                noteLbl.Text = server.SafeHttpsStatus ?? "Generating Safe HTTPS link...";
                return;
            }
            AdapterChoice ac = adapterCombo.SelectedItem as AdapterChoice;
            string ip = ac != null ? ac.Ip : (!string.IsNullOrEmpty(activeIp) ? activeIp : "127.0.0.1");
            activeIp = ip;
            string url = BuildQrUrl(ip);
            urlLbl.Text = url;
            try
            {
                Image old = qrBox.Image;
                qrBox.Image = QrCode.RenderBitmap(url, 10, 4);
                if (old != null) old.Dispose();
            }
            catch (Exception ex)
            {
                noteLbl.ForeColor = Theme.Warn;
                noteLbl.Text = "QR error: " + ex.Message;
            }
        }

        void UpdateFirewallButtonState()
        {
            Thread t = new Thread(new ThreadStart(delegate
            {
                bool allowed = PhoneStreamServer.IsFirewallRuleAllowed(server.Port);
                if (!IsDisposed && IsHandleCreated)
                {
                    try
                    {
                        BeginInvoke(new Action(delegate
                        {
                            if (!IsDisposed) SetFirewallAllowedUi(allowed);
                        }));
                    }
                    catch { }
                }
            }));
            t.IsBackground = true;
            t.Start();
        }

        void SetFirewallAllowedUi(bool allowed)
        {
            if (firewallBtn == null || IsDisposed) return;
            if (allowed)
            {
                firewallBtn.Text = "Firewall Allowed \u2713";
                firewallBtn.FillColor = Theme.TestActiveBg;
                firewallBtn.HoverColor = Theme.Good;
                firewallBtn.TextColor = Color.White;
                firewallBtn.BorderColor = Color.Transparent;
                firewallBtn.TextStyle = FontStyle.Bold;
            }
            else
            {
                firewallBtn.Text = "Allow Firewall (Admin)";
                firewallBtn.FillColor = Theme.InputBg;
                firewallBtn.HoverColor = Theme.InputHover;
                firewallBtn.TextColor = Theme.Text;
                firewallBtn.BorderColor = Theme.CardBorder;
                firewallBtn.TextStyle = FontStyle.Regular;
            }
            firewallBtn.Invalidate();
        }

        static void GetRowActionRects(Rectangle bounds, out Rectangle micRect, out Rectangle muteRect, out Rectangle kickRect)
        {
            int btnH = Math.Max(18, bounds.Height - 8);
            int btnY = bounds.Y + (bounds.Height - btnH) / 2;
            kickRect = new Rectangle(bounds.Right - 30, btnY, 24, btnH);
            muteRect = new Rectangle(kickRect.Left - 54, btnY, 50, btnH);
            micRect = new Rectangle(muteRect.Left - 64, btnY, 60, btnH);
        }

        void OnClientsListMouseDown(object sender, MouseEventArgs e)
        {
            if (displayedClients.Count == 0) return;
            int idx = clientsList.IndexFromPoint(e.Location);
            if (idx < 0 || idx >= displayedClients.Count) return;

            PhoneClientInfo c = displayedClients[idx];
            Rectangle rowRect = clientsList.GetItemRectangle(idx);
            Rectangle micRect, muteRect, kickRect;
            GetRowActionRects(rowRect, out micRect, out muteRect, out kickRect);

            if (kickRect.Contains(e.Location))
            {
                if (server.DisconnectClient(c.Id))
                {
                    checkedClientIds.Remove(c.Id);
                    RefreshClients();
                    noteLbl.ForeColor = Theme.Warn;
                    noteLbl.Text = "Disconnected Phone " + c.SlotNumber + " (" + (c.DeviceName ?? c.RemoteIp) + ").";
                }
                return;
            }
            if (muteRect.Contains(e.Location))
            {
                bool muted = server.ToggleClientAudioMute(c.Id);
                RefreshClients();
                noteLbl.ForeColor = muted ? Theme.Warn : Theme.Good;
                noteLbl.Text = "Phone " + c.SlotNumber + (muted ? " audio MUTED by host." : " audio unmuted.");
                return;
            }
            if (micRect.Contains(e.Location))
            {
                bool allowed = server.ToggleClientMicAllowed(c.Id);
                RefreshClients();
                noteLbl.ForeColor = allowed ? Theme.Good : Theme.Muted;
                noteLbl.Text = "Phone " + c.SlotNumber + (allowed ? " mic ALLOWED." : " mic blocked.");
                return;
            }

            string id = c.Id;
            if (!checkedClientIds.Remove(id))
                checkedClientIds.Add(id);

            SyncSelectAllCheckState();
            UpdateSyncSelectedButtonText();
            clientsList.Invalidate();
        }

        void SyncSelectAllCheckState()
        {
            if (selectAllChk == null) return;
            bool allChecked = displayedClients.Count > 0;
            for (int i = 0; i < displayedClients.Count; i++)
            {
                if (!checkedClientIds.Contains(displayedClients[i].Id))
                {
                    allChecked = false;
                    break;
                }
            }
            suppressSelectAll = true;
            selectAllChk.Checked = allChecked;
            suppressSelectAll = false;
        }

        void UpdateSyncSelectedButtonText()
        {
            if (syncOneBtn == null) return;
            int cnt = 0;
            for (int i = 0; i < displayedClients.Count; i++)
            {
                if (checkedClientIds.Contains(displayedClients[i].Id)) cnt++;
            }
            syncOneBtn.Text = (cnt > 0) ? ("Sync Selected (" + cnt + ")") : "Sync Selected";
            syncOneBtn.Invalidate();
        }

        void DrawClientListItem(object sender, DrawItemEventArgs e)
        {
            if (e.Index < 0 || e.Index >= clientsList.Items.Count) return;
            bool selected = (e.State & DrawItemState.Selected) != 0;
            Color bg = selected ? Theme.InputHover : Theme.Card;
            using (SolidBrush br = new SolidBrush(bg))
                e.Graphics.FillRectangle(br, e.Bounds);

            if (displayedClients.Count == 0 || e.Index >= displayedClients.Count)
            {
                string emptyTxt = clientsList.Items[e.Index].ToString();
                TextRenderer.DrawText(e.Graphics, emptyTxt, clientsList.Font,
                    new Rectangle(e.Bounds.X + 6, e.Bounds.Y, e.Bounds.Width - 12, e.Bounds.Height),
                    Theme.Muted, TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
                return;
            }

            PhoneClientInfo c = displayedClients[e.Index];
            bool isChecked = checkedClientIds.Contains(c.Id);
            Rectangle cbRect = new Rectangle(e.Bounds.X + 6, e.Bounds.Y + (e.Bounds.Height - 15) / 2, 15, 15);
            using (SolidBrush cbBg = new SolidBrush(isChecked ? Theme.TestActiveBg : Theme.WindowBg))
                e.Graphics.FillRectangle(cbBg, cbRect);
            using (Pen cbPen = new Pen(isChecked ? Theme.Good : Theme.CardBorder, 1f))
                e.Graphics.DrawRectangle(cbPen, cbRect.X, cbRect.Y, cbRect.Width - 1, cbRect.Height - 1);
            if (isChecked)
            {
                using (Font chkFont = Theme.Font(8.5f, FontStyle.Bold))
                    TextRenderer.DrawText(e.Graphics, "\u2713", chkFont, cbRect, Color.White,
                        TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
            }

            string name = !string.IsNullOrEmpty(c.DeviceName) ? c.DeviceName : "Phone";
            string rttStr = c.RttMs > 0 ? ("RTT " + Math.Round(c.RttMs) + " ms") : "syncing...";
            string mainText = "Phone " + c.SlotNumber + "  \u2022  " + name + "  [" + c.RemoteIp + "]  \u2022  " + rttStr;

            Rectangle micRect, muteRect, kickRect;
            GetRowActionRects(e.Bounds, out micRect, out muteRect, out kickRect);

            Color mainColor = c.AudioMuted ? Theme.Muted : (c.IsSpeaking ? Theme.Good : Theme.Text);
            TextRenderer.DrawText(e.Graphics, mainText, clientsList.Font,
                new Rectangle(e.Bounds.X + 28, e.Bounds.Y, Math.Max(40, micRect.Left - e.Bounds.X - 34), e.Bounds.Height),
                mainColor, TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);

            Color micBg = c.IsSpeaking ? Theme.TestActiveBg : (c.MicAllowed ? Color.FromArgb(34, 96, 54) : Theme.InputBg);
            Color micFg = c.IsSpeaking ? Color.White : (c.MicAllowed ? Theme.Good : Theme.Muted);
            string micTxt = c.IsSpeaking ? "SPEAK" : (c.MicAllowed ? "Mic ON" : "Mic OFF");
            using (SolidBrush mb = new SolidBrush(micBg)) e.Graphics.FillRectangle(mb, micRect);
            using (Pen mp = new Pen(Theme.CardBorder, 1f)) e.Graphics.DrawRectangle(mp, micRect.X, micRect.Y, micRect.Width - 1, micRect.Height - 1);
            using (Font bf = Theme.Font(7.75f, FontStyle.Bold))
                TextRenderer.DrawText(e.Graphics, micTxt, bf, micRect, micFg,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);

            Color muteBg = c.AudioMuted ? Theme.WarnBg : Theme.InputBg;
            Color muteFg = c.AudioMuted ? Theme.Warn : Theme.Text;
            string muteTxt = c.AudioMuted ? "Muted" : "Mute";
            using (SolidBrush ub = new SolidBrush(muteBg)) e.Graphics.FillRectangle(ub, muteRect);
            using (Pen up = new Pen(Theme.CardBorder, 1f)) e.Graphics.DrawRectangle(up, muteRect.X, muteRect.Y, muteRect.Width - 1, muteRect.Height - 1);
            using (Font bf2 = Theme.Font(7.75f, FontStyle.Bold))
                TextRenderer.DrawText(e.Graphics, muteTxt, bf2, muteRect, muteFg,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);

            using (SolidBrush kb = new SolidBrush(Theme.StopBg)) e.Graphics.FillRectangle(kb, kickRect);
            using (Font kf = Theme.Font(8.25f, FontStyle.Bold))
                TextRenderer.DrawText(e.Graphics, "\u2715", kf, kickRect, Color.White,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
        }

        public void RefreshClients()
        {
            if (IsDisposed) return;
            List<PhoneClientInfo> list = server.GetConnectedClients();
            if (!server.IsRunning)
                countLbl.Text = "QR Phone server is OFF";
            else
                countLbl.Text = "Connected: " + list.Count + " / " + PhoneStreamServer.MaxClients + " phones  \u2022  Port " + server.Port;

            if (disconnectAllBtn != null)
            {
                bool hasAny = list.Count > 0;
                disconnectAllBtn.Text = "Disconnect All Phones (" + list.Count + ")";
                disconnectAllBtn.Enabled = hasAny;
                disconnectAllBtn.FillColor = hasAny ? Theme.StopBg : Theme.InputBg;
                disconnectAllBtn.TextColor = hasAny ? Color.White : Theme.Muted;
                disconnectAllBtn.BorderColor = hasAny ? Color.Transparent : Theme.CardBorder;
                disconnectAllBtn.Invalidate();
            }

            StringBuilder sig = new StringBuilder();
            sig.Append(server.IsRunning ? "ON:" : "OFF:");
            HashSet<string> liveIds = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < list.Count; i++)
            {
                PhoneClientInfo c = list[i];
                liveIds.Add(c.Id);
                sig.Append(c.Id).Append('#').Append(c.SlotNumber).Append('|')
                   .Append(c.DeviceName).Append('|').Append(c.RemoteIp).Append('|')
                   .Append(Math.Round(c.RttMs)).Append('|')
                   .Append(c.MicAllowed ? 'A' : 'a')
                   .Append(c.MicEnabled ? '1' : '0')
                   .Append(c.AudioMuted ? 'M' : 'm')
                   .Append(c.IsSpeaking ? 'S' : '_').Append(';');
            }
            checkedClientIds.IntersectWith(liveIds);

            string newSig = sig.ToString();
            if (string.Equals(newSig, lastClientsSig, StringComparison.Ordinal) && clientsList.Items.Count > 0)
            {
                SyncSelectAllCheckState();
                UpdateSyncSelectedButtonText();
                return;
            }
            lastClientsSig = newSig;

            string prevId = null;
            int prevIdx = clientsList.SelectedIndex;
            if (prevIdx >= 0 && prevIdx < displayedClients.Count)
                prevId = displayedClients[prevIdx].Id;

            displayedClients = list;
            clientsList.BeginUpdate();
            clientsList.Items.Clear();
            int restoreIdx = -1;
            if (list.Count == 0)
            {
                clientsList.Items.Add("No phones connected yet - scan the QR code above with any phone camera.");
            }
            else
            {
                for (int i = 0; i < list.Count; i++)
                {
                    PhoneClientInfo c = list[i];
                    string name = !string.IsNullOrEmpty(c.DeviceName) ? c.DeviceName : "Phone";
                    string rttStr = c.RttMs > 0 ? ("RTT " + Math.Round(c.RttMs) + " ms") : "syncing...";
                    clientsList.Items.Add("Phone " + c.SlotNumber + "  " + name + "  [" + c.RemoteIp + "]  " + rttStr);
                    if (prevId != null && string.Equals(c.Id, prevId, StringComparison.Ordinal))
                        restoreIdx = i;
                }
            }
            if (restoreIdx >= 0) clientsList.SelectedIndex = restoreIdx;
            clientsList.EndUpdate();
            SyncSelectAllCheckState();
            UpdateSyncSelectedButtonText();
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            NetworkChange.NetworkAddressChanged -= OnNetworkChanged;
            server.SafeHttpsChanged -= OnSafeHttpsChanged;
            server.ServerStateChanged -= OnServerStateChanged;
            if (refreshTimer != null)
            {
                refreshTimer.Stop();
                refreshTimer.Dispose();
                refreshTimer = null;
            }
            if (qrBox != null && qrBox.Image != null)
            {
                qrBox.Image.Dispose();
                qrBox.Image = null;
            }
            base.OnFormClosing(e);
        }
    }
}
