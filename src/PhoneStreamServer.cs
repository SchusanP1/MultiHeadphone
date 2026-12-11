// MultiHeadphone - Built-in HTTP + RFC 6455 WebSocket Wi-Fi audio server for 20+ phones (zero app install, C# 5 compatible).
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace MultiHeadphone
{
    internal sealed class PhoneClientInfo
    {
        public string Id;
        public string RemoteIp;
        public double RttMs;
        public DateTime ConnectedAt;
    }

    internal sealed class PhoneStreamServer : IDisposable
    {
        public const int MaxClients = 64;
        public const int DefaultPort = 8765;
        const int PacketFrames = 960; // 20ms at 48kHz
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

        sealed class PhoneClient
        {
            public readonly string Id;
            public readonly string RemoteIp;
            public readonly DateTime ConnectedAt;
            public readonly TcpClient Tcp;
            public readonly NetworkStream Stream;
            public readonly object QueueLock = new object();
            public readonly Queue<byte[]> AudioQueue = new Queue<byte[]>(8);
            public readonly Queue<byte[]> ControlQueue = new Queue<byte[]>(8);
            public readonly AutoResetEvent Wake = new AutoResetEvent(false);
            public volatile bool Alive = true;
            public double LastRttMs = 0;

            public PhoneClient(string id, string ip, TcpClient tcp, NetworkStream stream)
            {
                Id = id;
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
                    if (AudioQueue.Count >= 6) AudioQueue.Dequeue();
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
        AudioEngine engine;
        volatile bool serverRunning;
        int nextClientId = 1;

        public volatile int TargetBufferMs = 160;
        public volatile int SyncOffsetMs = 0;
        public volatile int DefaultToneMode = (int)SlotToneMode.Normal;

        public bool IsRunning { get { return serverRunning; } }
        public int Port { get; private set; }
        public int ConnectedCount
        {
            get { lock (clientsLock) return clients.Count; }
        }

        public event Action ClientsChanged;

        public void Start(AudioEngine audioEngine, int preferredPort)
        {
            Stop();
            engine = audioEngine;
            if (preferredPort <= 0) preferredPort = DefaultPort;

            TcpListener bound = null;
            int chosenPort = preferredPort;
            for (int p = preferredPort; p <= preferredPort + 10; p++)
            {
                try
                {
                    TcpListener tl = new TcpListener(IPAddress.Any, p);
                    tl.Start(64);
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
            serverRunning = true;

            acceptThread = new Thread(new ThreadStart(AcceptLoop));
            acceptThread.IsBackground = true;
            acceptThread.Start();

            broadcastThread = new Thread(new ThreadStart(BroadcastLoop));
            broadcastThread.IsBackground = true;
            broadcastThread.Priority = ThreadPriority.AboveNormal;
            broadcastThread.Start();
        }

        public void Stop()
        {
            serverRunning = false;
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
                c.Alive = false;
                c.Wake.Set();
                try { c.Tcp.Close(); } catch { }
            }
            if (acceptThread != null) { try { acceptThread.Join(600); } catch { } acceptThread = null; }
            if (broadcastThread != null) { try { broadcastThread.Join(600); } catch { } broadcastThread = null; }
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
                    info.RemoteIp = c.RemoteIp;
                    info.RttMs = c.LastRttMs;
                    info.ConnectedAt = c.ConnectedAt;
                    list.Add(info);
                }
            }
            return list;
        }

        public void BroadcastConfigUpdate()
        {
            string json = "{\"t\":\"cfg\",\"buf\":" + TargetBufferMs + ",\"off\":" + SyncOffsetMs + ",\"eq\":" + DefaultToneMode + ",\"cnt\":" + ConnectedCount + "}";
            byte[] frame = WrapWsFrame(0x1, Encoding.UTF8.GetBytes(json));
            lock (clientsLock)
            {
                foreach (PhoneClient c in clients)
                    c.EnqueueControl(frame);
            }
        }

        public static double GetServerTimeMs()
        {
            return (double)Stopwatch.GetTimestamp() * 1000.0 / Stopwatch.Frequency;
        }

        public static List<KeyValuePair<string, string>> GetLocalIPv4Addresses()
        {
            List<KeyValuePair<string, string>> preferred = new List<KeyValuePair<string, string>>();
            List<KeyValuePair<string, string>> others = new List<KeyValuePair<string, string>>();
            try
            {
                foreach (NetworkInterface ni in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.OperationalStatus != OperationalStatus.Up) continue;
                    if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback ||
                        ni.NetworkInterfaceType == NetworkInterfaceType.Tunnel) continue;

                    string desc = (ni.Name ?? "") + " " + (ni.Description ?? "");
                    if (desc.IndexOf("VirtualBox", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        desc.IndexOf("VMware", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        desc.IndexOf("vEthernet", StringComparison.OrdinalIgnoreCase) >= 0) continue;

                    IPInterfaceProperties props = ni.GetIPProperties();
                    foreach (UnicastIPAddressInformation ua in props.UnicastAddresses)
                    {
                        if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                        string ip = ua.Address.ToString();
                        if (ip.StartsWith("169.254.") || ip == "127.0.0.1") continue;

                        string label = ni.Name + " - " + ip;
                        KeyValuePair<string, string> entry = new KeyValuePair<string, string>(label, ip);
                        bool isWifiOrHotspot = ni.NetworkInterfaceType == NetworkInterfaceType.Wireless80211 ||
                                               desc.IndexOf("Wi-Fi", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                               desc.IndexOf("Local Area Connection*", StringComparison.OrdinalIgnoreCase) >= 0;
                        if (isWifiOrHotspot) preferred.Add(entry);
                        else others.Add(entry);
                    }
                }
            }
            catch { }

            List<KeyValuePair<string, string>> all = new List<KeyValuePair<string, string>>(preferred.Count + others.Count);
            all.AddRange(preferred);
            all.AddRange(others);
            if (all.Count == 0)
                all.Add(new KeyValuePair<string, string>("Localhost - 127.0.0.1", "127.0.0.1"));
            return all;
        }

        public static bool TryAddFirewallRule(int port, out string error)
        {
            error = null;
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo();
                psi.FileName = "netsh.exe";
                psi.Arguments = "advfirewall firewall add rule name=\"MultiHeadphone Wi-Fi Audio\" dir=in action=allow protocol=TCP localport=" + port + " profile=any";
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
                NetworkStream stream = tcp.GetStream();

                string reqText = ReadHttpHeaders(stream);
                if (string.IsNullOrEmpty(reqText)) { tcp.Close(); return; }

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
                        tcp.Close();
                        return;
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
                    try
                    {
                        IPEndPoint ep = tcp.Client.RemoteEndPoint as IPEndPoint;
                        if (ep != null) ip = ep.Address.ToString();
                    }
                    catch { }

                    int num = Interlocked.Increment(ref nextClientId);
                    registered = new PhoneClient("P" + num, ip, tcp, stream);
                    lock (clientsLock) clients.Add(registered);
                    NotifyClientsChanged();
                    BroadcastConfigUpdate();

                    Thread writerThread = new Thread(new ParameterizedThreadStart(ClientWriterLoop));
                    writerThread.IsBackground = true;
                    writerThread.Start(registered);

                    ClientReaderLoop(registered);
                }
                else
                {
                    byte[] htmlBytes = Encoding.UTF8.GetBytes(BuildMobileWebPageHtml());
                    string headers =
                        "HTTP/1.1 200 OK\r\n" +
                        "Content-Type: text/html; charset=utf-8\r\n" +
                        "Cache-Control: no-store\r\n" +
                        "Content-Length: " + htmlBytes.Length + "\r\n" +
                        "Connection: close\r\n\r\n";
                    byte[] hdrBytes = Encoding.ASCII.GetBytes(headers);
                    stream.Write(hdrBytes, 0, hdrBytes.Length);
                    stream.Write(htmlBytes, 0, htmlBytes.Length);
                    stream.Flush();
                    tcp.Close();
                }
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
                        c.Stream.Write(frame, 0, frame.Length);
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
                if (opcode == 0x1 && len > 0)
                {
                    string msg = Encoding.UTF8.GetString(payload);
                    if (msg.IndexOf("\"ping\"", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        long cid = ExtractJsonLong(msg, "\"c\":");
                        long prevRtt = ExtractJsonLong(msg, "\"r\":");
                        if (prevRtt > 0 && prevRtt < 2000) c.LastRttMs = prevRtt;

                        double nowMs = GetServerTimeMs();
                        string pong = "{\"t\":\"pong\",\"c\":" + cid +
                            ",\"s\":" + nowMs.ToString("F3", System.Globalization.CultureInfo.InvariantCulture) +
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
            bool locked = false;
            double readPos = 0.0;
            double avgDrift = 0.0;
            int stepL = 0;
            int stepR = 0;

            Stopwatch pace = Stopwatch.StartNew();
            long packetCount = 0;

            while (serverRunning)
            {
                AudioEngine eng = engine;
                StereoRingBuffer rb = eng != null ? eng.ActiveRing : null;
                bool sharing = eng != null && eng.IsSharing && rb != null;
                int cnt = ConnectedCount;

                if (!sharing || cnt == 0)
                {
                    locked = false;
                    avgDrift = 0.0;
                    packetCount = 0;
                    pace.Restart();
                    Thread.Sleep(25);
                    continue;
                }

                if (rb.SecondsSinceLastWrite > 0.10)
                {
                    locked = false;
                    avgDrift = 0.0;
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
                    // Reset pacing if thread stalled
                    pace.Restart();
                    packetCount = 0;
                    locked = false;
                }

                double rateRatio = (double)rb.SampleRate / SampleRate;
                double baseDelayFrames = rb.SampleRate * 0.065;
                double targetStartPos = rb.EstimatedWritePositionNow - baseDelayFrames - (PacketFrames * rateRatio);
                double maxSafe = rb.WritePosition - (PacketFrames * rateRatio) - 32.0;
                if (targetStartPos > maxSafe) targetStartPos = maxSafe;

                if (!locked || Math.Abs(targetStartPos - readPos) > rb.SampleRate * 0.100)
                {
                    readPos = targetStartPos;
                    avgDrift = 0.0;
                    locked = true;
                }

                double drift = targetStartPos - readPos;
                avgDrift = avgDrift * 0.90 + drift * 0.10;
                double step = rateRatio;
                if (Math.Abs(avgDrift) > 24.0)
                {
                    double adj = Math.Max(-0.004, Math.Min(0.004, avgDrift / (rb.SampleRate * 0.6)));
                    step = rateRatio * (1.0 + adj);
                }

                for (int i = 0; i < PacketFrames; i++)
                {
                    rb.SampleInterpolated(readPos, out left[i], out right[i]);
                    readPos += step;
                }

                double playAtMs = GetServerTimeMs() + TargetBufferMs + SyncOffsetMs;
                byte[] payload = EncodeImaAdpcmPacket(left, right, PacketFrames, playAtMs, ref stepL, ref stepR);
                byte[] wsFrame = WrapWsFrame(0x2, payload);

                lock (clientsLock)
                {
                    for (int i = 0; i < clients.Count; i++)
                        clients[i].EnqueueAudio(wsFrame);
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
            byte[] buf = new byte[4096];
            int total = 0;
            while (total < buf.Length)
            {
                int r = s.Read(buf, total, buf.Length - total);
                if (r <= 0) break;
                total += r;
                string txt = Encoding.ASCII.GetString(buf, 0, total);
                if (txt.IndexOf("\r\n\r\n", StringComparison.Ordinal) >= 0) return txt;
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
h1{margin:0 0 6px;font-size:21px}
.sub{color:#94a3b8;font-size:13px;margin:0 0 16px}
.pill{display:inline-block;padding:5px 11px;border-radius:999px;font-size:12px;font-weight:600;background:#22304c;color:#93c5fd;margin-bottom:14px}
.pill.ok{background:#123828;color:#4ade80}
.btn{width:100%;padding:15px;border:none;border-radius:10px;font-size:16px;font-weight:700;cursor:pointer;background:#0078d4;color:#fff;margin-bottom:16px}
.btn.stop{background:#b83030}
.row{margin-bottom:14px}
label{display:flex;justify-content:space-between;font-size:13px;color:#cbd5e1;margin-bottom:6px}
input[type=range],select{width:100%;accent-color:#38bdf8}
select{background:#101726;color:#ecf2ff;border:1px solid #334155;border-radius:8px;padding:9px 10px;font-size:14px}
.ch{display:grid;grid-template-columns:repeat(4,1fr);gap:6px}
.ch button{padding:8px 0;border:1px solid #334155;border-radius:7px;background:#101726;color:#cbd5e1;font-weight:600;cursor:pointer}
.ch button.on{background:#0078d4;border-color:#0078d4;color:#fff}
.foot{font-size:12px;color:#94a3b8;margin-top:10px;text-align:center}
</style>
</head>
<body>
<div class='card'>
  <h1>MultiHeadphone</h1>
  <p class='sub'>Live Wi-Fi Speaker &bull; Auto-Synced</p>
  <div id='badge' class='pill'>Ready to connect</div>
  <button id='go' class='btn'>Tap to Listen &amp; Auto-Sync</button>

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

  <div id='stats' class='foot'>Waiting to start...</div>
</div>
<script>
(function(){
  const IDX_T=[-1,-1,-1,-1,2,4,6,8,-1,-1,-1,-1,2,4,6,8];
  const STEP_T=[7,8,9,10,11,12,13,14,16,17,19,21,23,25,28,31,34,37,41,45,50,55,60,66,73,80,88,97,107,118,130,143,157,173,190,209,230,253,279,307,337,371,408,449,494,544,598,658,724,796,876,963,1060,1166,1282,1411,1552,1707,1878,2066,2272,2499,2749,3024,3327,3660,4026,4428,4871,5358,5894,6484,7132,7845,8630,9493,10442,11487,12635,13899,15289,16818,18500,20350,22385,24623,27086,29794,32767];
  let ws=null, ctx=null, gainNode=null, b1=null, b2=null, b3=null, b4=null, eqPre=null;
  let running=false, clockOff=0, synced=false, bestRtt=9999, nextPlay=0, started=false;
  let chMode=0, eqCustom=false, localOff=0, lastRtt=0, pingId=1, pings={}, pingSamples=[];
  let pingTimer=null, wakeLock=null;

  const badge=document.getElementById('badge'), go=document.getElementById('go'), stats=document.getElementById('stats');
  const vol=document.getElementById('vol'), volV=document.getElementById('volV');
  const eq=document.getElementById('eq'), off=document.getElementById('off'), offV=document.getElementById('offV');

  vol.oninput=()=>{ volV.textContent=vol.value+'%'; if(gainNode) gainNode.gain.value=(vol.value/100); };
  off.oninput=()=>{ localOff=parseInt(off.value,10)||0; offV.textContent=localOff+' ms'; };
  eq.onchange=()=>{ eqCustom=true; applyEq(parseInt(eq.value,10)||0); };
  document.querySelectorAll('.ch button').forEach(b=>b.onclick=()=>{
    document.querySelectorAll('.ch button').forEach(x=>x.classList.remove('on'));
    b.classList.add('on');
    chMode=parseInt(b.dataset.c,10)||0;
  });

  function setBiquad(node, type, f, q, g){
    node.type=type; node.frequency.value=f; node.Q.value=q; node.gain.value=g;
  }
  function applyEq(mode){
    if(!b1) return;
    setBiquad(b1,'peaking',100,1,0); setBiquad(b2,'peaking',500,1,0);
    setBiquad(b3,'peaking',2000,1,0); setBiquad(b4,'peaking',8000,1,0);
    let pg=1.0;
    if(mode===1){ setBiquad(b1,'highpass',35,0.707,0); setBiquad(b2,'lowshelf',130,0.707,6.0); setBiquad(b3,'peaking',260,1.0,-2.5); setBiquad(b4,'highshelf',4500,0.707,-0.5); pg=0.72; }
    else if(mode===2){ setBiquad(b1,'lowshelf',140,0.707,-2.0); setBiquad(b2,'peaking',3000,0.75,2.0); setBiquad(b3,'highshelf',8500,0.707,2.8); setBiquad(b4,'peaking',12000,0.9,1.2); pg=0.74; }
    else if(mode===3){ setBiquad(b1,'lowshelf',120,0.707,-2.5); setBiquad(b2,'peaking',250,1.0,-1.5); setBiquad(b3,'peaking',2200,0.75,3.0); setBiquad(b4,'highshelf',7500,0.707,1.5); pg=0.72; }
    else if(mode===4){ setBiquad(b1,'highpass',42,0.707,0); setBiquad(b2,'peaking',95,0.75,4.0); setBiquad(b3,'peaking',450,0.8,-1.8); setBiquad(b4,'highshelf',8500,0.707,2.8); pg=0.64; }
    else if(mode===5){ setBiquad(b1,'lowshelf',110,0.65,2.5); setBiquad(b2,'peaking',850,0.7,1.2); setBiquad(b3,'peaking',3800,0.8,-1.0); setBiquad(b4,'highshelf',10000,0.707,1.2); pg=0.76; }
    else if(mode===6){ setBiquad(b1,'highpass',38,0.707,0); setBiquad(b2,'peaking',85,0.75,3.5); setBiquad(b3,'peaking',260,0.9,-1.5); setBiquad(b4,'peaking',2500,0.8,2.5); pg=0.68; }
    eqPre.gain.value=pg;
  }

  function decodePacket(ab){
    const dv=new DataView(ab);
    if(dv.getUint8(0)!==1) return null;
    const frames=dv.getUint16(2,true);
    const playAtMs=dv.getFloat64(4,true);
    let predL=dv.getInt16(12,true), idxL=Math.min(88,Math.max(0,dv.getUint8(14)));
    let predR=dv.getInt16(16,true), idxR=Math.min(88,Math.max(0,dv.getUint8(18)));
    const L=new Float32Array(frames), R=new Float32Array(frames);
    L[0]=predL/32768; R[0]=predR/32768;
    for(let i=1;i<frames;i++){
      const byte=dv.getUint8(20+i-1);
      for(let ch=0;ch<2;ch++){
        const nib=(ch===0)?(byte&0x0F):((byte>>4)&0x0F);
        let idx=(ch===0)?idxL:idxR, pred=(ch===0)?predL:predR;
        const step=STEP_T[idx];
        let vp=step>>3;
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
    return {frames, playAtMs, L, R};
  }

  function sendPing(){
    if(!ws || ws.readyState!==1) return;
    const id=pingId++;
    pings[id]=performance.now();
    ws.send(JSON.stringify({t:'ping',c:id,r:Math.round(lastRtt)}));
  }

  function start(){
    if(running){ stop(); return; }
    running=true; started=false; synced=false; bestRtt=9999; pingSamples=[];
    go.textContent='Disconnect'; go.classList.add('stop');
    badge.textContent='Connecting & syncing...'; badge.classList.remove('ok');

    const AC=window.AudioContext||window.webkitAudioContext;
    ctx=new AC({sampleRate:48000, latencyHint:'interactive'});
    if(ctx.state==='suspended') ctx.resume();
    b1=ctx.createBiquadFilter(); b2=ctx.createBiquadFilter(); b3=ctx.createBiquadFilter(); b4=ctx.createBiquadFilter();
    eqPre=ctx.createGain(); gainNode=ctx.createGain();
    gainNode.gain.value=vol.value/100;
    b1.connect(b2); b2.connect(b3); b3.connect(b4); b4.connect(eqPre); eqPre.connect(gainNode); gainNode.connect(ctx.destination);
    applyEq(parseInt(eq.value,10)||0);

    if(navigator.wakeLock) navigator.wakeLock.request('screen').then(w=>wakeLock=w).catch(()=>{});

    const proto=(location.protocol==='https:')?'wss://':'ws://';
    ws=new WebSocket(proto+location.host+'/ws');
    ws.binaryType='arraybuffer';
    ws.onopen=()=>{
      for(let i=0;i<6;i++) setTimeout(sendPing, i*40);
      pingTimer=setInterval(sendPing, 6000);
    };
    ws.onmessage=(ev)=>{
      if(typeof ev.data==='string'){
        const d=JSON.parse(ev.data);
        if(!eqCustom && typeof d.eq==='number'){ eq.value=String(d.eq); applyEq(d.eq); }
        if(d.t==='pong'){
          const t1=performance.now(), t0=pings[d.c]; delete pings[d.c];
          if(t0!==undefined){
            const rtt=t1-t0; lastRtt=rtt;
            const est=d.s-(t0+rtt*0.5);
            pingSamples.push({rtt, est});
            if(pingSamples.length>5) pingSamples.shift();
            let best=pingSamples[0];
            for(const p of pingSamples) if(p.rtt<best.rtt) best=p;
            if(!synced || rtt<bestRtt*1.25){
              clockOff=synced?(clockOff*0.8+best.est*0.2):best.est;
              bestRtt=Math.min(bestRtt, best.rtt);
              synced=true;
            }
            badge.textContent='Synced \u2022 '+(d.cnt||1)+' phone(s) online';
            badge.classList.add('ok');
            stats.textContent='Wi-Fi RTT: '+rtt.toFixed(1)+' ms | Buffer: '+d.buf+' ms';
          }
        }
        return;
      }
      if(!synced || !ctx) return;
      const pkt=decodePacket(ev.data);
      if(!pkt) return;
      const serverNow=performance.now()+clockOff;
      const deltaMs=(pkt.playAtMs - serverNow) + localOff;
      const targetStart=ctx.currentTime + deltaMs/1000.0;
      if(targetStart < ctx.currentTime - 0.05) return; // drop late frame

      const buf=ctx.createBuffer(2, pkt.frames, 48000);
      const c0=buf.getChannelData(0), c1=buf.getChannelData(1);
      if(chMode===0){ c0.set(pkt.L); c1.set(pkt.R); }
      else if(chMode===1){ for(let i=0;i<pkt.frames;i++){ const m=(pkt.L[i]+pkt.R[i])*0.5; c0[i]=m; c1[i]=m; } }
      else if(chMode===2){ c0.set(pkt.L); c1.set(pkt.L); }
      else { c0.set(pkt.R); c1.set(pkt.R); }

      const src=ctx.createBufferSource();
      src.buffer=buf;
      let rate=1.0;
      if(!started || Math.abs(nextPlay - targetStart) > 0.045){
        nextPlay=Math.max(ctx.currentTime + 0.015, targetStart);
        started=true;
      } else {
        const err=targetStart - nextPlay;
        rate=Math.max(0.996, Math.min(1.004, 1.0 - err*0.25));
      }
      src.playbackRate.value=rate;
      src.connect(b1);
      src.start(nextPlay);
      nextPlay += (pkt.frames / 48000.0) / rate;
    };
    ws.onclose=()=>{ if(running) stop(); };
  }

  function stop(){
    running=false;
    if(pingTimer){ clearInterval(pingTimer); pingTimer=null; }
    if(ws){ try{ws.close();}catch{} ws=null; }
    if(ctx){ try{ctx.close();}catch{} ctx=null; }
    if(wakeLock){ try{wakeLock.release();}catch{} wakeLock=null; }
    go.textContent='Tap to Listen & Auto-Sync'; go.classList.remove('stop');
    badge.textContent='Disconnected'; badge.classList.remove('ok');
    stats.textContent='Tap above to reconnect';
  }
  go.onclick=start;
})();
</script>
</body>
</html>";
        }
    }
}
