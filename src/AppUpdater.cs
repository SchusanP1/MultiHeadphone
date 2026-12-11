// MultiHeadphone - Lightweight GitHub auto-update checker & self-updater (C# 5 compatible).
using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Threading;
using System.Windows.Forms;

namespace MultiHeadphone
{
    internal sealed class UpdateCheckResult
    {
        public bool UpdateAvailable;
        public string RemoteVersion;
        public string DownloadUrl;
        public string ReleasePageUrl;
    }

    internal static class AppUpdater
    {
        public const string CurrentVersion = "1.4.5";
        const string VersionUrl = "https://raw.githubusercontent.com/SchusanP1/MultiHeadphone/main/version.txt";
        const string ExeDownloadUrl = "https://raw.githubusercontent.com/SchusanP1/MultiHeadphone/main/MultiHeadphone.exe";
        const string RepoPageUrl = "https://github.com/SchusanP1/MultiHeadphone";

        sealed class TimedWebClient : WebClient
        {
            readonly int timeoutMs;
            public TimedWebClient(int timeoutMillis) { timeoutMs = timeoutMillis; }
            protected override WebRequest GetWebRequest(Uri address)
            {
                WebRequest req = base.GetWebRequest(address);
                if (req != null) req.Timeout = timeoutMs;
                return req;
            }
        }

        public static bool IsNewerVersion(string remoteVer, string currentVer)
        {
            try
            {
                if (string.IsNullOrEmpty(remoteVer) || string.IsNullOrEmpty(currentVer)) return false;
                string rClean = remoteVer.Trim().TrimStart('v', 'V');
                string cClean = currentVer.Trim().TrimStart('v', 'V');
                Version rv = new Version(rClean);
                Version cv = new Version(cClean);
                return rv > cv;
            }
            catch
            {
                return false;
            }
        }

        public static void CheckForUpdateAsync(Action<UpdateCheckResult> callback)
        {
            Thread t = new Thread(new ThreadStart(delegate
            {
                UpdateCheckResult res = new UpdateCheckResult();
                res.DownloadUrl = ExeDownloadUrl;
                res.ReleasePageUrl = RepoPageUrl;
                try
                {
                    ServicePointManager.SecurityProtocol |= (SecurityProtocolType)3072; // TLS 1.2
                    using (TimedWebClient wc = new TimedWebClient(6000))
                    {
                        wc.Headers.Add("User-Agent", "MultiHeadphone-Updater/" + CurrentVersion);
                        string txt = wc.DownloadString(VersionUrl + "?t=" + DateTime.UtcNow.Ticks);
                        if (!string.IsNullOrEmpty(txt))
                        {
                            string ver = txt.Trim();
                            res.RemoteVersion = ver;
                            res.UpdateAvailable = IsNewerVersion(ver, CurrentVersion);
                        }
                    }
                }
                catch
                {
                    res.UpdateAvailable = false;
                }
                if (callback != null)
                {
                    try { callback(res); } catch { }
                }
            }));
            t.IsBackground = true;
            t.Start();
        }

        public static bool DownloadAndApplyUpdate(string downloadUrl, out string error)
        {
            error = null;
            string exePath = Application.ExecutablePath;
            string newPath = exePath + ".new";
            string url = string.IsNullOrEmpty(downloadUrl) ? ExeDownloadUrl : downloadUrl;

            try
            {
                ServicePointManager.SecurityProtocol |= (SecurityProtocolType)3072;
                using (TimedWebClient wc = new TimedWebClient(25000))
                {
                    wc.Headers.Add("User-Agent", "MultiHeadphone-Updater/" + CurrentVersion);
                    wc.DownloadFile(url, newPath);
                }

                FileInfo fi = new FileInfo(newPath);
                if (!fi.Exists || fi.Length < 50000)
                {
                    try { if (fi.Exists) fi.Delete(); } catch { }
                    error = "Downloaded update file was incomplete.";
                    return false;
                }

                byte[] magic = new byte[2];
                using (FileStream fs = File.OpenRead(newPath))
                {
                    if (fs.Read(magic, 0, 2) < 2 || magic[0] != 0x4D || magic[1] != 0x5A)
                    {
                        error = "Downloaded file is not a valid Windows executable.";
                        try { File.Delete(newPath); } catch { }
                        return false;
                    }
                }

                string cmdArgs = "/c timeout /t 2 /nobreak >nul & move /y \"" + newPath + "\" \"" + exePath + "\" & start \"\" \"" + exePath + "\"";
                ProcessStartInfo psi = new ProcessStartInfo();
                psi.FileName = "cmd.exe";
                psi.Arguments = cmdArgs;
                psi.CreateNoWindow = true;
                psi.UseShellExecute = false;
                psi.WindowStyle = ProcessWindowStyle.Hidden;
                Process.Start(psi);
                return true;
            }
            catch (Exception ex)
            {
                try { if (File.Exists(newPath)) File.Delete(newPath); } catch { }
                try
                {
                    Process.Start(RepoPageUrl);
                }
                catch { }
                error = "Opened GitHub page for manual update (" + ex.Message + ")";
                return false;
            }
        }
    }
}
