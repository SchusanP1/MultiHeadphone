// MultiHeadphone - High-precision Acoustic Auto-Sync ("Sync Audio").
// Streams chirps through the EXACT SAME warm AudioEngine RenderLoop used for real playback
// while recording ONE continuous microphone track, so cold-start delays and clock offsets cancel out completely!
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;

namespace MultiHeadphone
{
    internal sealed class AutoSyncResult
    {
        public bool Success;
        public string Message;
        public int[] DelaysMs;
    }

    internal static class AutoSync
    {
        const int Sr = 48000;
        const double ChirpSec = 0.070;
        const int CorrRate = 12000;

        static volatile bool feedRunning;
        static volatile bool micRunning;

        // Shared chirp trigger read by the 48kHz ring-buffer feeder thread
        static float[] activeChirp;
        static int chirpReadIdx;
        static long lastEmitRingFrame;
        static readonly object chirpLock = new object();

        public static AutoSyncResult MeasureAndCompute(AudioEngine engine, List<OutputSlotConfig> slots, Action<string> progress)
        {
            AutoSyncResult res = new AutoSyncResult();
            if (slots == null || slots.Count < 2)
            {
                res.Message = "Select at least 2 output devices to sync.";
                return res;
            }

            string micId = AudioDevices.GetDefaultDeviceId(EDataFlow.Capture);
            if (string.IsNullOrEmpty(micId))
            {
                res.Message = "No active microphone found for Sync Audio.";
                return res;
            }

            int n = slots.Count;
            int[] savedLatency = new int[n];
            int[] savedVolume = new int[n];
            ChannelMode[] savedChannel = new ChannelMode[n];
            for (int i = 0; i < n; i++)
            {
                savedLatency[i] = slots[i].LatencyMs;
                savedVolume[i] = slots[i].VolumePercent;
                savedChannel[i] = slots[i].ChannelMode;
                slots[i].LatencyMs = 0;
                slots[i].ChannelMode = ChannelMode.Stereo; // put all speakers in Stereo mode for sync
                if (slots[i].VolumePercent < 75) slots[i].VolumePercent = 85; // ensure audible during sync
                slots[i].MutedForSync = true;
            }

            float[] chirp48k = BuildLogChirp(Sr, ChirpSec, 800.0, 4500.0);
            float[] confirmBeep = BuildConfirmBeep(Sr);

            Thread feederThread = null;
            Thread micThread = null;
            List<float> micSamples = new List<float>(Sr * 8);
            int micRate = 48000;
            string micErr = null;
            long micStartRingFrame = 0;
            ManualResetEvent micReady = new ManualResetEvent(false);

            List<SilencedSession> silenced = null;
            try
            {
                if (progress != null) progress("Sync Audio: pausing audio & switching speakers to Stereo...");

                // Silence all other apps' audio sessions (music, YouTube, Spotify) during the sync measurement
                silenced = AudioDevices.SilenceOtherAppSessions();
                Thread.Sleep(250); // let audio & room echo settle completely

                // 1. Start ALL output devices through the exact same AudioEngine RenderLoop
                engine.StartExternalFeed(slots, Sr);
                StereoRingBuffer rb = engine.ActiveRing;
                rb.WriteSilence((int)(Sr * 0.070)); // 70ms pre-fill

                // 2. Start continuous 48kHz ring-buffer feeder (silence + on-demand chirps)
                feedRunning = true;
                activeChirp = null;
                chirpReadIdx = 0;
                feederThread = new Thread(new ThreadStart(delegate { FeederLoop(rb); }));
                feederThread.IsBackground = true;
                feederThread.Priority = ThreadPriority.Highest;
                feederThread.Start();

                // Warm up all speakers for 500ms so they are steady-state locked
                Thread.Sleep(500);

                // 3. Start ONE continuous microphone recording
                micRunning = true;
                micThread = new Thread(new ThreadStart(delegate
                {
                    RecordMicLoop(micId, rb, micSamples, ref micRate, ref micStartRingFrame, ref micErr, micReady);
                }));
                micThread.IsBackground = true;
                micThread.Priority = ThreadPriority.Highest;
                micThread.SetApartmentState(ApartmentState.MTA);
                micThread.Start();

                micReady.WaitOne(1200);
                if (micErr != null)
                {
                    res.Message = micErr;
                    RestoreSlots(slots, savedLatency);
                    return res;
                }

                Thread.Sleep(80);

                // 4. Play 3 interleaved rounds of chirps (one speaker soloed at a time while others stay warm & silent)
                const int rounds = 3;
                long[,] emitFrames = new long[n, rounds];

                for (int r = 0; r < rounds; r++)
                {
                    for (int i = 0; i < n; i++)
                    {
                        char letter = (char)('A' + i);
                        if (progress != null)
                            progress("Sync Audio: measuring " + letter + " (round " + (r + 1) + "/" + rounds + ")...");

                        for (int k = 0; k < n; k++) slots[k].MutedForSync = (k != i);
                        Thread.Sleep(60);

                        emitFrames[i, r] = TriggerChirp(chirp48k);
                        Thread.Sleep(460); // wait for chirp to finish + acoustic decay

                        slots[i].MutedForSync = true;
                        Thread.Sleep(40);
                    }
                }

                // Finish recording tail
                Thread.Sleep(150);
                micRunning = false;
                micThread.Join(1000);
                micThread = null;

                if (micSamples.Count < micRate)
                {
                    res.Message = "Microphone did not capture enough audio.";
                    RestoreSlots(slots, savedLatency);
                    return res;
                }

                // 5. Analyze the SINGLE continuous recording with matched-filter cross-correlation
                if (progress != null) progress("Sync Audio: calculating exact alignment...");
                float[] rec12k = Downsample(micSamples, micRate, CorrRate);
                float[] refChirp = BuildLogChirp(CorrRate, ChirpSec, 800.0, 4500.0);

                double[] medianLagMs = new double[n];
                for (int i = 0; i < n; i++)
                {
                    List<double> lags = new List<double>();
                    for (int r = 0; r < rounds; r++)
                    {
                        double nominalIdx = (emitFrames[i, r] - micStartRingFrame) * ((double)CorrRate / Sr);
                        int sStart = Math.Max(0, (int)Math.Floor(nominalIdx - CorrRate * 0.030));
                        int sEnd = Math.Min(rec12k.Length - refChirp.Length - 1, (int)Math.Ceiling(nominalIdx + CorrRate * 0.450));
                        if (sEnd <= sStart) continue;

                        int bestIdx;
                        double snr;
                        if (FindChirpPeak(rec12k, refChirp, sStart, sEnd, out bestIdx, out snr) && snr >= 3.0)
                        {
                            double lag = (bestIdx - nominalIdx) * (1000.0 / CorrRate);
                            lags.Add(lag);
                        }
                    }

                    if (lags.Count == 0)
                    {
                        res.Message = "Could not clearly hear device " + (char)('A' + i) + ". Turn up volume and try again.";
                        RestoreSlots(slots, savedLatency);
                        return res;
                    }

                    lags.Sort();
                    medianLagMs[i] = lags[lags.Count / 2];
                }

                // 6. Compute relative delays: slowest speaker = 0 ms, faster speakers = (maxLag - ownLag)
                double maxLag = medianLagMs[0];
                for (int i = 1; i < n; i++)
                    if (medianLagMs[i] > maxLag) maxLag = medianLagMs[i];

                res.DelaysMs = new int[n];
                List<string> summary = new List<string>();
                for (int i = 0; i < n; i++)
                {
                    int d = (int)Math.Round(maxLag - medianLagMs[i]);
                    if (d < 0) d = 0;
                    if (d > 500) d = 500;
                    res.DelaysMs[i] = d;
                    slots[i].LatencyMs = d;
                    slots[i].MutedForSync = false;
                    summary.Add(((char)('A' + i)) + "=" + d + "ms");
                }

                // 7. Play ONE simultaneous confirmation beep with the new synced latencies so user hears them locked!
                Thread.Sleep(120);
                TriggerChirp(confirmBeep);
                Thread.Sleep(260);

                res.Success = true;
                res.Message = "Synced! (" + string.Join(", ", summary.ToArray()) + ")";
                return res;
            }
            catch (Exception ex)
            {
                RestoreSlots(slots, savedLatency);
                res.Message = "Sync Audio error: " + ex.Message;
                return res;
            }
            finally
            {
                for (int i = 0; i < slots.Count; i++)
                {
                    slots[i].MutedForSync = false;
                    if (i < savedChannel.Length) slots[i].ChannelMode = savedChannel[i];
                    if (i < savedVolume.Length) slots[i].VolumePercent = savedVolume[i];
                }
                micRunning = false;
                feedRunning = false;
                if (micThread != null) { try { micThread.Join(600); } catch { } }
                if (feederThread != null) { try { feederThread.Join(600); } catch { } }
                engine.Stop();
                AudioDevices.RestoreSilencedSessions(silenced);
                Thread.Sleep(120);
            }
        }

