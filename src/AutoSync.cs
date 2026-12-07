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
        const double ChirpSec = 0.120;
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
            List<OutputSlotConfig> activeSlots = new List<OutputSlotConfig>();
            List<int> origIndices = new List<int>();
            if (slots != null)
            {
                for (int i = 0; i < slots.Count; i++)
                {
                    if (slots[i] != null && !string.IsNullOrEmpty(slots[i].DeviceId))
                    {
                        activeSlots.Add(slots[i]);
                        origIndices.Add(i);
                    }
                }
            }
            if (activeSlots.Count < 2)
            {
                res.Message = "Select at least 2 output devices to sync.";
                return res;
            }

            string micId = SelectSyncMicrophoneId();
            if (string.IsNullOrEmpty(micId))
            {
                res.Message = "No active microphone found for Sync Audio.";
                return res;
            }

            int n = activeSlots.Count;
            int[] savedLatency = new int[n];
            int[] savedVolume = new int[n];
            ChannelMode[] savedChannel = new ChannelMode[n];
            for (int i = 0; i < n; i++)
            {
                savedLatency[i] = activeSlots[i].LatencyMs;
                savedVolume[i] = activeSlots[i].VolumePercent;
                savedChannel[i] = activeSlots[i].ChannelMode;
                activeSlots[i].LatencyMs = 0;
                activeSlots[i].ChannelMode = ChannelMode.Stereo; // put all speakers in Stereo mode for sync
                activeSlots[i].VolumePercent = 100; // maximize audibility for quiet wired headphones during sync
                activeSlots[i].MutedForSync = true;
            }

            float[] chirp48k = BuildLogChirp(Sr, ChirpSec, 500.0, 3200.0);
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
                engine.StartExternalFeed(activeSlots, Sr);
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

                micReady.WaitOne(2500);
                if (micErr != null)
                {
                    res.Message = micErr;
                    RestoreSlots(activeSlots, savedLatency);
                    return res;
                }

                Thread.Sleep(80);

                // 4. Play 4 interleaved rounds of chirps (one speaker soloed at a time while others stay warm & silent)
                const int rounds = 4;
                long[,] emitFrames = new long[n, rounds];

                for (int r = 0; r < rounds; r++)
                {
                    for (int i = 0; i < n; i++)
                    {
                        char letter = (char)('A' + origIndices[i]);
                        if (progress != null)
                            progress("Sync Audio: measuring " + letter + " (round " + (r + 1) + "/" + rounds + ")...");

                        for (int k = 0; k < n; k++) activeSlots[k].MutedForSync = (k != i);
                        Thread.Sleep(150); // allow Bluetooth A2DP fade-in / wake-up before chirp

                        emitFrames[i, r] = TriggerChirp(chirp48k);
                        Thread.Sleep(780); // wait for chirp to finish + high-latency Bluetooth + acoustic decay

                        activeSlots[i].MutedForSync = true;
                        Thread.Sleep(40);
                    }
                }

                // Finish recording tail
                Thread.Sleep(220);
                micRunning = false;
                micThread.Join(1000);
                micThread = null;

                if (micSamples.Count < micRate)
                {
                    res.Message = "Microphone did not capture enough audio.";
                    RestoreSlots(activeSlots, savedLatency);
                    return res;
                }

                // 5. Analyze the SINGLE continuous recording with normalized matched-filter cross-correlation
                if (progress != null) progress("Sync Audio: calculating exact alignment...");
                float[] rec12k = HighPass(Downsample(micSamples, micRate, CorrRate));
                float[] refChirp = HighPass(BuildLogChirp(CorrRate, ChirpSec, 500.0, 3200.0));
                double refEnergy = 0;
                for (int j = 0; j < refChirp.Length; j++) refEnergy += refChirp[j] * refChirp[j];

                double[] medianLagMs = new double[n];
                for (int i = 0; i < n; i++)
                {
                    List<double> lags = new List<double>();
                    for (int r = 0; r < rounds; r++)
                    {
                        double nominalIdx = (emitFrames[i, r] - micStartRingFrame) * ((double)CorrRate / Sr);
                        int sStart = Math.Max(0, (int)Math.Floor(nominalIdx + CorrRate * 0.020));
                        int sEnd = Math.Min(rec12k.Length - refChirp.Length - 1, (int)Math.Ceiling(nominalIdx + CorrRate * 0.750));
                        if (sEnd <= sStart) continue;

                        int bestIdx;
                        double snr;
                        double ncc;
                        if (FindChirpPeak(rec12k, refChirp, refEnergy, sStart, sEnd, out bestIdx, out snr, out ncc)
                            && ((ncc >= 0.18 && snr >= 1.8) || (ncc >= 0.12 && snr >= 2.3)))
                        {
                            double lag = (bestIdx - nominalIdx) * (1000.0 / CorrRate);
                            lags.Add(lag);
                        }
                    }

                    if (lags.Count == 0)
                    {
                        res.Message = "Could not clearly hear device " + (char)('A' + origIndices[i]) + ". Hold it closer to mic and try again.";
                        RestoreSlots(activeSlots, savedLatency);
                        return res;
                    }

                    // Pick the tightest cluster of lags within 25ms so an outlier round never skews sync
                    lags.Sort();
                    List<double> bestCluster = new List<double>();
                    for (int a = 0; a < lags.Count; a++)
                    {
                        List<double> cur = new List<double>();
                        for (int b = 0; b < lags.Count; b++)
                        {
                            if (Math.Abs(lags[b] - lags[a]) <= 25.0) cur.Add(lags[b]);
                        }
                        if (cur.Count > bestCluster.Count) bestCluster = cur;
                    }
                    if (lags.Count >= 2 && bestCluster.Count < 2)
                    {
                        res.Message = "Inconsistent sync reading on device " + (char)('A' + origIndices[i]) + ". Hold it closer to mic and try again.";
                        RestoreSlots(activeSlots, savedLatency);
                        return res;
                    }
                    bestCluster.Sort();
                    medianLagMs[i] = bestCluster[bestCluster.Count / 2];
                }

                // 6. Compute relative delays: slowest speaker = 0 ms, faster speakers = (maxLag - ownLag)
                double maxLag = medianLagMs[0];
                for (int i = 1; i < n; i++)
                    if (medianLagMs[i] > maxLag) maxLag = medianLagMs[i];

                res.DelaysMs = new int[slots.Count];
                List<string> summary = new List<string>();
                for (int i = 0; i < n; i++)
                {
                    int d = (int)Math.Round(maxLag - medianLagMs[i]);
                    if (d < 0) d = 0;
                    if (d > 1000) d = 1000;
                    res.DelaysMs[origIndices[i]] = d;
                    activeSlots[i].LatencyMs = d;
                    activeSlots[i].MutedForSync = false;
                    summary.Add(((char)('A' + origIndices[i])) + "=" + d + "ms");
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
                RestoreSlots(activeSlots, savedLatency);
                res.Message = "Sync Audio error: " + ex.Message;
                return res;
            }
            finally
            {
                for (int i = 0; i < activeSlots.Count; i++)
                {
                    activeSlots[i].MutedForSync = false;
                    if (i < savedChannel.Length) activeSlots[i].ChannelMode = savedChannel[i];
                    if (i < savedVolume.Length) activeSlots[i].VolumePercent = savedVolume[i];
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
                                // Tiny inaudible dither keeps Bluetooth A2DP DACs awake between chirps
                                for (int i = 0; i < chunk; i++)
                                {
                                    float d = ((i & 1) == 0) ? 3e-6f : -3e-6f;
                                    bufL[i] = d;
                                    bufR[i] = d;
                                }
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
                            int stride = Math.Max(ch * bps, (int)wf.BlockAlign);
                            for (int i = 0; i < count; i++)
                            {
                                if (silent) { dst.Add(0f); continue; }
                                float sumCh = 0f;
                                int frameOff = i * stride;
                                for (int c = 0; c < ch; c++)
                                    sumCh += ReadSample(raw, frameOff + c * bps, bps, isFloat);
                                dst.Add(sumCh / ch);
                            }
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

        static string SelectSyncMicrophoneId()
        {
            string defId = AudioDevices.GetDefaultDeviceId(EDataFlow.Capture);
            try
            {
                List<AudioDeviceInfo> mics = AudioDevices.ListDevices(EDataFlow.Capture);
                AudioDeviceInfo defMic = null;
                foreach (AudioDeviceInfo m in mics)
                {
                    if (string.Equals(m.Id, defId, StringComparison.OrdinalIgnoreCase)) { defMic = m; break; }
                }
                bool defIsBt = defMic != null && (defMic.IsBluetooth ||
                    (defMic.Name != null && defMic.Name.IndexOf("Hands-Free", StringComparison.OrdinalIgnoreCase) >= 0));
                if (defIsBt)
                {
                    foreach (AudioDeviceInfo m in mics)
                    {
                        bool isBt = m.IsBluetooth ||
                            (m.Name != null && m.Name.IndexOf("Hands-Free", StringComparison.OrdinalIgnoreCase) >= 0);
                        if (!isBt) return m.Id;
                    }
                }
            }
            catch { }
            return defId;
        }

        static float[] HighPass(float[] src)
        {
            float[] dst = new float[src.Length];
            float prev = 0f;
            for (int i = 0; i < src.Length; i++)
            {
                dst[i] = src[i] - 0.95f * prev;
                prev = src[i];
            }
            return dst;
        }

        static bool FindChirpPeak(float[] rec, float[] refChirp, double refEnergy, int start, int end,
            out int bestIdx, out double snr, out double bestNcc)
        {
            bestIdx = start;
            bestNcc = 0;
            double best = 0;
            int step = 2;
            int len = (end - start) / step + 1;
            double[] mags = new double[len];

            int k = 0;
            for (int i = start; i <= end; i += step)
            {
                double dot = 0;
                double winEnergy = 0;
                for (int j = 0; j < refChirp.Length; j++)
                {
                    float s = rec[i + j];
                    dot += s * refChirp[j];
                    winEnergy += s * s;
                }
                double denom = Math.Sqrt(winEnergy * refEnergy + 1e-12);
                double ncc = Math.Abs(dot) / denom;
                mags[k++] = ncc;
                if (ncc > best) { best = ncc; bestIdx = i; }
            }

            int f0 = Math.Max(start, bestIdx - 4);
            int f1 = Math.Min(end, bestIdx + 4);
            for (int i = f0; i <= f1; i++)
            {
                double dot = 0;
                double winEnergy = 0;
                for (int j = 0; j < refChirp.Length; j++)
                {
                    float s = rec[i + j];
                    dot += s * refChirp[j];
                    winEnergy += s * s;
                }
                double denom = Math.Sqrt(winEnergy * refEnergy + 1e-12);
                double ncc = Math.Abs(dot) / denom;
                if (ncc > best) { best = ncc; bestIdx = i; }
            }

            bestNcc = best;
            // Compute noise floor excluding +/-20ms around the peak
            int guard = (int)(CorrRate * 0.020);
            double noiseSum = 0;
            int noiseCnt = 0;
            for (int idx = 0; idx < k; idx++)
            {
                int pos = start + idx * step;
                if (Math.Abs(pos - bestIdx) > guard)
                {
                    noiseSum += mags[idx];
                    noiseCnt++;
                }
            }
            double avg = noiseCnt > 0 ? (noiseSum / noiseCnt) : 0;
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
                arr[i] = (float)(0.85 * win * Math.Sin(phase));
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
