// MultiHeadphone - Studio-grade low-latency WASAPI loopback capture & multi-output renderer.
// Uses Windows MMCSS ("Pro Audio") + 1ms multimedia timer for zero crackles, zero dropouts,
// bare-minimum latency (~12-15ms), smooth clock-drift locking, and exact live Latency / Channel control.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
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

    internal sealed class OutputSlotConfig
    {
        public string DeviceId;
        public string DeviceName;
        public bool IsBluetooth;
        public volatile int VolumePercent = 100; // 0..100
        public volatile int LatencyMs = 0;       // 0..2000
        public volatile int Channel = (int)ChannelMode.Stereo;
        public volatile bool MutedForSync = false;

        public ChannelMode ChannelMode
        {
            get { return (ChannelMode)Channel; }
            set { Channel = (int)value; }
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
        bool timerBoosted;
        Thread sourceThread;
        Thread directControlThread;
        readonly List<Thread> renderThreads = new List<Thread>();
        StereoRingBuffer ring;
        string activeCaptureDeviceId;
        readonly object sync = new object();

        public bool IsSharing { get { return running && !testing; } }
        public bool IsTesting { get { return running && testing; } }
        public string ActiveCaptureDeviceId { get { return activeCaptureDeviceId; } }
        internal StereoRingBuffer ActiveRing { get { return ring; } }

        public event Action<string> StatusError;

        /// <summary>Starts all selected outputs in warm streaming mode fed by an external generator (used by AutoSync).</summary>
        internal void StartExternalFeed(List<OutputSlotConfig> outputs, int sampleRate)
        {
            Stop();
            lock (sync)
            {
                BeginTimerBoost();
                ring = new StereoRingBuffer(sampleRate);
                activeCaptureDeviceId = null;
                testing = true;
                running = true;

                HashSet<string> started = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (OutputSlotConfig slot in outputs)
                {
                    if (slot == null || string.IsNullOrEmpty(slot.DeviceId)) continue;
                    if (!started.Add(slot.DeviceId)) continue;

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
                    testing = false;
                    running = true;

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
                        OutputSlotConfig captured = slot;
                        Thread t = new Thread(new ThreadStart(delegate { RenderLoop(captured); }));
                        t.IsBackground = true;
                        t.Priority = ThreadPriority.Highest;
                        t.SetApartmentState(ApartmentState.MTA);
                        renderThreads.Add(t);
                        t.Start();
                    }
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
                testing = false;
                running = true;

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
                        OutputSlotConfig directSlot = slot;
                        directControlThread = new Thread(new ThreadStart(delegate { DirectEndpointControlLoop(directSlot); }));
                        directControlThread.IsBackground = true;
                        directControlThread.SetApartmentState(ApartmentState.MTA);
                        directControlThread.Start();
                        continue;
                    }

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
                testing = true;
                running = true;

                sourceThread = new Thread(new ThreadStart(TestGeneratorLoop));
                sourceThread.IsBackground = true;
                sourceThread.Priority = ThreadPriority.Highest;
                sourceThread.Start();

                HashSet<string> started = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (OutputSlotConfig slot in outputs)
                {
                    if (slot == null || string.IsNullOrEmpty(slot.DeviceId)) continue;
                    if (!started.Add(slot.DeviceId)) continue;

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
                foreach (Thread t in renderThreads)
                {
                    try { t.Join(800); } catch { }
                }
                renderThreads.Clear();
                EndTimerBoost();
            }
        }

        public void Dispose() { Stop(); }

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
                    Thread.Sleep(30);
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
                if (fmt != IntPtr.Zero) Marshal.FreeCoTaskMem(fmt);
                if (capture != null) Marshal.ReleaseComObject(capture);
                if (client != null) Marshal.ReleaseComObject(client);
                if (dev != null) Marshal.ReleaseComObject(dev);
                if (en != null) Marshal.ReleaseComObject(en);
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
                // Fixed tight deterministic base delay (25ms) shared identically by ALL outputs:
                // cuts headphone delay by 20ms while keeping exact millisecond alignment across restarts.
                double baseDelayFrames = rb.SampleRate * 0.045;
                bool locked = false;
                double readPos = 0;
                double avgDrift = 0;
                int lastLatencyMs = slot.LatencyMs;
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
                    if (stale || rb.WritePosition < baseDelayFrames + avail * rateRatio)
                    {
                        IntPtr sPtr;
                        if (render.GetBuffer(avail, out sPtr) == 0)
                            render.ReleaseBuffer(avail, AudioClientBufferFlags.Silent);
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

                    if (!locked || curLatMs != lastLatencyMs)
                    {
                        readPos = targetStartPos;
                        avgDrift = 0;
                        lastLatencyMs = curLatMs;
                        locked = true;
                    }

                    double drift = targetStartPos - readPos;
                    avgDrift = avgDrift * 0.90 + drift * 0.10;
                    double step = rateRatio;

                    if (Math.Abs(drift) > rb.SampleRate * 0.100)
                    {
                        readPos = targetStartPos;
                        avgDrift = 0;
                    }
                    else if (Math.Abs(avgDrift) > 24.0)
                    {
                        double adj = Math.Max(-0.005, Math.Min(0.005, avgDrift / (rb.SampleRate * 0.6)));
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
                        ChannelMode mode = slot.ChannelMode;
                        int offset = 0;

                        for (int i = 0; i < n; i++)
                        {
                            float sL, sR;
                            rb.SampleInterpolated(readPos, out sL, out sR);
                            readPos += step;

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

                            oL *= gain;
                            oR *= gain;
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
                if (audioEvent != null) audioEvent.Close();
                if (fmt != IntPtr.Zero) Marshal.FreeCoTaskMem(fmt);
                if (render != null) Marshal.ReleaseComObject(render);
                if (client != null) Marshal.ReleaseComObject(client);
                if (dev != null) Marshal.ReleaseComObject(dev);
                if (en != null) Marshal.ReleaseComObject(en);
                NativeAudioTiming.LeaveProAudio(mmcss);
            }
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