        static void RestoreSlots(List<OutputSlotConfig> slots, int[] saved)
        {
            for (int i = 0; i < Math.Min(slots.Count, saved.Length); i++)
            {
                slots[i].LatencyMs = saved[i];
                slots[i].MutedForSync = false;
            }
        }

        static long TriggerChirp(float[] samples)
        {
            lock (chirpLock)
            {
                activeChirp = samples;
                chirpReadIdx = 0;
                lastEmitRingFrame = -1;
            }
            // Wait until FeederLoop actually starts writing sample 0 into the ring buffer
            for (int w = 0; w < 50; w++)
            {
                long f = Interlocked.Read(ref lastEmitRingFrame);
                if (f >= 0) return f;
                Thread.Sleep(1);
            }
            return Interlocked.Read(ref lastEmitRingFrame);
        }

        static void FeederLoop(StereoRingBuffer rb)
        {
            IntPtr mmcss = NativeAudioTiming.EnterProAudio();
            try
            {
                const int chunk = 240; // 5ms
                float[] bufL = new float[chunk];
                float[] bufR = new float[chunk];
                long pushed = 0;
                Stopwatch sw = Stopwatch.StartNew();

                while (feedRunning)
                {
                    long target = (long)(sw.Elapsed.TotalSeconds * Sr) + (chunk * 8);
                    if (pushed >= target) { Thread.Sleep(1); continue; }

                    while (pushed < target && feedRunning)
                    {
                        lock (chirpLock)
                        {
                            if (activeChirp != null)
                            {
                                if (chirpReadIdx == 0)
                                    Interlocked.Exchange(ref lastEmitRingFrame, rb.WritePosition);

                                for (int i = 0; i < chunk; i++)
                                {
                                    float v = (chirpReadIdx < activeChirp.Length) ? activeChirp[chirpReadIdx++] : 0f;
                                    bufL[i] = v;
                                    bufR[i] = v;
                                }
                                if (chirpReadIdx >= activeChirp.Length) activeChirp = null;
                            }
                            else
                            {
                                Array.Clear(bufL, 0, chunk);
                                Array.Clear(bufR, 0, chunk);
                            }
                        }
                        rb.WriteFrames(bufL, bufR, chunk);
                        pushed += chunk;
                    }
                }
            }
            finally
            {
                NativeAudioTiming.LeaveProAudio(mmcss);
            }
        }

