// MultiHeadphone - Studio-grade low-latency WASAPI loopback capture & multi-output renderer.
// Uses Windows MMCSS ("Pro Audio") + 1ms multimedia timer for zero crackles, zero dropouts,
// bare-minimum latency (~12-15ms), smooth clock-drift locking, and exact live Latency / Channel control.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace MultiHeadphone
{
    internal enum ChannelMode
    {
        Stereo = 0,
        Mono = 1,
        Left = 2,
        Right = 3
    }

    internal enum SoundPreset
    {
        Normal = 0,
        Music = 1,
        Movie = 2
    }

    internal enum SlotToneMode
    {
        Normal = 0,
        Bass = 1,
        Treble = 2,
        Vocal = 3,
        Club = 4,
        Warm = 5,
        Cinema = 6
    }

    /// <summary>Double-precision stereo biquad filter (RBJ Audio EQ Cookbook) with zero per-sample allocations.</summary>
    internal sealed class StereoBiquad
    {
        double b0 = 1.0, b1, b2, a1, a2;
        double lx1, lx2, ly1, ly2;
        double rx1, rx2, ry1, ry2;

        public void Reset()
        {
            lx1 = lx2 = ly1 = ly2 = 0.0;
            rx1 = rx2 = ry1 = ry2 = 0.0;
        }

        public void SetLowShelf(int sampleRate, double freq, double gainDb, double slope)
        {
            double A = Math.Pow(10.0, gainDb / 40.0);
            double w0 = 2.0 * Math.PI * freq / sampleRate;
            double cosW0 = Math.Cos(w0);
            double sinW0 = Math.Sin(w0);
            double alpha = sinW0 / 2.0 * Math.Sqrt((A + 1.0 / A) * (1.0 / slope - 1.0) + 2.0);
            double twoSqrtAAlpha = 2.0 * Math.Sqrt(A) * alpha;

            double a0 = (A + 1.0) + (A - 1.0) * cosW0 + twoSqrtAAlpha;
            b0 = (A * ((A + 1.0) - (A - 1.0) * cosW0 + twoSqrtAAlpha)) / a0;
            b1 = (2.0 * A * ((A - 1.0) - (A + 1.0) * cosW0)) / a0;
            b2 = (A * ((A + 1.0) - (A - 1.0) * cosW0 - twoSqrtAAlpha)) / a0;
            a1 = (-2.0 * ((A - 1.0) + (A + 1.0) * cosW0)) / a0;
            a2 = ((A + 1.0) + (A - 1.0) * cosW0 - twoSqrtAAlpha) / a0;
        }

        public void SetHighShelf(int sampleRate, double freq, double gainDb, double slope)
        {
            double A = Math.Pow(10.0, gainDb / 40.0);
            double w0 = 2.0 * Math.PI * freq / sampleRate;
            double cosW0 = Math.Cos(w0);
            double sinW0 = Math.Sin(w0);
            double alpha = sinW0 / 2.0 * Math.Sqrt((A + 1.0 / A) * (1.0 / slope - 1.0) + 2.0);
            double twoSqrtAAlpha = 2.0 * Math.Sqrt(A) * alpha;

            double a0 = (A + 1.0) - (A - 1.0) * cosW0 + twoSqrtAAlpha;
            b0 = (A * ((A + 1.0) + (A - 1.0) * cosW0 + twoSqrtAAlpha)) / a0;
            b1 = (-2.0 * A * ((A - 1.0) + (A + 1.0) * cosW0)) / a0;
            b2 = (A * ((A + 1.0) + (A - 1.0) * cosW0 - twoSqrtAAlpha)) / a0;
            a1 = (2.0 * ((A - 1.0) - (A + 1.0) * cosW0)) / a0;
            a2 = ((A + 1.0) - (A - 1.0) * cosW0 - twoSqrtAAlpha) / a0;
        }

        public void SetPeaking(int sampleRate, double freq, double q, double gainDb)
        {
            double A = Math.Pow(10.0, gainDb / 40.0);
            double w0 = 2.0 * Math.PI * freq / sampleRate;
            double cosW0 = Math.Cos(w0);
            double sinW0 = Math.Sin(w0);
            double alpha = sinW0 / (2.0 * q);

            double a0 = 1.0 + alpha / A;
            b0 = (1.0 + alpha * A) / a0;
            b1 = (-2.0 * cosW0) / a0;
            b2 = (1.0 - alpha * A) / a0;
            a1 = (-2.0 * cosW0) / a0;
            a2 = (1.0 - alpha / A) / a0;
        }

        public void SetHighPass(int sampleRate, double freq, double q)
        {
            double w0 = 2.0 * Math.PI * freq / sampleRate;
            double cosW0 = Math.Cos(w0);
            double sinW0 = Math.Sin(w0);
            double alpha = sinW0 / (2.0 * q);

            double a0 = 1.0 + alpha;
            b0 = ((1.0 + cosW0) * 0.5) / a0;
            b1 = (-(1.0 + cosW0)) / a0;
            b2 = b0;
            a1 = (-2.0 * cosW0) / a0;
            a2 = (1.0 - alpha) / a0;
        }

        public void SetLowPass(int sampleRate, double freq, double q)
        {
            double w0 = 2.0 * Math.PI * freq / sampleRate;
            double cosW0 = Math.Cos(w0);
            double sinW0 = Math.Sin(w0);
            double alpha = sinW0 / (2.0 * q);

            double a0 = 1.0 + alpha;
            b0 = ((1.0 - cosW0) * 0.5) / a0;
            b1 = (1.0 - cosW0) / a0;
            b2 = b0;
            a1 = (-2.0 * cosW0) / a0;
            a2 = (1.0 - alpha) / a0;
        }

        public void Process(ref float l, ref float r)
        {
            double dl = l;
            double yl = b0 * dl + b1 * lx1 + b2 * lx2 - a1 * ly1 - a2 * ly2;
            lx2 = lx1; lx1 = dl; ly2 = ly1; ly1 = yl;
            l = (float)yl;

            double dr = r;
            double yr = b0 * dr + b1 * rx1 + b2 * rx2 - a1 * ry1 - a2 * ry2;
            rx2 = rx1; rx1 = dr; ry2 = ry1; ry1 = yr;
            r = (float)yr;
        }
    }

    internal sealed class OutputSlotConfig
    {
        public string DeviceId;
        public string DeviceName;
        public string PreferredDeviceId;
        public string PreferredDeviceName;
        public bool IsBluetooth;
        public volatile int VolumePercent = 100; // 0..100
        public volatile int LatencyMs = 0;       // 0..2000
        public volatile int Channel = (int)ChannelMode.Stereo;
        public volatile int Tone = (int)SlotToneMode.Normal;
        public volatile bool MutedForSync = false;

        // Live background sync chirp injection (played post-EQ without muting music)
        public float[] LiveChirp;
        public int LiveChirpRate = 48000;
        public volatile bool LiveChirpActive = false;
        public double LiveChirpPos = 0;
        public long LiveChirpEmitTick = 0;
        public double LiveChirpEmitPaddingSec = 0;

        public ChannelMode ChannelMode
        {
            get { return (ChannelMode)Channel; }
            set { Channel = (int)value; }
        }

        public SlotToneMode ToneMode
        {
            get { return (SlotToneMode)Tone; }
            set { Tone = (int)value; }
        }
    }

    internal static class NativeAudioTiming
    {
        [DllImport("winmm.dll", SetLastError = true)]
        public static extern uint timeBeginPeriod(uint uPeriod);

        [DllImport("winmm.dll", SetLastError = true)]
        public static extern uint timeEndPeriod(uint uPeriod);

        [DllImport("avrt.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        public static extern IntPtr AvSetMmThreadCharacteristics(string taskName, ref uint taskIndex);

        [DllImport("avrt.dll", SetLastError = true)]
        public static extern bool AvRevertMmThreadCharacteristics(IntPtr avrtHandle);

        public static IntPtr EnterProAudio()
        {
            try
            {
                uint idx = 0;
                return AvSetMmThreadCharacteristics("Pro Audio", ref idx);
            }
            catch { return IntPtr.Zero; }
        }

        public static void LeaveProAudio(IntPtr handle)
        {
            if (handle != IntPtr.Zero)
            {
                try { AvRevertMmThreadCharacteristics(handle); } catch { }
            }
        }
    }

    /// <summary>Stereo float ring buffer with a monotonic 64-bit frame counter and activity timestamp.</summary>
    internal sealed class StereoRingBuffer
    {
        readonly float[] left;
        readonly float[] right;
        readonly int mask;
        long writePos;
        long lastWriteTicks;

        public readonly int SampleRate;
        public readonly int Capacity;

        public StereoRingBuffer(int sampleRate)
        {
            SampleRate = sampleRate > 0 ? sampleRate : 48000;
            int minFrames = (int)(SampleRate * 2.6);
            int cap = 1;
            while (cap < minFrames) cap <<= 1;
            Capacity = cap;
            mask = cap - 1;
            left = new float[cap];
            right = new float[cap];
            lastWriteTicks = Stopwatch.GetTimestamp();
        }

        public long WritePosition
        {
            get { return Interlocked.Read(ref writePos); }
        }

        public double EstimatedWritePositionNow
        {
            get
            {
                long wp = Interlocked.Read(ref writePos);
                long t = Interlocked.Read(ref lastWriteTicks);
                double dt = (double)(Stopwatch.GetTimestamp() - t) / Stopwatch.Frequency;
                if (dt < 0) dt = 0;
                if (dt > 0.05) dt = 0.05;
                return wp + dt * SampleRate;
            }
        }

        public double SecondsSinceLastWrite
        {
            get
            {
                long t = Interlocked.Read(ref lastWriteTicks);
                return (double)(Stopwatch.GetTimestamp() - t) / Stopwatch.Frequency;
            }
        }

        public void WriteFrames(float[] srcL, float[] srcR, int count)
        {
            long wp = Interlocked.Read(ref writePos);
            for (int i = 0; i < count; i++)
            {
                int idx = (int)((wp + i) & mask);
                left[idx] = srcL[i];
                right[idx] = srcR[i];
            }
            Interlocked.Exchange(ref writePos, wp + count);
            Interlocked.Exchange(ref lastWriteTicks, Stopwatch.GetTimestamp());
        }

        public void WriteSilence(int count)
        {
            long wp = Interlocked.Read(ref writePos);
            for (int i = 0; i < count; i++)
            {
                int idx = (int)((wp + i) & mask);
                left[idx] = 0f;
                right[idx] = 0f;
            }
            Interlocked.Exchange(ref writePos, wp + count);
            Interlocked.Exchange(ref lastWriteTicks, Stopwatch.GetTimestamp());
        }

        public void SampleInterpolated(double pos, out float l, out float r)
        {
            long wp = Interlocked.Read(ref writePos);
            if (pos < 0 || pos >= wp - 1 || (wp - pos) >= Capacity - 64)
            {
                l = 0f;
                r = 0f;
                return;
            }
            long i0 = (long)Math.Floor(pos);
            float frac = (float)(pos - i0);
            int idx0 = (int)(i0 & mask);
            int idx1 = (int)((i0 + 1) & mask);
            l = left[idx0] + (left[idx1] - left[idx0]) * frac;
            r = right[idx0] + (right[idx1] - right[idx0]) * frac;
        }
    }

    internal sealed class AudioEngine : IDisposable
    {
        volatile bool running;
        volatile bool testing;
        volatile float masterGain = 1.0f;
        public volatile int SoundPresetIndex = (int)SoundPreset.Normal;
        public volatile bool VolumeBoosterEnabled = false;
        public volatile int JitterBufferMs = 95;
        bool timerBoosted;
        Thread sourceThread;
        Thread directControlThread;
        Thread masterVolumeThread;
        readonly List<Thread> renderThreads = new List<Thread>();
        StereoRingBuffer ring;
        string activeCaptureDeviceId;
        string activeDirectDeviceId;
        readonly HashSet<string> activeRenderLoopIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        readonly object sync = new object();

        readonly object phoneLocalSync = new object();
        volatile bool phoneLocalRunning;
        Thread phoneLocalThread;

        volatile bool micRunning;
        Thread micRelayThread;
        StereoRingBuffer micRing;
        readonly object micSync = new object();
        volatile string activeMicDeviceName;
        public volatile float MicGain = 1.0f;
        public volatile bool MicEchoCancelEnabled = true;
        public volatile bool HasRemotePhoneClients = false;
        volatile int activeNonBuiltInSlotCount = 0;
        volatile float micDuckFactor = 1.0f;
        volatile bool phoneLocalOnCapDev;
        volatile bool renderLoopOnCapDev;
        public volatile bool IsPlayingPhoneMicOnCaptureDevice;

        void RefreshCapturePhoneMicFlag()
        {
            IsPlayingPhoneMicOnCaptureDevice = phoneLocalOnCapDev || renderLoopOnCapDev;
        }

        static string NormalizeAudioHardwareKey(string name)
        {
            if (string.IsNullOrEmpty(name)) return "";
            string work = name.Trim();
            int openIdx = work.IndexOf('(');
            int closeIdx = work.LastIndexOf(')');
            if (openIdx >= 0 && closeIdx > openIdx + 1)
                work = work.Substring(openIdx + 1, closeIdx - openIdx - 1);

            work = work.ToLowerInvariant()
                .Replace("(r)", "")
                .Replace("(tm)", "")
                .Replace("hands-free", " ")
                .Replace("hands free", " ");

            // Strip Windows duplicate adapter numeric prefix such as "2- " or "3- "
            int p = 0;
            while (p < work.Length && work[p] >= '0' && work[p] <= '9') p++;
            if (p > 0 && p + 1 < work.Length && work[p] == '-' && work[p + 1] == ' ')
                work = work.Substring(p + 2);

            StringBuilder clean = new StringBuilder(work.Length);
            for (int i = 0; i < work.Length; i++)
            {
                char ch = work[i];
                if ((ch >= 'a' && ch <= 'z') || (ch >= '0' && ch <= '9'))
                    clean.Append(ch);
                else
                    clean.Append(' ');
            }

            string[] parts = clean.ToString().Split(new char[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            StringBuilder outSb = new StringBuilder();
            for (int i = 0; i < parts.Length; i++)
            {
                string tok = parts[i];
                if (tok == "hands" || tok == "free" || tok == "handsfree" ||
                    tok == "ag" || tok == "audio" || tok == "stereo" || tok == "avctp" ||
                    tok == "headphone" || tok == "headphones" || tok == "headset" ||
                    tok == "earphone" || tok == "earphones" || tok == "speaker" || tok == "speakers" ||
                    tok == "microphone" || tok == "mic" || tok == "array" ||
                    tok == "high" || tok == "definition" || tok == "device" ||
                    tok == "output" || tok == "input")
                    continue;
                if (outSb.Length > 0) outSb.Append(' ');
                outSb.Append(tok);
            }
            return outSb.ToString();
        }

        static bool IsSamePhysicalAudioDevice(string micName, string renderName)
        {
            string k1 = NormalizeAudioHardwareKey(micName);
            string k2 = NormalizeAudioHardwareKey(renderName);
            if (k1.Length < 4 || k2.Length < 4) return false;
            return string.Equals(k1, k2, StringComparison.Ordinal) ||
                   k1.IndexOf(k2, StringComparison.Ordinal) >= 0 ||
                   k2.IndexOf(k1, StringComparison.Ordinal) >= 0;
        }

        static bool IsLikelyBuiltInSpeaker(OutputSlotConfig slot)
        {
            if (slot == null || slot.IsBluetooth || string.IsNullOrEmpty(slot.DeviceName)) return false;
            string n = slot.DeviceName;
            if (n.IndexOf("Headphone", StringComparison.OrdinalIgnoreCase) >= 0 ||
                n.IndexOf("Headset", StringComparison.OrdinalIgnoreCase) >= 0 ||
                n.IndexOf("Earphone", StringComparison.OrdinalIgnoreCase) >= 0 ||
                n.IndexOf("Earbud", StringComparison.OrdinalIgnoreCase) >= 0 ||
                n.IndexOf("AirPods", StringComparison.OrdinalIgnoreCase) >= 0 ||
                n.IndexOf("Buds", StringComparison.OrdinalIgnoreCase) >= 0 ||
                n.IndexOf("USB", StringComparison.OrdinalIgnoreCase) >= 0 ||
                n.IndexOf("HDMI", StringComparison.OrdinalIgnoreCase) >= 0 ||
                n.IndexOf("Virtual", StringComparison.OrdinalIgnoreCase) >= 0 ||
                n.IndexOf("spacedesk", StringComparison.OrdinalIgnoreCase) >= 0 ||
                n.IndexOf("VB-Audio", StringComparison.OrdinalIgnoreCase) >= 0 ||
                n.IndexOf("Cable", StringComparison.OrdinalIgnoreCase) >= 0 ||
                n.IndexOf("Remote", StringComparison.OrdinalIgnoreCase) >= 0 ||
                n.IndexOf("Cast", StringComparison.OrdinalIgnoreCase) >= 0 ||
                n.IndexOf("Bluetooth", StringComparison.OrdinalIgnoreCase) >= 0)
                return false;
            return n.IndexOf("Speaker", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   n.IndexOf("Realtek", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   n.IndexOf("High Definition", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   n.IndexOf("Intel", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   n.IndexOf("Internal", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   n.IndexOf("Conexant", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        void UpdateActiveNonBuiltInCount(List<OutputSlotConfig> outputs)
        {
            int c = 0;
            HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (outputs != null)
            {
                foreach (OutputSlotConfig slot in outputs)
                {
                    if (slot == null || string.IsNullOrEmpty(slot.DeviceId)) continue;
                    if (!seen.Add(slot.DeviceId)) continue;
                    if (!IsLikelyBuiltInSpeaker(slot)) c++;
                }
            }
            activeNonBuiltInSlotCount = c;
        }

        public bool IsSharing { get { return running && !testing; } }
        public bool IsTesting { get { return running && testing; } }
        public bool IsMicRelaying { get { return micRunning; } }
        internal float MicDuckFactor { get { return MicEchoCancelEnabled ? micDuckFactor : 1.0f; } }
        public bool IsAudioActive
        {
            get
            {
                StereoRingBuffer rb = ring;
                return running && !testing && rb != null && rb.SecondsSinceLastWrite < 0.25;
            }
        }
        public string ActiveCaptureDeviceId { get { return activeCaptureDeviceId; } }
        internal StereoRingBuffer ActiveRing { get { return ring; } }
        internal StereoRingBuffer ActiveMicRing { get { return micRunning ? micRing : null; } }
        internal readonly StereoRingBuffer PhoneMicRing = new StereoRingBuffer(48000);

        public event Action<string> StatusError;
        public event Action<int> MasterVolumeChanged;

        public void SetMasterGainPercent(int percent)
        {
            int clamped = Math.Max(0, Math.Min(100, percent));
            masterGain = clamped / 100f;
        }

        /// <summary>Starts all selected outputs in warm streaming mode fed by an external generator (used by AutoSync).</summary>
        internal void StartExternalFeed(List<OutputSlotConfig> outputs, int sampleRate)
        {
            Stop();
            lock (sync)
            {
                BeginTimerBoost();
                ring = new StereoRingBuffer(sampleRate);
                activeCaptureDeviceId = null;
                activeDirectDeviceId = null;
                activeRenderLoopIds.Clear();
                testing = true;
                running = true;
                UpdateActiveNonBuiltInCount(outputs);

                HashSet<string> started = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (OutputSlotConfig slot in outputs)
                {
                    if (slot == null || string.IsNullOrEmpty(slot.DeviceId)) continue;
                    if (!started.Add(slot.DeviceId)) continue;

                    activeRenderLoopIds.Add(slot.DeviceId);
                    OutputSlotConfig captured = slot;
                    Thread t = new Thread(new ThreadStart(delegate { RenderLoop(captured); }));
                    t.IsBackground = true;
                    t.Priority = ThreadPriority.Highest;
                    t.SetApartmentState(ApartmentState.MTA);
                    renderThreads.Add(t);
                    t.Start();
                }
            }
        }

        void BeginTimerBoost()
        {
            if (!timerBoosted)
            {
                try { NativeAudioTiming.timeBeginPeriod(1); timerBoosted = true; } catch { }
            }
        }

        void EndTimerBoost()
        {
            if (timerBoosted)
            {
                try { NativeAudioTiming.timeEndPeriod(1); } catch { }
                timerBoosted = false;
            }
        }

        /// <summary>Starts sharing audio from a specific app (targetProcessId > 0) or system/device source to outputs.</summary>
        public void StartSharing(string sourceDeviceId, EDataFlow sourceFlow, uint targetProcessId, List<OutputSlotConfig> outputs)
        {
            Stop();
            lock (sync)
            {
                BeginTimerBoost();

                if (targetProcessId > 0)
                {
                    ring = new StereoRingBuffer(48000);
                    activeCaptureDeviceId = null;
                    activeDirectDeviceId = null;
                    activeRenderLoopIds.Clear();
                    testing = false;
                    running = true;
                    UpdateActiveNonBuiltInCount(outputs);

                    uint pidCopy = targetProcessId;
                    sourceThread = new Thread(new ThreadStart(delegate { ProcessLoopbackCaptureLoop(pidCopy); }));
                    sourceThread.IsBackground = true;
                    sourceThread.Priority = ThreadPriority.Highest;
                    sourceThread.SetApartmentState(ApartmentState.MTA);
                    sourceThread.Start();

                    HashSet<string> startedApp = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (OutputSlotConfig slot in outputs)
                    {
                        if (slot == null || string.IsNullOrEmpty(slot.DeviceId)) continue;
                        if (!startedApp.Add(slot.DeviceId)) continue;
                        activeRenderLoopIds.Add(slot.DeviceId);
                        OutputSlotConfig captured = slot;
                        Thread t = new Thread(new ThreadStart(delegate { RenderLoop(captured); }));
                        t.IsBackground = true;
                        t.Priority = ThreadPriority.Highest;
                        t.SetApartmentState(ApartmentState.MTA);
                        renderThreads.Add(t);
                        t.Start();
                    }
                    masterVolumeThread = new Thread(new ThreadStart(delegate { MasterVolumeLoop(null); }));
                    masterVolumeThread.IsBackground = true;
                    masterVolumeThread.SetApartmentState(ApartmentState.MTA);
                    masterVolumeThread.Start();
                    return;
                }

                string capId = sourceDeviceId;
                if (string.IsNullOrEmpty(capId))
                {
                    capId = AudioDevices.GetDefaultDeviceId(EDataFlow.Render);
                    sourceFlow = EDataFlow.Render;
                }
                if (string.IsNullOrEmpty(capId))
                    throw new InvalidOperationException("No active Windows audio output device found.");

                int capRate = ProbeMixSampleRate(capId);
                ring = new StereoRingBuffer(capRate);
                activeCaptureDeviceId = capId;
                activeDirectDeviceId = null;
                activeRenderLoopIds.Clear();
                testing = false;
                running = true;
                UpdateActiveNonBuiltInCount(outputs);

                EDataFlow flowCopy = sourceFlow;
                string idCopy = capId;
                sourceThread = new Thread(new ThreadStart(delegate { CaptureLoop(idCopy, flowCopy); }));
                sourceThread.IsBackground = true;
                sourceThread.Priority = ThreadPriority.Highest;
                sourceThread.SetApartmentState(ApartmentState.MTA);
                sourceThread.Start();

                HashSet<string> started = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (OutputSlotConfig slot in outputs)
                {
                    if (slot == null || string.IsNullOrEmpty(slot.DeviceId)) continue;
                    if (!started.Add(slot.DeviceId)) continue;

                    if (flowCopy == EDataFlow.Render && string.Equals(slot.DeviceId, capId, StringComparison.OrdinalIgnoreCase))
                    {
                        activeDirectDeviceId = slot.DeviceId;
                        OutputSlotConfig directSlot = slot;
                        directControlThread = new Thread(new ThreadStart(delegate { DirectEndpointControlLoop(directSlot); }));
                        directControlThread.IsBackground = true;
                        directControlThread.SetApartmentState(ApartmentState.MTA);
                        directControlThread.Start();
                        continue;
                    }

                    activeRenderLoopIds.Add(slot.DeviceId);
                    OutputSlotConfig captured = slot;
                    Thread t = new Thread(new ThreadStart(delegate { RenderLoop(captured); }));
                    t.IsBackground = true;
                    t.Priority = ThreadPriority.Highest;
                    t.SetApartmentState(ApartmentState.MTA);
                    renderThreads.Add(t);
                    t.Start();
                }

                if (directControlThread == null)
                {
                    string monId = (flowCopy == EDataFlow.Render) ? idCopy : null;
                    masterVolumeThread = new Thread(new ThreadStart(delegate { MasterVolumeLoop(monId); }));
                    masterVolumeThread.IsBackground = true;
                    masterVolumeThread.SetApartmentState(ApartmentState.MTA);
                    masterVolumeThread.Start();
                }
            }
        }

        /// <summary>
        /// Plays a crisp simultaneous sync beep + steady sine tone across ALL selected output devices
        /// at the exact same sample clock so you can dial in each device's Latency slider live.
        /// </summary>
        public void StartSyncTest(List<OutputSlotConfig> outputs)
        {
            Stop();
            lock (sync)
            {
                BeginTimerBoost();

                ring = new StereoRingBuffer(48000);
                activeCaptureDeviceId = null;
                activeDirectDeviceId = null;
                activeRenderLoopIds.Clear();
                testing = true;
                running = true;
                UpdateActiveNonBuiltInCount(outputs);

                sourceThread = new Thread(new ThreadStart(TestGeneratorLoop));
                sourceThread.IsBackground = true;
                sourceThread.Priority = ThreadPriority.Highest;
                sourceThread.Start();

                HashSet<string> started = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (OutputSlotConfig slot in outputs)
                {
                    if (slot == null || string.IsNullOrEmpty(slot.DeviceId)) continue;
                    if (!started.Add(slot.DeviceId)) continue;

                    activeRenderLoopIds.Add(slot.DeviceId);
                    OutputSlotConfig captured = slot;
                    Thread t = new Thread(new ThreadStart(delegate { RenderLoop(captured); }));
                    t.IsBackground = true;
                    t.Priority = ThreadPriority.Highest;
                    t.SetApartmentState(ApartmentState.MTA);
                    renderThreads.Add(t);
                    t.Start();
                }
            }
        }

        public void Stop()
        {
            lock (sync)
            {
                running = false;
                testing = false;
                activeCaptureDeviceId = null;
                activeDirectDeviceId = null;
                activeRenderLoopIds.Clear();
                activeNonBuiltInSlotCount = 0;

                if (sourceThread != null)
                {
                    try { sourceThread.Join(800); } catch { }
                    sourceThread = null;
                }
                if (directControlThread != null)
                {
                    try { directControlThread.Join(800); } catch { }
                    directControlThread = null;
                }
                if (masterVolumeThread != null)
                {
                    try { masterVolumeThread.Join(800); } catch { }
                    masterVolumeThread = null;
                }
                masterGain = 1.0f;
                foreach (Thread t in renderThreads)
                {
                    try { t.Join(800); } catch { }
                }
                renderThreads.Clear();
                EndTimerBoost();
            }
        }

        public void StartMicRelay(string micDeviceId)
        {
            StopMicRelay();
            lock (micSync)
            {
                micRing = new StereoRingBuffer(48000);
                micRunning = true;
                string capturedId = micDeviceId;
                micRelayThread = new Thread(new ThreadStart(delegate { MicRelayCaptureLoop(capturedId); }));
                micRelayThread.IsBackground = true;
                micRelayThread.Priority = ThreadPriority.Highest;
                micRelayThread.SetApartmentState(ApartmentState.MTA);
                micRelayThread.Start();
            }
        }

        public void StopMicRelay()
        {
            lock (micSync)
            {
                micRunning = false;
                activeMicDeviceName = null;
                micDuckFactor = 1.0f;
                if (micRelayThread != null)
                {
                    try { micRelayThread.Join(2000); } catch { }
                    micRelayThread = null;
                }
                micRing = null;
                try { GC.Collect(); GC.WaitForPendingFinalizers(); } catch { }
            }
        }

        public void StopPhoneMicLocal()
        {
            lock (phoneLocalSync)
            {
                phoneLocalRunning = false;
                if (phoneLocalThread != null)
                {
                    try { phoneLocalThread.Join(1000); } catch { }
                    phoneLocalThread = null;
                }
            }
        }

        public void EnsurePhoneMicLocalPlayback()
        {
            if (testing) return;
            string targetId = null;
            lock (sync)
            {
                if (!string.IsNullOrEmpty(activeDirectDeviceId))
                {
                    targetId = activeDirectDeviceId;
                }
                else if (!running)
                {
                    try { targetId = AudioDevices.GetDefaultDeviceId(EDataFlow.Render); } catch { }
                }
                if (string.IsNullOrEmpty(targetId) || activeRenderLoopIds.Contains(targetId))
                    return;
            }

            lock (phoneLocalSync)
            {
                if (phoneLocalRunning) return;
                phoneLocalRunning = true;
                string capturedId = targetId;
                phoneLocalThread = new Thread(new ThreadStart(delegate { PhoneMicLocalLoop(capturedId); }));
                phoneLocalThread.IsBackground = true;
                phoneLocalThread.Priority = ThreadPriority.Highest;
                phoneLocalThread.SetApartmentState(ApartmentState.MTA);
                phoneLocalThread.Start();
            }
        }

        void PhoneMicLocalLoop(string deviceId)
        {
            IntPtr mmcss = NativeAudioTiming.EnterProAudio();
            IMMDeviceEnumerator en = null;
            IMMDevice dev = null;
            IAudioClient client = null;
            IAudioRenderClient render = null;
            IntPtr fmt = IntPtr.Zero;

            try
            {
                en = AudioDevices.CreateEnumerator();
                if (en.GetDevice(deviceId, out dev) != 0 || dev == null) return;
                Guid iidClient = AudioGuids.IID_IAudioClient;
                object obj;
                if (dev.Activate(ref iidClient, AudioDevices.CLSCTX_ALL, IntPtr.Zero, out obj) != 0 || obj == null) return;
                client = (IAudioClient)obj;
                obj = null;

                if (client.GetMixFormat(out fmt) != 0 || fmt == IntPtr.Zero) return;
                WaveFormatEx wf = (WaveFormatEx)Marshal.PtrToStructure(fmt, typeof(WaveFormatEx));
                bool isFloat = AudioDevices.IsFloatFormat(fmt);
                int outChannels = Math.Max(1, (int)wf.Channels);
                int outRate = wf.SamplesPerSec > 0 ? (int)wf.SamplesPerSec : 48000;
                int bytesPerSample = Math.Max(1, wf.BitsPerSample / 8);

                if (client.Initialize(AudioClientShareMode.Shared, AudioClientStreamFlags.None, 300000, 0, fmt, IntPtr.Zero) != 0)
                    return;

                uint bufferFrameCount;
                client.GetBufferSize(out bufferFrameCount);

                Guid iidRen = AudioGuids.IID_IAudioRenderClient;
                if (client.GetService(ref iidRen, out obj) != 0 || obj == null) return;
                render = (IAudioRenderClient)obj;
                obj = null;

                if (client.Start() != 0) return;

                bool isCapDev = !string.IsNullOrEmpty(activeCaptureDeviceId) &&
                                string.Equals(deviceId, activeCaptureDeviceId, StringComparison.OrdinalIgnoreCase);
                if (isCapDev)
                {
                    phoneLocalOnCapDev = true;
                    RefreshCapturePhoneMicFlag();
                }

                bool lockedPos = false;
                double readPos = 0.0;
                byte[] outBytes = new byte[bufferFrameCount * wf.BlockAlign];

                while (phoneLocalRunning && PhoneMicRing.SecondsSinceLastWrite < 0.60)
                {
                    if (testing) break;
                    uint padding;
                    if (client.GetCurrentPadding(out padding) != 0) break;
                    uint avail = bufferFrameCount > padding ? (bufferFrameCount - padding) : 0;
                    if (avail == 0) { Thread.Sleep(2); continue; }

                    double ratio = (double)PhoneMicRing.SampleRate / outRate;
                    double target = PhoneMicRing.WritePosition - (PhoneMicRing.SampleRate * 0.095);
                    double maxPos = PhoneMicRing.WritePosition - (avail * ratio) - 16.0;
                    if (target > maxPos) target = maxPos;
                    if (target < 0.0) target = 0.0;
                    if (!lockedPos || Math.Abs(target - readPos) > PhoneMicRing.SampleRate * 0.180)
                    {
                        readPos = target;
                        lockedPos = true;
                    }
                    double step = ratio * (1.0 + Math.Max(-0.003, Math.Min(0.003, (target - readPos) / (PhoneMicRing.SampleRate * 0.5))));

                    IntPtr ptr;
                    if (render.GetBuffer(avail, out ptr) != 0) break;
                    try
                    {
                        int n = (int)avail;
                        int needBytes = n * wf.BlockAlign;
                        if (outBytes.Length < needBytes) outBytes = new byte[needBytes];
                        float gain = masterGain;
                        int off = 0;
                        for (int i = 0; i < n; i++)
                        {
                            float pmL, pmR;
                            PhoneMicRing.SampleInterpolated(readPos, out pmL, out pmR);
                            readPos += step;
                            float oL = SoftLimit(pmL * 1.15f) * gain;
                            float oR = SoftLimit(pmR * 1.15f) * gain;
                            if (oL > 1f) oL = 1f; else if (oL < -1f) oL = -1f;
                            if (oR > 1f) oR = 1f; else if (oR < -1f) oR = -1f;
                            EncodeSampleFrame(outBytes, ref off, oL, oR, outChannels, bytesPerSample, isFloat);
                        }
                        Marshal.Copy(outBytes, 0, ptr, needBytes);
                    }
                    finally
                    {
                        render.ReleaseBuffer(avail, AudioClientBufferFlags.None);
                    }
                }
            }
            catch { }
            finally
            {
                phoneLocalRunning = false;
                phoneLocalOnCapDev = false;
                RefreshCapturePhoneMicFlag();
                if (client != null) { try { client.Stop(); } catch { } try { client.Reset(); } catch { } }
                if (fmt != IntPtr.Zero) { Marshal.FreeCoTaskMem(fmt); fmt = IntPtr.Zero; }
                if (render != null) { try { Marshal.FinalReleaseComObject(render); } catch { } render = null; }
                if (client != null) { try { Marshal.FinalReleaseComObject(client); } catch { } client = null; }
                if (dev != null) { try { Marshal.FinalReleaseComObject(dev); } catch { } dev = null; }
                if (en != null) { try { Marshal.FinalReleaseComObject(en); } catch { } en = null; }
                NativeAudioTiming.LeaveProAudio(mmcss);
            }
        }

        public void Dispose() { StopPhoneMicLocal(); StopMicRelay(); Stop(); }

        void ReportError(string msg)
        {
            Action<string> h = StatusError;
            if (h != null) h(msg);
        }

        static int ProbeMixSampleRate(string deviceId)
        {
            IMMDeviceEnumerator en = AudioDevices.CreateEnumerator();
            IMMDevice dev = null;
            IAudioClient client = null;
            IntPtr fmt = IntPtr.Zero;
            try
            {
                if (en.GetDevice(deviceId, out dev) != 0 || dev == null) return 48000;
                Guid iid = AudioGuids.IID_IAudioClient;
                object obj;
                if (dev.Activate(ref iid, AudioDevices.CLSCTX_ALL, IntPtr.Zero, out obj) != 0 || obj == null) return 48000;
                client = (IAudioClient)obj;
                if (client.GetMixFormat(out fmt) != 0 || fmt == IntPtr.Zero) return 48000;
                WaveFormatEx wf = (WaveFormatEx)Marshal.PtrToStructure(fmt, typeof(WaveFormatEx));
                return wf.SamplesPerSec > 0 ? (int)wf.SamplesPerSec : 48000;
            }
            finally
            {
                if (fmt != IntPtr.Zero) Marshal.FreeCoTaskMem(fmt);
                if (client != null) Marshal.ReleaseComObject(client);
                if (dev != null) Marshal.ReleaseComObject(dev);
                Marshal.ReleaseComObject(en);
            }
        }

        void MasterVolumeLoop(string fixedDeviceId)
        {
            IMMDeviceEnumerator en = null;
            IMMDevice dev = null;
            IAudioEndpointVolume epVol = null;
            string boundId = null;
            int lastPct = -1;

            try
            {
                en = AudioDevices.CreateEnumerator();
                while (running && !testing)
                {
                    string targetId = fixedDeviceId;
                    if (string.IsNullOrEmpty(targetId))
                        targetId = AudioDevices.GetDefaultDeviceId(EDataFlow.Render);

                    if (!string.Equals(targetId, boundId, StringComparison.OrdinalIgnoreCase))
                    {
                        if (epVol != null) { Marshal.ReleaseComObject(epVol); epVol = null; }
                        if (dev != null) { Marshal.ReleaseComObject(dev); dev = null; }
                        boundId = targetId;
                        if (!string.IsNullOrEmpty(boundId) && en.GetDevice(boundId, out dev) == 0 && dev != null)
                        {
                            Guid iid = AudioGuids.IID_IAudioEndpointVolume;
                            object obj;
                            if (dev.Activate(ref iid, AudioDevices.CLSCTX_ALL, IntPtr.Zero, out obj) == 0 && obj != null)
                                epVol = (IAudioEndpointVolume)obj;
                        }
                    }

                    if (epVol != null)
                    {
                        bool muted = false;
                        float level = 1.0f;
                        epVol.GetMute(out muted);
                        epVol.GetMasterVolumeLevelScalar(out level);
                        float g = muted ? 0f : Math.Max(0f, Math.Min(1f, level));
                        masterGain = g;
                        int pct = (int)Math.Round(g * 100.0);
                        if (pct != lastPct)
                        {
                            lastPct = pct;
                            Action<int> h = MasterVolumeChanged;
                            if (h != null) h(pct);
                        }
                    }
                    Thread.Sleep(30);
                }
            }
            catch { }
            finally
            {
                masterGain = 1.0f;
                if (epVol != null) Marshal.ReleaseComObject(epVol);
                if (dev != null) Marshal.ReleaseComObject(dev);
                if (en != null) Marshal.ReleaseComObject(en);
            }
        }

        void DirectEndpointControlLoop(OutputSlotConfig slot)
        {
            IMMDeviceEnumerator en = null;
            IMMDevice dev = null;
            IAudioEndpointVolume epVol = null;
            float origL = 1f, origR = 1f;
            bool hasStereo = false;
            bool modified = false;

            try
            {
                en = AudioDevices.CreateEnumerator();
                if (en.GetDevice(slot.DeviceId, out dev) != 0 || dev == null) return;
                Guid iid = AudioGuids.IID_IAudioEndpointVolume;
                object obj;
                if (dev.Activate(ref iid, AudioDevices.CLSCTX_ALL, IntPtr.Zero, out obj) != 0 || obj == null) return;
                epVol = (IAudioEndpointVolume)obj;

                uint chCount = 0;
                if (epVol.GetChannelCount(out chCount) == 0 && chCount >= 2)
                {
                    epVol.GetChannelVolumeLevelScalar(0, out origL);
                    epVol.GetChannelVolumeLevelScalar(1, out origR);
                    hasStereo = true;
                }

                int lastVol = -1;
                int lastCh = -1;
                Guid ctx = Guid.Empty;

                while (running && !testing)
                {
                    if (slot.LiveChirpActive && slot.LiveChirp != null)
                    {
                        PlayOneShotChirp(slot, epVol, hasStereo, origL, origR);
                        lastVol = -1;
                        lastCh = -1;
                    }
                    int curVol = slot.VolumePercent;
                    int curCh = slot.Channel;
                    if (hasStereo && (curVol != lastVol || curCh != lastCh))
                    {
                        float baseLevel = Math.Max(0.0001f, Math.Max(origL, origR));
                        float scale = Math.Max(0f, Math.Min(1f, (curVol / 100f) * baseLevel));
                        float targetL = scale;
                        float targetR = scale;
                        if (curCh == (int)ChannelMode.Left) targetR = 0f;
                        else if (curCh == (int)ChannelMode.Right) targetL = 0f;

                        epVol.SetChannelVolumeLevelScalar(0, targetL, ref ctx);
                        epVol.SetChannelVolumeLevelScalar(1, targetR, ref ctx);
                        modified = true;
                        lastVol = curVol;
                        lastCh = curCh;
                    }
                    Thread.Sleep(10);
                }
            }
            catch { }
            finally
            {
                if (epVol != null && hasStereo && modified)
                {
                    try
                    {
                        Guid ctx = Guid.Empty;
                        epVol.SetChannelVolumeLevelScalar(0, origL, ref ctx);
                        epVol.SetChannelVolumeLevelScalar(1, origR, ref ctx);
                    }
                    catch { }
                }
                if (epVol != null) Marshal.ReleaseComObject(epVol);
                if (dev != null) Marshal.ReleaseComObject(dev);
                if (en != null) Marshal.ReleaseComObject(en);
            }
        }

        static float SampleChirpInterpolated(float[] chirp, double pos)
        {
            if (chirp == null || chirp.Length == 0 || pos < 0.0 || pos >= chirp.Length) return 0f;
            int i0 = (int)pos;
            int i1 = i0 + 1;
            if (i1 >= chirp.Length) return chirp[i0];
            float frac = (float)(pos - i0);
            return chirp[i0] + (chirp[i1] - chirp[i0]) * frac;
        }

        static void PlayOneShotChirp(OutputSlotConfig slot, IAudioEndpointVolume epVol, bool hasStereo, float origL, float origR)
        {
            float[] chirp = slot.LiveChirp;
            if (chirp == null || chirp.Length == 0 || string.IsNullOrEmpty(slot.DeviceId))
            {
                slot.LiveChirpActive = false;
                return;
            }

            IMMDeviceEnumerator en = null;
            IMMDevice dev = null;
            IAudioClient client = null;
            IAudioRenderClient render = null;
            IntPtr fmt = IntPtr.Zero;
            float savedL = origL, savedR = origR;
            bool raisedVol = false;

            try
            {
                if (epVol != null && hasStereo)
                {
                    try
                    {
                        epVol.GetChannelVolumeLevelScalar(0, out savedL);
                        epVol.GetChannelVolumeLevelScalar(1, out savedR);
                        float syncLvl = Math.Max(0.65f, Math.Max(origL, origR));
                        if (syncLvl > 1f) syncLvl = 1f;
                        Guid syncCtx = Guid.Empty;
                        epVol.SetChannelVolumeLevelScalar(0, syncLvl, ref syncCtx);
                        epVol.SetChannelVolumeLevelScalar(1, syncLvl, ref syncCtx);
                        raisedVol = true;
                    }
                    catch { }
                }

                en = AudioDevices.CreateEnumerator();
                if (en.GetDevice(slot.DeviceId, out dev) != 0 || dev == null) return;

                Guid iidClient = AudioGuids.IID_IAudioClient;
                object obj;
                if (dev.Activate(ref iidClient, AudioDevices.CLSCTX_ALL, IntPtr.Zero, out obj) != 0 || obj == null) return;
                client = (IAudioClient)obj;
                obj = null;

                if (client.GetMixFormat(out fmt) != 0 || fmt == IntPtr.Zero) return;
                WaveFormatEx wf = (WaveFormatEx)Marshal.PtrToStructure(fmt, typeof(WaveFormatEx));
                bool isFloat = AudioDevices.IsFloatFormat(fmt);
                int outChannels = Math.Max(1, (int)wf.Channels);
                int outRate = wf.SamplesPerSec > 0 ? (int)wf.SamplesPerSec : 48000;
                int bytesPerSample = Math.Max(1, wf.BitsPerSample / 8);

                if (client.Initialize(AudioClientShareMode.Shared, AudioClientStreamFlags.None, 300000, 0, fmt, IntPtr.Zero) != 0)
                    return;

                uint bufferFrameCount;
                client.GetBufferSize(out bufferFrameCount);

                Guid iidRen = AudioGuids.IID_IAudioRenderClient;
                if (client.GetService(ref iidRen, out obj) != 0 || obj == null) return;
                render = (IAudioRenderClient)obj;
                obj = null;

                uint primeFrames = Math.Min(bufferFrameCount, (uint)Math.Max(128, outRate / 50));
                IntPtr primePtr;
                if (primeFrames > 0 && render.GetBuffer(primeFrames, out primePtr) == 0)
                {
                    render.ReleaseBuffer(primeFrames, AudioClientBufferFlags.Silent);
                }

                if (client.Start() != 0) return;
                Thread.Sleep(20); // warm WASAPI DMA clock so emit timestamp matches active RenderLoop

                double step = (outRate > 0) ? ((double)slot.LiveChirpRate / outRate) : 1.0;
                float sGain = Math.Max(0.75f, Math.Max(0f, Math.Min(1f, slot.VolumePercent / 100f)));
                double pos = 0.0;
                bool markedEmit = false;
                byte[] buf = new byte[bufferFrameCount * wf.BlockAlign];

                while (pos < chirp.Length && slot.LiveChirpActive)
                {
                    uint padding;
                    if (client.GetCurrentPadding(out padding) != 0) break;
                    uint avail = bufferFrameCount > padding ? (bufferFrameCount - padding) : 0;
                    if (avail == 0) { Thread.Sleep(1); continue; }

                    IntPtr ptr;
                    if (render.GetBuffer(avail, out ptr) != 0) break;
                    try
                    {
                        if (!markedEmit)
                        {
                            markedEmit = true;
                            slot.LiveChirpEmitPaddingSec = (double)padding / outRate;
                            Interlocked.Exchange(ref slot.LiveChirpEmitTick, Stopwatch.GetTimestamp());
                        }
                        int n = (int)avail;
                        int needBytes = n * wf.BlockAlign;
                        if (buf.Length < needBytes) buf = new byte[needBytes];
                        int off = 0;
                        for (int i = 0; i < n; i++)
                        {
                            float v = 0f;
                            if (pos < chirp.Length)
                            {
                                v = SampleChirpInterpolated(chirp, pos) * 0.95f * sGain;
                                if (v > 1f) v = 1f; else if (v < -1f) v = -1f;
                                pos += step;
                            }
                            EncodeSampleFrame(buf, ref off, v, v, outChannels, bytesPerSample, isFloat);
                        }
                        Marshal.Copy(buf, 0, ptr, needBytes);
                    }
                    finally
                    {
                        render.ReleaseBuffer(avail, AudioClientBufferFlags.None);
                    }
                }

                for (int w = 0; w < 22; w++)
                {
                    uint drainPad = 0;
                    if (client.GetCurrentPadding(out drainPad) != 0 || drainPad == 0) break;
                    Thread.Sleep(10);
                }
            }
            catch { }
            finally
            {
                slot.LiveChirpActive = false;
                if (raisedVol && epVol != null && hasStereo)
                {
                    try
                    {
                        Guid syncCtx = Guid.Empty;
                        epVol.SetChannelVolumeLevelScalar(0, savedL, ref syncCtx);
                        epVol.SetChannelVolumeLevelScalar(1, savedR, ref syncCtx);
                    }
                    catch { }
                }
                if (client != null) { try { client.Stop(); } catch { } try { client.Reset(); } catch { } }
                if (fmt != IntPtr.Zero) { Marshal.FreeCoTaskMem(fmt); fmt = IntPtr.Zero; }
                if (render != null) { try { Marshal.FinalReleaseComObject(render); } catch { } render = null; }
                if (client != null) { try { Marshal.FinalReleaseComObject(client); } catch { } client = null; }
                if (dev != null) { try { Marshal.FinalReleaseComObject(dev); } catch { } dev = null; }
                if (en != null) { try { Marshal.FinalReleaseComObject(en); } catch { } en = null; }
            }
        }

        /// <summary>
        /// Generates a crisp simultaneous sync pattern every 0.7s:
        /// 1000 Hz short click/beep (30ms) + steady 440 Hz pure sine tone (320ms) at the exact same sample clock.
        /// </summary>
        void TestGeneratorLoop()
        {
            IntPtr mmcss = NativeAudioTiming.EnterProAudio();
            try
            {
                StereoRingBuffer rb = ring;
                const int sr = 48000;
                const int chunk = 240; // 5ms
                float[] bufL = new float[chunk];
                float[] bufR = new float[chunk];

                int cycleFrames = (int)(sr * 0.75);
                int beepEnd = (int)(sr * 0.032);
                int beepFade = (int)(sr * 0.004);
                int toneStart = (int)(sr * 0.10);
                int toneEnd = (int)(sr * 0.48);
                int toneFade = (int)(sr * 0.012);

                long frameIdx = 0;
                // Pre-fill 70ms (> 45ms baseDelayFrames) so all outputs lock cleanly at the exact same sample on frame 0
                for (int c = 0; c < 14; c++)
                {
                    FillTestChunk(bufL, bufR, chunk, ref frameIdx, sr, cycleFrames, beepEnd, beepFade, toneStart, toneEnd, toneFade);
                    rb.WriteFrames(bufL, bufR, chunk);
                }

                Stopwatch sw = Stopwatch.StartNew();

                while (running && testing)
                {
                    long targetFrames = (long)(sw.Elapsed.TotalSeconds * sr) + (14 * chunk);
                    if (frameIdx >= targetFrames)
                    {
                        Thread.Sleep(1);
                        continue;
                    }

                    while (frameIdx < targetFrames && running && testing)
                    {
                        FillTestChunk(bufL, bufR, chunk, ref frameIdx, sr, cycleFrames, beepEnd, beepFade, toneStart, toneEnd, toneFade);
                        rb.WriteFrames(bufL, bufR, chunk);
                    }
                }
            }
            finally
            {
                NativeAudioTiming.LeaveProAudio(mmcss);
            }
        }

        static void FillTestChunk(float[] bufL, float[] bufR, int chunk, ref long frameIdx, int sr,
            int cycleFrames, int beepEnd, int beepFade, int toneStart, int toneEnd, int toneFade)
        {
            for (int i = 0; i < chunk; i++)
            {
                int p = (int)(frameIdx % cycleFrames);
                float s = 0f;

                if (p < beepEnd)
                {
                    float env = 1f;
                    if (p < beepFade) env = 0.5f * (1f - (float)Math.Cos(Math.PI * p / beepFade));
                    else if (p > beepEnd - beepFade) env = 0.5f * (1f - (float)Math.Cos(Math.PI * (beepEnd - p) / beepFade));
                    s = 0.34f * env * (float)Math.Sin(2.0 * Math.PI * 1000.0 * p / sr);
                }
                else if (p >= toneStart && p < toneEnd)
                {
                    int tp = p - toneStart;
                    int tlen = toneEnd - toneStart;
                    float env = 1f;
                    if (tp < toneFade) env = 0.5f * (1f - (float)Math.Cos(Math.PI * tp / toneFade));
                    else if (tp > tlen - toneFade) env = 0.5f * (1f - (float)Math.Cos(Math.PI * (tlen - tp) / toneFade));
                    s = 0.24f * env * (float)Math.Sin(2.0 * Math.PI * 440.0 * tp / sr);
                }

                bufL[i] = s;
                bufR[i] = s;
                frameIdx++;
            }
        }

        void ProcessLoopbackCaptureLoop(uint targetPid)
        {
            IntPtr mmcss = NativeAudioTiming.EnterProAudio();
            StereoRingBuffer rb = ring;
            IAudioClient client = null;
            IAudioCaptureClient capture = null;
            IntPtr fmtPtr = IntPtr.Zero;

            try
            {
                client = AudioDevices.ActivateProcessLoopbackClient(targetPid);
                if (client == null) { ReportError("App audio capture unavailable (requires Windows 10 20348+ / Windows 11)."); return; }

                // Process Loopback requires caller-specified PCM/Float format (48kHz 32-bit IEEE float stereo)
                WaveFormatEx wf = new WaveFormatEx();
                wf.FormatTag = 3; // WAVE_FORMAT_IEEE_FLOAT
                wf.Channels = 2;
                wf.SamplesPerSec = 48000;
                wf.BitsPerSample = 32;
                wf.BlockAlign = 8;
                wf.AvgBytesPerSec = 48000 * 8;
                wf.CbSize = 0;

                fmtPtr = Marshal.AllocHGlobal(Marshal.SizeOf(typeof(WaveFormatEx)));
                Marshal.StructureToPtr(wf, fmtPtr, false);

                int hr = client.Initialize(AudioClientShareMode.Shared, AudioClientStreamFlags.Loopback, 200000, 0, fmtPtr, IntPtr.Zero);
                if (hr != 0) { ReportError("App loopback init failed (0x" + hr.ToString("X8") + ")."); return; }

                Guid iidCap = AudioGuids.IID_IAudioCaptureClient;
                object obj;
                hr = client.GetService(ref iidCap, out obj);
                if (hr != 0 || obj == null) return;
                capture = (IAudioCaptureClient)obj;

                hr = client.Start();
                if (hr != 0) return;

                float[] tmpL = new float[8192];
                float[] tmpR = new float[8192];
                byte[] rawBytes = new byte[65536];

                while (running && !testing)
                {
                    uint packetSize;
                    if (capture.GetNextPacketSize(out packetSize) != 0) break;
                    if (packetSize == 0) { Thread.Sleep(1); continue; }

                    while (packetSize > 0 && running && !testing)
                    {
                        IntPtr dataPtr; uint numFrames; AudioClientBufferFlags bufFlags; ulong dp, qp;
                        if (capture.GetBuffer(out dataPtr, out numFrames, out bufFlags, out dp, out qp) != 0) break;
                        try
                        {
                            int n = (int)numFrames;
                            if (n > 0)
                            {
                                if ((bufFlags & AudioClientBufferFlags.Silent) != 0 || dataPtr == IntPtr.Zero)
                                {
                                    rb.WriteSilence(n);
                                }
                                else
                                {
                                    if (tmpL.Length < n) { tmpL = new float[n]; tmpR = new float[n]; }
                                    int byteCount = n * wf.BlockAlign;
                                    if (rawBytes.Length < byteCount) rawBytes = new byte[byteCount];
                                    Marshal.Copy(dataPtr, rawBytes, 0, byteCount);
                                    DecodeToStereoFloat(rawBytes, n, 2, 4, true, tmpL, tmpR);
                                    rb.WriteFrames(tmpL, tmpR, n);
                                }
                            }
                        }
                        finally { capture.ReleaseBuffer(numFrames); }
                        if (capture.GetNextPacketSize(out packetSize) != 0) break;
                    }
                }
                client.Stop();
            }
            catch (Exception ex)
            {
                if (running) ReportError("App capture error: " + ex.Message);
            }
            finally
            {
                if (fmtPtr != IntPtr.Zero) Marshal.FreeHGlobal(fmtPtr);
                if (capture != null) Marshal.ReleaseComObject(capture);
                if (client != null) Marshal.ReleaseComObject(client);
                NativeAudioTiming.LeaveProAudio(mmcss);
            }
        }

        void CaptureLoop(string deviceId, EDataFlow flow)
        {
            IntPtr mmcss = NativeAudioTiming.EnterProAudio();
            StereoRingBuffer rb = ring;
            IMMDeviceEnumerator en = null;
            IMMDevice dev = null;
            IAudioClient client = null;
            IAudioCaptureClient capture = null;
            IntPtr fmt = IntPtr.Zero;

            try
            {
                en = AudioDevices.CreateEnumerator();
                int hr = en.GetDevice(deviceId, out dev);
                if (hr != 0 || dev == null) { ReportError("Capture device unavailable."); return; }

                Guid iidClient = AudioGuids.IID_IAudioClient;
                object obj;
                hr = dev.Activate(ref iidClient, AudioDevices.CLSCTX_ALL, IntPtr.Zero, out obj);
                if (hr != 0 || obj == null) { ReportError("Could not open capture audio client."); return; }
                client = (IAudioClient)obj;
                obj = null;

                hr = client.GetMixFormat(out fmt);
                if (hr != 0 || fmt == IntPtr.Zero) { ReportError("Could not read capture format."); return; }
                WaveFormatEx wf = (WaveFormatEx)Marshal.PtrToStructure(fmt, typeof(WaveFormatEx));
                bool isFloat = AudioDevices.IsFloatFormat(fmt);
                int channels = Math.Max(1, (int)wf.Channels);
                int bytesPerSample = Math.Max(1, wf.BitsPerSample / 8);

                long defaultPeriod, minPeriod;
                client.GetDevicePeriod(out defaultPeriod, out minPeriod);
                long bufferDuration = Math.Max(200000, defaultPeriod * 2);

                AudioClientStreamFlags flags = flow == EDataFlow.Render
                    ? AudioClientStreamFlags.Loopback
                    : AudioClientStreamFlags.None;

                hr = client.Initialize(AudioClientShareMode.Shared, flags, bufferDuration, 0, fmt, IntPtr.Zero);
                if (hr != 0) { ReportError("WASAPI capture init failed (0x" + hr.ToString("X8") + ")."); return; }

                Guid iidCap = AudioGuids.IID_IAudioCaptureClient;
                hr = client.GetService(ref iidCap, out obj);
                if (hr != 0 || obj == null) { ReportError("Could not get capture service."); return; }
                capture = (IAudioCaptureClient)obj;
                obj = null;

                hr = client.Start();
                if (hr != 0) { ReportError("Could not start capture."); return; }

                float[] tmpL = new float[8192];
                float[] tmpR = new float[8192];
                byte[] rawBytes = new byte[65536];

                while (running && !testing)
                {
                    uint packetSize;
                    if (capture.GetNextPacketSize(out packetSize) != 0) break;

                    if (packetSize == 0)
                    {
                        Thread.Sleep(1); // 1ms precision with timeBeginPeriod(1)
                        continue;
                    }

                    while (packetSize > 0 && running && !testing)
                    {
                        IntPtr dataPtr;
                        uint numFrames;
                        AudioClientBufferFlags bufFlags;
                        ulong devPos, qpcPos;
                        hr = capture.GetBuffer(out dataPtr, out numFrames, out bufFlags, out devPos, out qpcPos);
                        if (hr != 0) break;

                        try
                        {
                            int n = (int)numFrames;
                            if (n > 0)
                            {
                                if ((bufFlags & AudioClientBufferFlags.Silent) != 0 || dataPtr == IntPtr.Zero)
                                {
                                    rb.WriteSilence(n);
                                }
                                else
                                {
                                    if (tmpL.Length < n) { tmpL = new float[n]; tmpR = new float[n]; }
                                    int byteCount = n * wf.BlockAlign;
                                    if (rawBytes.Length < byteCount) rawBytes = new byte[byteCount];
                                    Marshal.Copy(dataPtr, rawBytes, 0, byteCount);
                                    DecodeToStereoFloat(rawBytes, n, channels, bytesPerSample, isFloat, tmpL, tmpR);
                                    rb.WriteFrames(tmpL, tmpR, n);
                                }
                            }
                        }
                        finally
                        {
                            capture.ReleaseBuffer(numFrames);
                        }

                        if (capture.GetNextPacketSize(out packetSize) != 0) break;
                    }
                }

                client.Stop();
            }
            catch (Exception ex)
            {
                if (running) ReportError("Capture error: " + ex.Message);
            }
            finally
            {
                if (client != null) { try { client.Stop(); } catch { } try { client.Reset(); } catch { } }
                if (fmt != IntPtr.Zero) { Marshal.FreeCoTaskMem(fmt); fmt = IntPtr.Zero; }
                if (capture != null) { try { Marshal.FinalReleaseComObject(capture); } catch { } capture = null; }
                if (client != null) { try { Marshal.FinalReleaseComObject(client); } catch { } client = null; }
                if (dev != null) { try { Marshal.FinalReleaseComObject(dev); } catch { } dev = null; }
                if (en != null) { try { Marshal.FinalReleaseComObject(en); } catch { } en = null; }
                NativeAudioTiming.LeaveProAudio(mmcss);
            }
        }

        void MicRelayCaptureLoop(string deviceId)
        {
            IntPtr mmcss = NativeAudioTiming.EnterProAudio();
            StereoRingBuffer rb = micRing;
            IMMDeviceEnumerator en = null;
            IMMDevice dev = null;
            IAudioClient client = null;
            IAudioCaptureClient capture = null;
            IntPtr fmt = IntPtr.Zero;

            try
            {
                en = AudioDevices.CreateEnumerator();
                string targetId = !string.IsNullOrEmpty(deviceId) ? deviceId : AudioDevices.GetDefaultDeviceId(EDataFlow.Capture);
                string resolvedId = targetId;
                if (string.IsNullOrEmpty(targetId) || en.GetDevice(targetId, out dev) != 0 || dev == null)
                {
                    if (!string.IsNullOrEmpty(deviceId))
                    {
                        string defCap = AudioDevices.GetDefaultDeviceId(EDataFlow.Capture);
                        if (!string.IsNullOrEmpty(defCap) && !string.Equals(defCap, targetId, StringComparison.OrdinalIgnoreCase))
                        {
                            if (en.GetDevice(defCap, out dev) == 0 && dev != null)
                                resolvedId = defCap;
                            else
                                dev = null;
                        }
                    }
                    if (dev == null)
                    {
                        ReportError("Live Mic: no active microphone found.");
                        micRunning = false;
                        return;
                    }
                }
                try
                {
                    activeMicDeviceName = null;
                    List<AudioDeviceInfo> caps = AudioDevices.ListDevices(EDataFlow.Capture);
                    foreach (AudioDeviceInfo c in caps)
                    {
                        if (string.Equals(c.Id, resolvedId, StringComparison.OrdinalIgnoreCase))
                        {
                            activeMicDeviceName = c.Name;
                            break;
                        }
                    }
                }
                catch { }

                Guid iidClient = AudioGuids.IID_IAudioClient;
                object obj;
                if (dev.Activate(ref iidClient, AudioDevices.CLSCTX_ALL, IntPtr.Zero, out obj) != 0 || obj == null)
                {
                    ReportError("Live Mic: could not open microphone.");
                    micRunning = false;
                    return;
                }
                client = (IAudioClient)obj;
                obj = null;

                if (client.GetMixFormat(out fmt) != 0 || fmt == IntPtr.Zero)
                {
                    ReportError("Live Mic: could not read mic format.");
                    micRunning = false;
                    return;
                }

                WaveFormatEx wf = (WaveFormatEx)Marshal.PtrToStructure(fmt, typeof(WaveFormatEx));
                int inRate = wf.SamplesPerSec > 0 ? (int)wf.SamplesPerSec : 48000;
                int channels = Math.Max(1, (int)wf.Channels);
                int bytesPerSample = Math.Max(1, wf.BitsPerSample / 8);
                bool isFloat = AudioDevices.IsFloatFormat(fmt);

                int hr = client.Initialize(AudioClientShareMode.Shared, AudioClientStreamFlags.None, 200000, 0, fmt, IntPtr.Zero);
                if (hr != 0)
                {
                    ReportError("Live Mic init failed (0x" + hr.ToString("X8") + ").");
                    micRunning = false;
                    return;
                }

                Guid iidCap = AudioGuids.IID_IAudioCaptureClient;
                if (client.GetService(ref iidCap, out obj) != 0 || obj == null)
                {
                    micRunning = false;
                    return;
                }
                capture = (IAudioCaptureClient)obj;
                obj = null;
                if (client.Start() != 0)
                {
                    micRunning = false;
                    return;
                }

                StereoBiquad micHpf = new StereoBiquad();
                micHpf.SetHighPass(48000, 110.0, 0.707);
                StereoBiquad micLpf = new StereoBiquad();
                micLpf.SetLowPass(48000, 7200.0, 0.707);

                // 4+4 all-pass Hilbert phase splitter for +5 Hz anti-feedback shift
                double[] hilbA = new double[] { 0.6923878, 0.9360654322959, 0.9882295226860, 0.9987488452737 };
                double[] hilbB = new double[] { 0.4021921162426, 0.8561710882420, 0.9722909545651, 0.9952884791278 };
                double[] ax1 = new double[4], ax2 = new double[4], ay1 = new double[4], ay2 = new double[4];
                double[] bx1 = new double[4], bx2 = new double[4], by1 = new double[4], by2 = new double[4];
                double hilbPrevI = 0.0;
                double shiftPhase = 0.0;
                const double shiftStep = 2.0 * Math.PI * 5.0 / 48000.0;

                // 512 ms circular echo-reference energy history (1 bin per ms = 48 samples)
                float[] refHist = new float[512];
                int refIdx = 0;
                int subSample = 0;
                int holdSamples = 0;
                float preAgcInEnv = 0f;
                float preAgcOutEnv = 0f;
                float agcEnv = 0.12f;
                float agcGain = 2.0f;
                float gateGain = 1.0f;
                float duck = 1.0f;

                float[] tmpL = new float[8192];
                float[] tmpR = new float[8192];
                float[] outL = new float[16384];
                float[] outR = new float[16384];
                byte[] rawBytes = new byte[65536];
                double resampPos = 0.0;
                double resampStep = (double)inRate / 48000.0;

                while (micRunning && rb != null)
                {
                    uint packetSize;
                    if (capture.GetNextPacketSize(out packetSize) != 0) break;
                    if (packetSize == 0) { Thread.Sleep(1); continue; }

                    while (packetSize > 0 && micRunning && rb != null)
                    {
                        IntPtr dataPtr;
                        uint numFrames;
                        AudioClientBufferFlags bufFlags;
                        ulong devPos, qpcPos;
                        if (capture.GetBuffer(out dataPtr, out numFrames, out bufFlags, out devPos, out qpcPos) != 0) break;

                        try
                        {
                            int n = (int)numFrames;
                            if (n > 0)
                            {
                                if ((bufFlags & AudioClientBufferFlags.Silent) != 0 || dataPtr == IntPtr.Zero)
                                {
                                    int silentFrames = (inRate == 48000) ? n : Math.Max(1, (int)Math.Round(n * 48000.0 / inRate));
                                    rb.WriteSilence(silentFrames);
                                    micDuckFactor = micDuckFactor * 0.95f + 1.0f * 0.05f;
                                }
                                else
                                {
                                    if (tmpL.Length < n) { tmpL = new float[n]; tmpR = new float[n]; }
                                    int byteCount = n * wf.BlockAlign;
                                    if (rawBytes.Length < byteCount) rawBytes = new byte[byteCount];
                                    Marshal.Copy(dataPtr, rawBytes, 0, byteCount);
                                    DecodeToStereoFloat(rawBytes, n, channels, bytesPerSample, isFloat, tmpL, tmpR);

                                    float[] procL;
                                    float[] procR;
                                    int procCount;
                                    if (inRate == 48000)
                                    {
                                        for (int i = 0; i < n; i++)
                                        {
                                            float m = 0.5f * (tmpL[i] + tmpR[i]);
                                            tmpL[i] = m;
                                            tmpR[i] = m;
                                        }
                                        procL = tmpL;
                                        procR = tmpR;
                                        procCount = n;
                                    }
                                    else
                                    {
                                        int estOut = (int)((n - resampPos) / resampStep) + 4;
                                        if (outL.Length < estOut) { outL = new float[estOut]; outR = new float[estOut]; }
                                        int outCount = 0;
                                        while (resampPos < n - 1 && outCount < outL.Length)
                                        {
                                            int i0 = (int)resampPos;
                                            float frac = (float)(resampPos - i0);
                                            float m0 = 0.5f * (tmpL[i0] + tmpR[i0]);
                                            float m1 = 0.5f * (tmpL[i0 + 1] + tmpR[i0 + 1]);
                                            float m = m0 + (m1 - m0) * frac;
                                            outL[outCount] = m;
                                            outR[outCount] = m;
                                            outCount++;
                                            resampPos += resampStep;
                                        }
                                        resampPos -= n;
                                        if (resampPos < 0) resampPos = 0;
                                        procL = outL;
                                        procR = outR;
                                        procCount = outCount;
                                    }

                                    bool ec = MicEchoCancelEnabled;
                                    for (int i = 0; i < procCount; i++)
                                    {
                                        float l = procL[i];
                                        float r = procR[i];
                                        micHpf.Process(ref l, ref r);
                                        if (ec)
                                        {
                                            micLpf.Process(ref l, ref r);
                                            float absIn = l < 0f ? -l : l;
                                            if (absIn > preAgcInEnv) preAgcInEnv = preAgcInEnv * 0.85f + absIn * 0.15f;
                                            else preAgcInEnv = preAgcInEnv * 0.996f + absIn * 0.004f;

                                            // Hilbert +5 Hz anti-feedback shift
                                            double xi = l;
                                            double xq = l;
                                            for (int s = 0; s < 4; s++)
                                            {
                                                double yi = hilbA[s] * (xi - ay2[s]) + ax2[s];
                                                ax2[s] = ax1[s]; ax1[s] = xi; ay2[s] = ay1[s]; ay1[s] = yi;
                                                xi = yi;

                                                double yq = hilbB[s] * (xq - by2[s]) + bx2[s];
                                                bx2[s] = bx1[s]; bx1[s] = xq; by2[s] = by1[s]; by1[s] = yq;
                                                xq = yq;
                                            }
                                            double iDel = hilbPrevI;
                                            hilbPrevI = xi;
                                            double shifted = iDel * Math.Cos(shiftPhase) - xq * Math.Sin(shiftPhase);
                                            shiftPhase += shiftStep;
                                            if (shiftPhase > Math.PI * 2.0) shiftPhase -= Math.PI * 2.0;

                                            subSample++;
                                            if (subSample >= 48)
                                            {
                                                subSample = 0;
                                                refIdx = (refIdx + 1) & 511;
                                                refHist[refIdx] = preAgcOutEnv;
                                            }

                                            float delayedRef = 0f;
                                            for (int k = 110; k <= 480; k += 4)
                                            {
                                                float h = refHist[(refIdx - k) & 511];
                                                if (h > delayedRef) delayedRef = h;
                                            }

                                            float echoThresh = Math.Max(0.0035f, delayedRef * 0.45f);
                                            if (preAgcInEnv > echoThresh) holdSamples = 6720;
                                            else if (holdSamples > 0) holdSamples--;
                                            bool speaking = (preAgcInEnv > echoThresh) || (holdSamples > 0);

                                            gateGain = speaking ? (gateGain * 0.90f + 1.0f * 0.10f) : (gateGain * 0.9978f + 0.06f * 0.0022f);
                                            duck = speaking ? (duck * 0.994f + 0.55f * 0.006f) : (duck * 0.99985f + 1.0f * 0.00015f);
                                            micDuckFactor = duck;

                                            float preAgcOut = (float)shifted * gateGain;
                                            float absOut = preAgcOut < 0f ? -preAgcOut : preAgcOut;
                                            if (absOut > preAgcOutEnv) preAgcOutEnv = preAgcOutEnv * 0.85f + absOut * 0.15f;
                                            else preAgcOutEnv = preAgcOutEnv * 0.997f + absOut * 0.003f;

                                            if (preAgcInEnv > 0.004f)
                                            {
                                                if (preAgcInEnv > agcEnv) agcEnv = agcEnv * 0.995f + preAgcInEnv * 0.005f;
                                                else agcEnv = agcEnv * 0.9999f + preAgcInEnv * 0.0001f;
                                                float targetAgc = Math.Max(1.0f, Math.Min(3.6f, 0.38f / Math.Max(0.03f, agcEnv)));
                                                agcGain = agcGain * 0.999f + targetAgc * 0.001f;
                                            }

                                            float clean = SoftLimit(preAgcOut * agcGain);
                                            procL[i] = clean;
                                            procR[i] = clean;
                                        }
                                        else
                                        {
                                            micDuckFactor = 1.0f;
                                            float clean = SoftLimit(l * 2.0f);
                                            procL[i] = clean;
                                            procR[i] = clean;
                                        }
                                    }
                                    if (procCount > 0) rb.WriteFrames(procL, procR, procCount);
                                }
                            }
                        }
                        finally
                        {
                            capture.ReleaseBuffer(numFrames);
                        }

                        if (capture.GetNextPacketSize(out packetSize) != 0) break;
                    }
                }

                client.Stop();
            }
            catch (Exception ex)
            {
                if (micRunning) ReportError("Live Mic error: " + ex.Message);
            }
            finally
            {
                micRunning = false;
                activeMicDeviceName = null;
                if (client != null) { try { client.Stop(); } catch { } try { client.Reset(); } catch { } }
                if (fmt != IntPtr.Zero) { Marshal.FreeCoTaskMem(fmt); fmt = IntPtr.Zero; }
                if (capture != null) { try { Marshal.FinalReleaseComObject(capture); } catch { } capture = null; }
                if (client != null) { try { Marshal.FinalReleaseComObject(client); } catch { } client = null; }
                if (dev != null) { try { Marshal.FinalReleaseComObject(dev); } catch { } dev = null; }
                if (en != null) { try { Marshal.FinalReleaseComObject(en); } catch { } en = null; }
                NativeAudioTiming.LeaveProAudio(mmcss);
            }
        }

        void RenderLoop(OutputSlotConfig slot)
        {
            IntPtr mmcss = NativeAudioTiming.EnterProAudio();
            StereoRingBuffer rb = ring;
            IMMDeviceEnumerator en = null;
            IMMDevice dev = null;
            IAudioClient client = null;
            IAudioRenderClient render = null;
            AutoResetEvent audioEvent = null;
            IntPtr fmt = IntPtr.Zero;

            try
            {
                en = AudioDevices.CreateEnumerator();
                int hr = en.GetDevice(slot.DeviceId, out dev);
                if (hr != 0 || dev == null) { ReportError("Output unavailable: " + slot.DeviceName); return; }

                Guid iidClient = AudioGuids.IID_IAudioClient;
                object obj;
                hr = dev.Activate(ref iidClient, AudioDevices.CLSCTX_ALL, IntPtr.Zero, out obj);
                if (hr != 0 || obj == null) { ReportError("Could not open output: " + slot.DeviceName); return; }
                client = (IAudioClient)obj;

                hr = client.GetMixFormat(out fmt);
                if (hr != 0 || fmt == IntPtr.Zero) return;
                WaveFormatEx wf = (WaveFormatEx)Marshal.PtrToStructure(fmt, typeof(WaveFormatEx));
                bool isFloat = AudioDevices.IsFloatFormat(fmt);
                int outChannels = Math.Max(1, (int)wf.Channels);
                int outRate = wf.SamplesPerSec > 0 ? (int)wf.SamplesPerSec : 48000;
                int bytesPerSample = Math.Max(1, wf.BitsPerSample / 8);

                long defaultPeriod, minPeriod;
                client.GetDevicePeriod(out defaultPeriod, out minPeriod);
                if (defaultPeriod <= 0) defaultPeriod = 100000; // 10ms

                // Standard 20ms (2x defaultPeriod) shared-mode EventCallback buffer: required by Bluetooth / AirPods / USB drivers
                long eventBuf = Math.Max(200000, defaultPeriod * 2);
                bool useEvent = false;
                hr = client.Initialize(AudioClientShareMode.Shared, AudioClientStreamFlags.EventCallback, eventBuf, 0, fmt, IntPtr.Zero);
                if (hr == 0)
                {
                    audioEvent = new AutoResetEvent(false);
                    if (client.SetEventHandle(audioEvent.SafeWaitHandle.DangerousGetHandle()) == 0)
                    {
                        useEvent = true;
                    }
                }

                if (!useEvent)
                {
                    Marshal.ReleaseComObject(client);
                    client = null;
                    hr = dev.Activate(ref iidClient, AudioDevices.CLSCTX_ALL, IntPtr.Zero, out obj);
                    if (hr != 0 || obj == null) return;
                    client = (IAudioClient)obj;
                    long pollBuf = Math.Max(300000, defaultPeriod * 3);
                    hr = client.Initialize(AudioClientShareMode.Shared, AudioClientStreamFlags.None, pollBuf, 0, fmt, IntPtr.Zero);
                    if (hr != 0) { ReportError("Output init failed for " + slot.DeviceName + " (0x" + hr.ToString("X8") + ")."); return; }
                }

                uint bufferFrameCount;
                client.GetBufferSize(out bufferFrameCount);

                Guid iidRen = AudioGuids.IID_IAudioRenderClient;
                hr = client.GetService(ref iidRen, out obj);
                if (hr != 0 || obj == null) return;
                render = (IAudioRenderClient)obj;

                // Prime ~10ms of silence before Start() so Bluetooth/AirPods EventCallback triggers immediately
                uint primeFrames = Math.Min(bufferFrameCount, (uint)Math.Max(128, outRate / 100));
                IntPtr initPtr;
                if (primeFrames > 0 && render.GetBuffer(primeFrames, out initPtr) == 0)
                {
                    render.ReleaseBuffer(primeFrames, AudioClientBufferFlags.Silent);
                }

                hr = client.Start();
                if (hr != 0) return;

                double rateRatio = (double)rb.SampleRate / outRate;
                int lastJitterMs = Math.Max(55, Math.Min(220, JitterBufferMs));
                double baseDelayFrames = rb.SampleRate * (lastJitterMs / 1000.0);
                bool locked = false;
                double readPos = 0;
                double avgDrift = 0;
                int snapFade = 0;
                bool micLocked = false;
                double micReadPos = 0;
                bool phoneMicLocked = false;
                double phoneMicReadPos = 0;
                int lastLatencyMs = slot.LatencyMs;
                int lastPreset = -1;
                int lastTone = -1;
                bool lastBoost = false;
                StereoBiquad eqSub = new StereoBiquad();
                StereoBiquad eqMud = new StereoBiquad();
                StereoBiquad eqMid = new StereoBiquad();
                StereoBiquad eqHigh = new StereoBiquad();
                StereoBiquad eqBoostLow = new StereoBiquad();
                StereoBiquad eqBoostHigh = new StereoBiquad();
                StereoBiquad toneLow = new StereoBiquad();
                StereoBiquad toneMid = new StereoBiquad();
                StereoBiquad toneHigh = new StereoBiquad();
                StereoBiquad toneAir = new StereoBiquad();
                float presetPreGain = 1.0f;
                float tonePreGain = 1.0f;
                float stereoWidth = 1.0f;
                bool useEq = false;
                bool useTone = false;
                bool useBoost = false;
                double boostEnv = 0.0;
                double toneEnv = 0.0;
                byte[] outBytes = new byte[bufferFrameCount * wf.BlockAlign];

                while (running)
                {
                    if (useEvent)
                    {
                        audioEvent.WaitOne(20);
                        if (!running) break;
                    }

                    uint padding;
                    hr = client.GetCurrentPadding(out padding);
                    if (hr != 0) break;

                    uint avail = bufferFrameCount > padding ? (bufferFrameCount - padding) : 0;
                    if (avail == 0)
                    {
                        if (!useEvent) Thread.Sleep(1);
                        continue;
                    }

                    bool stale = !testing && (rb.SecondsSinceLastWrite > 0.075);
                    StereoRingBuffer micRb = ActiveMicRing;
                    bool micActiveNow = !testing && micRb != null && micRb.SecondsSinceLastWrite < 0.35 && micRb.WritePosition >= 1600;
                    StereoRingBuffer pMicRb = PhoneMicRing;
                    bool phoneMicActiveNow = !testing && pMicRb != null && pMicRb.SecondsSinceLastWrite < 0.45 && pMicRb.WritePosition >= 1600;
                    if (string.Equals(slot.DeviceId, activeCaptureDeviceId, StringComparison.OrdinalIgnoreCase))
                    {
                        bool nowPlayingOnCap = phoneMicActiveNow && slot.VolumePercent > 0 && masterGain > 0.001f;
                        if (renderLoopOnCapDev != nowPlayingOnCap)
                        {
                            renderLoopOnCapDev = nowPlayingOnCap;
                            RefreshCapturePhoneMicFlag();
                        }
                    }
                    int curJitterMs = Math.Max(55, Math.Min(220, JitterBufferMs));
                    baseDelayFrames = rb.SampleRate * (curJitterMs / 1000.0);
                    if (stale || rb.WritePosition < baseDelayFrames + avail * rateRatio)
                    {
                        float[] silentChirp = slot.LiveChirpActive ? slot.LiveChirp : null;
                        if (silentChirp != null)
                        {
                            IntPtr sPtr;
                            if (render.GetBuffer(avail, out sPtr) == 0)
                            {
                                try
                                {
                                    int nSilent = (int)avail;
                                    int needBytesSilent = nSilent * wf.BlockAlign;
                                    if (outBytes.Length < needBytesSilent) outBytes = new byte[needBytesSilent];
                                    double stepSilent = (outRate > 0) ? ((double)slot.LiveChirpRate / outRate) : 1.0;
                                    if (slot.LiveChirpPos == 0.0)
                                    {
                                        slot.LiveChirpEmitPaddingSec = (double)padding / outRate;
                                        Interlocked.Exchange(ref slot.LiveChirpEmitTick, Stopwatch.GetTimestamp());
                                    }
                                    float sGain = Math.Max(0.75f, Math.Max(0f, Math.Min(1f, slot.VolumePercent / 100f)) * masterGain);
                                    int sOff = 0;
                                    for (int i = 0; i < nSilent; i++)
                                    {
                                        float cVal = 0f;
                                        if (slot.LiveChirpActive)
                                        {
                                            if (slot.LiveChirpPos < silentChirp.Length)
                                            {
                                                cVal = SampleChirpInterpolated(silentChirp, slot.LiveChirpPos) * 0.95f * sGain;
                                                if (cVal > 1f) cVal = 1f; else if (cVal < -1f) cVal = -1f;
                                                slot.LiveChirpPos += stepSilent;
                                            }
                                            else
                                            {
                                                slot.LiveChirpActive = false;
                                            }
                                        }
                                        EncodeSampleFrame(outBytes, ref sOff, cVal, cVal, outChannels, bytesPerSample, isFloat);
                                    }
                                    Marshal.Copy(outBytes, 0, sPtr, needBytesSilent);
                                }
                                finally
                                {
                                    render.ReleaseBuffer(avail, AudioClientBufferFlags.None);
                                }
                            }
                        }
                        else if (micActiveNow || phoneMicActiveNow)
                        {
                            double micStep = 0.0;
                            if (micActiveNow)
                            {
                                double micRateRatio = (double)micRb.SampleRate / outRate;
                                double micTarget = micRb.WritePosition - (micRb.SampleRate * 0.055);
                                double micMax = micRb.WritePosition - (avail * micRateRatio) - 16.0;
                                if (micTarget > micMax) micTarget = micMax;
                                if (micTarget < 0.0) micTarget = 0.0;
                                if (!micLocked || Math.Abs(micTarget - micReadPos) > micRb.SampleRate * 0.150)
                                {
                                    micReadPos = micTarget;
                                    micLocked = true;
                                }
                                micStep = micRateRatio * (1.0 + Math.Max(-0.004, Math.Min(0.004, (micTarget - micReadPos) / (micRb.SampleRate * 0.4))));
                            }
                            else { micLocked = false; }

                            double pMicStep = 0.0;
                            if (phoneMicActiveNow)
                            {
                                double pRatio = (double)pMicRb.SampleRate / outRate;
                                double pTarget = pMicRb.WritePosition - (pMicRb.SampleRate * 0.095);
                                double pMax = pMicRb.WritePosition - (avail * pRatio) - 16.0;
                                if (pTarget > pMax) pTarget = pMax;
                                if (pTarget < 0.0) pTarget = 0.0;
                                if (!phoneMicLocked || Math.Abs(pTarget - phoneMicReadPos) > pMicRb.SampleRate * 0.180)
                                {
                                    phoneMicReadPos = pTarget;
                                    phoneMicLocked = true;
                                }
                                pMicStep = pRatio * (1.0 + Math.Max(-0.003, Math.Min(0.003, (pTarget - phoneMicReadPos) / (pMicRb.SampleRate * 0.5))));
                            }
                            else { phoneMicLocked = false; }

                            IntPtr mPtr;
                            if (render.GetBuffer(avail, out mPtr) == 0)
                            {
                                try
                                {
                                    int nm = (int)avail;
                                    int needBytesMic = nm * wf.BlockAlign;
                                    if (outBytes.Length < needBytesMic) outBytes = new byte[needBytesMic];
                                    float sGain = Math.Max(0f, Math.Min(1f, slot.VolumePercent / 100f)) * masterGain;
                                    bool sameAsActiveMic = IsSamePhysicalAudioDevice(activeMicDeviceName, slot.DeviceName);
                                    bool suppressLocalMic = sameAsActiveMic || (MicEchoCancelEnabled && IsLikelyBuiltInSpeaker(slot));
                                    float localMicScale = suppressLocalMic ? 0.0f : 1.0f;
                                    float mg = Math.Max(0f, Math.Min(1.5f, MicGain)) * localMicScale;
                                    int mOff = 0;
                                    for (int i = 0; i < nm; i++)
                                    {
                                        float mixL = 0f, mixR = 0f;
                                        if (micActiveNow)
                                        {
                                            float mL, mR;
                                            micRb.SampleInterpolated(micReadPos, out mL, out mR);
                                            micReadPos += micStep;
                                            mixL += mL * mg;
                                            mixR += mR * mg;
                                        }
                                        if (phoneMicActiveNow)
                                        {
                                            float pmL, pmR;
                                            pMicRb.SampleInterpolated(phoneMicReadPos, out pmL, out pmR);
                                            phoneMicReadPos += pMicStep;
                                            mixL += pmL * 1.15f;
                                            mixR += pmR * 1.15f;
                                        }
                                        float oL = SoftLimit(mixL) * sGain;
                                        float oR = SoftLimit(mixR) * sGain;
                                        if (oL > 1f) oL = 1f; else if (oL < -1f) oL = -1f;
                                        if (oR > 1f) oR = 1f; else if (oR < -1f) oR = -1f;
                                        EncodeSampleFrame(outBytes, ref mOff, oL, oR, outChannels, bytesPerSample, isFloat);
                                    }
                                    Marshal.Copy(outBytes, 0, mPtr, needBytesMic);
                                }
                                finally
                                {
                                    render.ReleaseBuffer(avail, AudioClientBufferFlags.None);
                                }
                            }
                        }
                        else
                        {
                            micLocked = false;
                            phoneMicLocked = false;
                            IntPtr sPtr;
                            if (render.GetBuffer(avail, out sPtr) == 0)
                                render.ReleaseBuffer(avail, AudioClientBufferFlags.Silent);
                        }
                        locked = false;
                        avgDrift = 0;
                        if (!useEvent) Thread.Sleep(1);
                        continue;
                    }

                    int curLatMs = slot.LatencyMs;
                    double latencyFrames = curLatMs * rb.SampleRate / 1000.0;
                    // Align by actual DAC playback time: the first sample we write now plays at (now + padding/outRate).
                    // Adding (padding * rateRatio) cancels out each device's different WASAPI queue depth!
                    double streamNow = rb.EstimatedWritePositionNow;
                    double targetStartPos = streamNow + (padding * rateRatio) - baseDelayFrames - latencyFrames;
                    // Safety clamp so we never read past WritePosition
                    double maxSafeStart = rb.WritePosition - (avail * rateRatio) - 64.0;
                    if (targetStartPos > maxSafeStart) targetStartPos = maxSafeStart;

                    if (!locked || curLatMs != lastLatencyMs || curJitterMs != lastJitterMs)
                    {
                        readPos = targetStartPos;
                        avgDrift = 0;
                        lastLatencyMs = curLatMs;
                        lastJitterMs = curJitterMs;
                        snapFade = 240;
                        locked = true;
                    }

                    double drift = targetStartPos - readPos;
                    double alpha = slot.IsBluetooth ? 0.025 : 0.06;
                    avgDrift = avgDrift * (1.0 - alpha) + drift * alpha;
                    double step = rateRatio;

                    double snapThresh = rb.SampleRate * ((curJitterMs + 65) / 1000.0);
                    double deadband = Math.Max(24.0, rb.SampleRate * 0.0015);
                    if (Math.Abs(drift) > snapThresh)
                    {
                        readPos = targetStartPos;
                        avgDrift = 0;
                        snapFade = 240;
                    }
                    else if (Math.Abs(avgDrift) > deadband)
                    {
                        double adj = Math.Max(-0.0025, Math.Min(0.0025, avgDrift / (rb.SampleRate * 0.8)));
                        step = rateRatio * (1.0 + adj);
                    }

                    IntPtr destPtr;
                    hr = render.GetBuffer(avail, out destPtr);
                    if (hr != 0) break;

                    try
                    {
                        int n = (int)avail;
                        int needBytes = n * wf.BlockAlign;
                        if (outBytes.Length < needBytes) outBytes = new byte[needBytes];

                        float gain = slot.MutedForSync ? 0f : Math.Max(0f, Math.Min(1f, slot.VolumePercent / 100f));
                        if (!testing) gain *= masterGain;

                        int curPreset = testing ? (int)SoundPreset.Normal : SoundPresetIndex;
                        bool curBoost = !testing && VolumeBoosterEnabled;
                        if (curPreset != lastPreset || curBoost != lastBoost)
                        {
                            lastPreset = curPreset;
                            lastBoost = curBoost;
                            eqSub.Reset();
                            eqMud.Reset();
                            eqMid.Reset();
                            eqHigh.Reset();
                            eqBoostLow.Reset();
                            eqBoostHigh.Reset();

                            if (curPreset == (int)SoundPreset.Music)
                            {
                                // Apple-style full-spectrum musical curve: warm low-end, natural mids, silky open highs
                                eqSub.SetLowShelf(outRate, 110.0, 2.5, 0.65);
                                eqMud.SetPeaking(outRate, 1800.0, 0.5, 0.8);
                                eqMid.SetPeaking(outRate, 4500.0, 0.6, 1.0);
                                eqHigh.SetHighShelf(outRate, 6500.0, 2.8, 0.65);
                                presetPreGain = 0.88f;
                                stereoWidth = 1.12f;
                                useEq = true;
                                useBoost = true;
                            }
                            else if (curPreset == (int)SoundPreset.Movie)
                            {
                                // Clean Cinema: deep bass, clear dialogue, crisp detail with headroom
                                eqSub.SetLowShelf(outRate, 80.0, 3.5, 0.707);
                                eqMud.SetPeaking(outRate, 260.0, 0.9, -1.2);
                                eqMid.SetPeaking(outRate, 2500.0, 0.8, 2.5);
                                eqHigh.SetHighShelf(outRate, 9500.0, 1.5, 0.707);
                                presetPreGain = 0.90f;
                                stereoWidth = 1.12f;
                                useEq = true;
                                useBoost = true;
                            }
                            else
                            {
                                presetPreGain = 1.0f;
                                stereoWidth = 1.0f;
                                useEq = false;
                                useBoost = false;
                            }

                            if (curBoost)
                            {
                                // Clean dynamic Volume Booster (smooth AGC/limiter, no harsh clipping)
                                useBoost = true;
                            }
                        }

                        int curTone = testing ? (int)SlotToneMode.Normal : slot.Tone;
                        if (curTone != lastTone)
                        {
                            lastTone = curTone;
                            toneLow.Reset();
                            toneMid.Reset();
                            toneHigh.Reset();
                            toneAir.Reset();
                            if (curTone == (int)SlotToneMode.Bass)
                            {
                                // Marshall / MacBook style: sub-35Hz rumble guard, deep +6dB bass shelf up to 130Hz,
                                // clean 260Hz mud scoop, smooth natural highs (comfortable loudness, rich bass)
                                toneLow.SetHighPass(outRate, 35.0, 0.707);
                                toneMid.SetLowShelf(outRate, 130.0, 6.0, 0.707);
                                toneHigh.SetPeaking(outRate, 260.0, 1.0, -2.5);
                                toneAir.SetHighShelf(outRate, 4500.0, -0.5, 0.707);
                                tonePreGain = 0.72f;
                                useTone = true;
                            }
                            else if (curTone == (int)SlotToneMode.Treble)
                            {
                                // Crisp & Airy Treble: clean warmth, vocal presence, silky highs
                                toneLow.SetLowShelf(outRate, 140.0, -2.0, 0.707);
                                toneMid.SetPeaking(outRate, 3000.0, 0.75, 2.0);
                                toneHigh.SetHighShelf(outRate, 8500.0, 2.8, 0.707);
                                toneAir.SetPeaking(outRate, 12000.0, 0.9, 1.2);
                                tonePreGain = 0.74f;
                                useTone = true;
                            }
                            else if (curTone == (int)SlotToneMode.Vocal)
                            {
                                // Clear Dialogue / Vocal: tight low-end, forward voice clarity
                                toneLow.SetLowShelf(outRate, 120.0, -2.5, 0.707);
                                toneMid.SetPeaking(outRate, 250.0, 1.0, -1.5);
                                toneHigh.SetPeaking(outRate, 2200.0, 0.75, 3.0);
                                toneAir.SetHighShelf(outRate, 7500.0, 1.5, 0.707);
                                tonePreGain = 0.72f;
                                useTone = true;
                            }
                            else if (curTone == (int)SlotToneMode.Club)
                            {
                                // Club / Party: energetic V-shape punch & sparkle without clipping
                                toneLow.SetHighPass(outRate, 42.0, 0.707);
                                toneMid.SetPeaking(outRate, 95.0, 0.75, 4.0);
                                toneHigh.SetPeaking(outRate, 450.0, 0.8, -1.8);
                                toneAir.SetHighShelf(outRate, 8500.0, 2.8, 0.707);
                                tonePreGain = 0.64f;
                                useTone = true;
                            }
                            else if (curTone == (int)SlotToneMode.Warm)
                            {
                                // Warm / Acoustic: smooth analog fullness without harshness
                                toneLow.SetLowShelf(outRate, 110.0, 2.5, 0.65);
                                toneMid.SetPeaking(outRate, 850.0, 0.7, 1.2);
                                toneHigh.SetPeaking(outRate, 3800.0, 0.8, -1.0);
                                toneAir.SetHighShelf(outRate, 10000.0, 1.2, 0.707);
                                tonePreGain = 0.76f;
                                useTone = true;
                            }
                            else if (curTone == (int)SlotToneMode.Cinema)
                            {
                                // Movie / Cinema: deep sub-bass rumble + crisp dialogue
                                toneLow.SetHighPass(outRate, 38.0, 0.707);
                                toneMid.SetPeaking(outRate, 85.0, 0.75, 3.5);
                                toneHigh.SetPeaking(outRate, 260.0, 0.9, -1.5);
                                toneAir.SetPeaking(outRate, 2500.0, 0.8, 2.5);
                                tonePreGain = 0.68f;
                                useTone = true;
                            }
                            else
                            {
                                tonePreGain = 1.0f;
                                useTone = false;
                            }
                        }

                        float[] liveChirp = slot.LiveChirpActive ? slot.LiveChirp : null;
                        double liveChirpStep = (liveChirp != null && outRate > 0) ? ((double)slot.LiveChirpRate / outRate) : 1.0;
                        if (liveChirp != null && slot.LiveChirpPos == 0.0)
                        {
                            slot.LiveChirpEmitPaddingSec = (double)padding / outRate;
                            Interlocked.Exchange(ref slot.LiveChirpEmitTick, Stopwatch.GetTimestamp());
                        }

                        ChannelMode mode = slot.ChannelMode;
                        int offset = 0;

                        double micStepPlay = 0.0;
                        float micGainPlay = 0.0f;
                        if (micActiveNow)
                        {
                            double micRateRatio = (double)micRb.SampleRate / outRate;
                            double micTarget = micRb.WritePosition - (micRb.SampleRate * 0.055);
                            double micMax = micRb.WritePosition - (avail * micRateRatio) - 16.0;
                            if (micTarget > micMax) micTarget = micMax;
                            if (micTarget < 0.0) micTarget = 0.0;
                            if (!micLocked || Math.Abs(micTarget - micReadPos) > micRb.SampleRate * 0.150)
                            {
                                micReadPos = micTarget;
                                micLocked = true;
                            }
                            micStepPlay = micRateRatio * (1.0 + Math.Max(-0.004, Math.Min(0.004, (micTarget - micReadPos) / (micRb.SampleRate * 0.4))));
                            bool sameAsActiveMicPlay = IsSamePhysicalAudioDevice(activeMicDeviceName, slot.DeviceName);
                            bool suppressLocalMicPlay = sameAsActiveMicPlay || (MicEchoCancelEnabled && IsLikelyBuiltInSpeaker(slot));
                            float localMicScalePlay = suppressLocalMicPlay ? 0.0f : 1.0f;
                            micGainPlay = Math.Max(0f, Math.Min(1.5f, MicGain)) * localMicScalePlay;
                        }
                        else
                        {
                            micLocked = false;
                        }

                        double phoneMicStepPlay = 0.0;
                        if (phoneMicActiveNow)
                        {
                            double pRatio = (double)pMicRb.SampleRate / outRate;
                            double pTarget = pMicRb.WritePosition - (pMicRb.SampleRate * 0.095);
                            double pMax = pMicRb.WritePosition - (avail * pRatio) - 16.0;
                            if (pTarget > pMax) pTarget = pMax;
                            if (pTarget < 0.0) pTarget = 0.0;
                            if (!phoneMicLocked || Math.Abs(pTarget - phoneMicReadPos) > pMicRb.SampleRate * 0.180)
                            {
                                phoneMicReadPos = pTarget;
                                phoneMicLocked = true;
                            }
                            phoneMicStepPlay = pRatio * (1.0 + Math.Max(-0.003, Math.Min(0.003, (pTarget - phoneMicReadPos) / (pMicRb.SampleRate * 0.5))));
                        }
                        else
                        {
                            phoneMicLocked = false;
                        }

                        for (int i = 0; i < n; i++)
                        {
                            float sL, sR;
                            rb.SampleInterpolated(readPos, out sL, out sR);
                            readPos += step;
                            if (snapFade > 0)
                            {
                                float sf = (float)(0.5 * (1.0 - Math.Cos(Math.PI * (240 - snapFade) / 240.0)));
                                sL *= sf;
                                sR *= sf;
                                snapFade--;
                            }

                            float oL, oR;
                            switch (mode)
                            {
                                case ChannelMode.Mono:
                                    float m = (sL + sR) * 0.5f;
                                    oL = m; oR = m;
                                    break;
                                case ChannelMode.Left:
                                    // Take the Left channel and play it on BOTH speakers (L & R) of this device
                                    oL = sL; oR = sL;
                                    break;
                                case ChannelMode.Right:
                                    // Take the Right channel and play it on BOTH speakers (L & R) of this device
                                    oL = sR; oR = sR;
                                    break;
                                default:
                                    oL = sL; oR = sR;
                                    break;
                            }

                            if (useEq)
                            {
                                eqSub.Process(ref oL, ref oR);
                                eqMud.Process(ref oL, ref oR);
                                eqMid.Process(ref oL, ref oR);
                                eqHigh.Process(ref oL, ref oR);
                                if (mode == ChannelMode.Stereo && stereoWidth != 1.0f)
                                {
                                    float mid = 0.5f * (oL + oR);
                                    float side = 0.5f * (oL - oR) * stereoWidth;
                                    oL = mid + side;
                                    oR = mid - side;
                                }
                            }
                            if (useTone)
                            {
                                toneLow.Process(ref oL, ref oR);
                                toneMid.Process(ref oL, ref oR);
                                toneHigh.Process(ref oL, ref oR);
                                toneAir.Process(ref oL, ref oR);
                                oL *= tonePreGain;
                                oR *= tonePreGain;
                                double tPeak = Math.Max(Math.Abs(oL), Math.Abs(oR));
                                if (tPeak > toneEnv)
                                    toneEnv = toneEnv * 0.80 + tPeak * 0.20;
                                else
                                    toneEnv = toneEnv * 0.9993 + tPeak * 0.0007;
                                if (toneEnv > 0.92)
                                {
                                    float lim = (float)(0.92 / toneEnv);
                                    oL *= lim;
                                    oR *= lim;
                                }
                                oL = SoftLimit(oL);
                                oR = SoftLimit(oR);
                            }
                            if (useBoost)
                            {
                                oL *= presetPreGain;
                                oR *= presetPreGain;
                                if (curBoost)
                                {
                                    // Smooth dynamic loudness booster (moderate +2.4dB lift, no harsh clipping)
                                    double peak = Math.Max(Math.Abs(oL), Math.Abs(oR));
                                    if (peak > boostEnv)
                                        boostEnv = boostEnv * 0.85 + peak * 0.15;
                                    else
                                        boostEnv = boostEnv * 0.9994 + peak * 0.0006;
                                    double boostGain = 1.32;
                                    if (boostEnv * boostGain > 0.92)
                                        boostGain = 0.92 / Math.Max(0.01, boostEnv);
                                    oL = SoftLimit((float)(oL * boostGain));
                                    oR = SoftLimit((float)(oR * boostGain));
                                }
                                else
                                {
                                    oL = SoftLimit(oL);
                                    oR = SoftLimit(oR);
                                }
                            }

                            if (testing && slot.MutedForSync)
                            {
                                float d = ((i & 1) == 0) ? 1e-5f : -1e-5f;
                                oL = d; oR = d;
                            }
                            else
                            {
                                if (micActiveNow || phoneMicActiveNow)
                                {
                                    float addL = 0f, addR = 0f;
                                    if (micActiveNow)
                                    {
                                        float mL, mR;
                                        micRb.SampleInterpolated(micReadPos, out mL, out mR);
                                        micReadPos += micStepPlay;
                                        addL += mL * micGainPlay;
                                        addR += mR * micGainPlay;
                                    }
                                    if (phoneMicActiveNow)
                                    {
                                        float pmL, pmR;
                                        pMicRb.SampleInterpolated(phoneMicReadPos, out pmL, out pmR);
                                        phoneMicReadPos += phoneMicStepPlay;
                                        addL += pmL * 1.15f;
                                        addR += pmR * 1.15f;
                                    }
                                    float duck = micActiveNow ? MicDuckFactor : 1.0f;
                                    if (phoneMicActiveNow && duck > 0.65f) duck = 0.65f;
                                    oL = SoftLimit(oL * duck + addL);
                                    oR = SoftLimit(oR * duck + addR);
                                }
                                oL *= gain;
                                oR *= gain;
                            }

                            if (liveChirp != null && slot.LiveChirpActive)
                            {
                                if (slot.LiveChirpPos < liveChirp.Length)
                                {
                                    float cVal = SampleChirpInterpolated(liveChirp, slot.LiveChirpPos) * 0.95f * Math.Max(0.75f, gain);
                                    oL += cVal;
                                    oR += cVal;
                                    slot.LiveChirpPos += liveChirpStep;
                                }
                                else
                                {
                                    slot.LiveChirpActive = false;
                                }
                            }
                            if (oL > 1f) oL = 1f; else if (oL < -1f) oL = -1f;
                            if (oR > 1f) oR = 1f; else if (oR < -1f) oR = -1f;

                            EncodeSampleFrame(outBytes, ref offset, oL, oR, outChannels, bytesPerSample, isFloat);
                        }

                        Marshal.Copy(outBytes, 0, destPtr, needBytes);
                    }
                    finally
                    {
                        render.ReleaseBuffer(avail, AudioClientBufferFlags.None);
                    }
                }

                client.Stop();
            }
            catch (Exception ex)
            {
                if (running) ReportError("Output error (" + slot.DeviceName + "): " + ex.Message);
            }
            finally
            {
                if (string.Equals(slot.DeviceId, activeCaptureDeviceId, StringComparison.OrdinalIgnoreCase))
                {
                    renderLoopOnCapDev = false;
                    RefreshCapturePhoneMicFlag();
                }
                if (audioEvent != null) audioEvent.Close();
                if (fmt != IntPtr.Zero) Marshal.FreeCoTaskMem(fmt);
                if (render != null) Marshal.ReleaseComObject(render);
                if (client != null) Marshal.ReleaseComObject(client);
                if (dev != null) Marshal.ReleaseComObject(dev);
                if (en != null) Marshal.ReleaseComObject(en);
                NativeAudioTiming.LeaveProAudio(mmcss);
            }
        }

        static float SoftLimit(float x)
        {
            float ax = x < 0f ? -x : x;
            if (ax <= 0.92f) return x;
            float excess = ax - 0.92f;
            float limited = 0.92f + 0.075f * (excess / (0.08f + excess));
            return x < 0f ? -limited : limited;
        }

        static void DecodeToStereoFloat(byte[] raw, int frames, int channels, int bytesPerSample, bool isFloat, float[] dstL, float[] dstR)
        {
            int stride = channels * bytesPerSample;
            for (int f = 0; f < frames; f++)
            {
                int baseOff = f * stride;
                float l = ReadOneSample(raw, baseOff, bytesPerSample, isFloat);
                float r = channels > 1 ? ReadOneSample(raw, baseOff + bytesPerSample, bytesPerSample, isFloat) : l;
                dstL[f] = l;
                dstR[f] = r;
            }
        }

        static float ReadOneSample(byte[] buf, int off, int bytesPerSample, bool isFloat)
        {
            if (isFloat && bytesPerSample == 4) return BitConverter.ToSingle(buf, off);
            if (bytesPerSample == 2) return BitConverter.ToInt16(buf, off) / 32768f;
            if (bytesPerSample == 3)
            {
                int v = buf[off] | (buf[off + 1] << 8) | ((sbyte)buf[off + 2] << 16);
                return v / 8388608f;
            }
            if (bytesPerSample == 4) return BitConverter.ToInt32(buf, off) / 2147483648f;
            return 0f;
        }

        [StructLayout(LayoutKind.Explicit)]
        struct FloatBits
        {
            [FieldOffset(0)] public float F;
            [FieldOffset(0)] public int I;
        }

        static void EncodeSampleFrame(byte[] buf, ref int off, float l, float r, int channels, int bytesPerSample, bool isFloat)
        {
            for (int ch = 0; ch < channels; ch++)
            {
                float v;
                if (channels == 1) v = (l + r) * 0.5f;
                else if (ch == 0) v = l;
                else if (ch == 1) v = r;
                else v = 0f;

                if (isFloat && bytesPerSample == 4)
                {
                    FloatBits fb = new FloatBits { F = v };
                    int bits = fb.I;
                    buf[off++] = (byte)(bits & 0xFF);
                    buf[off++] = (byte)((bits >> 8) & 0xFF);
                    buf[off++] = (byte)((bits >> 16) & 0xFF);
                    buf[off++] = (byte)((bits >> 24) & 0xFF);
                }
                else if (bytesPerSample == 2)
                {
                    short s = (short)(v * 32767f);
                    buf[off++] = (byte)(s & 0xFF);
                    buf[off++] = (byte)((s >> 8) & 0xFF);
                }
                else if (bytesPerSample == 3)
                {
                    int iv = (int)(v * 8388607f);
                    buf[off++] = (byte)(iv & 0xFF);
                    buf[off++] = (byte)((iv >> 8) & 0xFF);
                    buf[off++] = (byte)((iv >> 16) & 0xFF);
                }
                else if (bytesPerSample == 4)
                {
                    int iv = (int)(v * 2147483647f);
                    buf[off++] = (byte)(iv & 0xFF);
                    buf[off++] = (byte)((iv >> 8) & 0xFF);
                    buf[off++] = (byte)((iv >> 16) & 0xFF);
                    buf[off++] = (byte)((iv >> 24) & 0xFF);
                }
                else
                {
                    off += bytesPerSample;
                }
            }
        }
    }
}
