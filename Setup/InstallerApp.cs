// MultiHeadphone-Setup.exe - Standalone 1-click offline installer for MultiHeadphone.
// Embeds MultiHeadphone.exe, Uninstall.bat, and the unmodified official VBCABLE_Driver_Pack46.zip
// so users can double-click ONE file on Windows and install completely offline.
using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

namespace MultiHeadphoneSetup
{
    internal static class Program
    {
        [DllImport("user32.dll")]
        static extern bool SetProcessDPIAware();

        [STAThread]
        static void Main()
        {
            try { SetProcessDPIAware(); } catch { }
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new SetupForm());
        }
    }

    internal sealed class SetupForm : Form
    {
        readonly string installDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Programs\MultiHeadphone");
        readonly string appExe;
        readonly string uninstallBat;
        readonly string startLnk = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "MultiHeadphone.lnk");
        readonly string desktopLnk = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "MultiHeadphone.lnk");
        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\MultiHeadphone";

        Label statusLbl;
        CheckBox chkDesktop;
        CheckBox chkStartup;
        CheckBox chkVirtual;
        ProgressBar progress;
        Label stepLbl;
        Button btnInstall;
        Button btnClose;

        public SetupForm()
        {
            appExe = Path.Combine(installDir, "MultiHeadphone.exe");
            uninstallBat = Path.Combine(installDir, "Uninstall.bat");

            Text = "MultiHeadphone Setup";
            ClientSize = new Size(444, 286);
            StartPosition = FormStartPosition.CenterScreen;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            Font = new Font("Segoe UI", 9.25f);
            try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }

            Label title = new Label();
            title.Text = "MultiHeadphone v1.0.0";
            title.Font = new Font("Segoe UI", 13f, FontStyle.Bold);
            title.Bounds = new Rectangle(20, 16, 404, 26);

            statusLbl = new Label();
            statusLbl.ForeColor = Color.FromArgb(80, 80, 80);
            statusLbl.Bounds = new Rectangle(22, 46, 404, 20);

            chkDesktop = new CheckBox();
            chkDesktop.Text = "Create Desktop shortcut";
            chkDesktop.Checked = true;
            chkDesktop.Bounds = new Rectangle(22, 78, 404, 24);

            chkStartup = new CheckBox();
            chkStartup.Text = "Start MultiHeadphone in background when Windows starts";
            chkStartup.Checked = true;
            chkStartup.Bounds = new Rectangle(22, 106, 404, 24);

            chkVirtual = new CheckBox();
            chkVirtual.Text = "Add \"MultiHeadphone\" to Windows taskbar speaker list (VB-Cable, offline)";
            chkVirtual.Checked = true;
            chkVirtual.Bounds = new Rectangle(22, 134, 412, 24);

            progress = new ProgressBar();
            progress.Bounds = new Rectangle(22, 174, 400, 20);
            progress.Minimum = 0;
            progress.Maximum = 100;

            stepLbl = new Label();
            stepLbl.Text = "Ready to install (100% offline).";
            stepLbl.ForeColor = Color.FromArgb(80, 80, 80);
            stepLbl.Bounds = new Rectangle(22, 200, 400, 20);

            btnInstall = new Button();
            btnInstall.Text = "Install";
            btnInstall.Font = new Font("Segoe UI", 9.25f, FontStyle.Bold);
            btnInstall.Bounds = new Rectangle(212, 236, 120, 32);
            btnInstall.Click += delegate { RunInstall(); };

            btnClose = new Button();
            btnClose.Text = "Close";
            btnClose.Bounds = new Rectangle(340, 236, 82, 32);
            btnClose.Click += delegate { Close(); };

            Controls.AddRange(new Control[] { title, statusLbl, chkDesktop, chkStartup, chkVirtual, progress, stepLbl, btnInstall, btnClose });
            RefreshState();
        }

        void RefreshState()
        {
            bool installed = File.Exists(appExe);
            bool vb = IsVbCableInstalled();
            statusLbl.Text = installed ? "Status: Already installed (click Update to update)." : "Status: Ready to install.";
            btnInstall.Text = installed ? "Update" : "Install";
            chkVirtual.Text = vb
                ? "Add \"MultiHeadphone\" taskbar speaker (already installed)"
                : "Add \"MultiHeadphone\" to Windows taskbar speaker list (VB-Cable, offline)";
        }

        void SetStep(int pct, string msg)
        {
            progress.Value = Math.Max(0, Math.Min(100, pct));
            stepLbl.Text = msg;
            Application.DoEvents();
        }

        static bool IsVbCableInstalled()
        {
            try
            {
                using (RegistryKey root = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64)
                    .OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\MMDevices\Audio\Render"))
                {
                    if (root == null) return false;
                    foreach (string sub in root.GetSubKeyNames())
                    {
                        using (RegistryKey dev = root.OpenSubKey(sub))
                        {
                            if (dev == null) continue;
                            object state = dev.GetValue("DeviceState");
                            if (!(state is int) || ((int)state) != 1) continue;
                            using (RegistryKey props = dev.OpenSubKey("Properties"))
                            {
                                if (props == null) continue;
                                string iface = props.GetValue("{b3f8fa53-0004-438e-9003-51a46e139bfc},6") as string;
                                string desc = props.GetValue("{a45c254e-df1c-4efd-8020-67d146a850e0},2") as string;
                                if ((iface != null && iface.IndexOf("VB-Audio Virtual Cable", StringComparison.OrdinalIgnoreCase) >= 0) ||
                                    (desc != null && desc.IndexOf("MultiHeadphone", StringComparison.OrdinalIgnoreCase) >= 0))
                                    return true;
                            }
                        }
                    }
                }
            }
            catch { }
            return false;
        }

        static void ExtractResource(string resourceName, string destPath)
        {
            Assembly asm = Assembly.GetExecutingAssembly();
            using (Stream s = asm.GetManifestResourceStream(resourceName))
            {
                if (s == null) throw new Exception("Embedded resource missing: " + resourceName);
                Directory.CreateDirectory(Path.GetDirectoryName(destPath));
                using (FileStream fs = File.Create(destPath)) s.CopyTo(fs);
            }
        }

        static void CreateShortcut(string lnkPath, string targetExe, string workDir, string desc)
        {
            Type shellType = Type.GetTypeFromProgID("WScript.Shell");
            object shell = Activator.CreateInstance(shellType);
            object lnk = shellType.InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, shell, new object[] { lnkPath });
            Type lnkType = lnk.GetType();
            lnkType.InvokeMember("TargetPath", BindingFlags.SetProperty, null, lnk, new object[] { targetExe });
            lnkType.InvokeMember("WorkingDirectory", BindingFlags.SetProperty, null, lnk, new object[] { workDir });
            lnkType.InvokeMember("Description", BindingFlags.SetProperty, null, lnk, new object[] { desc });
            lnkType.InvokeMember("IconLocation", BindingFlags.SetProperty, null, lnk, new object[] { targetExe + ",0" });
            lnkType.InvokeMember("Save", BindingFlags.InvokeMethod, null, lnk, null);
            Marshal.ReleaseComObject(lnk);
            Marshal.ReleaseComObject(shell);
        }

        void RunInstall()
        {
            btnInstall.Enabled = false;
            btnClose.Enabled = false;
            bool installedDriverNow = false;
            try
            {
                SetStep(15, "Closing running MultiHeadphone...");
                foreach (Process p in Process.GetProcessesByName("MultiHeadphone"))
                {
                    try { p.Kill(); p.WaitForExit(1000); } catch { }
                }
                Thread.Sleep(250);

                SetStep(35, "Extracting MultiHeadphone.exe...");
                Directory.CreateDirectory(installDir);
                ExtractResource("MultiHeadphone.exe", appExe);
                ExtractResource("Uninstall.bat", uninstallBat);

                SetStep(55, "Creating Start Menu & Desktop shortcuts...");
                CreateShortcut(startLnk, appExe, installDir, "MultiHeadphone - Share audio across multiple devices");
                if (chkDesktop.Checked)
                    CreateShortcut(desktopLnk, appExe, installDir, "MultiHeadphone - Share audio across multiple devices");
                else if (File.Exists(desktopLnk))
                    try { File.Delete(desktopLnk); } catch { }

                SetStep(70, "Updating Windows startup & Installed apps...");
                using (RegistryKey rk = Registry.CurrentUser.CreateSubKey(RunKey))
                {
                    if (chkStartup.Checked) rk.SetValue("MultiHeadphone", "\"" + appExe + "\" --minimized");
                    else if (rk.GetValue("MultiHeadphone") != null) rk.DeleteValue("MultiHeadphone");
                }
                using (RegistryKey uk = Registry.CurrentUser.CreateSubKey(UninstallKey))
                {
                    uk.SetValue("DisplayName", "MultiHeadphone");
                    uk.SetValue("DisplayIcon", appExe + ",0");
                    uk.SetValue("DisplayVersion", "1.0.0");
                    uk.SetValue("InstallLocation", installDir);
                    uk.SetValue("UninstallString", "\"" + uninstallBat + "\"");
                    uk.SetValue("EstimatedSize", (int)(new FileInfo(appExe).Length / 1024), RegistryValueKind.DWord);
                    uk.SetValue("NoModify", 1, RegistryValueKind.DWord);
                    uk.SetValue("NoRepair", 1, RegistryValueKind.DWord);
                }

                if (chkVirtual.Checked)
                {
                    if (!IsVbCableInstalled())
                    {
                        SetStep(80, "Extracting bundled VB-Audio Virtual Cable (offline)...");
                        string driverDir = Path.Combine(Path.GetTempPath(), "MultiHeadphoneDrivers");
                        string zipPath = Path.Combine(driverDir, "VBCABLE_Driver_Pack46.zip");
                        string extractDir = Path.Combine(driverDir, "vbcable");
                        Directory.CreateDirectory(driverDir);
                        ExtractResource("VBCABLE_Driver_Pack46.zip", zipPath);
                        if (Directory.Exists(extractDir)) Directory.Delete(extractDir, true);
                        ZipFile.ExtractToDirectory(zipPath, extractDir);

                        SetStep(88, "Click \"Install Driver\" in the VB-Audio window...");
                        ProcessStartInfo psi = new ProcessStartInfo(Path.Combine(extractDir, "VBCABLE_Setup_x64.exe"));
                        psi.WorkingDirectory = extractDir;
                        psi.UseShellExecute = true;
                        psi.Verb = "runas";
                        Process dp = Process.Start(psi);
                        if (dp != null) dp.WaitForExit();
                        installedDriverNow = true;
                        for (int i = 0; i < 12 && !IsVbCableInstalled(); i++) Thread.Sleep(700);
                    }
                    if (installedDriverNow && IsVbCableInstalled())
                    {
                        SetStep(95, "Naming virtual speaker \"MultiHeadphone\"...");
                        ProcessStartInfo psi2 = new ProcessStartInfo(appExe, "--setup-virtual");
                        psi2.UseShellExecute = true;
                        psi2.Verb = "runas";
                        psi2.WindowStyle = ProcessWindowStyle.Hidden;
                        try { Process np = Process.Start(psi2); if (np != null) np.WaitForExit(); } catch { }
                    }
                }

                SetStep(100, "Installation complete!");
                bool isUpdate = btnInstall.Text == "Update";
                string msg = isUpdate
                    ? "MultiHeadphone has been updated!\n\nLaunch MultiHeadphone now?"
                    : "MultiHeadphone is installed!\n\n- Search \"MultiHeadphone\" in the Start Menu to open it.";
                if (!isUpdate && chkVirtual.Checked) msg += "\n- Pick \"MultiHeadphone\" in your Windows taskbar speaker menu (Win + Ctrl + V) to stream.";
                if (installedDriverNow) msg += "\n\nRestart your PC once if \"MultiHeadphone\" does not appear in the speaker list yet.";
                if (!isUpdate) msg += "\n\nLaunch MultiHeadphone now?";
                if (MessageBox.Show(this, msg, "MultiHeadphone Setup", MessageBoxButtons.YesNo, MessageBoxIcon.Information) == DialogResult.Yes)
                {
                    Process.Start(appExe);
                }
                Close();
            }
            catch (Exception ex)
            {
                SetStep(0, "Error: " + ex.Message);
                RefreshState();
                btnInstall.Enabled = true;
                btnClose.Enabled = true;
                MessageBox.Show(this, ex.Message, "Install Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }
    }
}