        static void RecordMicLoop(string micId, StereoRingBuffer rb, List<float> dst, ref int micRate,
            ref long micStartRingFrame, ref string err, ManualResetEvent ready)
        {
            IMMDeviceEnumerator en = null;
            IMMDevice dev = null;
            IAudioClient client = null;
            IAudioCaptureClient cap = null;
            IntPtr fmt = IntPtr.Zero;
            try
            {
                en = AudioDevices.CreateEnumerator();
                if (en.GetDevice(micId, out dev) != 0 || dev == null) { err = "Microphone unavailable."; return; }
                Guid iid = AudioGuids.IID_IAudioClient;
                object obj;
                if (dev.Activate(ref iid, AudioDevices.CLSCTX_ALL, IntPtr.Zero, out obj) != 0 || obj == null) { err = "Could not open microphone."; return; }
                client = (IAudioClient)obj;
                if (client.GetMixFormat(out fmt) != 0 || fmt == IntPtr.Zero) { err = "Could not read mic format."; return; }
                WaveFormatEx wf = (WaveFormatEx)Marshal.PtrToStructure(fmt, typeof(WaveFormatEx));
                micRate = wf.SamplesPerSec > 0 ? (int)wf.SamplesPerSec : 48000;
                bool isFloat = AudioDevices.IsFloatFormat(fmt);
                int ch = Math.Max(1, (int)wf.Channels);
                int bps = Math.Max(1, wf.BitsPerSample / 8);

                if (client.Initialize(AudioClientShareMode.Shared, AudioClientStreamFlags.None, 200000, 0, fmt, IntPtr.Zero) != 0)
                {
                    err = "Could not initialize microphone.";
                    return;
                }
                Guid iidCap = AudioGuids.IID_IAudioCaptureClient;
                if (client.GetService(ref iidCap, out obj) != 0 || obj == null) return;
                cap = (IAudioCaptureClient)obj;

                client.Start();
                micStartRingFrame = rb.WritePosition;
                ready.Set();

                byte[] raw = new byte[32768];
                while (micRunning)
                {
                    uint pkt;
                    if (cap.GetNextPacketSize(out pkt) != 0) break;
                    if (pkt == 0) { Thread.Sleep(1); continue; }
                    while (pkt > 0 && micRunning)
                    {
                        IntPtr data; uint frames; AudioClientBufferFlags flags; ulong dp, qp;
                        if (cap.GetBuffer(out data, out frames, out flags, out dp, out qp) != 0) break;
                        try
                        {
                            int count = (int)frames;
                            int bytes = count * wf.BlockAlign;
                            if (raw.Length < bytes) raw = new byte[bytes];
                            bool silent = (flags & AudioClientBufferFlags.Silent) != 0 || data == IntPtr.Zero;
                            if (!silent) Marshal.Copy(data, raw, 0, bytes);
                            int stride = ch * bps;
                            for (int i = 0; i < count; i++)
                                dst.Add(silent ? 0f : ReadSample(raw, i * stride, bps, isFloat));
                        }
                        finally { cap.ReleaseBuffer(frames); }
                        if (cap.GetNextPacketSize(out pkt) != 0) break;
                    }
                }
                client.Stop();
            }
            catch (Exception ex) { err = "Microphone error: " + ex.Message; }
            finally
            {
                ready.Set();
                if (fmt != IntPtr.Zero) Marshal.FreeCoTaskMem(fmt);
                if (cap != null) Marshal.ReleaseComObject(cap);
                if (client != null) Marshal.ReleaseComObject(client);
                if (dev != null) Marshal.ReleaseComObject(dev);
                if (en != null) Marshal.ReleaseComObject(en);
            }
        }

