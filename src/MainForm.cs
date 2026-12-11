// MultiHeadphone - Widescreen desktop studio UI, system tray background mode, QR phone sync, and settings persistence (C# 5 compatible).
using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Text;
using System.Windows.Forms;
using Microsoft.Win32;

namespace MultiHeadphone
{
    internal sealed class SourceItem
    {
        public string Id;      // null = System Audio (All Apps) or App PID
        public uint ProcessId; // >0 = specific app via Windows 11 Process Loopback
        public string Name;
        public EDataFlow Flow;
        public override string ToString() { return Name; }
    }

    internal sealed class MainForm : Form
    {
        const int Pad = 18;
        const int LeftColW = 396;
        const int HeaderH = 54;
        const int MaxSlots = 4;
        const string StartupRunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        const string StartupRunName = "MultiHeadphone";

        readonly AudioEngine engine = new AudioEngine();
        readonly PhoneStreamServer phoneServer = new PhoneStreamServer();
        readonly List<AudioDeviceInfo> renderDevices = new List<AudioDeviceInfo>();
        readonly List<AudioDeviceInfo> captureDevices = new List<AudioDeviceInfo>();
        readonly List<OutputSlotConfig> slots = new List<OutputSlotConfig>();

        // Header bar
        Panel headerBar;
        Label brandLbl;
        Label versionLbl;
        ActionButton updateBtn;
        Label statusDot;
        Label statusText;
        ActionButton phonesBtn;
        ActionButton quitBtn;
        UpdateCheckResult pendingUpdate;

        // Left column cards
        RoundedCard srcCard;
        Label srcHdrLbl;
        CheckBox showAllChk;
        ComboBox sourceCombo;
        ActionButton refreshBtn;
        Label mixerLbl;
        ComboBox mixerCombo;
        CheckBox boostChk;
        Label jitterLbl;
        ComboBox jitterCombo;

        RoundedCard micCard;
        Label micHdrLbl;
        CheckBox micEchoChk;
        ActionButton micToggleBtn;
        ComboBox micCombo;
        Label micVolLbl;
        DarkSlider micVolSlider;
        Label micVolVal;

        RoundedCard outCard;
        Label outHdrLbl;
        CheckBox linkVolumesChk;
        Panel dropdownsPanel;
        ActionButton addDeviceBtn;
        ActionButton testBtn;
        ActionButton syncBtn;
        ActionButton shareBtn;
        CheckBox launchAtStartupChk;
        CheckBox autoSyncBgChk;

        // Right column
        Label cardsHdrLbl;
        Label btNoticeLbl;
        Panel cardsPanel;
        PhoneQrDialog qrDialog;

        bool isAutoSyncing;
        bool anyBluetoothSelected;

        // Tray icon & taskbar virtual-device watcher
        NotifyIcon tray;
        ToolStripMenuItem trayShareItem;
        ToolStripMenuItem trayTestItem;
        ToolStripMenuItem trayQrItem;
        ToolStripMenuItem trayAutoSyncItem;
        System.Windows.Forms.Timer taskbarTimer;
        System.Windows.Forms.Timer bgAutoSyncTimer;
        System.Windows.Forms.Timer connectSyncTimer;
        System.Windows.Forms.Timer saveTimer;
        string virtualSpeakerId;
        string previousDefaultId;
        bool switchedToVirtual;
        string lastObservedDefaultId;
        string lastDeviceListSignature = "";
        int pollTickCount;
        bool reallyExit;
        bool shownTrayTip;
        bool resumeShareAfterTest;
        bool suppressEvents;
        bool pendingAutoSync = true;
        bool startupConfigured;

        static string SettingsPath
        {
            get
            {
                return Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                    @"MultiHeadphone\settings.ini");
            }
        }

        public MainForm()
        {
            Text = "MultiHeadphone";
            BackColor = Theme.Bg;
            ForeColor = Theme.Text;
            Font = Theme.Font(9.5f, FontStyle.Regular);
            FormBorderStyle = FormBorderStyle.Sizable;
            MaximizeBox = true;
            MinimumSize = new Size(860, 596);
            StartPosition = FormStartPosition.CenterScreen;
            ClientSize = new Size(940, 656);
            DoubleBuffered = true;

            try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }
            HandleCreated += delegate { Theme.ApplyTitleBar(Handle); };
            Microsoft.Win32.SystemEvents.UserPreferenceChanged += OnSystemThemeChanged;

            // Start with 2 output slots (A and B)
            slots.Add(new OutputSlotConfig());
            slots.Add(new OutputSlotConfig());

            BuildUI();
            BuildTray();

            engine.StatusError += delegate(string err)
            {
                if (IsDisposed) return;
                try { BeginInvoke(new Action(delegate { SetStatus(Theme.Warn, err); })); } catch { }
            };

            // Safety: ensure no app sessions were left muted from an interrupted sync
            try { AudioDevices.UnmuteAllAppSessions(); } catch { }

            phoneServer.AttachEngine(engine);
            LoadDevicesAndSettings();
            RebuildOutputControls();
            UpdateButtons();

            try
            {
                if (phoneServer.QrEnabled)
                    phoneServer.Start(engine, PhoneStreamServer.DefaultPort);
            }
            catch { }
            phoneServer.ClientsChanged += delegate
            {
                if (IsDisposed) return;
                try { BeginInvoke(new Action(delegate { UpdatePhoneCountLabel(); })); } catch { }
            };
            phoneServer.ServerStateChanged += delegate
            {
                if (IsDisposed) return;
                try { BeginInvoke(new Action(delegate { UpdatePhoneCountLabel(); })); } catch { }
            };
            UpdatePhoneCountLabel();

            connectSyncTimer = new System.Windows.Forms.Timer();
            connectSyncTimer.Interval = 800;
            connectSyncTimer.Tick += delegate
            {
                connectSyncTimer.Stop();
                if (engine.IsSharing && !isAutoSyncing && !engine.IsTesting && CountConnectedOutputSlots() >= 2)
                {
                    pendingAutoSync = false;
                    RunLiveAutoSync(true);
                }
            };

            StartTaskbarWatcher();
            bgAutoSyncTimer = new System.Windows.Forms.Timer();
            bgAutoSyncTimer.Interval = 600000; // every 10 minutes
            bgAutoSyncTimer.Tick += delegate
            {
                if (autoSyncBgChk != null && autoSyncBgChk.Checked
                    && engine.IsSharing && engine.IsAudioActive
                    && !isAutoSyncing && !engine.IsTesting)
                {
                    RunBackgroundAutoSync();
                }
            };
            bgAutoSyncTimer.Start();

            saveTimer = new System.Windows.Forms.Timer();
            saveTimer.Interval = 400;
            saveTimer.Tick += delegate { saveTimer.Stop(); WriteSettingsToDisk(); };

