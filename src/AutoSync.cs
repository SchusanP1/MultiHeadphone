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
        const double ChirpSec = 0.035;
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
                if (activeSlots[i].VolumePercent < 50) activeSlots[i].VolumePercent = 50; // keep quiet & comfortable during sync
                activeSlots[i].MutedForSync = true;
            }

            const double ultraChirpSec = 0.100;
            const double ultraF0 = 17200.0;
            const double ultraF1 = 19000.0;
            float[] chirp48k = BuildLogChirp(Sr, ultraChirpSec, ultraF0, ultraF1);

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
                long micStartTick = 0;
                micThread = new Thread(new ThreadStart(delegate
                {
                    RecordMicLoop(micId, rb, micSamples, ref micRate, ref micStartRingFrame, ref micStartTick, ref micErr, micReady);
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
                if (micRate < 40000)
                {
                    res.Message = "Microphone sample rate too low for ultrasonic sync.";
                    RestoreSlots(activeSlots, savedLatency);
                    return res;
                }

                // 5. Analyze the SINGLE continuous recording at full micRate with 16.0 kHz high-pass filter
                if (progress != null) progress("Sync Audio: calculating exact alignment...");
                float[] recFull = BiquadHighPass2(micSamples.ToArray(), micRate, 16000.0);
                float[] refSin, refCos;
                BuildLogChirpPair(micRate, ultraChirpSec, ultraF0, ultraF1, 0.16, out refSin, out refCos);
                refSin = BiquadHighPass2(refSin, micRate, 16000.0);
                refCos = BiquadHighPass2(refCos, micRate, 16000.0);
                double refEnergy = 0;
                for (int j = 0; j < refSin.Length; j++) refEnergy += refSin[j] * refSin[j];

                double[] medianLagMs = new double[n];
                for (int i = 0; i < n; i++)
                {
                    List<double> lags = new List<double>();
                    for (int r = 0; r < rounds; r++)
                    {
                        double nominalIdx = (emitFrames[i, r] - micStartRingFrame) * ((double)micRate / Sr);
                        int sStart = Math.Max(0, (int)Math.Floor(nominalIdx + micRate * 0.020));
                        int sEnd = Math.Min(recFull.Length - refSin.Length - 1, (int)Math.Ceiling(nominalIdx + micRate * 0.750));
                        if (sEnd <= sStart) continue;

                        double bestIdx;
                        double snr;
                        double ncc;
                        if (FindChirpPeakAnalytic(recFull, refSin, refCos, refEnergy, sStart, sEnd, micRate, out bestIdx, out snr, out ncc)
                            && ((ncc >= 0.14 && snr >= 1.6) || (ncc >= 0.10 && snr >= 2.0)))
                        {
                            double lag = (bestIdx - nominalIdx) * (1000.0 / micRate);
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
                if (micThread != null) { try { micThread.Join(1500); } catch { } }
                if (feederThread != null) { try { feederThread.Join(600); } catch { } }
                try { GC.Collect(); GC.WaitForPendingFinalizers(); } catch { }
                engine.Stop();
                AudioDevices.RestoreSilencedSessions(silenced);
                Thread.Sleep(120);
            }
        }

        /// <summary>
        /// Fast (~2.5s), inaudible ultrasonic acoustic alignment WHILE music continues playing uninterrupted.
        /// Uses pure 17.2-19.0 kHz ultrasonic sweeps with smooth 120ms Hann envelope so it stays silent to human ears
        /// while remaining cleanly detectable across laptop speakers/mics and Bluetooth codecs.
        /// </summary>
        public static AutoSyncResult MeasureLiveFast(AudioEngine engine, List<OutputSlotConfig> slots, Action<string> progress)
        {
            return MeasureLiveInBackground(engine, slots, progress);
        }

        public static AutoSyncResult MeasureLiveInBackground(AudioEngine engine, List<OutputSlotConfig> slots, Action<string> progress)
        {
            AutoSyncResult res = new AutoSyncResult();
            if (engine == null || !engine.IsSharing)
            {
                res.Message = "Audio sharing is not active.";
                return res;
            }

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
                res.Message = "No active microphone found for Auto-Sync.";
                return res;
            }

            int n = activeSlots.Count;
            double[] finalLag;
            bool[] finalDet;
            string err1;
            if (progress != null) progress("Syncing (ultrasonic, music keeps playing)...");
            MeasureLiveBand(engine, activeSlots, micId, 17200.0, 19000.0, 16000.0, 0.42, out finalLag, out finalDet, out err1);
            if (!string.IsNullOrEmpty(err1))
            {
                res.Message = err1;
                return res;
            }

            int detCount = 0;
            List<string> missingLetters = new List<string>();
            for (int i = 0; i < n; i++)
            {
                if (finalDet[i]) detCount++;
                else missingLetters.Add(((char)('A' + origIndices[i])).ToString());
            }

            string bandTag = "Ultrasonic";
            if (missingLetters.Count > 0)
            {
                if (progress != null) progress("Retrying sync for Bluetooth/high-air (" + string.Join(",", missingLetters.ToArray()) + ")...");
                double[] lag2;
                bool[] det2;
                string err2;
                MeasureLiveBand(engine, activeSlots, micId, 14800.0, 16300.0, 13800.0, 0.24, out lag2, out det2, out err2);
                if (string.IsNullOrEmpty(err2))
                {
                    int detCount2 = 0;
                    for (int i = 0; i < n; i++) if (det2[i]) detCount2++;
                    if (detCount2 > detCount || (detCount2 == detCount && detCount2 >= 2 && detCount < 2))
                    {
                        finalLag = lag2;
                        finalDet = det2;
                        detCount = detCount2;
                        bandTag = "High-Air";
                    }
                }
            }

            if (detCount < 2)
            {
                string firstMissing = missingLetters.Count > 0 ? missingLetters[0] : "A";
                res.Message = "Auto-Sync skipped (could not hear sync on device " + firstMissing + ").";
                return res;
            }

            double maxLag = double.MinValue;
            for (int i = 0; i < n; i++)
            {
                if (finalDet[i] && finalLag[i] > maxLag) maxLag = finalLag[i];
            }

            res.DelaysMs = new int[slots.Count];
            for (int i = 0; i < slots.Count; i++)
            {
                res.DelaysMs[i] = slots[i] != null ? slots[i].LatencyMs : 0;
            }

            List<string> summary = new List<string>();
            List<string> skipped = new List<string>();
            for (int i = 0; i < n; i++)
            {
                char letter = (char)('A' + origIndices[i]);
                if (!finalDet[i])
                {
                    skipped.Add(letter.ToString());
                    continue;
                }
                int d = (int)Math.Round(maxLag - finalLag[i]);
                if (d < 0) d = 0;
                if (d > 1000) d = 1000;
                res.DelaysMs[origIndices[i]] = d;
                summary.Add(letter + "=" + d + "ms");
            }

            res.Success = true;
            res.Message = "Synced [" + bandTag + "]! (" + string.Join(", ", summary.ToArray()) + ")" +
                (skipped.Count > 0 ? (" [skipped: " + string.Join(",", skipped.ToArray()) + "]") : "");
            return res;
        }

        static void MeasureLiveBand(AudioEngine engine, List<OutputSlotConfig> activeSlots, string micId,
            double f0, double f1, double hpfHz, double chirpAmp, out double[] medianLagMs, out bool[] detected, out string err)
        {
            int n = activeSlots.Count;
            medianLagMs = new double[n];
            detected = new bool[n];
            err = null;

            const double liveChirpSec = 0.120;
            const int rounds = 3;
            float[] chirp48k = BuildLogChirp(Sr, liveChirpSec, f0, f1, chirpAmp);

            Thread micThread = null;
            List<float> micSamples = new List<float>(Sr * 4);
            int micRate = 48000;
            string micErr = null;
            long micStartRingFrame = 0;
            long micStartTick = 0;
            ManualResetEvent micReady = new ManualResetEvent(false);

            try
            {
                micRunning = true;
                micThread = new Thread(new ThreadStart(delegate
                {
                    RecordMicLoop(micId, null, micSamples, ref micRate, ref micStartRingFrame, ref micStartTick, ref micErr, micReady);
                }));
                micThread.IsBackground = true;
                micThread.Priority = ThreadPriority.Highest;
                micThread.SetApartmentState(ApartmentState.MTA);
                micThread.Start();

                micReady.WaitOne(2000);
                if (micErr != null) { err = micErr; return; }

                Thread.Sleep(40);

                long[,] emitTicks = new long[n, rounds];
                double[,] emitPadSec = new double[n, rounds];

                for (int r = 0; r < rounds; r++)
                {
                    for (int i = 0; i < n; i++)
                    {
                        if (!engine.IsSharing) { err = "Sharing stopped."; return; }

                        activeSlots[i].LiveChirp = chirp48k;
                        activeSlots[i].LiveChirpRate = Sr;
                        activeSlots[i].LiveChirpPos = 0.0;
                        activeSlots[i].LiveChirpEmitPaddingSec = 0.0;
                        Interlocked.Exchange(ref activeSlots[i].LiveChirpEmitTick, 0);
                        activeSlots[i].LiveChirpActive = true;

                        long tick = 0;
                        for (int w = 0; w < 400; w++)
                        {
                            tick = Interlocked.Read(ref activeSlots[i].LiveChirpEmitTick);
                            if (tick > 0) break;
                            Thread.Sleep(1);
                        }
                        emitTicks[i, r] = tick;
                        emitPadSec[i, r] = activeSlots[i].LiveChirpEmitPaddingSec;

                        Thread.Sleep(650);
                        activeSlots[i].LiveChirpActive = false;
                    }
                }

                Thread.Sleep(220);
                micRunning = false;
                micThread.Join(800);
                micThread = null;

                if (micSamples.Count < micRate / 2 || micStartTick <= 0)
                {
                    err = "Auto-Sync: not enough audio captured.";
                    return;
                }
                if (micRate < 40000)
                {
                    err = "Auto-Sync skipped (mic sample rate too low).";
                    return;
                }

                float[] recFull = BiquadHighPass2(micSamples.ToArray(), micRate, hpfHz);
                float[] refSin, refCos;
                BuildLogChirpPair(micRate, liveChirpSec, f0, f1, chirpAmp, out refSin, out refCos);
                refSin = BiquadHighPass2(refSin, micRate, hpfHz);
                refCos = BiquadHighPass2(refCos, micRate, hpfHz);
                double refEnergy = 0;
                for (int j = 0; j < refSin.Length; j++) refEnergy += refSin[j] * refSin[j];

                for (int i = 0; i < n; i++)
                {
                    List<double> lags = new List<double>();
                    double bestSingleLag = 0;
                    double bestSingleScore = 0;

                    for (int r = 0; r < rounds; r++)
                    {
                        if (emitTicks[i, r] <= 0) continue;
                        double emitSec = (double)(emitTicks[i, r] - micStartTick) / Stopwatch.Frequency + emitPadSec[i, r];
                        double nominalIdx = emitSec * micRate;
                        int sStart = Math.Max(0, (int)Math.Floor(nominalIdx + micRate * 0.004));
                        int sEnd = Math.Min(recFull.Length - refSin.Length - 1, (int)Math.Ceiling(nominalIdx + micRate * 0.650));
                        if (sEnd <= sStart) continue;

                        double refinedIdx;
                        double snr;
                        double ncc;
                        if (FindChirpPeakAnalytic(recFull, refSin, refCos, refEnergy, sStart, sEnd, micRate, out refinedIdx, out snr, out ncc)
                            && ((ncc >= 0.095 && snr >= 1.48) || (ncc >= 0.075 && snr >= 1.75)))
                        {
                            double lag = (refinedIdx - nominalIdx) * (1000.0 / micRate);
                            lags.Add(lag);
                            double score = ncc * snr;
                            if (score > bestSingleScore) { bestSingleScore = score; bestSingleLag = lag; }
                        }
                    }

                    if (lags.Count == 0) continue;

                    lags.Sort();
                    List<double> bestCluster = new List<double>();
                    for (int a = 0; a < lags.Count; a++)
                    {
                        List<double> cur = new List<double>();
                        for (int b = 0; b < lags.Count; b++)
                        {
                            if (Math.Abs(lags[b] - lags[a]) <= 24.0) cur.Add(lags[b]);
                        }
                        if (cur.Count > bestCluster.Count) bestCluster = cur;
                    }

                    if (bestCluster.Count >= 2)
                    {
                        bestCluster.Sort();
                        medianLagMs[i] = bestCluster[bestCluster.Count / 2];
                        detected[i] = true;
                    }
                    else if (bestSingleScore >= 0.24)
                    {
                        medianLagMs[i] = bestSingleLag;
                        detected[i] = true;
                    }
                }
            }
            catch (Exception ex)
            {
                err = "Auto-Sync error: " + ex.Message;
            }
            finally
            {
                for (int i = 0; i < activeSlots.Count; i++)
                    activeSlots[i].LiveChirpActive = false;
                micRunning = false;
                if (micThread != null) { try { micThread.Join(1500); } catch { } }
                try { GC.Collect(); GC.WaitForPendingFinalizers(); } catch { }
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
            ref long micStartRingFrame, ref long micStartTick, ref string err, ManualResetEvent ready)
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
                obj = null;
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
                obj = null;

                client.Start();
                micStartTick = Stopwatch.GetTimestamp();
                micStartRingFrame = rb != null ? rb.WritePosition : 0;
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
                if (client != null) { try { client.Stop(); } catch { } try { client.Reset(); } catch { } }
                if (fmt != IntPtr.Zero) { Marshal.FreeCoTaskMem(fmt); fmt = IntPtr.Zero; }
                if (cap != null) { try { Marshal.FinalReleaseComObject(cap); } catch { } cap = null; }
                if (client != null) { try { Marshal.FinalReleaseComObject(client); } catch { } client = null; }
                if (dev != null) { try { Marshal.FinalReleaseComObject(dev); } catch { } dev = null; }
                if (en != null) { try { Marshal.FinalReleaseComObject(en); } catch { } en = null; }
            }
        }

        static bool IsVirtualOrSoftwareMic(AudioDeviceInfo m)
        {
            if (m == null) return true;
            if (m.IsVirtualCable) return true;
            string n = m.Name ?? "";
            if (string.IsNullOrEmpty(n)) return true;
            string[] virtualTags = new string[]
            {
                "WO Mic", "DroidCam", "MicStream", "Iriun", "EpocCam", "Camo",
                "VB-Audio", "CABLE", "Virtual", "Voicemeeter", "Stereo Mix",
                "What U Hear", "Loopback", "Steam", "spacedesk", "NVIDIA Broadcast", "Krisp"
            };
            for (int i = 0; i < virtualTags.Length; i++)
            {
                if (n.IndexOf(virtualTags[i], StringComparison.OrdinalIgnoreCase) >= 0)
                    return true;
            }
            return false;
        }

        static bool IsBluetoothOrHfpMic(AudioDeviceInfo m)
        {
            if (m == null) return false;
            if (m.IsBluetooth) return true;
            string n = m.Name ?? "";
            return n.IndexOf("Hands-Free", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   n.IndexOf("AG Audio", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   n.IndexOf("Bluetooth", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   n.IndexOf("Headset", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   n.IndexOf("AirPods", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   n.IndexOf("Buds", StringComparison.OrdinalIgnoreCase) >= 0;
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
                if (defMic != null && !IsVirtualOrSoftwareMic(defMic) && !IsBluetoothOrHfpMic(defMic))
                    return defMic.Id;

                string[] hwTags = new string[]
                {
                    "Microphone Array", "Realtek", "Intel", "Internal", "High Definition"
                };
                foreach (AudioDeviceInfo m in mics)
                {
                    if (IsVirtualOrSoftwareMic(m) || IsBluetoothOrHfpMic(m)) continue;
                    string n = m.Name ?? "";
                    for (int k = 0; k < hwTags.Length; k++)
                    {
                        if (n.IndexOf(hwTags[k], StringComparison.OrdinalIgnoreCase) >= 0)
                            return m.Id;
                    }
                }

                foreach (AudioDeviceInfo m in mics)
                {
                    if (!IsVirtualOrSoftwareMic(m) && !IsBluetoothOrHfpMic(m))
                        return m.Id;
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

        static float[] BiquadHighPass2(float[] src, int sr, double freq)
        {
            double w0 = 2.0 * Math.PI * freq / sr;
            double cosW0 = Math.Cos(w0);
            double sinW0 = Math.Sin(w0);
            double alpha = sinW0 / (2.0 * 0.7071);
            double a0 = 1.0 + alpha;
            double b0 = ((1.0 + cosW0) * 0.5) / a0;
            double b1 = (-(1.0 + cosW0)) / a0;
            double b2 = b0;
            double a1 = (-2.0 * cosW0) / a0;
            double a2 = (1.0 - alpha) / a0;

            float[] buf = new float[src.Length];
            for (int pass = 0; pass < 2; pass++)
            {
                float[] input = (pass == 0) ? src : buf;
                double x1 = 0, x2 = 0, y1 = 0, y2 = 0;
                for (int i = 0; i < input.Length; i++)
                {
                    double x0 = input[i];
                    double y0 = b0 * x0 + b1 * x1 + b2 * x2 - a1 * y1 - a2 * y2;
                    x2 = x1; x1 = x0; y2 = y1; y1 = y0;
                    buf[i] = (float)y0;
                }
            }
            return buf;
        }

        static bool FindChirpPeak(float[] rec, float[] refChirp, double refEnergy, int start, int end,
            out int bestIdx, out double snr, out double bestNcc)
        {
            return FindChirpPeak(rec, refChirp, refEnergy, start, end, CorrRate, out bestIdx, out snr, out bestNcc);
        }

        static double ComputeEnvelopeNccAt(float[] rec, float[] refSin, float[] refCos, double refEnergy, int pos)
        {
            double dotSin = 0;
            double dotCos = 0;
            double winEnergy = 0;
            for (int j = 0; j < refSin.Length; j++)
            {
                float s = rec[pos + j];
                dotSin += s * refSin[j];
                dotCos += s * refCos[j];
                winEnergy += s * s;
            }
            double denom = Math.Sqrt(winEnergy * refEnergy + 1e-12);
            return Math.Sqrt(dotSin * dotSin + dotCos * dotCos) / denom;
        }

        static bool FindChirpPeakAnalytic(float[] rec, float[] refSin, float[] refCos, double refEnergy, int start, int end, int sampleRate,
            out double refinedIdx, out double snr, out double bestNcc)
        {
            int bestIdx = start;
            bestNcc = 0;
            double best = 0;
            int step = sampleRate >= 40000 ? 4 : 2;
            int len = (end - start) / step + 1;
            double[] mags = new double[len];

            int k = 0;
            for (int i = start; i <= end; i += step)
            {
                double ncc = ComputeEnvelopeNccAt(rec, refSin, refCos, refEnergy, i);
                mags[k++] = ncc;
                if (ncc > best) { best = ncc; bestIdx = i; }
            }

            int f0 = Math.Max(start, bestIdx - step * 2);
            int f1 = Math.Min(end, bestIdx + step * 2);
            for (int i = f0; i <= f1; i++)
            {
                double ncc = ComputeEnvelopeNccAt(rec, refSin, refCos, refEnergy, i);
                if (ncc > best) { best = ncc; bestIdx = i; }
            }

            bestNcc = best;
            refinedIdx = bestIdx;
            if (bestIdx > start && bestIdx < end)
            {
                double yL = ComputeEnvelopeNccAt(rec, refSin, refCos, refEnergy, bestIdx - 1);
                double yC = best;
                double yR = ComputeEnvelopeNccAt(rec, refSin, refCos, refEnergy, bestIdx + 1);
                double denom = 2.0 * (yL - 2.0 * yC + yR);
                if (Math.Abs(denom) > 1e-12)
                {
                    double delta = (yL - yR) / denom;
                    if (delta < -0.5) delta = -0.5;
                    else if (delta > 0.5) delta = 0.5;
                    refinedIdx = bestIdx + delta;
                }
            }

            int guard = (int)(sampleRate * 0.020);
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

        static void BuildLogChirpPair(int sr, double sec, double f0, double f1, double amp, out float[] sinChirp, out float[] cosChirp)
        {
            int len = (int)(sr * sec);
            sinChirp = new float[len];
            cosChirp = new float[len];
            double k = Math.Pow(f1 / f0, 1.0 / sec);
            double lnK = Math.Log(k);
            for (int i = 0; i < len; i++)
            {
                double t = (double)i / sr;
                double phase = 2.0 * Math.PI * f0 * (Math.Pow(k, t) - 1.0) / lnK;
                double win = 0.5 * (1.0 - Math.Cos(2.0 * Math.PI * i / (len - 1)));
                sinChirp[i] = (float)(amp * win * Math.Sin(phase));
                cosChirp[i] = (float)(amp * win * Math.Cos(phase));
            }
        }

        static bool FindChirpPeak(float[] rec, float[] refChirp, double refEnergy, int start, int end, int sampleRate,
            out int bestIdx, out double snr, out double bestNcc)
        {
            bestIdx = start;
            bestNcc = 0;
            double best = 0;
            int step = sampleRate >= 40000 ? 6 : 2;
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

            int f0 = Math.Max(start, bestIdx - step * 2);
            int f1 = Math.Min(end, bestIdx + step * 2);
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
            int guard = (int)(sampleRate * 0.020);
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
            return BuildLogChirp(sr, sec, f0, f1, 0.16);
        }

        static float[] BuildLogChirp(int sr, double sec, double f0, double f1, double amp)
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
                arr[i] = (float)(amp * win * Math.Sin(phase));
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