        static bool FindChirpPeak(float[] rec, float[] refChirp, int start, int end, out int bestIdx, out double snr)
        {
            bestIdx = start;
            double best = 0;
            double sum = 0;
            int cnt = 0;

            for (int i = start; i <= end; i += 2)
            {
                double dot = 0;
                for (int j = 0; j < refChirp.Length; j++) dot += rec[i + j] * refChirp[j];
                double a = Math.Abs(dot);
                sum += a;
                cnt++;
                if (a > best) { best = a; bestIdx = i; }
            }

            int f0 = Math.Max(start, bestIdx - 4);
            int f1 = Math.Min(end, bestIdx + 4);
            for (int i = f0; i <= f1; i++)
            {
                double dot = 0;
                for (int j = 0; j < refChirp.Length; j++) dot += rec[i + j] * refChirp[j];
                double a = Math.Abs(dot);
                if (a > best) { best = a; bestIdx = i; }
            }

            double avg = cnt > 0 ? (sum / cnt) : 0;
            snr = avg > 1e-8 ? (best / avg) : 0;
            return snr > 0;
        }

        static float[] BuildLogChirp(int sr, double sec, double f0, double f1)
        {
            int len = (int)(sr * sec);
            float[] arr = new float[len];
            double k = Math.Pow(f1 / f0, 1.0 / sec);
            double lnK = Math.Log(k);
            for (int i = 0; i < len; i++)
            {
                double t = (double)i / sr;
                double phase = 2.0 * Math.PI * f0 * (Math.Pow(k, t) - 1.0) / lnK;
                double win = 0.5 * (1.0 - Math.Cos(2.0 * Math.PI * i / (len - 1)));
                arr[i] = (float)(0.55 * win * Math.Sin(phase));
            }
            return arr;
        }

        static float[] BuildConfirmBeep(int sr)
        {
            int len = (int)(sr * 0.12);
            float[] arr = new float[len];
            for (int i = 0; i < len; i++)
            {
                double win = 0.5 * (1.0 - Math.Cos(2.0 * Math.PI * i / (len - 1)));
                arr[i] = (float)(0.30 * win * Math.Sin(2.0 * Math.PI * 880.0 * i / sr));
            }
            return arr;
        }

        static float[] Downsample(List<float> src, int inRate, int outRate)
        {
            double ratio = (double)inRate / outRate;
            int outLen = (int)(src.Count / ratio);
            float[] dst = new float[outLen];
            for (int i = 0; i < outLen; i++)
            {
                double p = i * ratio;
                int i0 = (int)p;
                int i1 = Math.Min(src.Count - 1, i0 + 1);
                float f = (float)(p - i0);
                dst[i] = src[i0] + (src[i1] - src[i0]) * f;
            }
            return dst;
        }

        static float ReadSample(byte[] buf, int off, int bps, bool isFloat)
        {
            if (isFloat && bps == 4) return BitConverter.ToSingle(buf, off);
            if (bps == 2) return BitConverter.ToInt16(buf, off) / 32768f;
            if (bps == 3) return (buf[off] | (buf[off + 1] << 8) | ((sbyte)buf[off + 2] << 16)) / 8388608f;
            if (bps == 4) return BitConverter.ToInt32(buf, off) / 2147483648f;
            return 0f;
        }
    }
}