            Shown += delegate { BeginUpdateCheck(); };
        }

        void BeginUpdateCheck()
        {
            AppUpdater.CheckForUpdateAsync(delegate(UpdateCheckResult res)
            {
                if (IsDisposed || !IsHandleCreated || res == null || !res.UpdateAvailable) return;
                try
                {
                    BeginInvoke(new Action(delegate
                    {
                        if (IsDisposed) return;
                        pendingUpdate = res;
                        updateBtn.Text = "Update v" + res.RemoteVersion;
                        updateBtn.Visible = true;
                        LayoutHeader();
                    }));
                }
                catch { }
            });
        }

        void PerformAppUpdate()
        {
            if (pendingUpdate == null || !pendingUpdate.UpdateAvailable) return;
            updateBtn.Enabled = false;
            updateBtn.Text = "Updating...";
            SetStatus(Theme.Accent, "Downloading MultiHeadphone v" + pendingUpdate.RemoteVersion + "...");

            string url = pendingUpdate.DownloadUrl;
            System.Threading.Thread t = new System.Threading.Thread(new System.Threading.ThreadStart(delegate
            {
                string err;
                bool ok = AppUpdater.DownloadAndApplyUpdate(url, out err);
                if (!IsDisposed)
                {
                    try
                    {
                        BeginInvoke(new Action(delegate
                        {
                            if (ok)
                            {
                                SetStatus(Theme.Good, "Update downloaded! Restarting...");
                                QuitApp();
                            }
                            else
                            {
                                updateBtn.Enabled = true;
                                updateBtn.Text = "Update v" + pendingUpdate.RemoteVersion;
                                SetStatus(Theme.Warn, err ?? "Update failed.");
                            }
                        }));
                    }
                    catch { }
                }
            }));
            t.IsBackground = true;
            t.Start();
        }

        void SaveSettings()
        {
            if (saveTimer != null)
            {
                saveTimer.Stop();
                saveTimer.Start();
            }
            else
            {
                WriteSettingsToDisk();
            }
        }

        void StartTaskbarWatcher()
        {
            try { lastObservedDefaultId = AudioDevices.GetDefaultDeviceId(EDataFlow.Render); } catch { }
            taskbarTimer = new System.Windows.Forms.Timer();
            taskbarTimer.Interval = 600;
            taskbarTimer.Tick += delegate { PollTaskbarSelection(); };
            taskbarTimer.Start();

            // Auto-activate on launch: set MultiHeadphone as Windows default speaker, start sharing, and sync once audio plays
            if (!string.IsNullOrEmpty(virtualSpeakerId))
            {
                try
                {
                    if (!string.Equals(lastObservedDefaultId, virtualSpeakerId, StringComparison.OrdinalIgnoreCase))
                    {
                        previousDefaultId = lastObservedDefaultId;
                        AudioDevices.SetDefaultRenderDevice(virtualSpeakerId);
                        lastObservedDefaultId = virtualSpeakerId;
                        switchedToVirtual = true;
                    }
                }
                catch { }
            }
            if (!engine.IsSharing && CountConnectedOutputSlots() >= 1)
            {
                pendingAutoSync = true;
                RestartSharing();
            }
            if (engine.IsSharing && CountConnectedOutputSlots() >= 2 && connectSyncTimer != null)
            {
                connectSyncTimer.Stop();
                connectSyncTimer.Interval = 1200;
                connectSyncTimer.Start();
            }
        }

        int CountConnectedOutputSlots()
        {
            int c = 0;
            foreach (OutputSlotConfig s in slots)
                if (s != null && !string.IsNullOrEmpty(s.DeviceId)) c++;
            return c;
        }

        void PollTaskbarSelection()
        {
            if (engine.IsTesting || isAutoSyncing) return;

            pollTickCount++;
            if (pollTickCount % 2 == 0)
            {
                CheckForDeviceListChanges();
            }

            if (pendingAutoSync && autoSyncBgChk != null && autoSyncBgChk.Checked
                && engine.IsSharing && engine.IsAudioActive && CountConnectedOutputSlots() >= 2)
            {
                pendingAutoSync = false;
                RunBackgroundAutoSync();
            }

            if (string.IsNullOrEmpty(virtualSpeakerId)) return;
            string curDef = null;
            try { curDef = AudioDevices.GetDefaultDeviceId(EDataFlow.Render); } catch { return; }
            if (string.Equals(curDef, lastObservedDefaultId, StringComparison.OrdinalIgnoreCase)) return;

            bool wasVirtual = string.Equals(lastObservedDefaultId, virtualSpeakerId, StringComparison.OrdinalIgnoreCase);
            bool isVirtual = string.Equals(curDef, virtualSpeakerId, StringComparison.OrdinalIgnoreCase);
            if (!isVirtual && !string.IsNullOrEmpty(curDef)) previousDefaultId = curDef;
            lastObservedDefaultId = curDef;

            if (isVirtual && !engine.IsSharing)
            {
                switchedToVirtual = false;
                RestartSharing();
            }
            else if (wasVirtual && !isVirtual && engine.IsSharing)
            {
                switchedToVirtual = false;
                engine.Stop();
                SetStatus(Theme.Muted, "Ready");
                UpdateButtons();
            }
        }

        void CheckForDeviceListChanges()
        {
            try
            {
                List<AudioDeviceInfo> allRender = AudioDevices.ListDevices(EDataFlow.Render);
                StringBuilder sig = new StringBuilder();
                foreach (AudioDeviceInfo d in allRender)
                    sig.Append(d.Id).Append('|').Append(d.Name).Append(';');
                string curSig = sig.ToString();
                if (curSig != lastDeviceListSignature)
                {
                    if (Control.MouseButtons != MouseButtons.None) return;
                    foreach (Control c in dropdownsPanel.Controls)
                    {
                        ComboBox cb = c as ComboBox;
                        if (cb != null && cb.DroppedDown) return;
                    }
                    if (sourceCombo != null && sourceCombo.DroppedDown) return;
                    if (micCombo != null && micCombo.DroppedDown) return;
                    if (mixerCombo != null && mixerCombo.DroppedDown) return;
                    if (cardsPanel != null)
                    {
                        foreach (Control card in cardsPanel.Controls)
                        {
                            foreach (Control cc in card.Controls)
                            {
                                ComboBox ccb = cc as ComboBox;
                                if (ccb != null && ccb.DroppedDown) return;
                            }
                        }
                    }
                    RefreshDeviceLists();
                }
            }
            catch { }
        }

        void RestoreRealSpeakerIfNeeded()
        {
            if (string.IsNullOrEmpty(virtualSpeakerId)) return;
            try
            {
                string curDef = AudioDevices.GetDefaultDeviceId(EDataFlow.Render);
                if (!string.Equals(curDef, virtualSpeakerId, StringComparison.OrdinalIgnoreCase)) return;
                string target = previousDefaultId;
                if (string.IsNullOrEmpty(target) || string.Equals(target, virtualSpeakerId, StringComparison.OrdinalIgnoreCase))
                {
                    if (renderDevices.Count > 0) target = renderDevices[0].Id;
                }
                if (!string.IsNullOrEmpty(target))
                {
                    AudioDevices.SetDefaultRenderDevice(target);
                    lastObservedDefaultId = target;
                }
            }
            catch { }
            switchedToVirtual = false;
        }

        void BuildUI()
        {
            // TOP HEADER BAR
            headerBar = new Panel();
            headerBar.BackColor = Theme.Card;
            headerBar.Bounds = new Rectangle(0, 0, ClientSize.Width, HeaderH);
            headerBar.Paint += delegate(object s, PaintEventArgs pe)
            {
                using (Pen p = new Pen(Theme.CardBorder, 1f))
                    pe.Graphics.DrawLine(p, 0, headerBar.Height - 1, headerBar.Width, headerBar.Height - 1);
            };

            brandLbl = new Label();
            brandLbl.Text = "MultiHeadphone";
            brandLbl.AutoSize = true;
            brandLbl.ForeColor = Theme.Text;
            brandLbl.BackColor = Theme.Card;
            brandLbl.Font = Theme.Font(13.5f, FontStyle.Bold);
            brandLbl.Location = new Point(Pad, 13);

            versionLbl = new Label();
            versionLbl.Text = "v" + AppUpdater.CurrentVersion;
            versionLbl.AutoSize = true;
            versionLbl.ForeColor = Theme.Muted;
            versionLbl.BackColor = Theme.Card;
            versionLbl.Font = Theme.Font(8.5f, FontStyle.Regular);
            versionLbl.Location = new Point(170, 20);

            updateBtn = new ActionButton();
            updateBtn.Text = "Update";
            updateBtn.FillColor = Theme.TestActiveBg;
            updateBtn.HoverColor = Theme.Good;
            updateBtn.TextColor = Color.White;
            updateBtn.BorderColor = Color.Transparent;
            updateBtn.Radius = 4;
            updateBtn.FontSize = 8.5f;
            updateBtn.TextStyle = FontStyle.Bold;
            updateBtn.Size = new Size(106, 26);
            updateBtn.Visible = false;
            updateBtn.Click += delegate { PerformAppUpdate(); };

            statusDot = new Label();
            statusDot.Text = "\u25CF";
            statusDot.AutoSize = true;
            statusDot.ForeColor = Theme.Muted;
            statusDot.BackColor = Theme.Card;
            statusDot.Font = Theme.Font(9f, FontStyle.Regular);

            statusText = new Label();
            statusText.Text = "Ready";
            statusText.AutoSize = false;
            statusText.AutoEllipsis = true;
            statusText.TextAlign = ContentAlignment.MiddleRight;
            statusText.ForeColor = Theme.Muted;
            statusText.BackColor = Theme.Card;
            statusText.Font = Theme.Font(8.75f, FontStyle.Regular);

            phonesBtn = new ActionButton();
            phonesBtn.Text = "QR Phones (0)";
            phonesBtn.FillColor = Theme.InputBg;
            phonesBtn.HoverColor = Theme.InputHover;
            phonesBtn.TextColor = Theme.Good;
            phonesBtn.BorderColor = Theme.CardBorder;
            phonesBtn.Radius = 4;
            phonesBtn.FontSize = 9.0f;
            phonesBtn.TextStyle = FontStyle.Bold;
            phonesBtn.Size = new Size(134, 28);
            phonesBtn.Click += delegate { ShowQrDialog(); };

            quitBtn = new ActionButton();
            quitBtn.Text = "Quit";
            quitBtn.FillColor = Theme.InputBg;
            quitBtn.HoverColor = Theme.StopBg;
            quitBtn.TextColor = Theme.Text;
            quitBtn.BorderColor = Theme.CardBorder;
            quitBtn.Radius = 4;
            quitBtn.FontSize = 8.75f;
            quitBtn.Size = new Size(58, 28);
            quitBtn.Click += delegate { QuitApp(); };

            headerBar.Controls.AddRange(new Control[]
            {
                brandLbl, versionLbl, updateBtn, statusDot, statusText, phonesBtn, quitBtn
            });

            // LEFT CARD 1: AUDIO SOURCE & VOLUME MIXER
            srcCard = new RoundedCard();
            srcHdrLbl = new Label();
            srcHdrLbl.Text = "AUDIO SOURCE";
            srcHdrLbl.AutoSize = true;
            srcHdrLbl.ForeColor = Theme.Muted;
            srcHdrLbl.BackColor = Theme.Card;
            srcHdrLbl.Font = Theme.Font(8.25f, FontStyle.Bold);
            srcHdrLbl.Location = new Point(14, 12);

            showAllChk = new CheckBox();
            showAllChk.Text = "Show all";
            showAllChk.AutoSize = true;
            showAllChk.ForeColor = Theme.Text;
            showAllChk.BackColor = Theme.Card;
            showAllChk.Location = new Point(LeftColW - 86, 10);
            showAllChk.CheckedChanged += delegate { PopulateSources(); };

            sourceCombo = MakeDarkCombo(14, 36, LeftColW - 64);
            sourceCombo.SelectedIndexChanged += delegate
            {
                if (!suppressEvents)
                {
                    SaveSettings();
                    if (engine.IsSharing) RestartSharing();
                }
            };

            refreshBtn = new ActionButton();
            refreshBtn.Text = "\u21BB";
            refreshBtn.FillColor = Theme.InputBg;
            refreshBtn.HoverColor = Theme.InputHover;
            refreshBtn.TextColor = Theme.Text;
            refreshBtn.BorderColor = Theme.CardBorder;
            refreshBtn.Radius = 3;
            refreshBtn.FontSize = 11f;
            refreshBtn.Bounds = new Rectangle(LeftColW - 44, 35, 30, 28);
            refreshBtn.Click += delegate { RefreshDeviceLists(); };

            mixerLbl = new Label();
            mixerLbl.Text = "Mixer";
            mixerLbl.AutoSize = true;
            mixerLbl.ForeColor = Theme.Muted;
            mixerLbl.BackColor = Theme.Card;
            mixerLbl.Font = Theme.Font(8.75f, FontStyle.Bold);
            mixerLbl.Location = new Point(14, 80);

            mixerCombo = MakeDarkCombo(64, 75, LeftColW - 188);
            mixerCombo.Items.AddRange(new object[]
            {
                "Normal",
                "Music (Bass & Vocal)",
                "Movie (Cinema)"
            });
            mixerCombo.SelectedIndex = 0;
            mixerCombo.SelectedIndexChanged += delegate
            {
                engine.SoundPresetIndex = Math.Max(0, mixerCombo.SelectedIndex);
                if (!suppressEvents) SaveSettings();
            };

            boostChk = new CheckBox();
            boostChk.Text = "Vol Booster";
            boostChk.AutoSize = true;
            boostChk.ForeColor = Theme.Text;
            boostChk.BackColor = Theme.Card;
            boostChk.Location = new Point(LeftColW - 116, 79);
            boostChk.CheckedChanged += delegate
            {
                engine.VolumeBoosterEnabled = boostChk.Checked;
                if (!suppressEvents) SaveSettings();
            };

            jitterLbl = new Label();
            jitterLbl.Text = "Jitter";
            jitterLbl.AutoSize = true;
            jitterLbl.ForeColor = Theme.Muted;
            jitterLbl.BackColor = Theme.Card;
            jitterLbl.Font = Theme.Font(8.75f, FontStyle.Bold);
            jitterLbl.Location = new Point(14, 114);

            jitterCombo = MakeDarkCombo(64, 109, LeftColW - 78);
            jitterCombo.Items.AddRange(new object[]
            {
                "Fast (65 ms \u2022 Lowest Lag)",
                "Balanced (95 ms \u2022 Default)",
                "Smooth Anti-Jitter (140 ms)",
                "Max Stability (200 ms \u2022 BT/Wi-Fi)"
            });
            jitterCombo.SelectedIndex = 1;
            jitterCombo.SelectedIndexChanged += delegate
            {
                engine.JitterBufferMs = GetJitterMsForComboIndex(jitterCombo.SelectedIndex);
                if (!suppressEvents)
                {
                    SaveSettings();
                    SetStatus(Theme.Accent, "Playback jitter buffer set to " + engine.JitterBufferMs + " ms");
                }
            };

            srcCard.Controls.AddRange(new Control[]
            {
                srcHdrLbl, showAllChk, sourceCombo, refreshBtn, mixerLbl, mixerCombo, boostChk, jitterLbl, jitterCombo
            });

            // LEFT CARD 2: LIVE MIC BROADCAST & INBUILT ECHO CANCELLER
            micCard = new RoundedCard();
            micHdrLbl = new Label();
            micHdrLbl.Text = "LIVE MIC BROADCAST";
            micHdrLbl.AutoSize = true;
            micHdrLbl.ForeColor = Theme.Muted;
            micHdrLbl.BackColor = Theme.Card;
            micHdrLbl.Font = Theme.Font(8.25f, FontStyle.Bold);
            micHdrLbl.Location = new Point(14, 12);

            micEchoChk = new CheckBox();
            micEchoChk.Text = "Echo Cancel";
            micEchoChk.AutoSize = true;
            micEchoChk.ForeColor = Theme.Text;
            micEchoChk.BackColor = Theme.Card;
            micEchoChk.Checked = true;
            micEchoChk.Location = new Point(LeftColW - 104, 10);
            micEchoChk.CheckedChanged += delegate
            {
                engine.MicEchoCancelEnabled = micEchoChk.Checked;
                if (!suppressEvents) SaveSettings();
            };

            micToggleBtn = new ActionButton();
            micToggleBtn.Text = "Mic: OFF";
            micToggleBtn.FillColor = Theme.InputBg;
            micToggleBtn.HoverColor = Theme.InputHover;
            micToggleBtn.TextColor = Theme.Text;
            micToggleBtn.BorderColor = Theme.CardBorder;
            micToggleBtn.Radius = 3;
            micToggleBtn.FontSize = 8.75f;
            micToggleBtn.TextStyle = FontStyle.Bold;
            micToggleBtn.Bounds = new Rectangle(14, 38, 86, 28);
            micToggleBtn.Click += delegate { ToggleMicRelay(); };

            micCombo = MakeDarkCombo(106, 38, LeftColW - 120);
            micCombo.SelectedIndexChanged += delegate
            {
                if (suppressEvents) return;
                if (engine.IsMicRelaying)
                {
                    SourceItem mItem = micCombo.SelectedItem as SourceItem;
                    engine.StartMicRelay(mItem != null ? mItem.Id : null);
                }
            };

            micVolLbl = new Label();
            micVolLbl.Text = "Mic Gain";
            micVolLbl.AutoSize = true;
            micVolLbl.ForeColor = Theme.Muted;
            micVolLbl.BackColor = Theme.Card;
            micVolLbl.Font = Theme.Font(8.5f, FontStyle.Regular);
            micVolLbl.Location = new Point(14, 74);

            micVolSlider = new DarkSlider();
            micVolSlider.Minimum = 0;
            micVolSlider.Maximum = 150;
            micVolSlider.Value = 100;
            micVolSlider.Bounds = new Rectangle(82, 72, LeftColW - 134, 22);
            micVolSlider.ValueChanged += delegate
            {
                engine.MicGain = micVolSlider.Value / 100f;
                micVolVal.Text = micVolSlider.Value + "%";
                if (!suppressEvents) SaveSettings();
            };

            micVolVal = new Label();
            micVolVal.Text = "100%";
            micVolVal.TextAlign = ContentAlignment.MiddleRight;
            micVolVal.ForeColor = Theme.Text;
            micVolVal.BackColor = Theme.Card;
            micVolVal.Font = Theme.Font(8.5f, FontStyle.Regular);
            micVolVal.Bounds = new Rectangle(LeftColW - 48, 72, 34, 20);

            micCard.Controls.AddRange(new Control[]
            {
                micHdrLbl, micEchoChk, micToggleBtn, micCombo, micVolLbl, micVolSlider, micVolVal
            });

            // LEFT CARD 3: OUTPUT DEVICES & CONTROLS
            outCard = new RoundedCard();
            outHdrLbl = new Label();
            outHdrLbl.Text = "OUTPUT DEVICES";
            outHdrLbl.AutoSize = true;
            outHdrLbl.ForeColor = Theme.Muted;
            outHdrLbl.BackColor = Theme.Card;
            outHdrLbl.Font = Theme.Font(8.25f, FontStyle.Bold);
            outHdrLbl.Location = new Point(14, 12);

            linkVolumesChk = new CheckBox();
            linkVolumesChk.Text = "Link volumes";
            linkVolumesChk.AutoSize = true;
            linkVolumesChk.ForeColor = Theme.Text;
            linkVolumesChk.BackColor = Theme.Card;
            linkVolumesChk.Location = new Point(LeftColW - 108, 10);
            linkVolumesChk.CheckedChanged += delegate { if (!suppressEvents) SaveSettings(); };

            dropdownsPanel = new Panel();
            dropdownsPanel.BackColor = Theme.Card;
            dropdownsPanel.Location = new Point(14, 36);
            dropdownsPanel.Width = LeftColW - 28;

            addDeviceBtn = new ActionButton();
            addDeviceBtn.Text = "+ Add device";
            addDeviceBtn.FillColor = Theme.InputBg;
            addDeviceBtn.HoverColor = Theme.InputHover;
            addDeviceBtn.TextColor = Theme.Text;
            addDeviceBtn.BorderColor = Theme.CardBorder;
            addDeviceBtn.FontSize = 8.75f;
            addDeviceBtn.Radius = 3;
            addDeviceBtn.Size = new Size(106, 28);
            addDeviceBtn.Click += delegate
            {
                if (slots.Count < MaxSlots)
                {
                    AudioDeviceInfo pick = PickUnusedDevice();
                    OutputSlotConfig s = new OutputSlotConfig();
                    if (pick != null)
                    {
                        s.DeviceId = pick.Id;
                        s.DeviceName = pick.Name;
                        s.PreferredDeviceId = pick.Id;
                        s.PreferredDeviceName = pick.Name;
                        s.IsBluetooth = pick.IsBluetooth;
                    }
                    else
                    {
                        s.DeviceId = null;
                        s.DeviceName = "(No other device connected)";
                    }
                    slots.Add(s);
                    RebuildOutputControls();
                    SaveSettings();
                    if (pick == null)
                        SetStatus(Theme.Warn, "Added slot - connect another audio device and click Refresh.");
                    if (engine.IsSharing) RestartSharing();
                    else if (engine.IsTesting) engine.StartSyncTest(slots);
                }
            };

            int halfBtn = (LeftColW - 36) / 2;
            testBtn = new ActionButton();
            testBtn.Text = "Test";
            testBtn.FillColor = Theme.InputBg;
            testBtn.HoverColor = Theme.InputHover;
            testBtn.TextColor = Theme.Text;
            testBtn.BorderColor = Theme.CardBorder;
            testBtn.Radius = 3;
            testBtn.FontSize = 9.5f;
            testBtn.Size = new Size(halfBtn, 32);
            testBtn.Click += delegate { ToggleTest(); };

            syncBtn = new ActionButton();
            syncBtn.Text = "Sync Audio";
            syncBtn.FillColor = Theme.InputBg;
            syncBtn.HoverColor = Theme.InputHover;
            syncBtn.TextColor = Theme.Accent;
            syncBtn.BorderColor = Theme.CardBorder;
            syncBtn.Radius = 3;
            syncBtn.FontSize = 9.5f;
            syncBtn.TextStyle = FontStyle.Bold;
            syncBtn.Size = new Size(LeftColW - 28 - halfBtn - 8, 32);
            syncBtn.Click += delegate { RunAutoSync(); };

            shareBtn = new ActionButton();
            shareBtn.Text = "Share Audio";
            shareBtn.FillColor = Theme.Accent;
            shareBtn.HoverColor = Theme.AccentHover;
            shareBtn.TextColor = Theme.AccentText;
            shareBtn.BorderColor = Color.Transparent;
            shareBtn.Radius = 4;
            shareBtn.FontSize = 10.5f;
            shareBtn.TextStyle = FontStyle.Bold;
            shareBtn.Size = new Size(LeftColW - 28, 38);
            shareBtn.Click += delegate { ToggleShare(); };

            launchAtStartupChk = new CheckBox();
            launchAtStartupChk.Text = "Launch at startup";
            launchAtStartupChk.AutoSize = true;
            launchAtStartupChk.ForeColor = Theme.Text;
            launchAtStartupChk.BackColor = Theme.Card;
            launchAtStartupChk.Checked = IsStartupEnabled();
            launchAtStartupChk.CheckedChanged += delegate
            {
                if (!suppressEvents)
                {
                    startupConfigured = true;
                    SetStartupEnabled(launchAtStartupChk.Checked);
                    SaveSettings();
                }
            };

            autoSyncBgChk = new CheckBox();
            autoSyncBgChk.Text = "Auto-sync in background";
            autoSyncBgChk.AutoSize = true;
            autoSyncBgChk.ForeColor = Theme.Text;
            autoSyncBgChk.BackColor = Theme.Card;
            autoSyncBgChk.Checked = true;
            autoSyncBgChk.CheckedChanged += delegate
            {
                if (trayAutoSyncItem != null) trayAutoSyncItem.Checked = autoSyncBgChk.Checked;
                if (!suppressEvents) SaveSettings();
            };

            outCard.Controls.AddRange(new Control[]
            {
                outHdrLbl, linkVolumesChk, dropdownsPanel, addDeviceBtn,
                testBtn, syncBtn, shareBtn, launchAtStartupChk, autoSyncBgChk
            });

            // RIGHT COLUMN: CONNECTED OUTPUT SPEAKERS & CARDS
            cardsHdrLbl = MakeSectionLabel("CONNECTED OUTPUT SPEAKERS", 430, 68);

            btNoticeLbl = new Label();
            btNoticeLbl.Text = "Bluetooth connected - Auto-Sync active";
            btNoticeLbl.TextAlign = ContentAlignment.MiddleCenter;
            btNoticeLbl.AutoSize = false;
            btNoticeLbl.ForeColor = Theme.Warn;
            btNoticeLbl.BackColor = Theme.WarnBg;
            btNoticeLbl.BorderStyle = BorderStyle.FixedSingle;
            btNoticeLbl.Font = Theme.Font(8.25f, FontStyle.Bold);
            btNoticeLbl.Size = new Size(248, 22);
            btNoticeLbl.Visible = false;

            cardsPanel = new Panel();
            cardsPanel.BackColor = Theme.Bg;
            cardsPanel.AutoScroll = true;

            Controls.AddRange(new Control[]
            {
                headerBar, srcCard, micCard, outCard, cardsHdrLbl, btNoticeLbl, cardsPanel
            });
        }

        void LayoutHeader()
        {
            if (headerBar == null) return;
            headerBar.Bounds = new Rectangle(0, 0, ClientSize.Width, HeaderH);
            brandLbl.Location = new Point(Pad, 13);
            versionLbl.Location = new Point(brandLbl.Right + 6, 20);
            updateBtn.Location = new Point(versionLbl.Right + 10, 14);

            quitBtn.Location = new Point(ClientSize.Width - Pad - quitBtn.Width, 13);
            phonesBtn.Location = new Point(quitBtn.Left - 10 - phonesBtn.Width, 13);

            int statusRight = phonesBtn.Left - 14;
            int statusLeft = (updateBtn.Visible ? updateBtn.Right : versionLbl.Right) + 14;
            int statusW = Math.Max(80, statusRight - statusLeft - 18);
            statusDot.Location = new Point(statusLeft, 18);
            statusText.Bounds = new Rectangle(statusLeft + 16, 17, statusW, 20);
        }

        void LayoutWindow()
        {
            if (headerBar == null) return;
            LayoutHeader();

            int topY = HeaderH + 12;
            srcCard.Bounds = new Rectangle(Pad, topY, LeftColW, 156);
            micCard.Bounds = new Rectangle(Pad, srcCard.Bottom + 10, LeftColW, 100);

            int outY = micCard.Bottom + 10;
            addDeviceBtn.Location = new Point(14, dropdownsPanel.Bottom + 4);
            addDeviceBtn.Enabled = (slots.Count < MaxSlots);

            int btnY = addDeviceBtn.Bottom + 10;
            testBtn.Location = new Point(14, btnY);
            syncBtn.Location = new Point(testBtn.Right + 8, btnY);
            shareBtn.Location = new Point(14, testBtn.Bottom + 10);

            int chkY = shareBtn.Bottom + 10;
            launchAtStartupChk.Location = new Point(14, chkY);
            autoSyncBgChk.Location = new Point(LeftColW - autoSyncBgChk.Width - 14, chkY);
            int outH = launchAtStartupChk.Bottom + 12;
            outCard.Bounds = new Rectangle(Pad, outY, LeftColW, outH);

            int rightX = Pad + LeftColW + 16;
            int rightW = Math.Max(360, ClientSize.Width - rightX - Pad);
            cardsHdrLbl.Location = new Point(rightX, topY + 2);
            btNoticeLbl.Visible = anyBluetoothSelected;
            btNoticeLbl.Location = new Point(rightX + rightW - btNoticeLbl.Width, topY);

            int cardsY = topY + 26;
            int cardsH = Math.Max(280, ClientSize.Height - cardsY - 14);
            cardsPanel.Bounds = new Rectangle(rightX, cardsY, rightW, cardsH);
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            if (WindowState == FormWindowState.Minimized) return;
            LayoutWindow();
            RebuildCardsOnly();
        }

        void BuildTray()
        {
            tray = new NotifyIcon();
            tray.Text = "MultiHeadphone";
            tray.Icon = Icon ?? SystemIcons.Application;
            tray.Visible = true;
            tray.DoubleClick += delegate { RestoreFromTray(); };

            ContextMenuStrip menu = new ContextMenuStrip();
            ToolStripMenuItem openItem = new ToolStripMenuItem("Open MultiHeadphone");
            openItem.Font = new Font(openItem.Font, FontStyle.Bold);
            openItem.Click += delegate { RestoreFromTray(); };

            trayShareItem = new ToolStripMenuItem("Share Audio");
            trayShareItem.Click += delegate { ToggleShare(); };

            trayTestItem = new ToolStripMenuItem("Test Sync");
            trayTestItem.Click += delegate { ToggleTest(); };

            trayQrItem = new ToolStripMenuItem("QR Code - Connect Phones");
            trayQrItem.Click += delegate { RestoreFromTray(); ShowQrDialog(); };

            trayAutoSyncItem = new ToolStripMenuItem("Auto-Sync in Background");
            trayAutoSyncItem.CheckOnClick = true;
            trayAutoSyncItem.Checked = autoSyncBgChk.Checked;
            trayAutoSyncItem.Click += delegate
            {
                autoSyncBgChk.Checked = trayAutoSyncItem.Checked;
            };

            ToolStripMenuItem exitItem = new ToolStripMenuItem("Quit");
            exitItem.Click += delegate { QuitApp(); };

            menu.Items.Add(openItem);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(trayShareItem);
            menu.Items.Add(trayTestItem);
            menu.Items.Add(trayQrItem);
            menu.Items.Add(trayAutoSyncItem);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(exitItem);
            tray.ContextMenuStrip = menu;
        }

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        static extern bool SetForegroundWindow(IntPtr hWnd);

        public void QuitApp()
        {
            reallyExit = true;
            try { phoneServer.Stop(); } catch { }
            engine.StopMicRelay();
            engine.Stop();
            RestoreRealSpeakerIfNeeded();
            if (tray != null) tray.Visible = false;
            Close();
        }

        public void RestoreFromTray()
        {
            Show();
            WindowState = FormWindowState.Normal;
            TopMost = true;
            TopMost = false;
            BringToFront();
            Activate();
            try { SetForegroundWindow(Handle); } catch { }
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (!reallyExit && e.CloseReason == CloseReason.UserClosing)
            {
                e.Cancel = true;
                Hide();
                if (!shownTrayTip)
                {
                    shownTrayTip = true;
                    tray.ShowBalloonTip(2500, "MultiHeadphone",
                        "Still running in the background. Double-click the tray icon to open, or right-click to exit.",
                        ToolTipIcon.Info);
                }
                return;
            }
            Microsoft.Win32.SystemEvents.UserPreferenceChanged -= OnSystemThemeChanged;
            if (taskbarTimer != null) { taskbarTimer.Stop(); taskbarTimer.Dispose(); }
            if (bgAutoSyncTimer != null) { bgAutoSyncTimer.Stop(); bgAutoSyncTimer.Dispose(); }
            if (connectSyncTimer != null) { connectSyncTimer.Stop(); connectSyncTimer.Dispose(); }
            if (saveTimer != null) { if (saveTimer.Enabled) WriteSettingsToDisk(); saveTimer.Stop(); saveTimer.Dispose(); }
            if (qrDialog != null && !qrDialog.IsDisposed) { try { qrDialog.Close(); } catch { } }
            phoneServer.Dispose();
            engine.StopMicRelay();
            engine.Dispose();
            RestoreRealSpeakerIfNeeded();
            if (tray != null) { tray.Visible = false; tray.Dispose(); }
            base.OnFormClosing(e);
        }

        static Label MakeSectionLabel(string text, int x, int y)
        {
            Label l = new Label();
            l.Text = text;
            l.AutoSize = true;
            l.ForeColor = Theme.Muted;
            l.BackColor = Theme.Bg;
            l.Font = Theme.Font(8.5f, FontStyle.Bold);
            l.Location = new Point(x, y);
            return l;
        }

        void OnSystemThemeChanged(object sender, Microsoft.Win32.UserPreferenceChangedEventArgs e)
        {
            if (IsDisposed) return;
            try
            {
                BeginInvoke(new Action(delegate
                {
                    if (IsDisposed) return;
                    Theme.SyncWithWindows();
                    ApplyThemeColors();
                }));
            }
            catch { }
        }

        void ApplyThemeColors()
        {
            Theme.ApplyTitleBar(Handle);
            BackColor = Theme.Bg;
            ForeColor = Theme.Text;

            headerBar.BackColor = Theme.Card;
            brandLbl.ForeColor = Theme.Text; brandLbl.BackColor = Theme.Card;
            versionLbl.ForeColor = Theme.Muted; versionLbl.BackColor = Theme.Card;
            statusDot.BackColor = Theme.Card;
            statusText.ForeColor = Theme.Muted; statusText.BackColor = Theme.Card;

            srcCard.BackColor = Theme.Card;
            micCard.BackColor = Theme.Card;
            outCard.BackColor = Theme.Card;
            dropdownsPanel.BackColor = Theme.Card;
            cardsPanel.BackColor = Theme.Bg;

            btNoticeLbl.ForeColor = Theme.Warn; btNoticeLbl.BackColor = Theme.WarnBg;
            srcHdrLbl.ForeColor = Theme.Muted; srcHdrLbl.BackColor = Theme.Card;
            micHdrLbl.ForeColor = Theme.Muted; micHdrLbl.BackColor = Theme.Card;
            outHdrLbl.ForeColor = Theme.Muted; outHdrLbl.BackColor = Theme.Card;
            cardsHdrLbl.ForeColor = Theme.Muted; cardsHdrLbl.BackColor = Theme.Bg;

            mixerLbl.ForeColor = Theme.Muted; mixerLbl.BackColor = Theme.Card;
            mixerCombo.BackColor = Theme.WindowBg; mixerCombo.ForeColor = Theme.Text;
            boostChk.ForeColor = Theme.Text; boostChk.BackColor = Theme.Card;
            showAllChk.ForeColor = Theme.Text; showAllChk.BackColor = Theme.Card;
            micEchoChk.ForeColor = Theme.Text; micEchoChk.BackColor = Theme.Card;
            micCombo.BackColor = Theme.WindowBg; micCombo.ForeColor = Theme.Text;
            micVolLbl.ForeColor = Theme.Muted; micVolLbl.BackColor = Theme.Card;
            micVolVal.ForeColor = Theme.Text; micVolVal.BackColor = Theme.Card;
            linkVolumesChk.ForeColor = Theme.Text; linkVolumesChk.BackColor = Theme.Card;
            launchAtStartupChk.ForeColor = Theme.Text; launchAtStartupChk.BackColor = Theme.Card;
            autoSyncBgChk.ForeColor = Theme.Text; autoSyncBgChk.BackColor = Theme.Card;
            sourceCombo.BackColor = Theme.WindowBg; sourceCombo.ForeColor = Theme.Text;

            refreshBtn.FillColor = Theme.InputBg; refreshBtn.HoverColor = Theme.InputHover; refreshBtn.TextColor = Theme.Text; refreshBtn.BorderColor = Theme.CardBorder;
            addDeviceBtn.FillColor = Theme.InputBg; addDeviceBtn.HoverColor = Theme.InputHover; addDeviceBtn.TextColor = Theme.Text; addDeviceBtn.BorderColor = Theme.CardBorder;
            syncBtn.FillColor = Theme.InputBg; syncBtn.HoverColor = Theme.InputHover; syncBtn.TextColor = Theme.Accent; syncBtn.BorderColor = Theme.CardBorder;
            phonesBtn.FillColor = Theme.InputBg; phonesBtn.HoverColor = Theme.InputHover; phonesBtn.TextColor = Theme.Good; phonesBtn.BorderColor = Theme.CardBorder;
            quitBtn.FillColor = Theme.InputBg; quitBtn.HoverColor = Theme.StopBg; quitBtn.TextColor = Theme.Text; quitBtn.BorderColor = Theme.CardBorder;

            RebuildOutputControls();
            UpdateButtons();
            Invalidate(true);
        }

        void PreAssumeBluetoothLatency(OutputSlotConfig newlySelectedBt)
        {
            if (newlySelectedBt == null || !newlySelectedBt.IsBluetooth) return;
            newlySelectedBt.LatencyMs = 0;
            foreach (OutputSlotConfig s in slots)
            {
                if (s != newlySelectedBt && !s.IsBluetooth && s.LatencyMs == 0)
                    s.LatencyMs = 180;
            }
        }

        static ComboBox MakeDarkCombo(int x, int y, int width)
        {
            ComboBox cb = new ComboBox();
            cb.DropDownStyle = ComboBoxStyle.DropDownList;
            cb.FlatStyle = FlatStyle.Standard;
            cb.BackColor = Theme.WindowBg;
            cb.ForeColor = Theme.Text;
            cb.Font = Theme.Font(9.25f, FontStyle.Regular);
            cb.Bounds = new Rectangle(x, y, width, 28);
            return cb;
        }

        void RefreshDeviceLists()
        {
            string[] prevIds = new string[slots.Count];
            for (int i = 0; i < slots.Count; i++) prevIds[i] = slots[i].DeviceId;

            LoadRenderAndCaptureLists();
            PopulateSources();
            RebuildOutputControls();

            bool slotsChanged = (prevIds.Length != slots.Count);
            if (!slotsChanged)
            {
                for (int i = 0; i < slots.Count; i++)
                {
                    if (!string.Equals(prevIds[i], slots[i].DeviceId, StringComparison.OrdinalIgnoreCase))
                    {
                        slotsChanged = true;
                        break;
                    }
                }
            }
            if (slotsChanged && engine.IsSharing)
            {
                pendingAutoSync = true;
                RestartSharing();
                if (CountConnectedOutputSlots() >= 2 && connectSyncTimer != null)
                {
                    connectSyncTimer.Stop();
                    connectSyncTimer.Interval = 800;
                    connectSyncTimer.Start();
                }
            }
        }

        void LoadRenderAndCaptureLists()
        {
            renderDevices.Clear();
            captureDevices.Clear();
            virtualSpeakerId = null;
            try
            {
                List<AudioDeviceInfo> allRender = AudioDevices.ListDevices(EDataFlow.Render);
                StringBuilder sig = new StringBuilder();
                foreach (AudioDeviceInfo d in allRender)
                    sig.Append(d.Id).Append('|').Append(d.Name).Append(';');
                lastDeviceListSignature = sig.ToString();

                AudioDeviceInfo vd = AudioDevices.FindVirtualSpeaker(allRender);
                if (vd != null) virtualSpeakerId = vd.Id;
                foreach (AudioDeviceInfo d in allRender)
                {
                    if (!d.IsVirtualCable) renderDevices.Add(d);
                }
            }
            catch { }
            try { captureDevices.AddRange(AudioDevices.ListDevices(EDataFlow.Capture)); } catch { }
        }

        void PopulateSources()
        {
            suppressEvents = true;
            SourceItem prev = sourceCombo.SelectedItem as SourceItem;
            string prevId = prev != null ? prev.Id : null;
            uint prevPid = prev != null ? prev.ProcessId : 0;

            sourceCombo.Items.Clear();
            sourceCombo.Items.Add(new SourceItem { Id = null, ProcessId = 0, Name = "System Audio (All Apps)", Flow = EDataFlow.Render });

            List<AudioAppInfo> apps = AudioDevices.ListAudioApps(showAllChk.Checked);
            foreach (AudioAppInfo app in apps)
                sourceCombo.Items.Add(new SourceItem { Id = null, ProcessId = app.ProcessId, Name = app.DisplayName, Flow = EDataFlow.Render });

            if (showAllChk.Checked)
            {
                foreach (AudioDeviceInfo d in captureDevices)
                    sourceCombo.Items.Add(new SourceItem { Id = d.Id, ProcessId = 0, Name = "[Input] " + d.Name, Flow = EDataFlow.Capture });
            }

            int selIdx = 0;
            for (int i = 0; i < sourceCombo.Items.Count; i++)
            {
                SourceItem si = (SourceItem)sourceCombo.Items[i];
                if (prevPid > 0 && si.ProcessId == prevPid) { selIdx = i; break; }
                if (!string.IsNullOrEmpty(prevId) && string.Equals(si.Id, prevId, StringComparison.OrdinalIgnoreCase)) { selIdx = i; break; }
            }
            sourceCombo.SelectedIndex = selIdx;
            PopulateMicList();
            suppressEvents = false;
        }

        void PopulateMicList()
        {
            if (micCombo == null) return;
            SourceItem prev = micCombo.SelectedItem as SourceItem;
            string prevId = prev != null ? prev.Id : null;

            micCombo.Items.Clear();
            micCombo.Items.Add(new SourceItem { Id = null, ProcessId = 0, Name = "Default Mic", Flow = EDataFlow.Capture });
            foreach (AudioDeviceInfo d in captureDevices)
                micCombo.Items.Add(new SourceItem { Id = d.Id, ProcessId = 0, Name = d.Name, Flow = EDataFlow.Capture });

            int selIdx = 0;
            for (int i = 0; i < micCombo.Items.Count; i++)
            {
                SourceItem si = (SourceItem)micCombo.Items[i];
                if (!string.IsNullOrEmpty(prevId) && string.Equals(si.Id, prevId, StringComparison.OrdinalIgnoreCase))
                {
                    selIdx = i;
                    break;
                }
            }
            micCombo.SelectedIndex = selIdx;
        }

        void ToggleMicRelay()
        {
            if (engine.IsMicRelaying)
            {
                engine.StopMicRelay();
                SetStatus(Theme.Muted, engine.IsSharing ? "Live Mic OFF (audio still sharing)" : "Live Mic OFF");
            }
            else
            {
                if (!engine.IsSharing)
                {
                    ToggleShare();
                }
                SourceItem mItem = micCombo.SelectedItem as SourceItem;
                engine.MicGain = micVolSlider.Value / 100f;
                engine.MicEchoCancelEnabled = micEchoChk.Checked;
                engine.StartMicRelay(mItem != null ? mItem.Id : null);
                SetStatus(Theme.Good, micEchoChk.Checked
                    ? "Live Mic ON - clear voice + echo cancel active"
                    : "Live Mic ON (raw mic)");
            }
            UpdateMicButton();
        }

        void UpdateMicButton()
        {
            if (micToggleBtn == null) return;
            if (engine.IsMicRelaying)
            {
                micToggleBtn.Text = "Mic: LIVE";
                micToggleBtn.FillColor = Theme.TestActiveBg;
                micToggleBtn.HoverColor = Theme.Good;
                micToggleBtn.TextColor = Color.White;
                micToggleBtn.BorderColor = Color.Transparent;
            }
            else
            {
                micToggleBtn.Text = "Mic: OFF";
                micToggleBtn.FillColor = Theme.InputBg;
                micToggleBtn.HoverColor = Theme.InputHover;
                micToggleBtn.TextColor = Theme.Text;
                micToggleBtn.BorderColor = Theme.CardBorder;
            }
            micToggleBtn.Invalidate();
        }

        AudioDeviceInfo PickUnusedDevice()
        {
            foreach (AudioDeviceInfo d in renderDevices)
            {
                bool used = false;
                foreach (OutputSlotConfig s in slots)
                    if (string.Equals(s.DeviceId, d.Id, StringComparison.OrdinalIgnoreCase)) { used = true; break; }
                if (!used) return d;
            }
            return null;
        }

        bool IsUsedByOtherSlot(string deviceId, int myIndex)
        {
            if (string.IsNullOrEmpty(deviceId)) return false;
            for (int k = 0; k < slots.Count; k++)
            {
                if (k == myIndex) continue;
                if (string.Equals(slots[k].DeviceId, deviceId, StringComparison.OrdinalIgnoreCase)) return true;
            }
            return false;
        }

        void DisposeControlsDeferred(List<Control> oldControls)
        {
            if (oldControls == null || oldControls.Count == 0) return;
            foreach (Control c in oldControls)
            {
                try { c.Visible = false; } catch { }
            }
            if (IsHandleCreated && !IsDisposed)
            {
                try
                {
                    BeginInvoke(new Action(delegate
                    {
                        foreach (Control c in oldControls)
                        {
                            try { if (!c.IsDisposed) c.Dispose(); } catch { }
                        }
                    }));
                    return;
                }
                catch { }
            }
            foreach (Control c in oldControls)
            {
                try { if (!c.IsDisposed) c.Dispose(); } catch { }
            }
        }

        void RunAfterMessage(Action work)
        {
            if (work == null) return;
            if (IsHandleCreated && !IsDisposed)
            {
                try
                {
                    BeginInvoke(new Action(delegate
                    {
                        if (!IsDisposed) work();
                    }));
                    return;
                }
                catch { }
            }
            work();
        }

        void RebuildOutputControls()
        {
            suppressEvents = true;

            HashSet<string> assigned = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            bool[] matchedPreferred = new bool[slots.Count];
            anyBluetoothSelected = false;

            for (int i = 0; i < slots.Count; i++)
            {
                OutputSlotConfig s = slots[i];
                string prefId = !string.IsNullOrEmpty(s.PreferredDeviceId) ? s.PreferredDeviceId : s.DeviceId;
                AudioDeviceInfo found = FindRenderDevice(prefId);
                if (found != null && assigned.Add(found.Id))
                {
                    s.DeviceId = found.Id;
                    s.DeviceName = found.Name;
                    s.PreferredDeviceId = found.Id;
                    s.PreferredDeviceName = found.Name;
                    s.IsBluetooth = found.IsBluetooth;
                    matchedPreferred[i] = true;
                }
            }

            for (int i = 0; i < slots.Count; i++)
            {
                OutputSlotConfig s = slots[i];
                if (!matchedPreferred[i])
                {
                    AudioDeviceInfo unused = null;
                    foreach (AudioDeviceInfo d in renderDevices)
                        if (!assigned.Contains(d.Id)) { unused = d; break; }
                    if (unused != null)
                    {
                        s.DeviceId = unused.Id;
                        s.DeviceName = unused.Name;
                        if (string.IsNullOrEmpty(s.PreferredDeviceId))
                        {
                            s.PreferredDeviceId = unused.Id;
                            s.PreferredDeviceName = unused.Name;
                        }
                        s.IsBluetooth = unused.IsBluetooth;
                        assigned.Add(unused.Id);
                    }
                    else
                    {
                        s.DeviceId = null;
                        s.DeviceName = !string.IsNullOrEmpty(s.PreferredDeviceName)
                            ? "(Waiting for " + s.PreferredDeviceName + "...)"
                            : "(No other device connected)";
                        s.IsBluetooth = false;
                    }
                }
                if (s.IsBluetooth) anyBluetoothSelected = true;
            }

            dropdownsPanel.SuspendLayout();
            List<Control> oldDropdowns = new List<Control>();
            while (dropdownsPanel.Controls.Count > 0)
            {
                Control c = dropdownsPanel.Controls[0];
                dropdownsPanel.Controls.RemoveAt(0);
                oldDropdowns.Add(c);
            }

            int ddAreaW = dropdownsPanel.Width;
            int dy = 0;
            for (int i = 0; i < slots.Count; i++)
            {
                int slotIndex = i;
                OutputSlotConfig slot = slots[i];
                bool canRemove = slots.Count > 2;
                int cbWidth = canRemove ? ddAreaW - 34 : ddAreaW;

                ComboBox cb = MakeDarkCombo(0, dy, cbWidth);
                int selected = -1;
                for (int d = 0; d < renderDevices.Count; d++)
                {
                    AudioDeviceInfo dev = renderDevices[d];
                    if (IsUsedByOtherSlot(dev.Id, slotIndex)) continue;
                    int idx = cb.Items.Add(dev);
                    if (string.Equals(dev.Id, slot.DeviceId, StringComparison.OrdinalIgnoreCase))
                        selected = idx;
                }
                if (selected >= 0) cb.SelectedIndex = selected;
                else if (cb.Items.Count > 0) cb.SelectedIndex = 0;

                cb.SelectedIndexChanged += delegate
                {
                    if (suppressEvents) return;
                    AudioDeviceInfo chosen = cb.SelectedItem as AudioDeviceInfo;
                    if (chosen != null)
                    {
                        slot.DeviceId = chosen.Id;
                        slot.DeviceName = chosen.Name;
                        slot.PreferredDeviceId = chosen.Id;
                        slot.PreferredDeviceName = chosen.Name;
                        slot.IsBluetooth = chosen.IsBluetooth;
                        RunAfterMessage(delegate
                        {
                            RebuildOutputControls();
                            SaveSettings();
                            if (engine.IsSharing) RestartSharing();
                            else if (engine.IsTesting) engine.StartSyncTest(slots);
                        });
                    }
                };
                dropdownsPanel.Controls.Add(cb);

                if (canRemove)
                {
                    ActionButton rm = new ActionButton();
                    rm.Text = "\u00D7";
                    rm.FillColor = Theme.InputBg;
                    rm.HoverColor = Theme.StopBg;
                    rm.TextColor = Theme.Text;
                    rm.BorderColor = Theme.CardBorder;
                    rm.Radius = 4;
                    rm.FontSize = 10f;
                    rm.Bounds = new Rectangle(ddAreaW - 28, dy, 28, 28);
                    OutputSlotConfig targetSlot = slot;
                    rm.Click += delegate
                    {
                        RunAfterMessage(delegate
                        {
                            if (slots.Count > 2 && slots.Remove(targetSlot))
                            {
                                RebuildOutputControls();
                                SaveSettings();
                                if (engine.IsSharing) RestartSharing();
                                else if (engine.IsTesting) engine.StartSyncTest(slots);
                            }
                        });
                    };
                    dropdownsPanel.Controls.Add(rm);
                }
                dy += 34;
            }
            dropdownsPanel.Height = dy;
            dropdownsPanel.ResumeLayout();
            DisposeControlsDeferred(oldDropdowns);

            LayoutWindow();
            RebuildCardsOnly();

            suppressEvents = false;
        }

        void RebuildCardsOnly()
        {
            if (cardsPanel == null) return;
            cardsPanel.SuspendLayout();
            List<Control> oldCards = new List<Control>();
            while (cardsPanel.Controls.Count > 0)
            {
                Control c = cardsPanel.Controls[0];
                cardsPanel.Controls.RemoveAt(0);
                oldCards.Add(c);
            }

            int needTotalH = slots.Count * 150;
            int cardW = Math.Max(320, cardsPanel.Width - (needTotalH > cardsPanel.Height ? 22 : 4));

            int cy = 0;
            for (int i = 0; i < slots.Count; i++)
            {
                OutputSlotConfig slot = slots[i];
                int slotIdx = i;
                RoundedCard card = new RoundedCard();
                card.Bounds = new Rectangle(0, cy, cardW, 140);

                BadgeLabel badge = new BadgeLabel();
                badge.Text = ((char)('A' + i)).ToString();
                badge.BadgeColor = Theme.BadgeColors[i % Theme.BadgeColors.Length];
                badge.Location = new Point(14, 13);

                ChannelPill chPill = new ChannelPill();
                chPill.Mode = slot.ChannelMode;
                chPill.Location = new Point(cardW - 14 - chPill.Width, 13);
                chPill.ModeChanged += delegate
                {
                    slot.ChannelMode = chPill.Mode;
                    SaveSettings();
                };

                Label nameLbl = new Label();
                nameLbl.Text = string.IsNullOrEmpty(slot.DeviceName) ? "(No device)" : slot.DeviceName;
                nameLbl.AutoSize = false;
                nameLbl.AutoEllipsis = true;
                nameLbl.ForeColor = Theme.Text;
                nameLbl.BackColor = Theme.Card;
                nameLbl.Font = Theme.Font(9.5f, FontStyle.Bold);
                nameLbl.Bounds = new Rectangle(46, 15, Math.Max(80, chPill.Left - 54), 22);

                Label toneLbl = new Label();
                toneLbl.Text = "Sound";
                toneLbl.ForeColor = Theme.Muted;
                toneLbl.BackColor = Theme.Card;
                toneLbl.Font = Theme.Font(8.75f, FontStyle.Regular);
                toneLbl.Bounds = new Rectangle(14, 47, 56, 20);

                ComboBox toneCombo = MakeDarkCombo(74, 43, cardW - 88);
                toneCombo.Items.AddRange(new object[]
                {
                    "Normal",
                    "Bass (Marshall / MacBook)",
                    "Treble (Crisp & Airy)",
                    "Vocal (Clear Dialogue)",
                    "Club / Party",
                    "Warm / Acoustic",
                    "Movie / Cinema"
                });
                toneCombo.SelectedIndex = Math.Max(0, Math.Min(toneCombo.Items.Count - 1, (int)slot.ToneMode));
                toneCombo.SelectedIndexChanged += delegate
                {
                    if (suppressEvents) return;
                    slot.ToneMode = (SlotToneMode)Math.Max(0, toneCombo.SelectedIndex);
                    SaveSettings();
                };

                Label volLbl = new Label();
                volLbl.Text = "Volume";
                volLbl.ForeColor = Theme.Muted;
                volLbl.BackColor = Theme.Card;
                volLbl.Font = Theme.Font(8.75f, FontStyle.Regular);
                volLbl.Bounds = new Rectangle(14, 79, 56, 20);

                Label volVal = new Label();
                volVal.Text = slot.VolumePercent + "%";
                volVal.TextAlign = ContentAlignment.MiddleRight;
                volVal.ForeColor = Theme.Text;
                volVal.BackColor = Theme.Card;
                volVal.Font = Theme.Font(8.75f, FontStyle.Regular);
                volVal.Bounds = new Rectangle(cardW - 62, 77, 48, 22);

                DarkSlider volSlider = new DarkSlider();
                volSlider.Minimum = 0;
                volSlider.Maximum = 100;
                volSlider.Value = slot.VolumePercent;
                volSlider.Tag = "vol_" + slotIdx;
                volSlider.Bounds = new Rectangle(74, 77, cardW - 142, 22);
                volSlider.ValueChanged += delegate
                {
                    slot.VolumePercent = volSlider.Value;
                    volVal.Text = volSlider.Value + "%";
                    if (linkVolumesChk.Checked && !suppressEvents)
                    {
                        suppressEvents = true;
                        for (int k = 0; k < slots.Count; k++)
                        {
                            slots[k].VolumePercent = volSlider.Value;
                        }
                        SyncLinkedVolumeControls(volSlider.Value, volSlider);
                        suppressEvents = false;
                    }
                    SaveSettings();
                };

                Label latLbl = new Label();
                latLbl.Text = "Latency";
                latLbl.ForeColor = Theme.Muted;
                latLbl.BackColor = Theme.Card;
                latLbl.Font = Theme.Font(8.75f, FontStyle.Regular);
                latLbl.Bounds = new Rectangle(14, 108, 56, 20);

                TextBox latBox = new TextBox();
                latBox.Text = slot.LatencyMs.ToString();
                latBox.BackColor = Theme.WindowBg;
                latBox.ForeColor = Theme.Text;
                latBox.BorderStyle = BorderStyle.FixedSingle;
                latBox.TextAlign = HorizontalAlignment.Right;
                latBox.Font = Theme.Font(8.75f, FontStyle.Regular);
                latBox.Bounds = new Rectangle(cardW - 64, 106, 50, 22);

                DarkSlider latSlider = new DarkSlider();
                latSlider.Minimum = 0;
                latSlider.Maximum = 500;
                latSlider.Value = Math.Min(500, slot.LatencyMs);
                latSlider.Bounds = new Rectangle(74, 106, cardW - 146, 22);
                latSlider.ValueChanged += delegate
                {
                    slot.LatencyMs = latSlider.Value;
                    if (latBox.Text != latSlider.Value.ToString()) latBox.Text = latSlider.Value.ToString();
                    SaveSettings();
                };

                latBox.TextChanged += delegate
                {
                    int ms;
                    if (int.TryParse(latBox.Text.Trim(), out ms))
                    {
                        ms = Math.Max(0, Math.Min(2000, ms));
                        slot.LatencyMs = ms;
                        int clampedSlider = Math.Min(500, ms);
                        if (latSlider.Value != clampedSlider) latSlider.Value = clampedSlider;
                        SaveSettings();
                    }
                };

                card.Controls.AddRange(new Control[]
                {
                    badge, nameLbl, chPill,
                    toneLbl, toneCombo,
                    volLbl, volSlider, volVal,
                    latLbl, latSlider, latBox
                });
                cardsPanel.Controls.Add(card);
                cy += 150;
            }

            cardsPanel.ResumeLayout();
            DisposeControlsDeferred(oldCards);
        }

        void SyncLinkedVolumeControls(int val, Control source)
        {
            foreach (Control card in cardsPanel.Controls)
            {
                foreach (Control c in card.Controls)
                {
                    DarkSlider ds = c as DarkSlider;
                    if (ds != null && ds != source && ds.Tag is string && ((string)ds.Tag).StartsWith("vol_"))
                    {
                        ds.Value = val;
                    }
                }
            }
        }

        AudioDeviceInfo FindRenderDevice(string id)
        {
            if (string.IsNullOrEmpty(id)) return null;
            foreach (AudioDeviceInfo d in renderDevices)
                if (string.Equals(d.Id, id, StringComparison.OrdinalIgnoreCase)) return d;
            return null;
        }

        void ToggleShare()
        {
            if (engine.IsSharing)
            {
                engine.Stop();
                if (switchedToVirtual) RestoreRealSpeakerIfNeeded();
                SetStatus(Theme.Muted, "Ready");
            }
            else
            {
                resumeShareAfterTest = false;
                if (!string.IsNullOrEmpty(virtualSpeakerId))
                {
                    try
                    {
                        string curDef = AudioDevices.GetDefaultDeviceId(EDataFlow.Render);
                        if (!string.Equals(curDef, virtualSpeakerId, StringComparison.OrdinalIgnoreCase))
                        {
                            previousDefaultId = curDef;
                            AudioDevices.SetDefaultRenderDevice(virtualSpeakerId);
                            lastObservedDefaultId = virtualSpeakerId;
                            switchedToVirtual = true;
                        }
                    }
                    catch { }
                }
                RestartSharing();
            }
            UpdateButtons();
        }

        void RestartSharing()
        {
            try
            {
                SourceItem src = sourceCombo.SelectedItem as SourceItem;
                string srcId = src != null ? src.Id : null;
                uint srcPid = src != null ? src.ProcessId : 0;
                EDataFlow srcFlow = src != null ? src.Flow : EDataFlow.Render;

                if (srcPid == 0 && string.IsNullOrEmpty(srcId) && !string.IsNullOrEmpty(virtualSpeakerId))
                {
                    string curDef = AudioDevices.GetDefaultDeviceId(EDataFlow.Render);
                    if (string.Equals(curDef, virtualSpeakerId, StringComparison.OrdinalIgnoreCase))
                    {
                        srcId = virtualSpeakerId;
                        srcFlow = EDataFlow.Render;
                    }
                }
                engine.StartSharing(srcId, srcFlow, srcPid, slots);
                string statusMsg = srcPid > 0
                    ? ("Sharing " + src.Name)
                    : (string.Equals(srcId, virtualSpeakerId, StringComparison.OrdinalIgnoreCase)
                        ? "Streaming from MultiHeadphone speaker"
                        : "Sharing audio");
                SetStatus(Theme.Good, statusMsg);
            }
            catch (Exception ex)
            {
                SetStatus(Theme.Warn, ex.Message);
            }
            UpdateButtons();
        }

        void ToggleTest()
        {
            if (engine.IsTesting)
            {
                engine.Stop();
                if (resumeShareAfterTest)
                {
                    resumeShareAfterTest = false;
                    RestartSharing();
                }
                else
                {
                    SetStatus(Theme.Muted, "Ready");
                }
            }
            else
            {
                resumeShareAfterTest = engine.IsSharing;
                try
                {
                    engine.StartSyncTest(slots);
                    SetStatus(Theme.TestActiveBg, "Testing sync: single beep + tone = in sync");
                }
                catch (Exception ex)
                {
                    SetStatus(Theme.Warn, ex.Message);
                }
            }
            UpdateButtons();
        }

        void UpdatePhoneCountLabel()
        {
            int c = phoneServer.ConnectedCount;
            bool qrOn = phoneServer.IsRunning;
            engine.HasRemotePhoneClients = (c > 0);
            if (phonesBtn != null)
            {
                phonesBtn.Text = qrOn ? ("QR Phones (" + c + ")") : "QR Phones (OFF)";
                phonesBtn.Invalidate();
            }
            if (trayQrItem != null)
            {
                trayQrItem.Text = qrOn ? ("QR Code - Connect Phones (" + c + ")") : "QR Code - Connect Phones (OFF)";
            }
        }

        void ShowQrDialog()
        {
            if (qrDialog != null && !qrDialog.IsDisposed)
            {
                qrDialog.BringToFront();
                qrDialog.Activate();
                return;
            }
            qrDialog = new PhoneQrDialog(phoneServer, delegate { SaveSettings(); });
            qrDialog.Show(this);
        }

        static int GetJitterMsForComboIndex(int idx)
        {
            if (idx == 0) return 65;
            if (idx == 2) return 140;
            if (idx == 3) return 200;
            return 95;
        }

        void SetJitterComboFromMs(int ms)
        {
            int idx = 1;
            if (ms <= 75) idx = 0;
            else if (ms <= 115) idx = 1;
            else if (ms <= 165) idx = 2;
            else idx = 3;
            jitterCombo.SelectedIndex = idx;
            engine.JitterBufferMs = GetJitterMsForComboIndex(idx);
        }

        void RunAutoSync()
        {
            if (isAutoSyncing) return;
            if (!engine.IsSharing)
            {
                ToggleShare();
                if (!engine.IsSharing) return;
                System.Windows.Forms.Timer t = new System.Windows.Forms.Timer();
                t.Interval = 650;
                t.Tick += delegate
                {
                    t.Stop();
                    t.Dispose();
                    RunLiveAutoSync(false);
                };
                t.Start();
                return;
            }
            RunLiveAutoSync(false);
        }

        void RunBackgroundAutoSync()
        {
            RunLiveAutoSync(true);
        }

        void RunLiveAutoSync(bool isBackground)
        {
            if (isAutoSyncing) return;

            int phoneCnt = phoneServer.ConnectedCount;
            bool syncedPhones = false;
            if (phoneCnt > 0)
            {
                phoneServer.TriggerClientResync(null);
                syncedPhones = true;
            }

            if (!engine.IsSharing)
            {
                if (syncedPhones && !isBackground)
                    SetStatus(Theme.Good, "Synced all connected Wi-Fi phones (" + phoneCnt + ")!");
                return;
            }

            int activeOutputCount = CountConnectedOutputSlots();
            if (activeOutputCount < 2)
            {
                if (syncedPhones)
                {
                    if (!isBackground)
                        SetStatus(Theme.Good, "Synced all connected Wi-Fi phones (" + phoneCnt + ")!");
                    return;
                }
            }

            isAutoSyncing = true;
            UpdateButtons();
            if (!isBackground)
                SetStatus(Theme.Accent, syncedPhones
                    ? "Syncing speakers + " + phoneCnt + " Wi-Fi phone(s)..."
                    : "Syncing live (music keeps playing)...");

            List<OutputSlotConfig> snapshot = new List<OutputSlotConfig>(slots);
            System.Threading.Thread t = new System.Threading.Thread(new System.Threading.ThreadStart(delegate
            {
                Action<string> reportProgress = delegate(string msg)
                {
                    if (!IsDisposed)
                    {
                        try { BeginInvoke(new Action(delegate { SetStatus(Theme.Accent, msg); })); } catch { }
                    }
                };

                AutoSyncResult result = AutoSync.MeasureLiveFast(engine, snapshot, reportProgress);
                bool usedIsolatedFallback = false;

                if (!isBackground && !result.Success && activeOutputCount >= 2 && !IsDisposed)
                {
                    try
                    {
                        Invoke(new Action(delegate
                        {
                            SetStatus(Theme.Accent, "Sync Audio: running isolated ultrasonic calibration...");
                            engine.Stop();
                        }));
                        usedIsolatedFallback = true;
                        result = AutoSync.MeasureAndCompute(engine, snapshot, reportProgress);
                    }
                    catch { }
                }

                if (!IsDisposed)
                {
                    try
                    {
                        BeginInvoke(new Action(delegate
                        {
                            isAutoSyncing = false;
                            string phoneTag = syncedPhones ? (" + " + phoneCnt + " phone(s)") : "";
                            bool changed = false;
                            if (result.Success && result.DelaysMs != null)
                            {
                                int threshold = isBackground ? 3 : 1;
                                for (int i = 0; i < Math.Min(slots.Count, result.DelaysMs.Length); i++)
                                {
                                    if (Math.Abs(slots[i].LatencyMs - result.DelaysMs[i]) >= threshold)
                                    {
                                        slots[i].LatencyMs = result.DelaysMs[i];
                                        changed = true;
                                    }
                                }
                                if (changed)
                                {
                                    RebuildCardsOnly();
                                    SaveSettings();
                                }
                            }

                            if (usedIsolatedFallback)
                            {
                                RestartSharing();
                                if (phoneServer.ConnectedCount > 0)
                                    phoneServer.TriggerClientResync(null);
                            }

                            if (result.Success && result.DelaysMs != null)
                            {
                                if (changed)
                                    SetStatus(Theme.Good, result.Message + phoneTag);
                                else
                                    SetStatus(Theme.Good, "In sync (" + result.Message + ")" + phoneTag);
                            }
                            else if (!string.IsNullOrEmpty(result.Message))
                            {
                                string msg = syncedPhones ? (result.Message + " (Wi-Fi phones synced)") : result.Message;
                                SetStatus(isBackground ? Theme.Muted : Theme.Warn, msg);
                            }
                            UpdateButtons();
                        }));
                    }
                    catch { }
                }
            }));
            t.IsBackground = true;
            t.Start();
        }

        void UpdateButtons()
        {
            testBtn.Enabled = !isAutoSyncing;
            syncBtn.Enabled = !isAutoSyncing;
            shareBtn.Enabled = !isAutoSyncing;
            syncBtn.Text = isAutoSyncing ? "Syncing..." : "Sync Audio";
            syncBtn.Invalidate();
            if (engine.IsSharing)
            {
                shareBtn.Text = "Stop Sharing";
                shareBtn.FillColor = Theme.StopBg;
                shareBtn.HoverColor = Theme.StopHover;
                shareBtn.TextColor = Color.White;
                trayShareItem.Text = "Stop Sharing";
            }
            else
            {
                shareBtn.Text = "Share Audio";
                shareBtn.FillColor = Theme.Accent;
                shareBtn.HoverColor = Theme.AccentHover;
                shareBtn.TextColor = Theme.AccentText;
                trayShareItem.Text = "Share Audio";
            }
            shareBtn.Invalidate();

            if (engine.IsTesting)
            {
                testBtn.Text = "Stop Test";
                testBtn.FillColor = Theme.TestActiveBg;
                testBtn.HoverColor = Theme.Good;
                testBtn.TextColor = Color.White;
                testBtn.BorderColor = Color.Transparent;
                trayTestItem.Text = "Stop Test";
            }
            else
            {
                testBtn.Text = "Test";
                testBtn.FillColor = Theme.InputBg;
                testBtn.HoverColor = Theme.InputHover;
                testBtn.TextColor = Theme.Text;
                testBtn.BorderColor = Theme.CardBorder;
                trayTestItem.Text = "Test Sync";
            }
            testBtn.Invalidate();
            UpdateMicButton();
        }

        void SetStatus(Color dotColor, string msg)
        {
            statusDot.ForeColor = dotColor;
            statusText.Text = msg;
        }

        void LoadDevicesAndSettings()
        {
            LoadRenderAndCaptureLists();

            suppressEvents = true;
            try
            {
                if (File.Exists(SettingsPath))
                {
                    List<OutputSlotConfig> loaded = new List<OutputSlotConfig>();
                    int count = 2;
                    foreach (string raw in File.ReadAllLines(SettingsPath, Encoding.UTF8))
                    {
                        string line = raw.Trim();
                        int eq = line.IndexOf('=');
                        if (eq <= 0 || line.StartsWith("#")) continue;
                        string k = line.Substring(0, eq).Trim();
                        string v = line.Substring(eq + 1).Trim();
                        if (k == "LinkVolumes") linkVolumesChk.Checked = (v == "1");
                        else if (k == "ShowAll") showAllChk.Checked = (v == "1");
                        else if (k == "StartupConfigured")
                        {
                            startupConfigured = true;
                            bool wantStartup = (v != "0");
                            launchAtStartupChk.Checked = wantStartup;
                            SetStartupEnabled(wantStartup);
                        }
                        else if (k == "AutoSyncBackground")
                        {
                            autoSyncBgChk.Checked = (v != "0");
                            if (trayAutoSyncItem != null) trayAutoSyncItem.Checked = autoSyncBgChk.Checked;
                        }
                        else if (k == "PhoneBufferMs")
                        {
                            int pb;
                            if (int.TryParse(v, out pb) && pb >= 80 && pb <= 400) phoneServer.TargetBufferMs = pb;
                        }
                        else if (k == "PhoneSyncOffsetMs")
                        {
                            int po;
                            if (int.TryParse(v, out po) && po >= -200 && po <= 200) phoneServer.SyncOffsetMs = po;
                        }
                        else if (k == "PhoneDefaultTone")
                        {
                            int pt;
                            if (int.TryParse(v, out pt) && pt >= 0 && pt <= 6) phoneServer.DefaultToneMode = pt;
                        }
                        else if (k == "AllowPhoneMics")
                        {
                            phoneServer.SetAllowPhoneMics(v == "1");
                        }
                        else if (k == "RoomKeyword")
                        {
                            if (!string.IsNullOrEmpty(v)) phoneServer.SetRoomKeyword(v);
                        }
                        else if (k == "SafeHttps")
                        {
                            phoneServer.SetSafeHttpsEnabled(v != "0");
                        }
                        else if (k == "TunnelProvider")
                        {
                            int tp;
                            if (int.TryParse(v, out tp) && tp >= 0 && tp <= 2)
                                phoneServer.SetTunnelProvider(tp);
                        }
                        else if (k == "QrServerEnabled")
                        {
                            phoneServer.QrEnabled = (v != "0");
                        }
                        else if (k == "JitterBufferMs")
                        {
                            int jm;
                            if (int.TryParse(v, out jm) && jm >= 55 && jm <= 250)
                                SetJitterComboFromMs(jm);
                        }
                        else if (k == "MicVolume")
                        {
                            int mv;
                            if (int.TryParse(v, out mv) && mv >= 0 && mv <= 150)
                            {
                                micVolSlider.Value = mv;
                                micVolVal.Text = mv + "%";
                                engine.MicGain = mv / 100f;
                            }
                        }
                        else if (k == "MicEchoCancel")
                        {
                            bool ec = (v != "0");
                            micEchoChk.Checked = ec;
                            engine.MicEchoCancelEnabled = ec;
                        }
                        else if (k == "VolumeMixer")
                        {
                            int vm;
                            if (int.TryParse(v, out vm) && vm >= 0 && vm < mixerCombo.Items.Count)
                            {
                                mixerCombo.SelectedIndex = vm;
                                engine.SoundPresetIndex = vm;
                            }
                        }
                        else if (k == "SlotCount")
                        {
                            int c;
                            if (int.TryParse(v, out c) && c >= 2 && c <= MaxSlots) count = c;
                        }
                    }
                    while (loaded.Count < count) loaded.Add(new OutputSlotConfig());
                    foreach (string raw in File.ReadAllLines(SettingsPath, Encoding.UTF8))
                    {
                        string line = raw.Trim();
                        int eq = line.IndexOf('=');
                        if (eq <= 0 || line.StartsWith("#")) continue;
                        string k = line.Substring(0, eq).Trim();
                        string v = line.Substring(eq + 1).Trim();
                        if (k.StartsWith("Slot"))
                        {
                            int dot = k.IndexOf('.');
                            int idx;
                            if (dot > 4 && int.TryParse(k.Substring(4, dot - 4), out idx) && idx >= 0 && idx < loaded.Count)
                            {
                                string prop = k.Substring(dot + 1);
                                int n;
                                ChannelMode cm;
                                SlotToneMode tm;
                                if (prop == "Id")
                                {
                                    loaded[idx].DeviceId = v;
                                    loaded[idx].PreferredDeviceId = v;
                                }
                                else if (prop == "Name")
                                {
                                    loaded[idx].DeviceName = v;
                                    loaded[idx].PreferredDeviceName = v;
                                }
                                else if (prop == "Volume" && int.TryParse(v, out n)) loaded[idx].VolumePercent = Math.Max(0, Math.Min(100, n));
                                else if (prop == "Latency" && int.TryParse(v, out n)) loaded[idx].LatencyMs = Math.Max(0, Math.Min(2000, n));
                                else if (prop == "Channel" && Enum.TryParse<ChannelMode>(v, true, out cm)) loaded[idx].ChannelMode = cm;
                                else if (prop == "Tone" && Enum.TryParse<SlotToneMode>(v, true, out tm)) loaded[idx].ToneMode = tm;
                            }
                        }
                    }
                    if (loaded.Count >= 2)
                    {
                        slots.Clear();
                        slots.AddRange(loaded);
                    }
                }
            }
            catch { }
            if (!startupConfigured)
            {
                launchAtStartupChk.Checked = true;
                SetStartupEnabled(true);
            }
            PopulateSources();
            suppressEvents = false;
        }

        static bool IsStartupEnabled()
        {
            try
            {
                using (RegistryKey rk = Registry.CurrentUser.OpenSubKey(StartupRunKey, false))
                {
                    if (rk == null) return false;
                    object val = rk.GetValue(StartupRunName);
                    return val != null && !string.IsNullOrEmpty(val.ToString());
                }
            }
            catch { return false; }
        }

        void SetStartupEnabled(bool enable)
        {
            try
            {
                using (RegistryKey rk = Registry.CurrentUser.CreateSubKey(StartupRunKey))
                {
                    if (rk == null) return;
                    if (enable)
                        rk.SetValue(StartupRunName, "\"" + Application.ExecutablePath + "\" --minimized");
                    else
                        rk.DeleteValue(StartupRunName, false);
                }
                SetStatus(Theme.Good, enable ? "Will launch at Windows startup" : "Removed from Windows startup");
            }
            catch (Exception ex)
            {
                SetStatus(Theme.Warn, "Startup setting error: " + ex.Message);
            }
        }

        void WriteSettingsToDisk()
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath));
                StringBuilder sb = new StringBuilder();
                sb.AppendLine("# MultiHeadphone settings");
                sb.AppendLine("LinkVolumes=" + (linkVolumesChk.Checked ? "1" : "0"));
                sb.AppendLine("ShowAll=" + (showAllChk.Checked ? "1" : "0"));
                sb.AppendLine("StartupConfigured=" + (launchAtStartupChk.Checked ? "1" : "0"));
                sb.AppendLine("AutoSyncBackground=" + (autoSyncBgChk.Checked ? "1" : "0"));
                sb.AppendLine("PhoneBufferMs=" + phoneServer.TargetBufferMs);
                sb.AppendLine("PhoneSyncOffsetMs=" + phoneServer.SyncOffsetMs);
                sb.AppendLine("PhoneDefaultTone=" + phoneServer.DefaultToneMode);
                sb.AppendLine("AllowPhoneMics=" + (phoneServer.AllowPhoneMics ? "1" : "0"));
                sb.AppendLine("RoomKeyword=" + PhoneStreamServer.SanitizeKeyword(phoneServer.RoomKeyword));
                sb.AppendLine("SafeHttps=" + (phoneServer.SafeHttpsEnabled ? "1" : "0"));
                sb.AppendLine("TunnelProvider=" + phoneServer.TunnelProviderMode);
                sb.AppendLine("QrServerEnabled=" + (phoneServer.QrEnabled ? "1" : "0"));
                sb.AppendLine("JitterBufferMs=" + engine.JitterBufferMs);
                sb.AppendLine("MicVolume=" + micVolSlider.Value);
                sb.AppendLine("MicEchoCancel=" + (micEchoChk.Checked ? "1" : "0"));
                sb.AppendLine("VolumeMixer=" + Math.Max(0, mixerCombo.SelectedIndex));
                sb.AppendLine("SlotCount=" + slots.Count);
                for (int i = 0; i < slots.Count; i++)
                {
                    string saveId = !string.IsNullOrEmpty(slots[i].PreferredDeviceId) ? slots[i].PreferredDeviceId : (slots[i].DeviceId ?? "");
                    string saveName = !string.IsNullOrEmpty(slots[i].PreferredDeviceName) ? slots[i].PreferredDeviceName : (slots[i].DeviceName ?? "");
                    sb.AppendLine("Slot" + i + ".Id=" + saveId);
                    sb.AppendLine("Slot" + i + ".Name=" + saveName);
                    sb.AppendLine("Slot" + i + ".Volume=" + slots[i].VolumePercent);
                    sb.AppendLine("Slot" + i + ".Latency=" + slots[i].LatencyMs);
                    sb.AppendLine("Slot" + i + ".Channel=" + slots[i].ChannelMode);
                    sb.AppendLine("Slot" + i + ".Tone=" + slots[i].ToneMode);
                }
                File.WriteAllText(SettingsPath, sb.ToString(), Encoding.UTF8);
            }
            catch { }
        }
    }
}
