// MultiHeadphone - QR Code & Multi-Phone Wi-Fi Audio manager dialog (C# 5 compatible).
using System;
using System.Collections.Generic;
using System.Drawing;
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

        ComboBox adapterCombo;
        PictureBox qrBox;
        Label urlLbl;
        ActionButton copyBtn;
        Label countLbl;
        ListBox clientsList;
        ActionButton syncOneBtn;
        ActionButton syncAllBtn;
        List<PhoneClientInfo> displayedClients = new List<PhoneClientInfo>();
        ComboBox eqCombo;
        ComboBox bufCombo;
        DarkSlider offsetSlider;
        Label offsetValLbl;
        ActionButton firewallBtn;
        Label noteLbl;
        System.Windows.Forms.Timer refreshTimer;
        bool suppressEvents;
        string lastAdapterSig = "";
        string activeIp = "";

        sealed class AdapterChoice
        {
            public string Label;
            public string Ip;
            public override string ToString() { return Label; }
        }

        public PhoneQrDialog(PhoneStreamServer phoneServer, Action onSettingsChanged)
        {
            server = phoneServer;
            settingsChanged = onSettingsChanged;

            Text = "Connect 20+ Phones via QR Code";
            BackColor = Theme.Bg;
            ForeColor = Theme.Text;
            Font = Theme.Font(9.25f, FontStyle.Regular);
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            StartPosition = FormStartPosition.CenterParent;
            ClientSize = new Size(440, 666);

            HandleCreated += delegate { Theme.ApplyTitleBar(Handle); };

            BuildLayout();
            PopulateAdapters();
            RefreshClients();
            UpdateFirewallButtonState();

            NetworkChange.NetworkAddressChanged += OnNetworkChanged;

            refreshTimer = new System.Windows.Forms.Timer();
            refreshTimer.Interval = 1000;
            refreshTimer.Tick += delegate
            {
                CheckNetworkChanged();
                RefreshClients();
            };
            refreshTimer.Start();
        }

        void BuildLayout()
        {
            const int pad = 18;
            int innerW = ClientSize.Width - pad * 2;

            Label hdr = new Label();
            hdr.Text = "NETWORK / WI-FI ADAPTER (SAME QR FOR ALL PHONES)";
            hdr.AutoSize = true;
            hdr.ForeColor = Theme.Muted;
            hdr.BackColor = Theme.Bg;
            hdr.Font = Theme.Font(8.25f, FontStyle.Bold);
            hdr.Location = new Point(pad, 14);

            adapterCombo = new ComboBox();
            adapterCombo.DropDownStyle = ComboBoxStyle.DropDownList;
            adapterCombo.BackColor = Theme.WindowBg;
            adapterCombo.ForeColor = Theme.Text;
            adapterCombo.Font = Theme.Font(9.25f, FontStyle.Regular);
            adapterCombo.Bounds = new Rectangle(pad, 36, innerW, 28);
            adapterCombo.SelectedIndexChanged += delegate { UpdateQr(); };

            Panel qrCard = new Panel();
            qrCard.BackColor = Color.White;
            qrCard.Bounds = new Rectangle((ClientSize.Width - 220) / 2, 74, 220, 220);

            qrBox = new PictureBox();
            qrBox.SizeMode = PictureBoxSizeMode.Zoom;
            qrBox.BackColor = Color.White;
            qrBox.Bounds = new Rectangle(6, 6, 208, 208);
            qrCard.Controls.Add(qrBox);

            urlLbl = new Label();
            urlLbl.AutoSize = false;
            urlLbl.TextAlign = ContentAlignment.MiddleLeft;
            urlLbl.ForeColor = Theme.Accent;
            urlLbl.BackColor = Theme.Bg;
            urlLbl.Font = Theme.Font(9.5f, FontStyle.Bold);
            urlLbl.Bounds = new Rectangle(pad, 304, innerW - 96, 26);

            copyBtn = new ActionButton();
            copyBtn.Text = "Copy Link";
            copyBtn.FillColor = Theme.InputBg;
            copyBtn.HoverColor = Theme.InputHover;
            copyBtn.TextColor = Theme.Text;
            copyBtn.BorderColor = Theme.CardBorder;
            copyBtn.Radius = 2;
            copyBtn.FontSize = 8.75f;
            copyBtn.Bounds = new Rectangle(pad + innerW - 88, 303, 88, 28);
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
            countLbl.Bounds = new Rectangle(pad, 338, innerW, 22);

            clientsList = new ListBox();
            clientsList.BackColor = Theme.Card;
            clientsList.ForeColor = Theme.Text;
            clientsList.BorderStyle = BorderStyle.FixedSingle;
            clientsList.Font = Theme.Font(8.75f, FontStyle.Regular);
            clientsList.Bounds = new Rectangle(pad, 364, innerW, 74);

            int halfBtn = (innerW - 8) / 2;
            syncOneBtn = new ActionButton();
            syncOneBtn.Text = "Sync Selected";
            syncOneBtn.FillColor = Theme.InputBg;
            syncOneBtn.HoverColor = Theme.InputHover;
            syncOneBtn.TextColor = Theme.Accent;
            syncOneBtn.BorderColor = Theme.CardBorder;
            syncOneBtn.Radius = 2;
            syncOneBtn.FontSize = 8.75f;
            syncOneBtn.TextStyle = FontStyle.Bold;
            syncOneBtn.Bounds = new Rectangle(pad, 444, halfBtn, 28);
            syncOneBtn.Click += delegate
            {
                int idx = clientsList.SelectedIndex;
                if (idx >= 0 && idx < displayedClients.Count)
                {
                    PhoneClientInfo chosen = displayedClients[idx];
                    server.TriggerClientResync(chosen.Id);
                    noteLbl.ForeColor = Theme.Good;
                    noteLbl.Text = "Syncing " + (chosen.DeviceName ?? chosen.RemoteIp) + "...";
                }
                else
                {
                    noteLbl.ForeColor = Theme.Warn;
                    noteLbl.Text = "Select a connected phone from the list first (or click Sync All Phones).";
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
            syncAllBtn.Bounds = new Rectangle(pad + halfBtn + 8, 444, innerW - halfBtn - 8, 28);
            syncAllBtn.Click += delegate
            {
                server.TriggerClientResync(null);
                noteLbl.ForeColor = Theme.Good;
                noteLbl.Text = "Syncing all connected phones (" + displayedClients.Count + ")...";
            };

            // Default Phone EQ
            Label eqLbl = new Label();
            eqLbl.Text = "Default Phone EQ";
            eqLbl.ForeColor = Theme.Muted;
            eqLbl.BackColor = Theme.Bg;
            eqLbl.Font = Theme.Font(8.75f, FontStyle.Regular);
            eqLbl.Bounds = new Rectangle(pad, 488, 126, 22);

            eqCombo = new ComboBox();
            eqCombo.DropDownStyle = ComboBoxStyle.DropDownList;
            eqCombo.BackColor = Theme.WindowBg;
            eqCombo.ForeColor = Theme.Text;
            eqCombo.Font = Theme.Font(9.0f, FontStyle.Regular);
            eqCombo.Bounds = new Rectangle(pad + 132, 484, innerW - 132, 28);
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
            Label bufLbl = new Label();
            bufLbl.Text = "Wi-Fi Buffer";
            bufLbl.ForeColor = Theme.Muted;
            bufLbl.BackColor = Theme.Bg;
            bufLbl.Font = Theme.Font(8.75f, FontStyle.Regular);
            bufLbl.Bounds = new Rectangle(pad, 524, 126, 22);

            bufCombo = new ComboBox();
            bufCombo.DropDownStyle = ComboBoxStyle.DropDownList;
            bufCombo.BackColor = Theme.WindowBg;
            bufCombo.ForeColor = Theme.Text;
            bufCombo.Font = Theme.Font(9.0f, FontStyle.Regular);
            bufCombo.Bounds = new Rectangle(pad + 132, 520, innerW - 132, 28);
            bufCombo.Items.AddRange(new object[]
            {
                "140 ms (Fast LAN)",
                "200 ms (Balanced / iPhone)",
                "280 ms (Crowded Event)"
            });

            // Phone Sync Offset
            Label offLbl = new Label();
            offLbl.Text = "Phone Sync Offset";
            offLbl.ForeColor = Theme.Muted;
            offLbl.BackColor = Theme.Bg;
            offLbl.Font = Theme.Font(8.75f, FontStyle.Regular);
            offLbl.Bounds = new Rectangle(pad, 560, 126, 22);

            offsetValLbl = new Label();
            offsetValLbl.TextAlign = ContentAlignment.MiddleRight;
            offsetValLbl.ForeColor = Theme.Text;
            offsetValLbl.BackColor = Theme.Bg;
            offsetValLbl.Font = Theme.Font(8.75f, FontStyle.Regular);
            offsetValLbl.Bounds = new Rectangle(pad + innerW - 64, 558, 64, 22);

            offsetSlider = new DarkSlider();
            offsetSlider.Minimum = -200;
            offsetSlider.Maximum = 200;
            offsetSlider.Bounds = new Rectangle(pad + 132, 558, innerW - 200, 22);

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

            firewallBtn = new ActionButton();
            firewallBtn.Text = "Allow Firewall (Admin)";
            firewallBtn.FillColor = Theme.InputBg;
            firewallBtn.HoverColor = Theme.InputHover;
            firewallBtn.TextColor = Theme.Text;
            firewallBtn.BorderColor = Theme.CardBorder;
            firewallBtn.Radius = 2;
            firewallBtn.FontSize = 8.75f;
            firewallBtn.Bounds = new Rectangle(pad, 594, 168, 28);
            firewallBtn.Click += delegate
            {
                string err;
                if (PhoneStreamServer.TryAddFirewallRule(server.Port, out err))
                {
                    SetFirewallAllowedUi(true);
                    noteLbl.ForeColor = Theme.Good;
                    noteLbl.Text = "Firewall allowed for TCP port " + server.Port + " (all routers/subnets).";
                }
                else
                {
                    UpdateFirewallButtonState();
                    noteLbl.ForeColor = Theme.Warn;
                    noteLbl.Text = "Firewall setup canceled or failed: " + (err ?? "unknown");
                }
            };

            noteLbl = new Label();
            noteLbl.AutoSize = false;
            noteLbl.ForeColor = Theme.Muted;
            noteLbl.BackColor = Theme.Bg;
            noteLbl.Font = Theme.Font(8.25f, FontStyle.Regular);
            noteLbl.Text = "Same QR works for 20+ phones. Auto-syncs in <250ms on connect.";
            noteLbl.Bounds = new Rectangle(pad, 630, innerW, 24);

            Controls.AddRange(new Control[]
            {
                hdr, adapterCombo, qrCard, urlLbl, copyBtn,
                countLbl, clientsList, syncOneBtn, syncAllBtn,
                eqLbl, eqCombo,
                bufLbl, bufCombo,
                offLbl, offsetSlider, offsetValLbl,
                firewallBtn, noteLbl
            });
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
                PopulateAdaptersFromList(ips, sig);
                noteLbl.ForeColor = Theme.Good;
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
            PopulateAdaptersFromList(ips, BuildAdapterSig(ips));
        }

        void PopulateAdaptersFromList(List<KeyValuePair<string, string>> ips, string sig)
        {
            lastAdapterSig = sig;
            suppressEvents = true;
            adapterCombo.Items.Clear();
            int keepIdx = -1;
            foreach (KeyValuePair<string, string> kv in ips)
            {
                AdapterChoice ac = new AdapterChoice();
                ac.Label = kv.Key;
                ac.Ip = kv.Value;
                int idx = adapterCombo.Items.Add(ac);
                if (!string.IsNullOrEmpty(activeIp) && string.Equals(ac.Ip, activeIp, StringComparison.Ordinal))
                    keepIdx = idx;
            }
            suppressEvents = false;
            if (adapterCombo.Items.Count > 0)
            {
                adapterCombo.SelectedIndex = (keepIdx >= 0) ? keepIdx : 0;
                UpdateQr();
            }
        }

        void UpdateQr()
        {
            AdapterChoice ac = adapterCombo.SelectedItem as AdapterChoice;
            if (ac == null) return;
            activeIp = ac.Ip;
            string url = "http://" + ac.Ip + ":" + server.Port;
            urlLbl.Text = url;
            try
            {
                Image old = qrBox.Image;
                qrBox.Image = QrCode.RenderBitmap(url, 7, 4);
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

        public void RefreshClients()
        {
            if (IsDisposed) return;
            List<PhoneClientInfo> list = server.GetConnectedClients();
            countLbl.Text = "Connected: " + list.Count + " / " + PhoneStreamServer.MaxClients + " phones  \u2022  Port " + server.Port;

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
                    clientsList.Items.Add("#" + (i + 1) + "  " + name + "  [" + c.RemoteIp + "]  \u2022  " + rttStr);
                    if (prevId != null && string.Equals(c.Id, prevId, StringComparison.Ordinal))
                        restoreIdx = i;
                }
            }
            if (restoreIdx >= 0) clientsList.SelectedIndex = restoreIdx;
            clientsList.EndUpdate();
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            NetworkChange.NetworkAddressChanged -= OnNetworkChanged;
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
