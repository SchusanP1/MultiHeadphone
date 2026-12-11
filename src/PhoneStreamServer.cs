// MultiHeadphone - Built-in HTTP + RFC 6455 WebSocket Wi-Fi audio server for 20+ phones (zero app install, C# 5 compatible).
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace MultiHeadphone
{
    internal sealed class PhoneClientInfo
    {
        public string Id;
        public int SlotNumber;
        public string DeviceName;
        public string RemoteIp;
        public double RttMs;
        public bool MicAllowed;
        public bool MicEnabled;
        public bool AudioMuted;
        public bool IsSpeaking;
        public DateTime ConnectedAt;
    }

    internal sealed class PhoneStreamServer : IDisposable
    {
        public const int MaxClients = 64;
        public const int DefaultPort = 8765;
        const int PacketFrames = 1920; // 40ms at 48kHz (low Wi-Fi overhead for 20+ phones & iOS)
        const int SampleRate = 48000;

        static readonly int[] ImaIndexTable = new int[]
        {
            -1, -1, -1, -1, 2, 4, 6, 8,
            -1, -1, -1, -1, 2, 4, 6, 8
        };

        static readonly int[] ImaStepTable = new int[]
        {
            7, 8, 9, 10, 11, 12, 13, 14, 16, 17,
            19, 21, 23, 25, 28, 31, 34, 37, 41, 45,
            50, 55, 60, 66, 73, 80, 88, 97, 107, 118,
            130, 143, 157, 173, 190, 209, 230, 253, 279, 307,
            337, 371, 408, 449, 494, 544, 598, 658, 724, 796,
            876, 963, 1060, 1166, 1282, 1411, 1552, 1707, 1878, 2066,
            2272, 2499, 2749, 3024, 3327, 3660, 4026, 4428, 4871, 5358,
            5894, 6484, 7132, 7845, 8630, 9493, 10442, 11487, 12635, 13899,
            15289, 16818, 18500, 20350, 22385, 24623, 27086, 29794, 32767
        };

        sealed class PeekStream : Stream
        {
            readonly Stream inner;
            int peekByte;

            public PeekStream(Stream innerStream, int firstByte)
            {
                inner = innerStream;
                peekByte = firstByte;
            }

            public override bool CanRead { get { return inner.CanRead; } }
            public override bool CanSeek { get { return false; } }
            public override bool CanWrite { get { return inner.CanWrite; } }
            public override long Length { get { throw new NotSupportedException(); } }
            public override long Position { get { throw new NotSupportedException(); } set { throw new NotSupportedException(); } }
            public override void Flush() { inner.Flush(); }
            public override long Seek(long offset, SeekOrigin origin) { throw new NotSupportedException(); }
            public override void SetLength(long value) { throw new NotSupportedException(); }

            public override int Read(byte[] buffer, int offset, int count)
            {
                if (count <= 0) return 0;
                if (peekByte >= 0)
                {
                    buffer[offset] = (byte)peekByte;
                    peekByte = -1;
                    return 1;
                }
                return inner.Read(buffer, offset, count);
            }

            public override int ReadByte()
            {
                if (peekByte >= 0)
                {
                    int b = peekByte;
                    peekByte = -1;
                    return b;
                }
                return inner.ReadByte();
            }

            public override void Write(byte[] buffer, int offset, int count)
            {
                inner.Write(buffer, offset, count);
            }

            protected override void Dispose(bool disposing)
            {
                if (disposing)
                {
                    try { inner.Dispose(); } catch { }
                }
                base.Dispose(disposing);
            }
        }

        sealed class PhoneClient
        {
            public readonly string Id;
            public readonly int SlotNumber;
            public readonly string RemoteIp;
            public readonly DateTime ConnectedAt;
            public readonly TcpClient Tcp;
            public readonly Stream Stream;
            public readonly object QueueLock = new object();
            public readonly object WriteLock = new object();
            public readonly Queue<byte[]> AudioQueue = new Queue<byte[]>(8);
            public readonly Queue<byte[]> ControlQueue = new Queue<byte[]>(8);
            public readonly AutoResetEvent Wake = new AutoResetEvent(false);
            public readonly StereoRingBuffer MicRing = new StereoRingBuffer(48000);
            public volatile bool Alive = true;
            public volatile string DeviceName;
            public volatile bool MicAllowed = true;
            public volatile bool MicEnabled;
            public volatile bool AudioMuted;
            public volatile bool IsSpeaking;
            public long LastSpeakingTick;
            public double LastRttMs = 0;
            public bool MicReadLocked;
            public double MicReadPos;
            public int ImaStepL;
            public int ImaStepR;
            public float LastUpSample;
            public float HpfPrevIn;
            public float HpfPrevOut;
            public float VoiceEnv = 0.08f;
            public float VoiceGain = 1.6f;
            public float VoiceGateGain = 0.04f;

            public PhoneClient(string id, int slotNumber, string deviceName, string ip, TcpClient tcp, Stream stream)
            {
                Id = id;
                SlotNumber = slotNumber;
                DeviceName = string.IsNullOrEmpty(deviceName) ? "Phone" : deviceName;
                RemoteIp = ip;
                ConnectedAt = DateTime.Now;
                Tcp = tcp;
                Stream = stream;
            }

            public void EnqueueAudio(byte[] wsFrame)
            {
                if (!Alive) return;
                lock (QueueLock)
                {
                    if (AudioQueue.Count >= 12) AudioQueue.Dequeue();
                    AudioQueue.Enqueue(wsFrame);
                }
                Wake.Set();
            }

            public void EnqueueControl(byte[] wsFrame)
            {
                if (!Alive) return;
                lock (QueueLock)
                {
                    if (ControlQueue.Count >= 8) ControlQueue.Dequeue();
                    ControlQueue.Enqueue(wsFrame);
                }
                Wake.Set();
            }
        }

        readonly object clientsLock = new object();
        readonly List<PhoneClient> clients = new List<PhoneClient>();

        TcpListener listener;
        Thread acceptThread;
        Thread broadcastThread;
        Thread mdnsThread;
        UdpClient mdnsUdp;
        AudioEngine engine;
        volatile bool serverRunning;
        int nextClientId = 1;

        readonly object tunnelLock = new object();
        Process cloudflaredProc;
        IntPtr tunnelJobHandle = IntPtr.Zero;
        int tunnelGen;
        int tunnelRetryCount;
        volatile string safeHttpsUrl;
        volatile bool safeHttpsReady;
        volatile bool safeHttpsOfflineFallback;
        volatile string safeHttpsStatus = "Off";
        AudioEngine lastEngine;
        static byte[] cachedMobileHtmlBytes;
        static readonly object htmlCacheLock = new object();

        static byte[] GetMobileHtmlBytes()
        {
            byte[] cached = cachedMobileHtmlBytes;
            if (cached != null) return cached;
            lock (htmlCacheLock)
            {
                if (cachedMobileHtmlBytes == null)
                    cachedMobileHtmlBytes = Encoding.UTF8.GetBytes(BuildMobileWebPageHtml());
                return cachedMobileHtmlBytes;
            }
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool SetHandleInformation(IntPtr hObject, uint dwMask, uint dwFlags);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern IntPtr CreateJobObject(IntPtr lpJobAttributes, string lpName);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool SetInformationJobObject(IntPtr hJob, int infoClass, ref JOBOBJECT_EXTENDED_LIMIT_INFORMATION info, int length);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool AssignProcessToJobObject(IntPtr hJob, IntPtr hProcess);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool CloseHandle(IntPtr hObject);

        [DllImport("dnsapi.dll", EntryPoint = "DnsQuery_W", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
        static extern int DnsQuery_W(string pszName, ushort wType, uint options, IntPtr pExtra, out IntPtr ppQueryResults, IntPtr pReserved);

        [DllImport("dnsapi.dll", ExactSpelling = true)]
        static extern void DnsRecordListFree(IntPtr pRecordList, int freeType);

        [StructLayout(LayoutKind.Sequential)]
        struct JOBOBJECT_BASIC_LIMIT_INFORMATION
        {
            public long PerProcessUserTimeLimit;
            public long PerJobUserTimeLimit;
            public uint LimitFlags;
            public UIntPtr MinimumWorkingSetSize;
            public UIntPtr MaximumWorkingSetSize;
            public uint ActiveProcessLimit;
            public UIntPtr Affinity;
            public uint PriorityClass;
            public uint SchedulingClass;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct IO_COUNTERS
        {
            public ulong ReadOperationCount;
            public ulong WriteOperationCount;
            public ulong OtherOperationCount;
            public ulong ReadTransferCount;
            public ulong WriteTransferCount;
            public ulong OtherTransferCount;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
        {
            public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
            public IO_COUNTERS IoInfo;
            public UIntPtr ProcessMemoryLimit;
            public UIntPtr JobMemoryLimit;
            public UIntPtr PeakProcessMemoryUsed;
            public UIntPtr PeakJobMemoryUsed;
        }

        public volatile int TargetBufferMs = 200;
        public volatile int SyncOffsetMs = 0;
        public volatile int DefaultToneMode = (int)SlotToneMode.Normal;
        public volatile bool AllowPhoneMics = false;
        public volatile bool SafeHttpsEnabled = true;
        public volatile int TunnelProviderMode = 0; // 0 = Fast Instant SSH, 1 = localhost.run SSH, 2 = Cloudflare
        public volatile bool QrEnabled = true;
        public volatile string RoomKeyword = "multiheadphone";

        static X509Certificate2 tlsCert;
        static readonly object tlsCertLock = new object();
        static volatile bool tlsCertInitStarted;
        public static bool HasTlsCertificate { get { return tlsCert != null; } }

        public bool IsRunning { get { return serverRunning; } }
        public int Port { get { return PortBackingField; } private set { PortBackingField = value; } }
        int PortBackingField;
        public string SafeHttpsUrl { get { return safeHttpsUrl; } }
        public bool SafeHttpsReady { get { return safeHttpsReady; } }
        public bool IsQrReady
        {
            get
            {
                if (!serverRunning) return false;
                if (!SafeHttpsEnabled) return true;
                if (safeHttpsReady && !string.IsNullOrEmpty(safeHttpsUrl)) return true;
                return safeHttpsOfflineFallback;
            }
        }
        public string SafeHttpsStatus { get { return safeHttpsStatus; } }
        public int ConnectedCount
        {
            get { lock (clientsLock) return clients.Count; }
        }

        public event Action ClientsChanged;
        public event Action SafeHttpsChanged;
        public event Action ServerStateChanged;

        public void AttachEngine(AudioEngine audioEngine)
        {
            lastEngine = audioEngine;
        }

        void NotifyServerStateChanged()
        {
            Action h = ServerStateChanged;
            if (h != null)
            {
                try { h(); } catch { }
            }
        }

        public bool SetQrEnabled(bool enabled)
        {
            QrEnabled = enabled;
            if (!enabled)
            {
                Stop();
                NotifyServerStateChanged();
                return false;
            }
            if (!serverRunning)
            {
                AudioEngine targetEng = lastEngine ?? engine;
                if (targetEng != null)
                {
                    try { Start(targetEng, DefaultPort); } catch { }
                }
            }
            NotifyServerStateChanged();
            return serverRunning;
        }

        static readonly string[] KeywordWords = new string[]
        {
            "sound", "music", "party", "beats", "pulse", "stage",
            "audio", "waves", "dance", "vibe", "remix", "disco"
        };

        public static string GenerateRoomKeyword()
        {
            Random r = new Random(unchecked((int)Stopwatch.GetTimestamp() ^ Environment.TickCount));
            string w = KeywordWords[r.Next(KeywordWords.Length)];
            int num = r.Next(100, 999);
            return w + "-" + num;
        }

        public static string SanitizeKeyword(string raw)
        {
            if (string.IsNullOrEmpty(raw)) return "multiheadphone";
            StringBuilder sb = new StringBuilder();
            string lower = raw.Trim().ToLowerInvariant();
            for (int i = 0; i < lower.Length && sb.Length < 24; i++)
            {
                char ch = lower[i];
                if ((ch >= 'a' && ch <= 'z') || (ch >= '0' && ch <= '9') || ch == '-')
                    sb.Append(ch);
                else if (ch == ' ' || ch == '_')
                    sb.Append('-');
            }
            string s = sb.ToString().Trim('-');
            return s.Length > 0 ? s : "multiheadphone";
        }

        public void SetRoomKeyword(string rawKeyword)
        {
            RoomKeyword = SanitizeKeyword(rawKeyword);
            BroadcastConfigUpdate();
        }

        public void SetSafeHttpsEnabled(bool enabled)
        {
            SafeHttpsEnabled = enabled;
            if (enabled && serverRunning) StartSafeHttpsTunnel();
            else StopSafeHttpsTunnel();
        }

        public void SetTunnelProvider(int mode)
        {
            if (mode < 0) mode = 0;
            if (mode > 2) mode = 2;
            if (TunnelProviderMode == mode) return;
            TunnelProviderMode = mode;
            if (SafeHttpsEnabled && serverRunning)
                RestartSafeHttpsTunnel();
        }

        void NotifySafeHttpsChanged()
        {
            Action h = SafeHttpsChanged;
            if (h != null)
            {
                try { h(); } catch { }
            }
        }

        public void Start(AudioEngine audioEngine, int preferredPort)
        {
            Stop();
            KillStaleCloudflaredProcesses();
            engine = audioEngine;
            lastEngine = audioEngine;
            if (preferredPort <= 0) preferredPort = DefaultPort;

            TcpListener bound = null;
            int chosenPort = preferredPort;
            for (int p = preferredPort; p <= preferredPort + 10; p++)
            {
                try
                {
                    TcpListener tl = new TcpListener(IPAddress.Any, p);
                    try { tl.Server.ExclusiveAddressUse = true; } catch { }
                    tl.Start(64);
                    try { SetHandleInformation(tl.Server.Handle, 1u, 0u); } catch { }
                    bound = tl;
                    chosenPort = p;
                    break;
                }
                catch { }
            }
            if (bound == null)
                throw new InvalidOperationException("Could not bind Wi-Fi phone server port " + preferredPort + ".");

            listener = bound;
            Port = chosenPort;
            QrEnabled = true;
            serverRunning = true;

            acceptThread = new Thread(new ThreadStart(AcceptLoop));
            acceptThread.IsBackground = true;
            acceptThread.Start();

            broadcastThread = new Thread(new ThreadStart(BroadcastLoop));
            broadcastThread.IsBackground = true;
            broadcastThread.Priority = ThreadPriority.AboveNormal;
            broadcastThread.Start();

            mdnsThread = new Thread(new ThreadStart(MdnsLoop));
            mdnsThread.IsBackground = true;
            mdnsThread.Start();

            if (SafeHttpsEnabled) StartSafeHttpsTunnel();
            NotifyServerStateChanged();
        }

        public void RestartSafeHttpsTunnel()
        {
            if (!serverRunning || !SafeHttpsEnabled) return;
            lock (tunnelLock)
            {
                safeHttpsUrl = null;
                safeHttpsReady = false;
                safeHttpsOfflineFallback = false;
                tunnelRetryCount = 0;
            }
            StartSafeHttpsTunnel();
        }

        void StartSafeHttpsTunnel()
        {
            int gen;
            lock (tunnelLock)
            {
                if (cloudflaredProc != null && !cloudflaredProc.HasExited && safeHttpsReady && !string.IsNullOrEmpty(safeHttpsUrl))
                    return;
                gen = ++tunnelGen;
                KillTunnelProcessLocked();
                safeHttpsUrl = null;
                safeHttpsReady = false;
                safeHttpsOfflineFallback = false;
                safeHttpsStatus = "Starting Safe HTTPS...";
            }
            NotifySafeHttpsChanged();

            int targetPort = Port;
            Thread t = new Thread(new ThreadStart(delegate { RunSafeHttpsTunnelWorker(gen, targetPort); }));
            t.IsBackground = true;
            t.Start();
        }

        void StopSafeHttpsTunnel()
        {
            lock (tunnelLock)
            {
                tunnelGen++;
                KillTunnelProcessLocked();
                safeHttpsUrl = null;
                safeHttpsReady = false;
                safeHttpsOfflineFallback = false;
                safeHttpsStatus = SafeHttpsEnabled ? "Stopped" : "Off";
            }
            KillStaleCloudflaredProcesses();
            NotifySafeHttpsChanged();
        }

        static void KillStaleCloudflaredProcesses()
        {
            string expectedPath = Path.Combine(
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "MultiHeadphone"),
                "cloudflared.exe");
            try
            {
                Process[] procs = Process.GetProcessesByName("cloudflared");
                if (procs == null) return;
                foreach (Process p in procs)
                {
                    try
                    {
                        string mod = null;
                        try { mod = p.MainModule != null ? p.MainModule.FileName : null; } catch { }
                        if (!string.IsNullOrEmpty(mod) && string.Equals(mod, expectedPath, StringComparison.OrdinalIgnoreCase))
                        {
                            if (!p.HasExited)
                            {
                                p.Kill();
                                p.WaitForExit(1000);
                            }
                        }
                    }
                    catch { }
                    finally
                    {
                        try { p.Dispose(); } catch { }
                    }
                }
            }
            catch { }
        }

        void AssignProcessToKillJobLocked(Process proc)
        {
            try
            {
                if (tunnelJobHandle != IntPtr.Zero)
                {
                    try { CloseHandle(tunnelJobHandle); } catch { }
                    tunnelJobHandle = IntPtr.Zero;
                }
                IntPtr job = CreateJobObject(IntPtr.Zero, null);
                if (job != IntPtr.Zero)
                {
                    JOBOBJECT_EXTENDED_LIMIT_INFORMATION info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION();
                    info.BasicLimitInformation.LimitFlags = 0x2000u; // JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
                    if (SetInformationJobObject(job, 9, ref info, Marshal.SizeOf(typeof(JOBOBJECT_EXTENDED_LIMIT_INFORMATION))) &&
                        AssignProcessToJobObject(job, proc.Handle))
                    {
                        tunnelJobHandle = job;
                    }
                    else
                    {
                        CloseHandle(job);
                    }
                }
            }
            catch { }
        }

        void KillTunnelProcessLocked()
        {
            if (tunnelJobHandle != IntPtr.Zero)
            {
                try { CloseHandle(tunnelJobHandle); } catch { }
                tunnelJobHandle = IntPtr.Zero;
            }
            if (cloudflaredProc != null)
            {
                try
                {
                    if (!cloudflaredProc.HasExited)
                    {
                        cloudflaredProc.Kill();
                        cloudflaredProc.WaitForExit(1500);
                    }
                }
                catch { }
                try { cloudflaredProc.Dispose(); } catch { }
                cloudflaredProc = null;
            }
        }

        public static string FindSshExecutable()
        {
            try
            {
                string sysDir = Environment.SystemDirectory;
                string winDir = Environment.GetEnvironmentVariable("windir");
                string[] candidates = new string[]
                {
                    Path.Combine(sysDir, "OpenSSH\\ssh.exe"),
                    string.IsNullOrEmpty(winDir) ? "" : Path.Combine(winDir, "Sysnative\\OpenSSH\\ssh.exe"),
                    string.IsNullOrEmpty(winDir) ? "" : Path.Combine(winDir, "System32\\OpenSSH\\ssh.exe")
                };
                for (int i = 0; i < candidates.Length; i++)
                {
                    if (!string.IsNullOrEmpty(candidates[i]) && File.Exists(candidates[i]))
                        return candidates[i];
                }
                string pathEnv = Environment.GetEnvironmentVariable("PATH");
                if (!string.IsNullOrEmpty(pathEnv))
                {
                    string[] dirs = pathEnv.Split(';');
                    for (int i = 0; i < dirs.Length; i++)
                    {
                        string d = dirs[i].Trim().Trim('"');
                        if (string.IsNullOrEmpty(d)) continue;
                        string p = Path.Combine(d, "ssh.exe");
                        if (File.Exists(p)) return p;
                    }
                }
            }
            catch { }
            return null;
        }

        void RunSafeHttpsTunnelWorker(int gen, int targetPort)
        {
            try
            {
                int mode = TunnelProviderMode;
                string sshPath = FindSshExecutable();
                bool anyAttemptSucceeded = false;

                if (mode != 2 && !string.IsNullOrEmpty(sshPath))
                {
                    if (mode == 0)
                    {
                        // Fast Instant SSH (~1-2s): try Pinggy first, then localhost.run
                        string pinggyArgs = "-p 443 -o StrictHostKeyChecking=no -o UserKnownHostsFile=NUL -o BatchMode=yes -o ConnectTimeout=6 -o ServerAliveInterval=25 -o ServerAliveCountMax=3 -o ExitOnForwardFailure=yes -T -R 0:127.0.0.1:" + targetPort + " a.pinggy.io";
                        anyAttemptSucceeded = RunSingleTunnelProcess(gen, sshPath, pinggyArgs, true, 9000, "Connecting Fast HTTPS (Pinggy)...");
                        if (gen != tunnelGen || !serverRunning || !SafeHttpsEnabled) return;

                        if (!anyAttemptSucceeded)
                        {
                            string lhrArgs = "-o StrictHostKeyChecking=no -o UserKnownHostsFile=NUL -o BatchMode=yes -o ConnectTimeout=6 -o ServerAliveInterval=25 -o ServerAliveCountMax=3 -o ExitOnForwardFailure=yes -T -R 80:127.0.0.1:" + targetPort + " nokey@localhost.run";
                            anyAttemptSucceeded = RunSingleTunnelProcess(gen, sshPath, lhrArgs, true, 10000, "Connecting Fast HTTPS (localhost.run)...");
                            if (gen != tunnelGen || !serverRunning || !SafeHttpsEnabled) return;
                        }
                    }
                    else
                    {
                        // localhost.run SSH mode
                        string lhrArgs = "-o StrictHostKeyChecking=no -o UserKnownHostsFile=NUL -o BatchMode=yes -o ConnectTimeout=6 -o ServerAliveInterval=25 -o ServerAliveCountMax=3 -o ExitOnForwardFailure=yes -T -R 80:127.0.0.1:" + targetPort + " nokey@localhost.run";
                        anyAttemptSucceeded = RunSingleTunnelProcess(gen, sshPath, lhrArgs, true, 10000, "Connecting Fast HTTPS (localhost.run)...");
                        if (gen != tunnelGen || !serverRunning || !SafeHttpsEnabled) return;
                    }
                }

                // Fall back to Cloudflare when selected (mode == 2) or when SSH is blocked/unavailable
                if (!anyAttemptSucceeded)
                {
                    string dir = Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                        "MultiHeadphone");
                    Directory.CreateDirectory(dir);
                    string exePath = Path.Combine(dir, "cloudflared.exe");

                    if (!File.Exists(exePath) || new FileInfo(exePath).Length < 5000000)
                    {
                        lock (tunnelLock)
                        {
                            if (gen != tunnelGen || !serverRunning || !SafeHttpsEnabled) return;
                            safeHttpsStatus = "Preparing Cloudflare HTTPS (one-time download)...";
                        }
                        NotifySafeHttpsChanged();

                        string tmpPath = exePath + ".tmp";
                        ServicePointManager.SecurityProtocol |= (SecurityProtocolType)3072;
                        using (WebClient wc = new WebClient())
                        {
                            wc.Headers.Add("User-Agent", "MultiHeadphone");
                            wc.DownloadFile("https://github.com/cloudflare/cloudflared/releases/latest/download/cloudflared-windows-amd64.exe", tmpPath);
                        }
                        if (File.Exists(exePath)) File.Delete(exePath);
                        File.Move(tmpPath, exePath);
                    }

                    string cfArgs = "tunnel --no-autoupdate --protocol http2 --url http://127.0.0.1:" + targetPort;
                    anyAttemptSucceeded = RunSingleTunnelProcess(gen, exePath, cfArgs, false, 18000, "Connecting Cloudflare HTTPS tunnel...");
                    if (gen != tunnelGen || !serverRunning || !SafeHttpsEnabled) return;
                }

                bool notifyFallback = false;
                bool scheduleReconnect = false;
                lock (tunnelLock)
                {
                    if (gen == tunnelGen)
                    {
                        safeHttpsUrl = null;
                        safeHttpsReady = false;
                        if (serverRunning && SafeHttpsEnabled)
                        {
                            if (anyAttemptSucceeded || tunnelRetryCount < 3)
                            {
                                tunnelRetryCount = anyAttemptSucceeded ? 0 : (tunnelRetryCount + 1);
                                safeHttpsOfflineFallback = false;
                                safeHttpsStatus = "Reconnecting Safe HTTPS...";
                                scheduleReconnect = true;
                                notifyFallback = true;
                            }
                            else
                            {
                                safeHttpsOfflineFallback = true;
                                safeHttpsStatus = "Local Wi-Fi Ready (Safe HTTPS unavailable on this network)";
                                notifyFallback = true;
                            }
                        }
                    }
                }
                if (notifyFallback) NotifySafeHttpsChanged();
                if (scheduleReconnect)
                {
                    int expectedGen = gen;
                    Thread retryThread = new Thread(new ThreadStart(delegate
                    {
                        int waitSteps = anyAttemptSucceeded ? 3 : 10;
                        for (int k = 0; k < waitSteps; k++)
                        {
                            Thread.Sleep(300);
                            if (expectedGen != tunnelGen || !serverRunning || !SafeHttpsEnabled) return;
                        }
                        if (expectedGen == tunnelGen && serverRunning && SafeHttpsEnabled)
                            StartSafeHttpsTunnel();
                    }));
                    retryThread.IsBackground = true;
                    retryThread.Start();
                }
            }
            catch
            {
                lock (tunnelLock)
                {
                    if (gen == tunnelGen)
                    {
                        safeHttpsUrl = null;
                        safeHttpsReady = false;
                        safeHttpsOfflineFallback = true;
                        safeHttpsStatus = "Offline (Local Wi-Fi Ready)";
                    }
                }
                NotifySafeHttpsChanged();
            }
        }

        bool RunSingleTunnelProcess(int gen, string fileName, string args, bool fastSshMode, int noUrlTimeoutMs, string initialStatus)
        {
            lock (tunnelLock)
            {
                if (gen != tunnelGen || !serverRunning || !SafeHttpsEnabled) return false;
                safeHttpsStatus = initialStatus;
            }
            NotifySafeHttpsChanged();

            ProcessStartInfo psi = new ProcessStartInfo();
            psi.FileName = fileName;
            psi.Arguments = args;
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            psi.RedirectStandardError = true;
            psi.RedirectStandardOutput = true;

            Process proc = null;
            try { proc = Process.Start(psi); } catch { return false; }
            if (proc == null) return false;

            lock (tunnelLock)
            {
                if (gen != tunnelGen || !serverRunning || !SafeHttpsEnabled)
                {
                    try { proc.Kill(); proc.Dispose(); } catch { }
                    return false;
                }
                cloudflaredProc = proc;
                AssignProcessToKillJobLocked(proc);
            }

            string pendingUrl = null;
            bool verifyStarted = false;
            bool becameReady = false;
            DateTime readyAtUtc = DateTime.MinValue;
            object sync = new object();

            Action<string> startVerifyAndPublish = delegate(string capturedUrl)
            {
                lock (tunnelLock)
                {
                    if (gen == tunnelGen && !safeHttpsReady)
                        safeHttpsStatus = fastSshMode ? "Verifying Fast HTTPS..." : "Verifying DNS & edge server...";
                }
                NotifySafeHttpsChanged();

                Thread dnsThread = new Thread(new ThreadStart(delegate
                {
                    Func<bool> isCancelled = delegate
                    {
                        bool exited = true;
                        try { exited = (proc == null || proc.HasExited); } catch { }
                        return exited || gen != tunnelGen || !serverRunning || !SafeHttpsEnabled;
                    };

                    bool ok = fastSshMode
                        ? WaitForSshTunnelReady(capturedUrl, isCancelled)
                        : WaitForTunnelDnsReady(capturedUrl, isCancelled);

                    bool changed = false;
                    lock (tunnelLock)
                    {
                        bool alive = false;
                        try { alive = (proc != null && !proc.HasExited); } catch { }
                        if (gen == tunnelGen && serverRunning && SafeHttpsEnabled && !safeHttpsReady)
                        {
                            if (ok && alive)
                            {
                                safeHttpsUrl = capturedUrl;
                                safeHttpsReady = true;
                                safeHttpsOfflineFallback = false;
                                safeHttpsStatus = "Safe HTTPS Ready";
                                tunnelRetryCount = 0;
                                becameReady = true;
                                readyAtUtc = DateTime.UtcNow;
                                changed = true;
                            }
                            else if (!ok)
                            {
                                safeHttpsUrl = null;
                                safeHttpsReady = false;
                                safeHttpsStatus = "Switching tunnel provider...";
                                KillTunnelProcessLocked();
                                changed = true;
                            }
                        }
                    }
                    if (changed) NotifySafeHttpsChanged();
                }));
                dnsThread.IsBackground = true;
                dnsThread.Start();
            };

            Action<string> onLine = delegate(string line)
            {
                if (string.IsNullOrEmpty(line)) return;
                if (gen != tunnelGen || !serverRunning || !SafeHttpsEnabled) return;

                string url = ExtractTunnelUrl(line);
                if (!string.IsNullOrEmpty(url))
                {
                    bool triggerNow = false;
                    lock (sync)
                    {
                        if (string.IsNullOrEmpty(pendingUrl))
                        {
                            pendingUrl = url;
                            verifyStarted = fastSshMode;
                            triggerNow = fastSshMode;
                        }
                    }
                    if (triggerNow)
                    {
                        startVerifyAndPublish(url);
                    }
                    else
                    {
                        lock (tunnelLock)
                        {
                            if (gen == tunnelGen && string.IsNullOrEmpty(safeHttpsUrl))
                                safeHttpsStatus = "Safe HTTPS: connecting...";
                        }
                        NotifySafeHttpsChanged();

                        string fallbackUrl = url;
                        Thread fallbackStart = new Thread(new ThreadStart(delegate
                        {
                            for (int k = 0; k < 16; k++)
                            {
                                Thread.Sleep(250);
                                if (gen != tunnelGen || !serverRunning || !SafeHttpsEnabled) return;
                            }
                            bool doStart = false;
                            lock (sync)
                            {
                                if (!verifyStarted)
                                {
                                    verifyStarted = true;
                                    doStart = true;
                                }
                            }
                            if (doStart) startVerifyAndPublish(fallbackUrl);
                        }));
                        fallbackStart.IsBackground = true;
                        fallbackStart.Start();
                    }
                }
                else if (!fastSshMode &&
                         line.IndexOf("Registered tunnel connection", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    string captured = null;
                    bool doStartNow = false;
                    lock (sync)
                    {
                        if (!string.IsNullOrEmpty(pendingUrl) && !verifyStarted)
                        {
                            captured = pendingUrl;
                            verifyStarted = true;
                            doStartNow = true;
                        }
                    }
                    if (doStartNow) startVerifyAndPublish(captured);
                }
            };

            proc.OutputDataReceived += delegate(object s, DataReceivedEventArgs ev) { onLine(ev.Data); };
            proc.ErrorDataReceived += delegate(object s, DataReceivedEventArgs ev) { onLine(ev.Data); };
            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();

            int waitedMs = 0;
            while (true)
            {
                try { if (proc.WaitForExit(200)) break; } catch { break; }
                waitedMs += 200;
                if (gen != tunnelGen || !serverRunning || !SafeHttpsEnabled)
                {
                    lock (tunnelLock) { KillTunnelProcessLocked(); }
                    break;
                }
                bool hasUrl;
                lock (sync) hasUrl = !string.IsNullOrEmpty(pendingUrl);
                if (!hasUrl && noUrlTimeoutMs > 0 && waitedMs >= noUrlTimeoutMs)
                {
                    lock (tunnelLock) { KillTunnelProcessLocked(); }
                    break;
                }
            }

            try { proc.WaitForExit(1000); } catch { }
            lock (tunnelLock)
            {
                if (cloudflaredProc == proc)
                {
                    try { cloudflaredProc.Dispose(); } catch { }
                    cloudflaredProc = null;
                }
            }
            if (becameReady && readyAtUtc != DateTime.MinValue && (DateTime.UtcNow - readyAtUtc).TotalSeconds >= 45.0)
                return true;
            return becameReady;
        }

        static bool WaitForSshTunnelReady(string httpsUrl, Func<bool> isCancelled)
        {
            try
            {
                if (string.IsNullOrEmpty(httpsUrl)) return false;
                for (int attempt = 0; attempt < 32; attempt++)
                {
                    if (isCancelled != null && isCancelled()) return false;

                    bool trustBlocked;
                    if (ProbeTunnelHealth(httpsUrl, out trustBlocked) ||
                        ProbeTunnelHttpReachable(httpsUrl, out trustBlocked))
                    {
                        return true;
                    }
                    if (trustBlocked)
                    {
                        for (int w = 0; w < 6; w++)
                        {
                            if (isCancelled != null && isCancelled()) return false;
                            Thread.Sleep(250);
                        }
                        return true;
                    }

                    Thread.Sleep(250);
                }
            }
            catch { }
            return false;
        }

        static bool ProbeTunnelHttpReachable(string httpsUrl, out bool trustBlocked)
        {
            trustBlocked = false;
            if (string.IsNullOrEmpty(httpsUrl)) return false;
            try
            {
                ServicePointManager.SecurityProtocol |= (SecurityProtocolType)3072;
                HttpWebRequest req = (HttpWebRequest)WebRequest.Create(httpsUrl.TrimEnd('/') + "/health");
                req.Method = "GET";
                req.Timeout = 2000;
                req.ReadWriteTimeout = 2000;
                req.KeepAlive = false;
                req.AllowAutoRedirect = false;
                req.UserAgent = "MultiHeadphone-Health/1.4";
                using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse())
                {
                    int code = (int)resp.StatusCode;
                    return code >= 200 && code < 400;
                }
            }
            catch (WebException wex)
            {
                if (wex.Status == WebExceptionStatus.TrustFailure)
                    trustBlocked = true;
                HttpWebResponse errResp = wex.Response as HttpWebResponse;
                if (errResp != null)
                {
                    int code = (int)errResp.StatusCode;
                    try { errResp.Close(); } catch { }
                    if (code >= 200 && code < 500 && code != 404) return true;
                }
                return false;
            }
            catch
            {
                return false;
            }
        }

        static bool TryResolveHostBypassCache(string host)
        {
            if (string.IsNullOrEmpty(host)) return false;
            const uint DNS_QUERY_BYPASS_CACHE = 0x00000008u;
            ushort[] types = new ushort[] { 1 /* DNS_TYPE_A */, 28 /* DNS_TYPE_AAAA */ };
            for (int ti = 0; ti < types.Length; ti++)
            {
                IntPtr ptr = IntPtr.Zero;
                try
                {
                    int rc = DnsQuery_W(host, types[ti], DNS_QUERY_BYPASS_CACHE, IntPtr.Zero, out ptr, IntPtr.Zero);
                    if (rc == 0 && ptr != IntPtr.Zero)
                        return true;
                }
                catch { }
                finally
                {
                    if (ptr != IntPtr.Zero)
                    {
                        try { DnsRecordListFree(ptr, 1); } catch { }
                    }
                }
            }
            return false;
        }

        static bool TryResolvePublicDoH_A(string host)
        {
            if (string.IsNullOrEmpty(host)) return false;
            try
            {
                ServicePointManager.SecurityProtocol |= (SecurityProtocolType)3072;
                HttpWebRequest req = (HttpWebRequest)WebRequest.Create("https://1.1.1.1/dns-query?name=" + Uri.EscapeDataString(host) + "&type=A");
                req.Method = "GET";
                req.Accept = "application/dns-json";
                req.Timeout = 1500;
                req.ReadWriteTimeout = 1500;
                req.KeepAlive = false;
                using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse())
                using (StreamReader sr = new StreamReader(resp.GetResponseStream()))
                {
                    string json = sr.ReadToEnd();
                    return json.IndexOf("\"Answer\"", StringComparison.OrdinalIgnoreCase) >= 0 &&
                           json.IndexOf("\"Status\":0", StringComparison.OrdinalIgnoreCase) >= 0;
                }
            }
            catch
            {
                return false;
            }
        }

        static bool ProbeTunnelHealth(string httpsUrl)
        {
            bool dummy;
            return ProbeTunnelHealth(httpsUrl, out dummy);
        }

        static bool ProbeTunnelHealth(string httpsUrl, out bool trustBlocked)
        {
            trustBlocked = false;
            if (string.IsNullOrEmpty(httpsUrl)) return false;
            try
            {
                ServicePointManager.SecurityProtocol |= (SecurityProtocolType)3072;
                string url = httpsUrl.TrimEnd('/') + "/health";
                HttpWebRequest req = (HttpWebRequest)WebRequest.Create(url);
                req.Method = "GET";
                req.Timeout = 2500;
                req.ReadWriteTimeout = 2500;
                req.KeepAlive = false;
                req.AllowAutoRedirect = false;
                req.UserAgent = "MultiHeadphone-Health/1.4";
                using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse())
                {
                    if (resp.StatusCode != HttpStatusCode.OK) return false;
                    using (StreamReader sr = new StreamReader(resp.GetResponseStream()))
                    {
                        string body = sr.ReadToEnd();
                        return body != null && body.Trim().Equals("OK", StringComparison.Ordinal);
                    }
                }
            }
            catch (WebException wex)
            {
                if (wex.Status == WebExceptionStatus.TrustFailure)
                    trustBlocked = true;
                return false;
            }
            catch
            {
                return false;
            }
        }

        static bool WaitForTunnelDnsReady(string httpsUrl, Func<bool> isCancelled)
        {
            try
            {
                if (string.IsNullOrEmpty(httpsUrl)) return false;
                string host = new Uri(httpsUrl).Host;
                if (string.IsNullOrEmpty(host)) return false;

                Thread.Sleep(350);
                for (int attempt = 0; attempt < 90; attempt++)
                {
                    if (isCancelled != null && isCancelled()) return false;

                    // Check router/ISP DNS A-record bypassing Windows negative cache before calling HttpWebRequest
                    bool localDnsOk = TryResolveHostBypassCache(host);
                    if (localDnsOk)
                    {
                        // Also check Cloudflare 1.1.1.1 public DoH if reachable so mobile Private DNS sees it too
                        bool dohReachable = TryResolvePublicDoH_A(host);
                        bool trustBlocked;
                        if (ProbeTunnelHealth(httpsUrl, out trustBlocked))
                        {
                            for (int w = 0; w < 3; w++)
                            {
                                if (isCancelled != null && isCancelled()) return false;
                                Thread.Sleep(250);
                            }
                            return true;
                        }
                        if (trustBlocked && dohReachable)
                        {
                            for (int w = 0; w < 8; w++)
                            {
                                if (isCancelled != null && isCancelled()) return false;
                                Thread.Sleep(250);
                            }
                            return true;
                        }
                    }

                    for (int s = 0; s < 2; s++)
                    {
                        if (isCancelled != null && isCancelled()) return false;
                        Thread.Sleep(250);
                    }
                }
            }
            catch { }
            return false;
        }

        public static string ExtractTunnelUrl(string line)
        {
            if (string.IsNullOrEmpty(line)) return null;
            int search = 0;
            while (search < line.Length)
            {
                int idx = line.IndexOf("https://", search, StringComparison.OrdinalIgnoreCase);
                if (idx < 0) return null;
                int end = idx + 8;
                while (end < line.Length)
                {
                    char ch = line[end];
                    if ((ch >= 'a' && ch <= 'z') || (ch >= 'A' && ch <= 'Z') ||
                        (ch >= '0' && ch <= '9') || ch == '-' || ch == '.')
                    {
                        end++;
                    }
                    else break;
                }
                search = end;
                string url = line.Substring(idx, end - idx).TrimEnd('.');
                if (url.Length <= 8) continue;
                string host = url.Substring(8);

                if (string.Equals(host, "api.trycloudflare.com", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(host, "www.trycloudflare.com", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(host, "pinggy.io", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(host, "www.pinggy.io", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(host, "dashboard.pinggy.io", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(host, "docs.pinggy.io", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(host, "localhost.run", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(host, "www.localhost.run", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(host, "admin.localhost.run", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(host, "twitter.com", StringComparison.OrdinalIgnoreCase))
                    continue;

                if (host.EndsWith(".trycloudflare.com", StringComparison.OrdinalIgnoreCase))
                {
                    string sub = host.Substring(0, host.Length - ".trycloudflare.com".Length);
                    if (sub.Length < 6 || sub.IndexOf('.') >= 0) continue;
                    return url;
                }
                if (host.EndsWith(".a.free.pinggy.link", StringComparison.OrdinalIgnoreCase))
                {
                    string sub = host.Substring(0, host.Length - ".a.free.pinggy.link".Length);
                    if (sub.Length < 3 || sub.IndexOf('.') >= 0) continue;
                    return url;
                }
                if (host.EndsWith(".pinggy.link", StringComparison.OrdinalIgnoreCase))
                {
                    string sub = host.Substring(0, host.Length - ".pinggy.link".Length);
                    if (sub.Length < 3) continue;
                    return url;
                }
                if (host.EndsWith(".lhr.life", StringComparison.OrdinalIgnoreCase))
                {
                    string sub = host.Substring(0, host.Length - ".lhr.life".Length);
                    if (sub.Length < 3 || sub.IndexOf('.') >= 0) continue;
                    return url;
                }
                if (host.EndsWith(".localhost.run", StringComparison.OrdinalIgnoreCase))
                {
                    string sub = host.Substring(0, host.Length - ".localhost.run".Length);
                    if (sub.Length < 3 || string.Equals(sub, "admin", StringComparison.OrdinalIgnoreCase)) continue;
                    return url;
                }
            }
            return null;
        }

        static string ExtractTryCloudflareUrl(string line)
        {
            string url = ExtractTunnelUrl(line);
            if (!string.IsNullOrEmpty(url) && url.EndsWith(".trycloudflare.com", StringComparison.OrdinalIgnoreCase))
                return url;
            return null;
        }

        void MdnsLoop()
        {
            UdpClient udp = null;
            try
            {
                udp = new UdpClient();
                udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                udp.Client.Bind(new IPEndPoint(IPAddress.Any, 5353));
                udp.JoinMulticastGroup(IPAddress.Parse("224.0.0.251"));
                mdnsUdp = udp;

                IPEndPoint mcast = new IPEndPoint(IPAddress.Parse("224.0.0.251"), 5353);
                while (serverRunning)
                {
                    IPEndPoint remote = new IPEndPoint(IPAddress.Any, 0);
                    byte[] pkt = udp.Receive(ref remote);
                    if (pkt == null || pkt.Length < 12) continue;
                    if ((pkt[2] & 0x80) != 0) continue; // Only queries
                    int qd = (pkt[4] << 8) | pkt[5];
                    if (qd <= 0) continue;

                    int pos = 12;
                    string qName = ReadDnsName(pkt, ref pos);
                    if (string.IsNullOrEmpty(qName) || pos + 4 > pkt.Length) continue;
                    int qType = (pkt[pos] << 8) | pkt[pos + 1];
                    if (qType != 1 && qType != 255) continue;

                    string kwHost = SanitizeKeyword(RoomKeyword) + ".local";
                    bool match = string.Equals(qName, kwHost, StringComparison.OrdinalIgnoreCase) ||
                                 string.Equals(qName, "multiheadphone.local", StringComparison.OrdinalIgnoreCase);
                    if (!match) continue;

                    string ipStr = GetLocalIPv4Addresses()[0].Value;
                    IPAddress ipAddr;
                    if (!IPAddress.TryParse(ipStr, out ipAddr) || ipAddr.AddressFamily != AddressFamily.InterNetwork) continue;

                    byte[] resp = BuildMdnsAResponse(qName, ipAddr.GetAddressBytes());
                    try { udp.Send(resp, resp.Length, mcast); } catch { }
                    if (remote.Port != 5353)
                    {
                        try { udp.Send(resp, resp.Length, remote); } catch { }
                    }
                }
            }
            catch { }
            finally
            {
                if (udp != null) { try { udp.Close(); } catch { } }
                mdnsUdp = null;
            }
        }

        static string ReadDnsName(byte[] pkt, ref int pos)
        {
            StringBuilder sb = new StringBuilder();
            int steps = 0;
            while (pos < pkt.Length && steps < 16)
            {
                steps++;
                int len = pkt[pos++];
                if (len == 0) break;
                if ((len & 0xC0) != 0 || pos + len > pkt.Length) return null;
                if (sb.Length > 0) sb.Append('.');
                sb.Append(Encoding.ASCII.GetString(pkt, pos, len));
                pos += len;
            }
            return sb.ToString();
        }

        static byte[] BuildMdnsAResponse(string host, byte[] ipv4Bytes)
        {
            List<byte> buf = new List<byte>(64);
            // Header: ID=0, Flags=0x8400 (Response + AA), QD=0, AN=1, NS=0, AR=0
            buf.AddRange(new byte[] { 0, 0, 0x84, 0x00, 0, 0, 0, 1, 0, 0, 0, 0 });
            string[] parts = host.Split('.');
            for (int i = 0; i < parts.Length; i++)
            {
                byte[] lb = Encoding.ASCII.GetBytes(parts[i]);
                buf.Add((byte)lb.Length);
                buf.AddRange(lb);
            }
            buf.Add(0); // Root
            // Type A (1), Class IN + cache-flush (0x8001), TTL=120s, RDLEN=4
            buf.AddRange(new byte[] { 0, 1, 0x80, 1, 0, 0, 0, 120, 0, 4 });
            buf.AddRange(ipv4Bytes);
            return buf.ToArray();
        }

        public static void EnsureTlsCertificateAsync()
        {
            if (tlsCert != null || tlsCertInitStarted) return;
            tlsCertInitStarted = true;
            ThreadPool.QueueUserWorkItem(new WaitCallback(delegate
            {
                try { GetOrCreateTlsCertificate(); } catch { }
            }));
        }

        static X509Certificate2 GetOrCreateTlsCertificate()
        {
            if (tlsCert != null) return tlsCert;
            lock (tlsCertLock)
            {
                if (tlsCert != null) return tlsCert;
                try
                {
                    string dir = Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                        "MultiHeadphone");
                    Directory.CreateDirectory(dir);
                    string pfxPath = Path.Combine(dir, "phone_cert.pfx");
                    const string pfxPass = "mh_local_tls";

                    if (File.Exists(pfxPath))
                    {
                        try
                        {
                            X509Certificate2 existing = new X509Certificate2(pfxPath, pfxPass, X509KeyStorageFlags.Exportable);
                            if (existing.NotAfter > DateTime.Now.AddDays(30))
                            {
                                tlsCert = existing;
                                return tlsCert;
                            }
                            existing.Dispose();
                        }
                        catch { }
                    }

                    string escPath = pfxPath.Replace("'", "''");
                    string psScript =
                        "$ErrorActionPreference='Stop';" +
                        "$c=New-SelfSignedCertificate -Subject 'CN=MultiHeadphone' -DnsName 'multiheadphone.local','localhost' " +
                        "-CertStoreLocation 'Cert:\\CurrentUser\\My' -KeyAlgorithm RSA -KeyLength 2048 -HashAlgorithm SHA256 " +
                        "-NotAfter (Get-Date).AddYears(5) -TextExtension @('2.5.29.37={text}1.3.6.1.5.5.7.3.1');" +
                        "$pw=ConvertTo-SecureString '" + pfxPass + "' -AsPlainText -Force;" +
                        "Export-PfxCertificate -Cert $c -FilePath '" + escPath + "' -Password $pw | Out-Null;" +
                        "Remove-Item -Path ('Cert:\\CurrentUser\\My\\' + $c.Thumbprint) -Force -ErrorAction SilentlyContinue;";

                    ProcessStartInfo psi = new ProcessStartInfo();
                    psi.FileName = "powershell.exe";
                    psi.Arguments = "-NoProfile -NonInteractive -ExecutionPolicy Bypass -WindowStyle Hidden -Command \"" + psScript + "\"";
                    psi.UseShellExecute = false;
                    psi.CreateNoWindow = true;
                    using (Process p = Process.Start(psi))
                    {
                        if (p != null) p.WaitForExit(15000);
                    }

                    if (File.Exists(pfxPath))
                    {
                        tlsCert = new X509Certificate2(pfxPath, pfxPass, X509KeyStorageFlags.Exportable);
                        return tlsCert;
                    }
                }
                catch { }
                return null;
            }
        }

        public void SetAllowPhoneMics(bool allow)
        {
            AllowPhoneMics = allow;
            if (allow)
            {
                EnsureTlsCertificateAsync();
            }
            lock (clientsLock)
            {
                foreach (PhoneClient c in clients)
                {
                    c.MicAllowed = allow;
                    if (!allow)
                    {
                        c.MicEnabled = false;
                        c.IsSpeaking = false;
                    }
                }
            }
            NotifyClientsChanged();
            BroadcastConfigUpdate();
        }

        public bool ToggleClientMicAllowed(string clientId)
        {
            if (string.IsNullOrEmpty(clientId)) return false;
            PhoneClient found = null;
            bool newState = false;
            lock (clientsLock)
            {
                foreach (PhoneClient c in clients)
                {
                    if (string.Equals(c.Id, clientId, StringComparison.Ordinal))
                    {
                        newState = !c.MicAllowed;
                        c.MicAllowed = newState;
                        if (!newState)
                        {
                            c.MicEnabled = false;
                            c.IsSpeaking = false;
                        }
                        found = c;
                        break;
                    }
                }
            }
            if (found != null)
            {
                found.EnqueueControl(WrapWsFrame(0x1, Encoding.UTF8.GetBytes(BuildClientControlJson(found, "cfg"))));
                NotifyClientsChanged();
            }
            return newState;
        }

        public bool ToggleClientAudioMute(string clientId)
        {
            if (string.IsNullOrEmpty(clientId)) return false;
            PhoneClient found = null;
            bool newMuted = false;
            lock (clientsLock)
            {
                foreach (PhoneClient c in clients)
                {
                    if (string.Equals(c.Id, clientId, StringComparison.Ordinal))
                    {
                        newMuted = !c.AudioMuted;
                        c.AudioMuted = newMuted;
                        found = c;
                        break;
                    }
                }
            }
            if (found != null)
            {
                found.EnqueueControl(WrapWsFrame(0x1, Encoding.UTF8.GetBytes(BuildClientControlJson(found, "cfg"))));
                NotifyClientsChanged();
            }
            return newMuted;
        }

        static void SendKickedAndClose(PhoneClient c)
        {
            if (c == null) return;
            c.Alive = false;
            c.MicEnabled = false;
            c.IsSpeaking = false;
            c.Wake.Set();
            try
            {
                byte[] kickedFrame = WrapWsFrame(0x1, Encoding.UTF8.GetBytes("{\"t\":\"kicked\"}"));
                byte[] closeFrame = WrapWsFrame(0x8, new byte[0]);
                lock (c.WriteLock)
                {
                    try { c.Tcp.SendTimeout = 150; } catch { }
                    c.Stream.Write(kickedFrame, 0, kickedFrame.Length);
                    c.Stream.Write(closeFrame, 0, closeFrame.Length);
                    c.Stream.Flush();
                }
                try { c.Tcp.Client.Shutdown(SocketShutdown.Send); } catch { }
                Thread.Sleep(25);
            }
            catch { }
            try { c.Tcp.Close(); } catch { }
        }

        public bool DisconnectClient(string clientId)
        {
            if (string.IsNullOrEmpty(clientId)) return false;
            PhoneClient target = null;
            lock (clientsLock)
            {
                for (int i = 0; i < clients.Count; i++)
                {
                    if (string.Equals(clients[i].Id, clientId, StringComparison.Ordinal))
                    {
                        target = clients[i];
                        clients.RemoveAt(i);
                        break;
                    }
                }
            }
            if (target == null) return false;
            SendKickedAndClose(target);
            NotifyClientsChanged();
            BroadcastConfigUpdate();
            return true;
        }

        public int DisconnectAllClients()
        {
            List<PhoneClient> snapshot;
            lock (clientsLock)
            {
                snapshot = new List<PhoneClient>(clients);
                clients.Clear();
            }
            foreach (PhoneClient c in snapshot)
            {
                SendKickedAndClose(c);
            }
            NotifyClientsChanged();
            return snapshot.Count;
        }

        int AllocateSlotNumberLocked()
        {
            HashSet<int> used = new HashSet<int>();
            foreach (PhoneClient c in clients)
                used.Add(c.SlotNumber);
            int n = 1;
            while (used.Contains(n)) n++;
            return n;
        }

        public void Stop()
        {
            serverRunning = false;
            StopSafeHttpsTunnel();
            if (mdnsUdp != null)
            {
                try { mdnsUdp.Close(); } catch { }
                mdnsUdp = null;
            }
            if (listener != null)
            {
                try { listener.Stop(); } catch { }
                listener = null;
            }
            List<PhoneClient> snapshot;
            lock (clientsLock)
            {
                snapshot = new List<PhoneClient>(clients);
                clients.Clear();
            }
            foreach (PhoneClient c in snapshot)
            {
                SendKickedAndClose(c);
            }
            if (acceptThread != null) { try { acceptThread.Join(600); } catch { } acceptThread = null; }
            if (broadcastThread != null) { try { broadcastThread.Join(600); } catch { } broadcastThread = null; }
            if (mdnsThread != null) { try { mdnsThread.Join(400); } catch { } mdnsThread = null; }
            NotifyClientsChanged();
        }

        public void Dispose()
        {
            Stop();
        }

        public List<PhoneClientInfo> GetConnectedClients()
        {
            List<PhoneClientInfo> list = new List<PhoneClientInfo>();
            lock (clientsLock)
            {
                foreach (PhoneClient c in clients)
                {
                    PhoneClientInfo info = new PhoneClientInfo();
                    info.Id = c.Id;
                    info.SlotNumber = c.SlotNumber;
                    info.DeviceName = c.DeviceName;
                    info.RemoteIp = c.RemoteIp;
                    info.RttMs = c.LastRttMs;
                    info.MicAllowed = c.MicAllowed;
                    info.MicEnabled = c.MicEnabled;
                    info.AudioMuted = c.AudioMuted;
                    info.IsSpeaking = c.IsSpeaking;
                    info.ConnectedAt = c.ConnectedAt;
                    list.Add(info);
                }
            }
            list.Sort(delegate(PhoneClientInfo a, PhoneClientInfo b) { return a.SlotNumber.CompareTo(b.SlotNumber); });
            return list;
        }

        public void TriggerClientResync(string clientId)
        {
            byte[] frame = WrapWsFrame(0x1, Encoding.UTF8.GetBytes("{\"t\":\"resync\"}"));
            lock (clientsLock)
            {
                foreach (PhoneClient c in clients)
                {
                    if (string.IsNullOrEmpty(clientId) || string.Equals(c.Id, clientId, StringComparison.Ordinal))
                        c.EnqueueControl(frame);
                }
            }
        }

        string BuildClientControlJson(PhoneClient c, string msgType)
        {
            string kw = SanitizeKeyword(RoomKeyword);
            return "{\"t\":\"" + msgType + "\",\"id\":\"" + c.Id +
                "\",\"num\":" + c.SlotNumber +
                ",\"key\":\"" + kw + "\"" +
                ",\"allowMic\":" + (c.MicAllowed ? "true" : "false") +
                ",\"muted\":" + (c.AudioMuted ? "true" : "false") +
                ",\"hasHttps\":" + (HasTlsCertificate ? "true" : "false") +
                ",\"buf\":" + TargetBufferMs +
                ",\"off\":" + SyncOffsetMs +
                ",\"eq\":" + DefaultToneMode +
                ",\"cnt\":" + ConnectedCount + "}";
        }

        public void BroadcastConfigUpdate()
        {
            List<PhoneClient> snapshot;
            lock (clientsLock) snapshot = new List<PhoneClient>(clients);
            foreach (PhoneClient c in snapshot)
            {
                string json = BuildClientControlJson(c, "cfg");
                c.EnqueueControl(WrapWsFrame(0x1, Encoding.UTF8.GetBytes(json)));
            }
        }

        public static double GetServerTimeMs()
        {
            return (double)Stopwatch.GetTimestamp() * 1000.0 / Stopwatch.Frequency;
        }

        public static List<KeyValuePair<string, string>> GetLocalIPv4Addresses()
        {
            List<KeyValuePair<string, string>> wifiWithGw = new List<KeyValuePair<string, string>>();
            List<KeyValuePair<string, string>> lanWithGw = new List<KeyValuePair<string, string>>();
            List<KeyValuePair<string, string>> hotspot = new List<KeyValuePair<string, string>>();
            List<KeyValuePair<string, string>> others = new List<KeyValuePair<string, string>>();
            try
            {
                foreach (NetworkInterface ni in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.OperationalStatus != OperationalStatus.Up) continue;
                    if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback ||
                        ni.NetworkInterfaceType == NetworkInterfaceType.Tunnel) continue;

                    string desc = (ni.Name ?? "") + " " + (ni.Description ?? "");
                    bool isWifiDirect = desc.IndexOf("Wi-Fi Direct Virtual Adapter", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                        desc.IndexOf("Local Area Connection*", StringComparison.OrdinalIgnoreCase) >= 0;

                    if (!isWifiDirect && (
                        desc.IndexOf("VirtualBox", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        desc.IndexOf("VMware", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        desc.IndexOf("vEthernet", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        desc.IndexOf("Hyper-V", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        desc.IndexOf("WSL", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        desc.IndexOf("Bluetooth", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        desc.IndexOf("Npcap", StringComparison.OrdinalIgnoreCase) >= 0))
                        continue;

                    IPInterfaceProperties props = ni.GetIPProperties();
                    bool hasGateway = false;
                    try
                    {
                        foreach (GatewayIPAddressInformation gw in props.GatewayAddresses)
                        {
                            if (gw != null && gw.Address != null &&
                                gw.Address.AddressFamily == AddressFamily.InterNetwork &&
                                !IPAddress.Any.Equals(gw.Address))
                            {
                                hasGateway = true;
                                break;
                            }
                        }
                    }
                    catch { }

                    foreach (UnicastIPAddressInformation ua in props.UnicastAddresses)
                    {
                        if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                        string ip = ua.Address.ToString();
                        if (ip.StartsWith("169.254.") || ip == "127.0.0.1") continue;

                        bool isHotspot = ip.StartsWith("192.168.137.") ||
                                         desc.IndexOf("Wi-Fi Direct Virtual Adapter", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                         (desc.IndexOf("Local Area Connection*", StringComparison.OrdinalIgnoreCase) >= 0 && ip.StartsWith("192.168."));
                        bool isWifi = ni.NetworkInterfaceType == NetworkInterfaceType.Wireless80211 ||
                                      desc.IndexOf("Wi-Fi", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                      desc.IndexOf("Wireless", StringComparison.OrdinalIgnoreCase) >= 0;

                        if (isHotspot)
                        {
                            hotspot.Add(new KeyValuePair<string, string>("Laptop Hotspot - " + ip, ip));
                        }
                        else if (hasGateway && isWifi)
                        {
                            wifiWithGw.Add(new KeyValuePair<string, string>(ni.Name + " - " + ip, ip));
                        }
                        else if (hasGateway)
                        {
                            lanWithGw.Add(new KeyValuePair<string, string>(ni.Name + " - " + ip, ip));
                        }
                        else
                        {
                            others.Add(new KeyValuePair<string, string>(ni.Name + " - " + ip, ip));
                        }
                    }
                }
            }
            catch { }

            List<KeyValuePair<string, string>> all = new List<KeyValuePair<string, string>>(
                wifiWithGw.Count + lanWithGw.Count + hotspot.Count + others.Count);
            all.AddRange(wifiWithGw);
            all.AddRange(lanWithGw);
            all.AddRange(hotspot);
            all.AddRange(others);
            if (all.Count == 0)
                all.Add(new KeyValuePair<string, string>("Localhost - 127.0.0.1", "127.0.0.1"));
            return all;
        }

        static bool CheckFirewallRulePresent(string ruleName, string requiredToken)
        {
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo();
                psi.FileName = "netsh.exe";
                psi.Arguments = "advfirewall firewall show rule name=\"" + ruleName + "\"";
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                psi.RedirectStandardOutput = true;
                using (Process p = Process.Start(psi))
                {
                    if (p == null) return false;
                    string output = p.StandardOutput.ReadToEnd();
                    p.WaitForExit(3000);
                    if (p.ExitCode != 0 || string.IsNullOrEmpty(output)) return false;
                    if (output.IndexOf("Block", StringComparison.OrdinalIgnoreCase) >= 0) return false;
                    bool hasAllow = output.IndexOf("Allow", StringComparison.OrdinalIgnoreCase) >= 0;
                    if (!hasAllow) return false;
                    if (!string.IsNullOrEmpty(requiredToken) && output.IndexOf(requiredToken, StringComparison.Ordinal) < 0) return false;
                    return true;
                }
            }
            catch
            {
                return false;
            }
        }

        public static bool IsFirewallRuleAllowed(int port)
        {
            return CheckFirewallRulePresent("MultiHeadphone Wi-Fi Audio", port.ToString()) &&
                   (CheckFirewallRulePresent("MultiHeadphone App", null) ||
                    CheckFirewallRulePresent("multiheadphone.exe", null));
        }

        public static bool TryAddFirewallRule(int port, out string error)
        {
            error = null;
            try
            {
                string exePath = null;
                try { exePath = typeof(PhoneStreamServer).Assembly.Location; } catch { }
                if (string.IsNullOrEmpty(exePath))
                {
                    try { exePath = Process.GetCurrentProcess().MainModule.FileName; } catch { }
                }

                StringBuilder cmd = new StringBuilder();
                if (!string.IsNullOrEmpty(exePath))
                {
                    cmd.Append("netsh advfirewall firewall delete rule name=all program=\"").Append(exePath).Append("\" >nul 2>&1 & ");
                }
                cmd.Append("netsh advfirewall firewall delete rule name=\"multiheadphone.exe\" >nul 2>&1 & ");
                cmd.Append("netsh advfirewall firewall delete rule name=\"MultiHeadphone Wi-Fi Audio\" >nul 2>&1 & ");
                cmd.Append("netsh advfirewall firewall delete rule name=\"MultiHeadphone App\" >nul 2>&1 & ");
                cmd.Append("netsh advfirewall firewall add rule name=\"MultiHeadphone Wi-Fi Audio\" dir=in action=allow protocol=TCP localport=").Append(port).Append(" profile=any remoteip=any edge=yes enable=yes");
                if (!string.IsNullOrEmpty(exePath))
                {
                    cmd.Append(" && netsh advfirewall firewall add rule name=\"MultiHeadphone App\" dir=in action=allow program=\"").Append(exePath).Append("\" protocol=TCP profile=any remoteip=any edge=yes enable=yes");
                }

                ProcessStartInfo psi = new ProcessStartInfo();
                psi.FileName = "cmd.exe";
                psi.Arguments = "/c " + cmd.ToString();
                psi.Verb = "runas";
                psi.UseShellExecute = true;
                psi.WindowStyle = ProcessWindowStyle.Hidden;
                Process p = Process.Start(psi);
                if (p != null)
                {
                    p.WaitForExit(15000);
                    if (p.ExitCode != 0)
                    {
                        error = "Firewall rule exited with code " + p.ExitCode;
                        return false;
                    }
                }
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
        }

        void AcceptLoop()
        {
            while (serverRunning)
            {
                try
                {
                    TcpClient tcp = listener.AcceptTcpClient();
                    ThreadPool.QueueUserWorkItem(new WaitCallback(HandleIncomingConnection), tcp);
                }
                catch
                {
                    if (!serverRunning) break;
                    Thread.Sleep(50);
                }
            }
        }

        void HandleIncomingConnection(object state)
        {
            TcpClient tcp = (TcpClient)state;
            PhoneClient registered = null;
            try
            {
                tcp.NoDelay = true;
                tcp.ReceiveTimeout = 10000;
                tcp.SendTimeout = 5000;
                NetworkStream rawStream = tcp.GetStream();
                int b0 = rawStream.ReadByte();
                if (b0 < 0) { tcp.Close(); return; }

                Stream stream = new PeekStream(rawStream, b0);
                if (b0 == 0x16)
                {
                    X509Certificate2 cert = GetOrCreateTlsCertificate();
                    if (cert == null) { tcp.Close(); return; }
                    SslStream ssl = new SslStream(stream, false);
                    ssl.AuthenticateAsServer(cert, false, SslProtocols.Tls | (SslProtocols)768 | (SslProtocols)3072, false);
                    stream = ssl;
                }

                for (int reqNum = 0; reqNum < 32 && serverRunning; reqNum++)
                {
                    tcp.ReceiveTimeout = 10000;
                    string reqText = ReadHttpHeaders(stream);
                    if (string.IsNullOrEmpty(reqText)) break;

                    string wsKey = ExtractHeader(reqText, "Sec-WebSocket-Key");
                    string upgrade = ExtractHeader(reqText, "Upgrade");
                    if (!string.IsNullOrEmpty(wsKey) &&
                        !string.IsNullOrEmpty(upgrade) &&
                        upgrade.IndexOf("websocket", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        if (ConnectedCount >= MaxClients)
                        {
                            byte[] fullResp = Encoding.ASCII.GetBytes("HTTP/1.1 503 Service Unavailable\r\nConnection: close\r\n\r\n");
                            stream.Write(fullResp, 0, fullResp.Length);
                            stream.Flush();
                            break;
                        }

                        string accept;
                        using (SHA1 sha1 = SHA1.Create())
                        {
                            byte[] hash = sha1.ComputeHash(Encoding.ASCII.GetBytes(wsKey.Trim() + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11"));
                            accept = Convert.ToBase64String(hash);
                        }

                        string handshake =
                            "HTTP/1.1 101 Switching Protocols\r\n" +
                            "Upgrade: websocket\r\n" +
                            "Connection: Upgrade\r\n" +
                            "Sec-WebSocket-Accept: " + accept + "\r\n\r\n";
                        byte[] hsBytes = Encoding.ASCII.GetBytes(handshake);
                        stream.Write(hsBytes, 0, hsBytes.Length);
                        stream.Flush();

                        tcp.ReceiveTimeout = 0; // long-lived WebSocket
                        string ip = "Phone";
                        string cfIp = ExtractHeader(reqText, "CF-Connecting-IP");
                        string xff = ExtractHeader(reqText, "X-Forwarded-For");
                        if (!string.IsNullOrEmpty(cfIp))
                        {
                            ip = cfIp.Trim();
                        }
                        else if (!string.IsNullOrEmpty(xff))
                        {
                            int comma = xff.IndexOf(',');
                            ip = (comma > 0 ? xff.Substring(0, comma) : xff).Trim();
                        }
                        else
                        {
                            try
                            {
                                IPEndPoint ep = tcp.Client.RemoteEndPoint as IPEndPoint;
                                if (ep != null) ip = ep.Address.ToString();
                            }
                            catch { }
                        }

                        int num = Interlocked.Increment(ref nextClientId);
                        string uaName = ParseUserAgentDeviceName(ExtractHeader(reqText, "User-Agent"));
                        int slotNum;
                        lock (clientsLock)
                        {
                            slotNum = AllocateSlotNumberLocked();
                            registered = new PhoneClient("P" + num, slotNum, uaName, ip, tcp, stream);
                            registered.MicAllowed = AllowPhoneMics;
                            clients.Add(registered);
                        }
                        string welcome = BuildClientControlJson(registered, "welcome");
                        registered.EnqueueControl(WrapWsFrame(0x1, Encoding.UTF8.GetBytes(welcome)));
                        NotifyClientsChanged();
                        BroadcastConfigUpdate();

                        Thread writerThread = new Thread(new ParameterizedThreadStart(ClientWriterLoop));
                        writerThread.IsBackground = true;
                        writerThread.Start(registered);

                        PhoneClient wsClient = registered;
                        registered = null;
                        Thread readerThread = new Thread(new ParameterizedThreadStart(RunWebSocketClientLoop));
                        readerThread.IsBackground = true;
                        readerThread.Start(wsClient);
                        return;
                    }

                    int lineEnd = reqText.IndexOf("\r\n", StringComparison.Ordinal);
                    string reqLine = lineEnd > 0 ? reqText.Substring(0, lineEnd) : reqText;
                    bool isHead = reqLine.StartsWith("HEAD ", StringComparison.OrdinalIgnoreCase);
                    string connHdr = ExtractHeader(reqText, "Connection");
                    bool wantClose = !string.IsNullOrEmpty(connHdr) &&
                                     connHdr.IndexOf("close", StringComparison.OrdinalIgnoreCase) >= 0;
                    string connResp = wantClose ? "close" : "keep-alive";

                    if (reqLine.IndexOf(" /health", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        byte[] okBody = Encoding.ASCII.GetBytes("OK");
                        string headers =
                            "HTTP/1.1 200 OK\r\n" +
                            "Content-Type: text/plain\r\n" +
                            "Cache-Control: no-store\r\n" +
                            "Content-Length: " + okBody.Length + "\r\n" +
                            "Connection: " + connResp + "\r\n\r\n";
                        byte[] hdrBytes = Encoding.ASCII.GetBytes(headers);
                        stream.Write(hdrBytes, 0, hdrBytes.Length);
                        if (!isHead) stream.Write(okBody, 0, okBody.Length);
                        stream.Flush();
                    }
                    else if (reqLine.IndexOf(" /favicon.ico", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        byte[] noContent = Encoding.ASCII.GetBytes(
                            "HTTP/1.1 204 No Content\r\nConnection: " + connResp + "\r\n\r\n");
                        stream.Write(noContent, 0, noContent.Length);
                        stream.Flush();
                    }
                    else
                    {
                        byte[] htmlBytes = GetMobileHtmlBytes();
                        string headers =
                            "HTTP/1.1 200 OK\r\n" +
                            "Content-Type: text/html; charset=utf-8\r\n" +
                            "Cache-Control: no-store\r\n" +
                            "Content-Length: " + htmlBytes.Length + "\r\n" +
                            "Connection: " + connResp + "\r\n\r\n";
                        byte[] hdrBytes = Encoding.ASCII.GetBytes(headers);
                        stream.Write(hdrBytes, 0, hdrBytes.Length);
                        if (!isHead) stream.Write(htmlBytes, 0, htmlBytes.Length);
                        stream.Flush();
                    }

                    if (wantClose) break;
                }

                try { tcp.Client.Shutdown(SocketShutdown.Send); } catch { }
                try { tcp.Close(); } catch { }
            }
            catch
            {
                try { tcp.Close(); } catch { }
            }
            finally
            {
                if (registered != null)
                {
                    registered.Alive = false;
                    registered.Wake.Set();
                    lock (clientsLock) clients.Remove(registered);
                    try { tcp.Close(); } catch { }
                    NotifyClientsChanged();
                    BroadcastConfigUpdate();
                }
            }
        }

        void RunWebSocketClientLoop(object state)
        {
            PhoneClient wsClient = (PhoneClient)state;
            try
            {
                ClientReaderLoop(wsClient);
            }
            catch { }
            finally
            {
                wsClient.Alive = false;
                wsClient.Wake.Set();
                bool removed = false;
                lock (clientsLock) removed = clients.Remove(wsClient);
                try { wsClient.Tcp.Close(); } catch { }
                if (removed)
                {
                    NotifyClientsChanged();
                    BroadcastConfigUpdate();
                }
            }
        }

        void ClientWriterLoop(object state)
        {
            PhoneClient c = (PhoneClient)state;
            try
            {
                while (serverRunning && c.Alive)
                {
                    byte[] frame = null;
                    lock (c.QueueLock)
                    {
                        if (c.ControlQueue.Count > 0) frame = c.ControlQueue.Dequeue();
                        else if (c.AudioQueue.Count > 0) frame = c.AudioQueue.Dequeue();
                    }
                    if (frame != null)
                    {
                        lock (c.WriteLock)
                        {
                            c.Stream.Write(frame, 0, frame.Length);
                        }
                    }
                    else
                    {
                        c.Wake.WaitOne(100);
                    }
                }
            }
            catch
            {
                c.Alive = false;
                try { c.Tcp.Close(); } catch { }
            }
        }

        void ClientReaderLoop(PhoneClient c)
        {
            byte[] header = new byte[2];
            byte[] ext = new byte[8];
            byte[] mask = new byte[4];
            while (serverRunning && c.Alive)
            {
                if (!ReadExact(c.Stream, header, 2)) break;
                int opcode = header[0] & 0x0F;
                bool masked = (header[1] & 0x80) != 0;
                int len = header[1] & 0x7F;
                if (len == 126)
                {
                    if (!ReadExact(c.Stream, ext, 2)) break;
                    len = (ext[0] << 8) | ext[1];
                }
                else if (len == 127)
                {
                    if (!ReadExact(c.Stream, ext, 8)) break;
                    long l64 = 0;
                    for (int i = 0; i < 8; i++) l64 = (l64 << 8) | ext[i];
                    if (l64 > 65536) break;
                    len = (int)l64;
                }
                if (masked && !ReadExact(c.Stream, mask, 4)) break;
                byte[] payload = len > 0 ? new byte[len] : new byte[0];
                if (len > 0 && !ReadExact(c.Stream, payload, len)) break;
                if (masked)
                {
                    for (int i = 0; i < len; i++)
                        payload[i] = (byte)(payload[i] ^ mask[i & 3]);
                }

                if (opcode == 0x8) break; // Close
                if (opcode == 0x9)
                {
                    c.EnqueueControl(WrapWsFrame(0xA, payload));
                    continue;
                }
                if (opcode == 0x2 && len >= 4 && payload[0] == 0x02)
                {
                    if (!c.MicAllowed)
                    {
                        if (c.MicEnabled || c.IsSpeaking)
                        {
                            c.MicEnabled = false;
                            c.IsSpeaking = false;
                            NotifyClientsChanged();
                            c.EnqueueControl(WrapWsFrame(0x1, Encoding.UTF8.GetBytes(BuildClientControlJson(c, "cfg"))));
                        }
                        continue;
                    }
                    int flags = payload[1];
                    int count = payload[2] | (payload[3] << 8);
                    int maxSamples = (len - 4) / 2;
                    if (count > maxSamples) count = maxSamples;
                    bool spkNow = (flags & 1) != 0;
                    if (count > 0)
                    {
                        int upCount = count * 3;
                        float[] upL = new float[upCount];
                        float[] upR = new float[upCount];
                        float prev = c.LastUpSample;
                        float targetGate = spkNow ? 1.0f : 0.08f;
                        for (int i = 0; i < count; i++)
                        {
                            int off = 4 + i * 2;
                            short s = (short)(payload[off] | (payload[off + 1] << 8));
                            float cur = s / 32768f;
                            float s0 = prev + (cur - prev) * (1.0f / 3.0f);
                            float s1 = prev + (cur - prev) * (2.0f / 3.0f);
                            float s2 = cur;
                            prev = cur;

                            int baseIdx = i * 3;
                            for (int k = 0; k < 3; k++)
                            {
                                float raw = (k == 0) ? s0 : ((k == 1) ? s1 : s2);
                                float hp = 0.9844f * (c.HpfPrevOut + raw - c.HpfPrevIn);
                                c.HpfPrevIn = raw;
                                c.HpfPrevOut = hp;

                                if (targetGate > c.VoiceGateGain)
                                    c.VoiceGateGain = c.VoiceGateGain * 0.92f + targetGate * 0.08f;
                                else
                                    c.VoiceGateGain = c.VoiceGateGain * 0.9992f + targetGate * 0.0008f;

                                float absHp = hp < 0f ? -hp : hp;
                                if (spkNow)
                                {
                                    if (absHp > c.VoiceEnv) c.VoiceEnv = c.VoiceEnv * 0.992f + absHp * 0.008f;
                                    else c.VoiceEnv = c.VoiceEnv * 0.9997f + absHp * 0.0003f;
                                    float targetGain = 0.28f / Math.Max(0.03f, c.VoiceEnv);
                                    if (targetGain < 0.65f) targetGain = 0.65f;
                                    else if (targetGain > 4.0f) targetGain = 4.0f;
                                    c.VoiceGain = c.VoiceGain * 0.9985f + targetGain * 0.0015f;
                                }

                                float outV = SoftLimitSample(hp * c.VoiceGain * c.VoiceGateGain);
                                upL[baseIdx + k] = outV;
                                upR[baseIdx + k] = outV;
                            }
                        }
                        c.LastUpSample = prev;
                        c.MicRing.WriteFrames(upL, upR, upCount);
                    }
                    long nowTick = Stopwatch.GetTimestamp();
                    if (spkNow) c.LastSpeakingTick = nowTick;
                    bool newSpeaking = spkNow || ((nowTick - c.LastSpeakingTick) < (Stopwatch.Frequency * 35 / 100));
                    bool prevEn = c.MicEnabled;
                    bool prevSpk = c.IsSpeaking;
                    c.MicEnabled = true;
                    c.IsSpeaking = newSpeaking;
                    if (!prevEn || prevSpk != newSpeaking) NotifyClientsChanged();
                    continue;
                }
                if (opcode == 0x1 && len > 0)
                {
                    string msg = Encoding.UTF8.GetString(payload);
                    if (msg.IndexOf("\"hello\"", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        string customName = ExtractJsonString(msg, "\"name\":");
                        if (!string.IsNullOrEmpty(customName))
                        {
                            c.DeviceName = customName;
                            NotifyClientsChanged();
                        }
                    }
                    else if (msg.IndexOf("\"mic\"", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        bool on = msg.IndexOf("\"on\":true", StringComparison.OrdinalIgnoreCase) >= 0;
                        if (on && !c.MicAllowed)
                        {
                            c.MicEnabled = false;
                            c.IsSpeaking = false;
                            c.EnqueueControl(WrapWsFrame(0x1, Encoding.UTF8.GetBytes(BuildClientControlJson(c, "cfg"))));
                        }
                        else
                        {
                            c.MicEnabled = on;
                            if (!on) c.IsSpeaking = false;
                            NotifyClientsChanged();
                        }
                    }
                    else if (msg.IndexOf("\"synced\"", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        long rttNow = ExtractJsonLong(msg, "\"r\":");
                        if (rttNow > 0 && rttNow < 2000) c.LastRttMs = rttNow;
                        NotifyClientsChanged();
                    }
                    else if (msg.IndexOf("\"ping\"", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        long cid = ExtractJsonLong(msg, "\"c\":");
                        long prevRtt = ExtractJsonLong(msg, "\"r\":");
                        if (prevRtt > 0 && prevRtt < 2000) c.LastRttMs = prevRtt;

                        double nowMs = GetServerTimeMs();
                        string pong = "{\"t\":\"pong\",\"c\":" + cid +
                            ",\"s\":" + nowMs.ToString("F3", System.Globalization.CultureInfo.InvariantCulture) +
                            ",\"num\":" + c.SlotNumber +
                            ",\"allowMic\":" + (c.MicAllowed ? "true" : "false") +
                            ",\"muted\":" + (c.AudioMuted ? "true" : "false") +
                            ",\"hasHttps\":" + (HasTlsCertificate ? "true" : "false") +
                            ",\"buf\":" + TargetBufferMs +
                            ",\"off\":" + SyncOffsetMs +
                            ",\"eq\":" + DefaultToneMode +
                            ",\"cnt\":" + ConnectedCount + "}";
                        c.EnqueueControl(WrapWsFrame(0x1, Encoding.UTF8.GetBytes(pong)));
                    }
                }
            }
        }

        void BroadcastLoop()
        {
            float[] left = new float[PacketFrames];
            float[] right = new float[PacketFrames];
            float[] rawPhoneSum = new float[PacketFrames];
            float[] phoneMix = new float[PacketFrames];
            float[] allLeft = new float[PacketFrames];
            float[] allRight = new float[PacketFrames];
            float[] selfLeft = new float[PacketFrames];
            float[] selfRight = new float[PacketFrames];
            bool locked = false;
            double readPos = 0.0;
            double avgDrift = 0.0;
            bool micLocked = false;
            double micReadPos = 0.0;
            int stepL = 0;
            int stepR = 0;

            Stopwatch pace = Stopwatch.StartNew();
            long packetCount = 0;

            while (serverRunning)
            {
                AudioEngine eng = engine;
                StereoRingBuffer rb = eng != null ? eng.ActiveRing : null;
                StereoRingBuffer micRb = eng != null ? eng.ActiveMicRing : null;
                bool sharing = eng != null && eng.IsSharing && rb != null;
                bool micActive = eng != null && micRb != null && micRb.SecondsSinceLastWrite < 0.35 && micRb.WritePosition >= 1600;

                List<PhoneClient> snapshot;
                lock (clientsLock) snapshot = new List<PhoneClient>(clients);
                int cnt = snapshot.Count;

                long nowTick = Stopwatch.GetTimestamp();
                long spkTimeout = Stopwatch.Frequency * 40 / 100;
                bool anySpeakingChanged = false;
                bool anyPhoneMicActive = false;
                bool anyPhoneSpeakingNow = false;
                for (int i = 0; i < cnt; i++)
                {
                    PhoneClient c = snapshot[i];
                    if (c.IsSpeaking && (!c.MicAllowed || !c.MicEnabled || (nowTick - c.LastSpeakingTick) > spkTimeout))
                    {
                        c.IsSpeaking = false;
                        anySpeakingChanged = true;
                    }
                    if (c.MicAllowed && c.MicEnabled && c.MicRing.SecondsSinceLastWrite < 0.35 && c.MicRing.WritePosition >= 1600)
                    {
                        anyPhoneMicActive = true;
                        if (c.IsSpeaking) anyPhoneSpeakingNow = true;
                    }
                    else
                        c.MicReadLocked = false;
                }
                if (anySpeakingChanged) NotifyClientsChanged();

                if ((!sharing && !micActive && !anyPhoneMicActive) || cnt == 0)
                {
                    locked = false;
                    avgDrift = 0.0;
                    micLocked = false;
                    packetCount = 0;
                    pace.Restart();
                    Thread.Sleep(25);
                    continue;
                }

                bool musicActive = sharing && rb.SecondsSinceLastWrite <= 0.10 && rb.WritePosition >= (rb.SampleRate * 0.065 + PacketFrames);
                if (!musicActive && !micActive && !anyPhoneMicActive)
                {
                    locked = false;
                    avgDrift = 0.0;
                    micLocked = false;
                    Thread.Sleep(15);
                    continue;
                }

                double targetSec = packetCount * ((double)PacketFrames / SampleRate);
                double waitMs = (targetSec - pace.Elapsed.TotalSeconds) * 1000.0;
                if (waitMs > 1.5)
                {
                    Thread.Sleep((int)Math.Min(15, waitMs));
                    continue;
                }
                if (waitMs < -0.100)
                {
                    pace.Restart();
                    packetCount = 0;
                    locked = false;
                    micLocked = false;
                }

                if (musicActive)
                {
                    double rateRatio = (double)rb.SampleRate / SampleRate;
                    double baseDelayFrames = rb.SampleRate * 0.065;
                    double targetStartPos = rb.EstimatedWritePositionNow - baseDelayFrames - (PacketFrames * rateRatio);
                    double maxSafe = rb.WritePosition - (PacketFrames * rateRatio) - 32.0;
                    if (targetStartPos > maxSafe) targetStartPos = maxSafe;

                    if (!locked || Math.Abs(targetStartPos - readPos) > rb.SampleRate * 0.150)
                    {
                        readPos = targetStartPos;
                        avgDrift = 0.0;
                        locked = true;
                    }

                    double drift = targetStartPos - readPos;
                    avgDrift = avgDrift * 0.94 + drift * 0.06;
                    double step = rateRatio;
                    if (Math.Abs(avgDrift) > 36.0)
                    {
                        double adj = Math.Max(-0.002, Math.Min(0.002, avgDrift / (rb.SampleRate * 0.8)));
                        step = rateRatio * (1.0 + adj);
                    }

                    float duck = Math.Min(eng.MicDuckFactor, anyPhoneMicActive ? 0.65f : 1.0f);
                    for (int i = 0; i < PacketFrames; i++)
                    {
                        rb.SampleInterpolated(readPos, out left[i], out right[i]);
                        left[i] *= duck;
                        right[i] *= duck;
                        readPos += step;
                    }
                }
                else
                {
                    locked = false;
                    avgDrift = 0.0;
                    Array.Clear(left, 0, PacketFrames);
                    Array.Clear(right, 0, PacketFrames);
                }

                if (eng != null && eng.IsPlayingPhoneMicOnCaptureDevice && anyPhoneSpeakingNow)
                {
                    Array.Clear(left, 0, PacketFrames);
                    Array.Clear(right, 0, PacketFrames);
                }

                if (micActive)
                {
                    double micRatio = (double)micRb.SampleRate / SampleRate;
                    double micTarget = micRb.WritePosition - (micRb.SampleRate * 0.055) - (PacketFrames * micRatio);
                    double micMax = micRb.WritePosition - (PacketFrames * micRatio) - 16.0;
                    if (micTarget > micMax) micTarget = micMax;
                    if (micTarget < 0.0) micTarget = 0.0;
                    if (!micLocked || Math.Abs(micTarget - micReadPos) > micRb.SampleRate * 0.150)
                    {
                        micReadPos = micTarget;
                        micLocked = true;
                    }
                    double micStep = micRatio * (1.0 + Math.Max(-0.004, Math.Min(0.004, (micTarget - micReadPos) / (micRb.SampleRate * 0.5))));
                    float mg = Math.Max(0f, Math.Min(1.5f, eng.MicGain));
                    for (int i = 0; i < PacketFrames; i++)
                    {
                        float mL, mR;
                        micRb.SampleInterpolated(micReadPos, out mL, out mR);
                        micReadPos += micStep;
                        float sL = left[i] + mL * mg;
                        float sR = right[i] + mR * mg;
                        if (sL > 1f) sL = 1f; else if (sL < -1f) sL = -1f;
                        if (sR > 1f) sR = 1f; else if (sR < -1f) sR = -1f;
                        left[i] = sL;
                        right[i] = sR;
                    }
                }
                else
                {
                    micLocked = false;
                }

                Dictionary<PhoneClient, float[]> perPhoneAudio = null;
                int speakingCount = 0;
                float mixScale = 1.0f;
                if (anyPhoneMicActive)
                {
                    Array.Clear(rawPhoneSum, 0, PacketFrames);
                    perPhoneAudio = new Dictionary<PhoneClient, float[]>();
                    for (int ci = 0; ci < cnt; ci++)
                    {
                        PhoneClient c = snapshot[ci];
                        if (!c.MicAllowed || !c.MicEnabled || c.MicRing.SecondsSinceLastWrite >= 0.35 || c.MicRing.WritePosition < 1600)
                            continue;

                        if (c.IsSpeaking) speakingCount++;

                        double prTarget = c.MicRing.WritePosition - (c.MicRing.SampleRate * 0.085) - PacketFrames;
                        double prMax = c.MicRing.WritePosition - PacketFrames - 16.0;
                        if (prTarget > prMax) prTarget = prMax;
                        if (prTarget < 0.0) prTarget = 0.0;
                        if (!c.MicReadLocked || Math.Abs(prTarget - c.MicReadPos) > c.MicRing.SampleRate * 0.180)
                        {
                            c.MicReadPos = prTarget;
                            c.MicReadLocked = true;
                        }
                        double prStep = 1.0 + Math.Max(-0.003, Math.Min(0.003, (prTarget - c.MicReadPos) / (c.MicRing.SampleRate * 0.5)));
                        float[] own = new float[PacketFrames];
                        for (int i = 0; i < PacketFrames; i++)
                        {
                            float pl, pr;
                            c.MicRing.SampleInterpolated(c.MicReadPos, out pl, out pr);
                            c.MicReadPos += prStep;
                            own[i] = pl;
                            rawPhoneSum[i] += pl;
                        }
                        perPhoneAudio[c] = own;
                    }
                    if (speakingCount < 1) speakingCount = 1;
                    mixScale = (speakingCount > 1) ? (float)(1.0 / Math.Sqrt(speakingCount)) : 1.0f;
                    for (int i = 0; i < PacketFrames; i++)
                    {
                        phoneMix[i] = SoftLimitSample(rawPhoneSum[i] * mixScale);
                    }
                    if (eng != null)
                    {
                        eng.PhoneMicRing.WriteFrames(phoneMix, phoneMix, PacketFrames);
                        eng.EnsurePhoneMicLocalPlayback();
                    }
                }

                double playAtMs = GetServerTimeMs() + TargetBufferMs + SyncOffsetMs;
                if (perPhoneAudio == null || perPhoneAudio.Count == 0)
                {
                    byte[] payload = EncodeImaAdpcmPacket(left, right, PacketFrames, playAtMs, ref stepL, ref stepR);
                    byte[] wsFrame = WrapWsFrame(0x2, payload);
                    for (int i = 0; i < cnt; i++)
                    {
                        if (!snapshot[i].AudioMuted)
                            snapshot[i].EnqueueAudio(wsFrame);
                    }
                }
                else
                {
                    for (int i = 0; i < PacketFrames; i++)
                    {
                        float pm = rawPhoneSum[i] * mixScale;
                        allLeft[i] = SoftLimitSample(left[i] + pm);
                        allRight[i] = SoftLimitSample(right[i] + pm);
                    }
                    byte[] sharedFrame = WrapWsFrame(0x2, EncodeImaAdpcmPacket(allLeft, allRight, PacketFrames, playAtMs, ref stepL, ref stepR));
                    for (int ci = 0; ci < cnt; ci++)
                    {
                        PhoneClient c = snapshot[ci];
                        if (c.AudioMuted) continue;
                        float[] own;
                        if (!perPhoneAudio.TryGetValue(c, out own))
                        {
                            c.EnqueueAudio(sharedFrame);
                        }
                        else
                        {
                            int otherTalkers = (c.IsSpeaking && speakingCount > 1) ? (speakingCount - 1) : speakingCount;
                            float otherScale = (otherTalkers > 1) ? (float)(1.0 / Math.Sqrt(otherTalkers)) : 1.0f;
                            for (int i = 0; i < PacketFrames; i++)
                            {
                                float other = (rawPhoneSum[i] - own[i]) * otherScale;
                                selfLeft[i] = SoftLimitSample(left[i] + other);
                                selfRight[i] = SoftLimitSample(right[i] + other);
                            }
                            byte[] selfFrame = WrapWsFrame(0x2, EncodeImaAdpcmPacket(selfLeft, selfRight, PacketFrames, playAtMs, ref c.ImaStepL, ref c.ImaStepR));
                            c.EnqueueAudio(selfFrame);
                        }
                    }
                }
                packetCount++;
            }
        }

        public static byte[] EncodeImaAdpcmPacket(float[] left, float[] right, int frames, double playAtServerMs)
        {
            int sl = 0, sr = 0;
            return EncodeImaAdpcmPacket(left, right, frames, playAtServerMs, ref sl, ref sr);
        }

        static byte[] EncodeImaAdpcmPacket(float[] left, float[] right, int frames, double playAtServerMs, ref int stepIdxL, ref int stepIdxR)
        {
            byte[] buf = new byte[20 + (frames - 1)];
            buf[0] = 0x01;
            buf[1] = 2;
            buf[2] = (byte)(frames & 0xFF);
            buf[3] = (byte)((frames >> 8) & 0xFF);
            byte[] ts = BitConverter.GetBytes(playAtServerMs);
            Array.Copy(ts, 0, buf, 4, 8);

            int predL = Clamp16((int)Math.Round(left[0] * 32767.0f));
            int predR = Clamp16((int)Math.Round(right[0] * 32767.0f));
            buf[12] = (byte)(predL & 0xFF);
            buf[13] = (byte)((predL >> 8) & 0xFF);
            buf[14] = (byte)stepIdxL;
            buf[15] = 0;

            buf[16] = (byte)(predR & 0xFF);
            buf[17] = (byte)((predR >> 8) & 0xFF);
            buf[18] = (byte)stepIdxR;
            buf[19] = 0;

            for (int i = 1; i < frames; i++)
            {
                int sL = Clamp16((int)Math.Round(left[i] * 32767.0f));
                int sR = Clamp16((int)Math.Round(right[i] * 32767.0f));
                int nL = EncodeImaSample(sL, ref predL, ref stepIdxL);
                int nR = EncodeImaSample(sR, ref predR, ref stepIdxR);
                buf[20 + i - 1] = (byte)((nL & 0x0F) | ((nR & 0x0F) << 4));
            }
            return buf;
        }

        public static void DecodeImaAdpcmPacket(byte[] packet, out float[] left, out float[] right, out double playAtServerMs)
        {
            int frames = packet[2] | (packet[3] << 8);
            playAtServerMs = BitConverter.ToDouble(packet, 4);
            left = new float[frames];
            right = new float[frames];

            int predL = (short)(packet[12] | (packet[13] << 8));
            int idxL = Math.Max(0, Math.Min(88, (int)packet[14]));
            int predR = (short)(packet[16] | (packet[17] << 8));
            int idxR = Math.Max(0, Math.Min(88, (int)packet[18]));

            left[0] = predL / 32768f;
            right[0] = predR / 32768f;
            for (int i = 1; i < frames; i++)
            {
                byte b = packet[20 + i - 1];
                predL = DecodeImaSample(b & 0x0F, predL, ref idxL);
                predR = DecodeImaSample((b >> 4) & 0x0F, predR, ref idxR);
                left[i] = predL / 32768f;
                right[i] = predR / 32768f;
            }
        }

        static int EncodeImaSample(int sample, ref int predictor, ref int stepIndex)
        {
            int step = ImaStepTable[stepIndex];
            int diff = sample - predictor;
            int nibble = 0;
            if (diff < 0) { nibble = 8; diff = -diff; }
            int vpdiff = step >> 3;
            if (diff >= step) { nibble |= 4; diff -= step; vpdiff += step; }
            step >>= 1;
            if (diff >= step) { nibble |= 2; diff -= step; vpdiff += step; }
            step >>= 1;
            if (diff >= step) { nibble |= 1; vpdiff += step; }
            if ((nibble & 8) != 0) predictor -= vpdiff;
            else predictor += vpdiff;
            predictor = Clamp16(predictor);
            stepIndex += ImaIndexTable[nibble & 0x0F];
            if (stepIndex < 0) stepIndex = 0;
            else if (stepIndex > 88) stepIndex = 88;
            return nibble;
        }

        static int DecodeImaSample(int nibble, int predictor, ref int stepIndex)
        {
            int step = ImaStepTable[stepIndex];
            int vpdiff = step >> 3;
            if ((nibble & 4) != 0) vpdiff += step;
            if ((nibble & 2) != 0) vpdiff += step >> 1;
            if ((nibble & 1) != 0) vpdiff += step >> 2;
            if ((nibble & 8) != 0) predictor -= vpdiff;
            else predictor += vpdiff;
            predictor = Clamp16(predictor);
            stepIndex += ImaIndexTable[nibble & 0x0F];
            if (stepIndex < 0) stepIndex = 0;
            else if (stepIndex > 88) stepIndex = 88;
            return predictor;
        }

        static float SoftLimitSample(float x)
        {
            float ax = x < 0f ? -x : x;
            if (ax <= 0.85f) return x;
            float excess = ax - 0.85f;
            float lim = 0.85f + 0.145f * (excess / (0.15f + excess));
            return x < 0f ? -lim : lim;
        }

        static int Clamp16(int v)
        {
            if (v > 32767) return 32767;
            if (v < -32768) return -32768;
            return v;
        }

        static byte[] WrapWsFrame(int opcode, byte[] payload)
        {
            int len = payload.Length;
            int hdrLen = len < 126 ? 2 : 4;
            byte[] frame = new byte[hdrLen + len];
            frame[0] = (byte)(0x80 | (opcode & 0x0F));
            if (len < 126)
            {
                frame[1] = (byte)len;
            }
            else
            {
                frame[1] = 126;
                frame[2] = (byte)((len >> 8) & 0xFF);
                frame[3] = (byte)(len & 0xFF);
            }
            if (len > 0) Array.Copy(payload, 0, frame, hdrLen, len);
            return frame;
        }

        static bool ReadExact(Stream s, byte[] buf, int count)
        {
            int read = 0;
            while (read < count)
            {
                int r = s.Read(buf, read, count - read);
                if (r <= 0) return false;
                read += r;
            }
            return true;
        }

        static string ReadHttpHeaders(Stream s)
        {
            byte[] buf = new byte[16384];
            int total = 0;
            while (total < buf.Length)
            {
                int b = s.ReadByte();
                if (b < 0) break;
                buf[total++] = (byte)b;
                if (total >= 4 &&
                    buf[total - 4] == (byte)'\r' &&
                    buf[total - 3] == (byte)'\n' &&
                    buf[total - 2] == (byte)'\r' &&
                    buf[total - 1] == (byte)'\n')
                {
                    return Encoding.ASCII.GetString(buf, 0, total);
                }
            }
            return null;
        }

        static string ExtractHeader(string httpText, string name)
        {
            string[] lines = httpText.Split(new string[] { "\r\n" }, StringSplitOptions.RemoveEmptyEntries);
            string prefix = name + ":";
            foreach (string line in lines)
            {
                if (line.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    return line.Substring(prefix.Length).Trim();
            }
            return null;
        }

        static long ExtractJsonLong(string json, string key)
        {
            int idx = json.IndexOf(key, StringComparison.OrdinalIgnoreCase);
            if (idx < 0) return 0;
            idx += key.Length;
            while (idx < json.Length && json[idx] == ' ') idx++;
            long val = 0;
            bool neg = false;
            if (idx < json.Length && json[idx] == '-') { neg = true; idx++; }
            while (idx < json.Length && json[idx] >= '0' && json[idx] <= '9')
            {
                val = val * 10 + (json[idx] - '0');
                idx++;
            }
            return neg ? -val : val;
        }

        static string ExtractJsonString(string json, string key)
        {
            int idx = json.IndexOf(key, StringComparison.OrdinalIgnoreCase);
            if (idx < 0) return null;
            idx += key.Length;
            while (idx < json.Length && json[idx] == ' ') idx++;
            if (idx >= json.Length || json[idx] != '"') return null;
            idx++;
            StringBuilder sb = new StringBuilder();
            while (idx < json.Length && sb.Length < 32)
            {
                char ch = json[idx++];
                if (ch == '\\' && idx < json.Length)
                {
                    char esc = json[idx++];
                    if (esc == '"' || esc == '\\' || esc == '/') sb.Append(esc);
                    continue;
                }
                if (ch == '"') break;
                if (ch >= 32) sb.Append(ch);
            }
            string res = sb.ToString().Trim();
            return res.Length > 0 ? res : null;
        }

        public static string ParseUserAgentDeviceName(string ua)
        {
            if (string.IsNullOrEmpty(ua)) return "Phone";
            if (ua.IndexOf("iPhone", StringComparison.OrdinalIgnoreCase) >= 0) return "iPhone";
            if (ua.IndexOf("iPad", StringComparison.OrdinalIgnoreCase) >= 0) return "iPad";
            if (ua.IndexOf("Pixel", StringComparison.OrdinalIgnoreCase) >= 0) return "Google Pixel";
            if (ua.IndexOf("Samsung", StringComparison.OrdinalIgnoreCase) >= 0 ||
                ua.IndexOf("SM-", StringComparison.OrdinalIgnoreCase) >= 0 ||
                ua.IndexOf("Galaxy", StringComparison.OrdinalIgnoreCase) >= 0) return "Samsung Galaxy";
            if (ua.IndexOf("OnePlus", StringComparison.OrdinalIgnoreCase) >= 0) return "OnePlus";
            if (ua.IndexOf("Xiaomi", StringComparison.OrdinalIgnoreCase) >= 0 ||
                ua.IndexOf("Redmi", StringComparison.OrdinalIgnoreCase) >= 0 ||
                ua.IndexOf("POCO", StringComparison.OrdinalIgnoreCase) >= 0) return "Xiaomi";
            if (ua.IndexOf("Android", StringComparison.OrdinalIgnoreCase) >= 0) return "Android Phone";
            if (ua.IndexOf("Macintosh", StringComparison.OrdinalIgnoreCase) >= 0) return "Mac";
            if (ua.IndexOf("Windows", StringComparison.OrdinalIgnoreCase) >= 0) return "Windows PC";
            return "Phone";
        }

        void NotifyClientsChanged()
        {
            Action handler = ClientsChanged;
            if (handler != null)
            {
                try { handler(); } catch { }
            }
        }

        static string BuildMobileWebPageHtml()
        {
            return
@"<!DOCTYPE html>
<html lang='en'>
<head>
<meta charset='utf-8'>
<meta name='viewport' content='width=device-width,initial-scale=1,maximum-scale=1,user-scalable=no'>
<title>MultiHeadphone Wi-Fi Speaker</title>
<style>
*{box-sizing:border-box;font-family:-apple-system,BlinkMacSystemFont,'Segoe UI',Roboto,sans-serif}
body{margin:0;background:#101726;color:#ecf2ff;display:flex;justify-content:center;padding:18px}
.card{width:100%;max-width:420px;background:#192338;border:1px solid #2b3a59;border-radius:14px;padding:20px;box-shadow:0 12px 30px rgba(0,0,0,.4)}
.hero{display:flex;align-items:center;gap:14px;margin-bottom:14px}
.numBadge{min-width:62px;height:62px;padding:0 10px;border-radius:14px;background:linear-gradient(135deg,#0078d4,#0ea5e9);color:#fff;font-size:32px;font-weight:800;display:flex;align-items:center;justify-content:center;box-shadow:0 6px 16px rgba(14,165,233,.35)}
.numBadge.ok{background:linear-gradient(135deg,#16a34a,#22c55e);box-shadow:0 6px 16px rgba(34,197,94,.35)}
.heroTxt{flex:1;min-width:0}
h1{margin:0 0 3px;font-size:20px;white-space:nowrap;overflow:hidden;text-overflow:ellipsis}
.sub{color:#94a3b8;font-size:12px;margin:0}
.pill{display:inline-block;padding:5px 11px;border-radius:999px;font-size:12px;font-weight:600;background:#22304c;color:#93c5fd;margin-bottom:12px}
.pill.ok{background:#123828;color:#4ade80}
.btn{width:100%;padding:14px;border:none;border-radius:10px;font-size:16px;font-weight:700;cursor:pointer;background:#0078d4;color:#fff;margin-bottom:10px;-webkit-tap-highlight-color:transparent}
.btn.stop{background:#b83030}
.btn.sec{background:#22304c;color:#93c5fd;border:1px solid #354b75;padding:11px;font-size:14px;margin-bottom:10px}
.btn.mic{background:#1e293b;color:#cbd5e1;border:1px solid #354b75;padding:12px;font-size:15px;margin-bottom:14px}
.btn.micLive{background:#15803d;color:#fff;border-color:#22c55e}
.btn.micSpeak{background:#16a34a;color:#fff;border-color:#4ade80;box-shadow:0 0 14px rgba(74,222,128,.5)}
.btn:disabled{opacity:.45;cursor:not-allowed}
.row{margin-bottom:14px}
label{display:flex;justify-content:space-between;font-size:13px;color:#cbd5e1;margin-bottom:6px}
input[type=range],select,input[type=text]{width:100%;accent-color:#38bdf8}
select,input[type=text]{background:#101726;color:#ecf2ff;border:1px solid #334155;border-radius:8px;padding:9px 10px;font-size:14px}
.ch{display:grid;grid-template-columns:repeat(4,1fr);gap:6px}
.ch button{padding:8px 0;border:1px solid #334155;border-radius:7px;background:#101726;color:#cbd5e1;font-weight:600;cursor:pointer}
.ch button.on{background:#0078d4;border-color:#0078d4;color:#fff}
.foot{font-size:12px;color:#94a3b8;margin-top:10px;text-align:center}
</style>
</head>
<body>
<div class='card'>
  <div class='hero'>
    <div id='devNum' class='numBadge'>&mdash;</div>
    <div class='heroTxt'>
      <h1 id='devTitle'>MultiHeadphone</h1>
      <p class='sub'>Live Wi-Fi Speaker &bull; iPhone &amp; Android</p>
    </div>
  </div>
  <div style='display:flex;gap:8px;flex-wrap:wrap;margin-bottom:12px'>
    <div id='badge' class='pill' style='margin-bottom:0'>Auto-connecting...</div>
    <div id='roomPill' class='pill' style='margin-bottom:0;background:#1e293b;color:#38bdf8'>Key: &mdash;</div>
  </div>

  <div class='row'>
    <label><span>Device Name</span></label>
    <input id='devName' type='text' maxlength='28' placeholder='e.g. Sujan iPhone'>
  </div>

  <button id='go' class='btn'>Tap to Enable Sound</button>
  <button id='syncBtn' class='btn sec' disabled>Sync Device</button>
  <button id='micBtn' class='btn mic' disabled>Phone Mic (Disabled by Host)</button>

  <div class='row'>
    <label><span>Volume</span><span id='volV'>100%</span></label>
    <input id='vol' type='range' min='0' max='100' value='100'>
  </div>

  <div class='row'>
    <label><span>Sound / EQ</span></label>
    <select id='eq'>
      <option value='0'>Normal</option>
      <option value='1'>Bass (Marshall / MacBook)</option>
      <option value='2'>Treble (Crisp &amp; Airy)</option>
      <option value='3'>Vocal (Clear Dialogue)</option>
      <option value='4'>Club / Party</option>
      <option value='5'>Warm / Acoustic</option>
      <option value='6'>Movie / Cinema</option>
    </select>
  </div>

  <div class='row'>
    <label><span>Channel</span></label>
    <div class='ch'>
      <button data-c='0' class='on'>Stereo</button>
      <button data-c='1'>Mono</button>
      <button data-c='2'>L</button>
      <button data-c='3'>R</button>
    </div>
  </div>

  <div class='row'>
    <label><span>Fine Sync Offset</span><span id='offV'>0 ms</span></label>
    <input id='off' type='range' min='-120' max='120' value='0'>
  </div>

  <div id='stats' class='foot'>Connecting to MultiHeadphone PC...</div>
</div>
<script>
(function(){
  var IDX_T=[-1,-1,-1,-1,2,4,6,8,-1,-1,-1,-1,2,4,6,8];
  var STEP_T=[7,8,9,10,11,12,13,14,16,17,19,21,23,25,28,31,34,37,41,45,50,55,60,66,73,80,88,97,107,118,130,143,157,173,190,209,230,253,279,307,337,371,408,449,494,544,598,658,724,796,876,963,1060,1166,1282,1411,1552,1707,1878,2066,2272,2499,2749,3024,3327,3660,4026,4428,4871,5358,5894,6484,7132,7845,8630,9493,10442,11487,12635,13899,15289,16818,18500,20350,22385,24623,27086,29794,32767];
  var RING_SIZE=131072, RING_MASK=131071;
  var ringL=new Float32Array(RING_SIZE), ringR=new Float32Array(RING_SIZE);
  var wPos=0, rPos=0, playing=false, needSnap=false, smoothErrMs=0, fadeIn=0;
  var lastPktEndWPos=0, lastPktEndServerMs=0, targetBufMs=200;

  var ws=null, ctx=null, procNode=null, gainNode=null, b1=null, b2=null, b3=null, b4=null, eqPre=null, iosKeepAlive=null;
  var running=false, manualStop=false, clockOff=0, synced=false, bestRtt=9999;
  var chMode=0, eqCustom=false, localOff=0, lastRtt=0, pingId=1, pings={}, pingSamples=[];
  var pingTimer=null, reconnTimer=null, wakeLock=null;
  var slotNum=0, allowMic=false, hasHttps=false, hostMuted=false, micHoldUntil=0;
  var micOn=false, micStarting=false, micStream=null, micSrc=null, micProc=null, micMute=null;

  var devNumEl=document.getElementById('devNum'), devTitleEl=document.getElementById('devTitle');
  var badge=document.getElementById('badge'), roomPill=document.getElementById('roomPill'), go=document.getElementById('go'), syncBtn=document.getElementById('syncBtn'), micBtn=document.getElementById('micBtn'), stats=document.getElementById('stats');
  var devName=document.getElementById('devName');
  var vol=document.getElementById('vol'), volV=document.getElementById('volV');
  var eq=document.getElementById('eq'), off=document.getElementById('off'), offV=document.getElementById('offV');

  function guessDeviceName(){
    var ua=navigator.userAgent||'';
    if(/iPhone/i.test(ua)) return 'iPhone';
    if(/iPad/i.test(ua)) return 'iPad';
    if(/Pixel/i.test(ua)) return 'Google Pixel';
    if(/Samsung|SM-|Galaxy/i.test(ua)) return 'Samsung Galaxy';
    if(/Android/i.test(ua)) return 'Android Phone';
    return 'Phone';
  }
  try{
    var savedName=localStorage.getItem('mh_name');
    devName.value=(savedName && savedName.trim()) ? savedName : guessDeviceName();
  }catch(e){ devName.value=guessDeviceName(); }

  function sendHello(){
    if(!ws || ws.readyState!==1) return;
    var nm=(devName.value||'').trim() || guessDeviceName();
    try{ localStorage.setItem('mh_name', nm); }catch(e){}
    ws.send(JSON.stringify({t:'hello', name:nm}));
  }
  devName.onchange=sendHello;

  function setSlotDisplay(num){
    if(typeof num==='number' && num>0){
      slotNum=num;
      devNumEl.textContent=String(num);
      devNumEl.classList.add('ok');
      devTitleEl.textContent='Phone #' + num;
    }
  }

  function refreshMainButton(){
    if(!running){
      go.textContent='Tap to Listen & Auto-Sync';
      go.classList.remove('stop');
      return;
    }
    if(ctx && ctx.state==='running'){
      go.textContent='Listening \u2022 Disconnect';
      go.classList.add('stop');
    }else{
      go.textContent='Tap to Enable Sound';
      go.classList.remove('stop');
    }
  }

  function updateMicUi(speakingNow){
    if(!running || !ws || ws.readyState!==1){
      micBtn.disabled=true;
      micBtn.className='btn mic';
      micBtn.textContent=allowMic ? 'Mic: OFF (Connecting...)' : 'Phone Mic (Disabled by Host)';
      return;
    }
    if(!allowMic){
      micBtn.disabled=true;
      micBtn.className='btn mic';
      micBtn.textContent='Phone Mic (Disabled by Host)';
      if(micOn) stopMic();
      return;
    }
    micBtn.disabled=false;
    if(micStarting){
      micBtn.disabled=true;
      micBtn.className='btn mic';
      micBtn.textContent='Mic: Starting...';
      return;
    }
    if(micOn){
      micBtn.className = speakingNow ? 'btn mic micSpeak' : 'btn mic micLive';
      micBtn.textContent = speakingNow ? 'Mic: LIVE \u2022 Speaking (Tap to Mute)' : 'Mic: LIVE (Tap to Mute)';
    }else{
      micBtn.className='btn mic';
      micBtn.textContent='Mic: OFF (Tap to Speak Everywhere)';
    }
  }

  vol.oninput=function(){ volV.textContent=vol.value+'%'; if(gainNode) gainNode.gain.value = hostMuted ? 0 : (vol.value/100); };
  off.oninput=function(){ localOff=parseInt(off.value,10)||0; offV.textContent=localOff+' ms'; };
  eq.onchange=function(){ eqCustom=true; applyEq(parseInt(eq.value,10)||0); };
  var chBtns=document.querySelectorAll('.ch button');
  for(var ci=0;ci<chBtns.length;ci++){
    (function(b){
      b.onclick=function(){
        for(var j=0;j<chBtns.length;j++) chBtns[j].classList.remove('on');
        b.classList.add('on');
        chMode=parseInt(b.getAttribute('data-c'),10)||0;
      };
    })(chBtns[ci]);
  }

  function setBiquad(node, type, f, q, g){
    node.type=type; node.frequency.value=f; node.Q.value=q; node.gain.value=g;
  }
  function applyEq(mode){
    if(!b1) return;
    setBiquad(b1,'peaking',100,1,0); setBiquad(b2,'peaking',500,1,0);
    setBiquad(b3,'peaking',2000,1,0); setBiquad(b4,'peaking',8000,1,0);
    var pg=1.0;
    if(mode===1){ setBiquad(b1,'highpass',35,0.707,0); setBiquad(b2,'lowshelf',130,0.707,6.0); setBiquad(b3,'peaking',260,1.0,-2.5); setBiquad(b4,'highshelf',4500,0.707,-0.5); pg=0.72; }
    else if(mode===2){ setBiquad(b1,'lowshelf',140,0.707,-2.0); setBiquad(b2,'peaking',3000,0.75,2.0); setBiquad(b3,'highshelf',8500,0.707,2.8); setBiquad(b4,'peaking',12000,0.9,1.2); pg=0.74; }
    else if(mode===3){ setBiquad(b1,'lowshelf',120,0.707,-2.5); setBiquad(b2,'peaking',250,1.0,-1.5); setBiquad(b3,'peaking',2200,0.75,3.0); setBiquad(b4,'highshelf',7500,0.707,1.5); pg=0.72; }
    else if(mode===4){ setBiquad(b1,'highpass',42,0.707,0); setBiquad(b2,'peaking',95,0.75,4.0); setBiquad(b3,'peaking',450,0.8,-1.8); setBiquad(b4,'highshelf',8500,0.707,2.8); pg=0.64; }
    else if(mode===5){ setBiquad(b1,'lowshelf',110,0.65,2.5); setBiquad(b2,'peaking',850,0.7,1.2); setBiquad(b3,'peaking',3800,0.8,-1.0); setBiquad(b4,'highshelf',10000,0.707,1.2); pg=0.76; }
    else if(mode===6){ setBiquad(b1,'highpass',38,0.707,0); setBiquad(b2,'peaking',85,0.75,3.5); setBiquad(b3,'peaking',260,0.9,-1.5); setBiquad(b4,'peaking',2500,0.8,2.5); pg=0.68; }
    eqPre.gain.value=pg;
  }

  function decodePacket(ab){
    var dv=new DataView(ab);
    if(dv.getUint8(0)!==1) return null;
    var frames=dv.getUint16(2,true);
    var playAtMs=dv.getFloat64(4,true);
    var predL=dv.getInt16(12,true), idxL=Math.min(88,Math.max(0,dv.getUint8(14)));
    var predR=dv.getInt16(16,true), idxR=Math.min(88,Math.max(0,dv.getUint8(18)));
    var L=new Float32Array(frames), R=new Float32Array(frames);
    L[0]=predL/32768; R[0]=predR/32768;
    for(var i=1;i<frames;i++){
      var byte=dv.getUint8(20+i-1);
      for(var ch=0;ch<2;ch++){
        var nib=(ch===0)?(byte&0x0F):((byte>>4)&0x0F);
        var idx=(ch===0)?idxL:idxR, pred=(ch===0)?predL:predR;
        var step=STEP_T[idx];
        var vp=step>>3;
        if(nib&4) vp+=step;
        if(nib&2) vp+=step>>1;
        if(nib&1) vp+=step>>2;
        pred=(nib&8)?(pred-vp):(pred+vp);
        if(pred>32767) pred=32767; else if(pred<-32768) pred=-32768;
        idx+=IDX_T[nib];
        if(idx<0) idx=0; else if(idx>88) idx=88;
        if(ch===0){ predL=pred; idxL=idx; L[i]=pred/32768; }
        else { predR=pred; idxR=idx; R[i]=pred/32768; }
      }
    }
    return {frames:frames, playAtMs:playAtMs, L:L, R:R};
  }

  function sendPing(){
    if(!ws || ws.readyState!==1) return;
    var id=pingId++;
    pings[id]=performance.now();
    ws.send(JSON.stringify({t:'ping',c:id,r:Math.round(lastRtt)}));
  }

  function triggerResync(){
    if(!running) return;
    unlockAudio();
    synced=false; needSnap=true; smoothErrMs=0; bestRtt=9999; pingSamples=[];
    badge.textContent='Syncing device...'; badge.classList.remove('ok');
    for(var k=0;k<10;k++) setTimeout(sendPing, k*25);
  }
  syncBtn.onclick=triggerResync;

  function setIosAudioSession(mode){
    try{ if(navigator.audioSession && navigator.audioSession.type!==mode){ navigator.audioSession.type=mode; } }catch(e){}
  }

  function unlockIosAudio(){
    setIosAudioSession((micOn || micStarting) ? 'play-and-record' : 'playback');
    try{
      if(!iosKeepAlive){
        iosKeepAlive=document.createElement('audio');
        iosKeepAlive.setAttribute('playsinline','');
        iosKeepAlive.setAttribute('webkit-playsinline','');
        iosKeepAlive.loop=true;
        iosKeepAlive.volume=0.01;
        iosKeepAlive.src='data:audio/wav;base64,UklGRigAAABXQVZFZm10IBIAAAABAAEARKwAAIhYAQACABAAAABkYXRhAgAAAAEA';
      }
      var p=iosKeepAlive.play();
      if(p && p.catch) p.catch(function(){});
    }catch(e){}
  }

  function ensureAudioContext(){
    if(ctx) return;
    var AC=window.AudioContext||window.webkitAudioContext;
    try{ ctx=new AC({sampleRate:48000, latencyHint:'interactive'}); }
    catch(e){ try{ ctx=new AC({sampleRate:48000}); }catch(e2){ ctx=new AC(); } }

    ctx.onstatechange=function(){ refreshMainButton(); };
    b1=ctx.createBiquadFilter(); b2=ctx.createBiquadFilter(); b3=ctx.createBiquadFilter(); b4=ctx.createBiquadFilter();
    eqPre=ctx.createGain(); gainNode=ctx.createGain();
    gainNode.gain.value = hostMuted ? 0 : (vol.value/100);
    procNode=ctx.createScriptProcessor(2048, 0, 2);
    procNode.onaudioprocess=onAudioProcess;
    procNode.connect(b1);
    b1.connect(b2); b2.connect(b3); b3.connect(b4); b4.connect(eqPre); eqPre.connect(gainNode); gainNode.connect(ctx.destination);
    applyEq(parseInt(eq.value,10)||0);
  }

  function unlockAudio(){
    ensureAudioContext();
    unlockIosAudio();
    try{
      var u=ctx.createBuffer(1, 1, 22050);
      var us=ctx.createBufferSource();
      us.buffer=u;
      us.connect(ctx.destination);
      us.start(0);
    }catch(e){}
    if(ctx && ctx.state!=='running'){
      try{
        var rp=ctx.resume();
        if(rp && rp.then) rp.then(refreshMainButton).catch(function(){});
      }catch(e){}
    }
    refreshMainButton();
  }

  function attachMicStream(stream){
    micStarting=false;
    if(!allowMic || !running){
      try{ stream.getTracks().forEach(function(t){t.stop();}); }catch(e){}
      setIosAudioSession('playback');
      updateMicUi(false);
      return;
    }
    setIosAudioSession('play-and-record');
    ensureAudioContext();
    if(ctx && ctx.state!=='running'){
      try{ var rp=ctx.resume(); if(rp && rp.then) rp.then(refreshMainButton).catch(function(){}); }catch(e){}
    }
    micStream=stream;
    micOn=true;
    try{
      micSrc=ctx.createMediaStreamSource(stream);
      micProc=ctx.createScriptProcessor(2048, 1, 1);
      micMute=ctx.createGain();
      micMute.gain.value=0;
      var inRate=ctx.sampleRate||48000;
      var step=inRate/16000.0;
      var rPosM=0.0;
      micProc.onaudioprocess=function(ev){
        if(!micOn || !ws || ws.readyState!==1 || !allowMic) return;
        var inp=ev.inputBuffer.getChannelData(0);
        var n=inp.length;
        var sum=0.0;
        var outArr=[];
        while(rPosM < n-1){
          var i0=Math.floor(rPosM), frac=rPosM-i0;
          var s=inp[i0] + (inp[i0+1]-inp[i0])*frac;
          outArr.push(s);
          sum += s*s;
          rPosM += step;
        }
        rPosM -= n;
        if(rPosM < 0) rPosM=0;
        var cnt=outArr.length;
        if(cnt<=0) return;
        var rms=Math.sqrt(sum/cnt);
        var nowT=performance.now();
        if(rms > 0.0045) micHoldUntil = nowT + 400;
        var spk=(nowT < micHoldUntil);
        updateMicUi(spk);
        var buf=new ArrayBuffer(4 + cnt*2);
        var dv=new DataView(buf);
        dv.setUint8(0, 2);
        dv.setUint8(1, spk ? 1 : 0);
        dv.setUint16(2, cnt, true);
        for(var k=0;k<cnt;k++){
          var v=Math.max(-1, Math.min(1, outArr[k]));
          dv.setInt16(4 + k*2, Math.round(v*32767), true);
        }
        ws.send(buf);
      };
      micSrc.connect(micProc);
      micProc.connect(micMute);
      micMute.connect(ctx.destination);
      if(ws && ws.readyState===1) ws.send(JSON.stringify({t:'mic', on:true}));
      updateMicUi(false);
      setTimeout(function(){
        if(running && micOn){
          setIosAudioSession('play-and-record');
          if(ctx && ctx.state!=='running'){
            try{ var r2=ctx.resume(); if(r2 && r2.then) r2.then(refreshMainButton).catch(function(){}); }catch(e){}
          }
          if(iosKeepAlive){ try{ var kp=iosKeepAlive.play(); if(kp && kp.catch) kp.catch(function(){}); }catch(e){} }
        }
      }, 220);
    }catch(ex){
      stopMic();
      stats.textContent='Mic setup error: '+(ex && ex.message ? ex.message : 'audio graph error');
    }
  }

  function startMic(){
    if(!allowMic){ updateMicUi(false); return; }
    if(micOn || micStarting) return;
    if(!navigator.mediaDevices || !navigator.mediaDevices.getUserMedia){
      stats.textContent='Phone Mic needs Safe HTTPS URL (enable Safe HTTPS on PC QR window).';
      return;
    }
    micStarting=true;
    setIosAudioSession('play-and-record');
    unlockAudio();
    updateMicUi(false);
    navigator.mediaDevices.getUserMedia({
      audio:{echoCancellation:true, noiseSuppression:true, autoGainControl:true}
    }).then(attachMicStream).catch(function(err){
      if(err && (err.name==='OverconstrainedError' || err.name==='ConstraintNotSatisfiedError')){
        return navigator.mediaDevices.getUserMedia({audio:true}).then(attachMicStream);
      }
      throw err;
    }).catch(function(err){
      micStarting=false;
      micOn=false;
      setIosAudioSession('playback');
      updateMicUi(false);
      stats.textContent='Mic blocked/unavailable: allow Safari Microphone access or check Safe HTTPS ('+(err && err.message ? err.message : 'blocked')+').';
    });
  }

  function stopMic(){
    micStarting=false;
    micOn=false;
    if(micProc){ try{micProc.disconnect();}catch(e){} micProc=null; }
    if(micSrc){ try{micSrc.disconnect();}catch(e){} micSrc=null; }
    if(micMute){ try{micMute.disconnect();}catch(e){} micMute=null; }
    if(micStream){ try{micStream.getTracks().forEach(function(t){t.stop();});}catch(e){} micStream=null; }
    setIosAudioSession('playback');
    if(running && ctx && ctx.state!=='running'){
      try{ var r=ctx.resume(); if(r && r.then) r.then(refreshMainButton).catch(function(){}); }catch(e){}
    }
    if(ws && ws.readyState===1){ try{ws.send(JSON.stringify({t:'mic', on:false}));}catch(e){} }
    updateMicUi(false);
  }
  micBtn.onclick=function(){ if(micOn) stopMic(); else if(!micStarting) startMic(); };

  function onAudioProcess(ev){
    var out0=ev.outputBuffer.getChannelData(0);
    var out1=ev.outputBuffer.getChannelData(1);
    var len=out0.length;
    if(!running || !synced || lastPktEndWPos<=0){
      for(var z=0;z<len;z++){ out0[z]=0; out1[z]=0; }
      return;
    }

    var baseStep=48000.0/(ctx ? ctx.sampleRate : 48000.0);
    var avail=wPos - rPos;
    var preFill=Math.max(2880, Math.round(targetBufMs * 48.0 * 0.8));
    if(!playing){
      if(avail < preFill){
        for(var z2=0;z2<len;z2++){ out0[z2]=0; out1[z2]=0; }
        return;
      }
      var initTarget=lastPktEndWPos - Math.round(targetBufMs * 48.0);
      rPos=Math.max(0, Math.min(wPos - 2400, initTarget));
      playing=true; needSnap=false; smoothErrMs=0; fadeIn=480;
    }

    var needIn=len * baseStep + 128;
    if(wPos - rPos < needIn){
      playing=false;
      for(var z3=0;z3<len;z3++){ out0[z3]=0; out1[z3]=0; }
      return;
    }

    var curPlayServerMs=lastPktEndServerMs - ((lastPktEndWPos - rPos) * 1000.0 / 48000.0);
    var nowServerMs=performance.now() + clockOff - localOff;
    var errMs=curPlayServerMs - nowServerMs;
    smoothErrMs=smoothErrMs * 0.97 + errMs * 0.03;

    var snapThresh=Math.max(180.0, targetBufMs * 0.9);
    if(needSnap || Math.abs(errMs) > snapThresh){
      var snapTarget=lastPktEndWPos - ((lastPktEndServerMs - nowServerMs) * 48.0);
      var minR=Math.max(0, wPos - RING_SIZE + 4096);
      var maxR=Math.max(minR, wPos - 2400);
      if(snapTarget < minR) snapTarget=minR;
      if(snapTarget > maxR) snapTarget=maxR;
      rPos=snapTarget;
      needSnap=false; smoothErrMs=0; fadeIn=480;
    }

    var rateAdj=(Math.abs(smoothErrMs) > 10.0) ? Math.max(-0.0025, Math.min(0.0025, -smoothErrMs * 0.00004)) : 0.0;
    var step=baseStep * (1.0 + rateAdj);

    for(var i=0;i<len;i++){
      var i0=Math.floor(rPos);
      var frac=rPos - i0;
      var idx0=i0 & RING_MASK;
      var idx1=(i0 + 1) & RING_MASK;
      var sL=ringL[idx0] + (ringL[idx1] - ringL[idx0]) * frac;
      var sR=ringR[idx0] + (ringR[idx1] - ringR[idx0]) * frac;
      if(fadeIn > 0){
        var fg=(480 - fadeIn) / 480.0;
        sL*=fg; sR*=fg; fadeIn--;
      }
      out0[i]=sL; out1[i]=sR;
      rPos += step;
    }
  }

  function connectWs(withGesture){
    if(reconnTimer){ clearTimeout(reconnTimer); reconnTimer=null; }
    if(running) return;
    running=true; manualStop=false; hostMuted=false; micHoldUntil=0; playing=false; needSnap=false; synced=false; bestRtt=9999; pingSamples=[];
    wPos=0; rPos=0; lastPktEndWPos=0; lastPktEndServerMs=0; smoothErrMs=0; fadeIn=0;
    syncBtn.disabled=false;
    badge.textContent='Connecting & syncing...'; badge.classList.remove('ok');

    if(withGesture){ unlockAudio(); }
    else{ ensureAudioContext(); }
    refreshMainButton();

    if(navigator.wakeLock){ try{ navigator.wakeLock.request('screen').then(function(w){wakeLock=w;}).catch(function(){}); }catch(e){} }

    var proto=(location.protocol==='https:')?'wss://':'ws://';
    ws=new WebSocket(proto+location.host+'/ws');
    ws.binaryType='arraybuffer';
    ws.onopen=function(){
      sendHello();
      for(var i=0;i<6;i++) setTimeout(sendPing, i*35);
      pingTimer=setInterval(sendPing, 6000);
      updateMicUi(false);
    };
    ws.onmessage=function(ev){
      if(typeof ev.data==='string'){
        var d=JSON.parse(ev.data);
        if(d.t==='kicked'){
          manualStop=true;
          stopInternal();
          badge.textContent='Disconnected by host';
          stats.textContent='Tap Connect above to rejoin';
          return;
        }
        if(typeof d.num==='number') setSlotDisplay(d.num);
        if(typeof d.key==='string' && d.key) roomPill.textContent='Key: '+d.key;
        if(typeof d.allowMic==='boolean') allowMic=d.allowMic;
        if(typeof d.muted==='boolean'){
          hostMuted=d.muted;
          if(gainNode) gainNode.gain.value = hostMuted ? 0 : (vol.value/100);
        }
        if(typeof d.hasHttps==='boolean') hasHttps=d.hasHttps;
        if(typeof d.buf==='number') targetBufMs=d.buf;
        if(!eqCustom && typeof d.eq==='number'){ eq.value=String(d.eq); applyEq(d.eq); }
        updateMicUi(micOn && (performance.now() < micHoldUntil));
        if(d.t==='welcome'){
          if(allowMic && location.search.indexOf('mic=1')>=0 && !micOn && ctx && ctx.state==='running'){
            startMic();
          }
          return;
        }
        if(d.t==='cfg'){
          if(hostMuted){
            var mtag=(slotNum>0 ? ('Phone #'+slotNum+' \u2022 ') : '');
            badge.textContent=mtag+'Muted by Host';
            badge.classList.remove('ok');
          }
          return;
        }
        if(d.t==='resync'){ triggerResync(); return; }
        if(d.t==='pong'){
          var t1=performance.now(), t0=pings[d.c]; delete pings[d.c];
          if(t0!==undefined){
            var rtt=t1-t0; lastRtt=rtt;
            var est=d.s-(t0+rtt*0.5);
            pingSamples.push({rtt:rtt, est:est});
            if(pingSamples.length>5) pingSamples.shift();
            var best=pingSamples[0];
            for(var pi=0;pi<pingSamples.length;pi++) if(pingSamples[pi].rtt<best.rtt) best=pingSamples[pi];
            if(!synced || rtt<bestRtt*1.25){
              clockOff=synced?(clockOff*0.85+best.est*0.15):best.est;
              bestRtt=Math.min(bestRtt, best.rtt);
              synced=true;
            }
            var tag=(slotNum>0 ? ('Phone #'+slotNum+' \u2022 ') : '');
            badge.textContent=hostMuted ? (tag+'Muted by Host') : (tag+'Synced ('+(d.cnt||1)+' online)');
            if(hostMuted) badge.classList.remove('ok'); else badge.classList.add('ok');
            var stName=(ctx ? ctx.state : 'off');
            stats.textContent='RTT: '+rtt.toFixed(1)+' ms | Buf: '+targetBufMs+' ms | Sound: '+(hostMuted ? 'muted by host' : stName);
            refreshMainButton();
          }
        }
        return;
      }
      if(!synced || !ctx) return;
      var pkt=decodePacket(ev.data);
      if(!pkt) return;
      var n=pkt.frames;
      for(var i=0;i<n;i++){
        var wi=(wPos + i) & RING_MASK;
        if(chMode===0){ ringL[wi]=pkt.L[i]; ringR[wi]=pkt.R[i]; }
        else if(chMode===1){ var m=(pkt.L[i]+pkt.R[i])*0.5; ringL[wi]=m; ringR[wi]=m; }
        else if(chMode===2){ ringL[wi]=pkt.L[i]; ringR[wi]=pkt.L[i]; }
        else { ringL[wi]=pkt.R[i]; ringR[wi]=pkt.R[i]; }
      }
      wPos += n;
      if(wPos - rPos > RING_SIZE - 4096){
        rPos = wPos - Math.round(targetBufMs * 48.0);
        fadeIn = 480;
      }
      lastPktEndWPos=wPos;
      lastPktEndServerMs=pkt.playAtMs + (n * 1000.0 / 48000.0);
    };
    ws.onclose=function(){
      var wasManual=manualStop;
      stopInternal();
      if(!wasManual){
        badge.textContent='Reconnecting...';
        reconnTimer=setTimeout(function(){ connectWs(false); }, 1500);
      }
    };
  }

  function stopInternal(){
    running=false; playing=false;
    stopMic();
    if(pingTimer){ clearInterval(pingTimer); pingTimer=null; }
    if(ws){ try{ws.close();}catch(e){} ws=null; }
    if(procNode){ try{procNode.disconnect();}catch(e){} procNode=null; }
    if(ctx){ try{ctx.close();}catch(e){} ctx=null; }
    if(iosKeepAlive){ try{iosKeepAlive.pause();}catch(e){} }
    if(wakeLock){ try{wakeLock.release();}catch(e){} wakeLock=null; }
    syncBtn.disabled=true;
    refreshMainButton();
    updateMicUi(false);
    badge.textContent='Disconnected'; badge.classList.remove('ok');
    stats.textContent='Tap above to reconnect';
  }

  function stopManual(){
    manualStop=true;
    if(reconnTimer){ clearTimeout(reconnTimer); reconnTimer=null; }
    stopInternal();
  }

  go.onclick=function(){
    if(!running){ connectWs(true); return; }
    if(ctx && ctx.state!=='running'){ unlockAudio(); return; }
    stopManual();
  };

  function firstGestureUnlock(){
    if(running && (!ctx || ctx.state!=='running')) unlockAudio();
  }
  document.addEventListener('touchstart', firstGestureUnlock, {once:true, passive:true});
  document.addEventListener('click', firstGestureUnlock, {once:true});

  document.addEventListener('visibilitychange', function(){
    if(running && !document.hidden && ctx && ctx.state!=='running'){
      unlockAudio();
    }
  });

  // Auto-connect immediately on QR scan so phone gets #1/#2/#3 ID and syncs automatically
  connectWs(false);
})();
</script>
</body>
</html>";
        }
    }
}
