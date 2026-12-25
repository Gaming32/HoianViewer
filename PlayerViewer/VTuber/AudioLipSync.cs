using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace PlayerViewer.VTuber
{
    public readonly record struct AudioDeviceInfo(string Id, string DisplayName);

    /// <summary>Real-time speech viseme weights (0..1) estimated from microphone audio.</summary>
    public struct VisemeFrame
    {
        public bool IsSpeaking;
        public float Volume;    // normalized 0..1 above gate
        public float LevelDb;   // instantaneous input level in dBFS (-80..0)
        public float A;         // "Ah" wide open
        public float I;         // "Ee" wide stretched, small gap
        public float U;         // "Oo" tight pucker
        public float E;         // "Eh" medium open, bright/wide
        public float O;         // "Oh" rounded medium-large open
        public float S;         // "S/Sh/F" sibilant/fricative
        public string Dominant; // "A", "I", "U", "E", "O", "S", or "-"
    }

    /// <summary>
    /// Low-latency microphone capture + real-time 512-point FFT formant-band viseme classifier
    /// (A / I / U / E / O / S). Uses PipeWire/PulseAudio (<c>parec</c> / <c>pw-record</c>) on
    /// Linux so it shares the microphone cleanly with OBS and Discord, with <c>ffmpeg</c> fallback
    /// on Windows/macOS.
    /// </summary>
    public sealed class AudioLipSync : IDisposable
    {
        const int SampleRate = 16000;
        const int FftSize = 512;      // 32 ms window -> 31.25 Hz per bin
        const int HopSize = 256;      // 16 ms hop -> ~62.5 Hz viseme updates

        readonly object _lock = new();
        Process _proc;
        CancellationTokenSource _cts;

        // Reusable DSP scratch buffers (single capture thread)
        readonly float[] _ring = new float[FftSize];
        readonly float[] _hann = new float[FftSize];
        readonly float[] _re = new float[FftSize];
        readonly float[] _im = new float[FftSize];

        // Smoothed viseme state updated on the render thread for frame-rate independence
        VisemeFrame _raw;
        DateTime _lastSampleUtc = DateTime.MinValue;
        public VisemeFrame Smoothed;

        public bool IsRunning => _proc != null && !_proc.HasExited;
        public string StatusMessage { get; private set; } = "Stopped";
        public string ErrorMessage { get; private set; }

        public AudioLipSync()
        {
            for (int i = 0; i < FftSize; i++)
                _hann[i] = 0.5f * (1f - MathF.Cos(2f * MathF.PI * i / (FftSize - 1)));
            Smoothed.LevelDb = -80f;
            Smoothed.Dominant = "-";
            _raw.LevelDb = -80f;
            _raw.Dominant = "-";
        }

        /// <summary>Lists available microphone sources (filtering out speaker monitors on Linux).</summary>
        public static List<AudioDeviceInfo> EnumerateMicrophones()
        {
            var list = new List<AudioDeviceInfo> { new("", "Default Microphone") };

            if (OperatingSystem.IsLinux())
            {
                try
                {
                    var psi = new ProcessStartInfo("pactl", "list sources")
                    {
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        UseShellExecute = false,
                        CreateNoWindow = true,
                    };
                    using var p = Process.Start(psi);
                    if (p != null)
                    {
                        string output = p.StandardOutput.ReadToEnd();
                        p.WaitForExit(3000);
                        string curName = null;
                        string curDesc = null;
                        void Flush()
                        {
                            if (
                                !string.IsNullOrEmpty(curName)
                                && !curName.EndsWith(".monitor", StringComparison.OrdinalIgnoreCase)
                            )
                            {
                                string label = string.IsNullOrWhiteSpace(curDesc) ? curName : curDesc;
                                list.Add(new AudioDeviceInfo(curName, label));
                            }
                            curName = null;
                            curDesc = null;
                        }
                        foreach (var rawLine in output.Split('\n'))
                        {
                            string line = rawLine.Trim();
                            if (line.StartsWith("Source #", StringComparison.Ordinal))
                                Flush();
                            else if (line.StartsWith("Name:", StringComparison.Ordinal))
                                curName = line.Substring(5).Trim();
                            else if (line.StartsWith("Description:", StringComparison.Ordinal))
                                curDesc = line.Substring(12).Trim();
                        }
                        Flush();
                    }
                }
                catch { }
            }
            else if (OperatingSystem.IsWindows())
            {
                try
                {
                    var psi = new ProcessStartInfo("ffmpeg", "-list_devices true -f dshow -i dummy")
                    {
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        UseShellExecute = false,
                        CreateNoWindow = true,
                    };
                    using var p = Process.Start(psi);
                    if (p != null)
                    {
                        string err = p.StandardError.ReadToEnd();
                        p.WaitForExit(3000);
                        foreach (Match m in Regex.Matches(err, "\"([^\"]+)\"\\s*\\(audio\\)"))
                        {
                            string name = m.Groups[1].Value;
                            list.Add(new AudioDeviceInfo(name, name));
                        }
                    }
                }
                catch { }
            }

            return list;
        }

        public void Start(VTuberConfig cfg)
        {
            Stop();
            ErrorMessage = null;

            if (!TryStartCaptureProcess(cfg.AudioDevice, out var proc, out string err))
            {
                ErrorMessage = err;
                StatusMessage = "Start failed";
                return;
            }

            _proc = proc;
            _cts = new CancellationTokenSource();
            StatusMessage = "Listening";
            var ct = _cts.Token;
            Task.Run(() => CaptureLoop(proc, cfg, ct), ct);
        }

        static bool TryStartCaptureProcess(string device, out Process proc, out string error)
        {
            proc = null;
            error = null;

            if (OperatingSystem.IsLinux())
            {
                string devArg = string.IsNullOrWhiteSpace(device) ? "" : $" --device=\"{device}\"";
                // Prefer parec (PipeWire-Pulse / PulseAudio) for 20ms latency & shared mic access
                if (TrySpawn("parec", $"--raw --format=s16le --rate={SampleRate} --channels=1 --latency-msec=20{devArg}", out proc))
                    return true;
                // Fallback to pw-record (native PipeWire)
                string pwTarget = string.IsNullOrWhiteSpace(device) ? "" : $" --target=\"{device}\"";
                if (TrySpawn("pw-record", $"--raw --format=s16 --rate={SampleRate} --channels=1{pwTarget} -", out proc))
                    return true;
                // Fallback to ALSA arecord
                if (TrySpawn("arecord", $"-q -t raw -f S16_LE -r {SampleRate} -c 1", out proc))
                    return true;
                error = "Could not start audio capture (tried parec, pw-record, arecord).";
                return false;
            }

            if (OperatingSystem.IsWindows())
            {
                string input = string.IsNullOrWhiteSpace(device) ? "audio=default" : $"audio={device}";
                if (TrySpawn("ffmpeg", $"-hide_banner -loglevel error -f dshow -audio_buffer_size 25 -i \"{input}\" -f s16le -ar {SampleRate} -ac 1 -", out proc))
                    return true;
                error = "Could not start ffmpeg audio capture. Make sure ffmpeg is installed and a microphone is selected.";
                return false;
            }

            // macOS
            string macDev = string.IsNullOrWhiteSpace(device) ? ":0" : $":{device}";
            if (TrySpawn("ffmpeg", $"-hide_banner -loglevel error -f avfoundation -i \"{macDev}\" -f s16le -ar {SampleRate} -ac 1 -", out proc))
                return true;
            error = "Could not start ffmpeg audio capture.";
            return false;
        }

        static bool TrySpawn(string exe, string args, out Process proc)
        {
            proc = null;
            try
            {
                var psi = new ProcessStartInfo(exe, args)
                {
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                };
                proc = Process.Start(psi);
                if (proc == null)
                    return false;
                // Give the helper a tiny moment to fail fast if binary/server is missing
                if (proc.WaitForExit(40))
                {
                    proc.Dispose();
                    proc = null;
                    return false;
                }
                return true;
            }
            catch
            {
                proc?.Dispose();
                proc = null;
                return false;
            }
        }

        public void Stop()
        {
            try
            {
                _cts?.Cancel();
            }
            catch { }
            _cts?.Dispose();
            _cts = null;

            if (_proc != null)
            {
                try
                {
                    if (!_proc.HasExited)
                        _proc.Kill(entireProcessTree: true);
                }
                catch { }
                _proc.Dispose();
                _proc = null;
            }

            lock (_lock)
            {
                _raw = new VisemeFrame { LevelDb = -80f, Dominant = "-" };
                _lastSampleUtc = DateTime.MinValue;
            }
            StatusMessage = "Stopped";
        }

        void CaptureLoop(Process proc, VTuberConfig cfg, CancellationToken ct)
        {
            var byteBuf = new byte[HopSize * 2]; // 16-bit mono PCM
            var floatHop = new float[HopSize];
            try
            {
                Stream stream = proc.StandardOutput.BaseStream;
                while (!ct.IsCancellationRequested)
                {
                    int read = 0;
                    while (read < byteBuf.Length)
                    {
                        int n = stream.Read(byteBuf, read, byteBuf.Length - read);
                        if (n <= 0)
                            return;
                        read += n;
                    }

                    for (int i = 0; i < HopSize; i++)
                    {
                        short s = (short)(byteBuf[i * 2] | (byteBuf[i * 2 + 1] << 8));
                        floatHop[i] = s * (1f / 32768f);
                    }

                    // Shift ring buffer left by HopSize and append new samples
                    Array.Copy(_ring, HopSize, _ring, 0, FftSize - HopSize);
                    Array.Copy(floatHop, 0, _ring, FftSize - HopSize, HopSize);

                    var frame = AnalyzeWindow(_ring, cfg.AudioGateDb, cfg.AudioGain);
                    lock (_lock)
                    {
                        _raw = frame;
                        _lastSampleUtc = DateTime.UtcNow;
                    }
                }
            }
            catch { }
            finally
            {
                if (!ct.IsCancellationRequested && ErrorMessage == null)
                {
                    string err = "";
                    try
                    {
                        err = proc.StandardError.ReadToEnd().Trim();
                    }
                    catch { }
                    if (!string.IsNullOrEmpty(err))
                        ErrorMessage = err.Split('\n').LastOrDefault()?.Trim();
                    StatusMessage = "Stopped";
                }
            }
        }

        /// <summary>
        /// Analyzes a 512-sample 16 kHz mono window into speech visemes (A, I, U, E, O, S)
        /// using formant energy bands (F1, F2-back, F2-front, high-frequency sibilants).
        /// </summary>
        public VisemeFrame AnalyzeWindow(ReadOnlySpan<float> samples, float gateDb, float gain)
        {
            int n = Math.Min(samples.Length, FftSize);

            // 1. RMS level & zero-crossing rate
            double sumSq = 0;
            int zcr = 0;
            float prev = 0;
            for (int i = 0; i < n; i++)
            {
                float x = samples[i];
                sumSq += x * x;
                if (i > 0 && ((x >= 0f && prev < 0f) || (x < 0f && prev >= 0f)))
                    zcr++;
                prev = x;
                _re[i] = x * _hann[i];
                _im[i] = 0f;
            }
            for (int i = n; i < FftSize; i++)
            {
                _re[i] = 0f;
                _im[i] = 0f;
            }

            float rms = MathF.Sqrt((float)(sumSq / Math.Max(1, n)));
            float levelDb = rms > 1e-6f ? 20f * MathF.Log10(rms) : -80f;
            float zcrRate = zcr / (float)Math.Max(1, n);

            // Map dB above noise gate to 0..1 speaking envelope
            float dbAbove = levelDb - gateDb;
            if (dbAbove <= 0f)
            {
                return new VisemeFrame
                {
                    IsSpeaking = false,
                    Volume = 0f,
                    LevelDb = levelDb,
                    Dominant = "-",
                };
            }

            // Typical speech peaks ~22-28 dB above gate
            float vol = Math.Clamp((dbAbove / 26f) * gain, 0f, 1.15f);
            float env = MathF.Pow(Math.Clamp(vol, 0f, 1f), 0.78f);

            // 2. 512-point radix-2 FFT (bin width = 16000 / 512 = 31.25 Hz)
            FftInPlace(_re, _im);

            // Band RMS energy (sqrt of sum of power): independent of band width so wide
            // high-frequency formant bands aren't diluted relative to narrow low bands.
            float BandRms(float hzLo, float hzHi)
            {
                int b0 = Math.Clamp((int)MathF.Floor(hzLo / (SampleRate / (float)FftSize)), 1, FftSize / 2 - 1);
                int b1 = Math.Clamp((int)MathF.Ceiling(hzHi / (SampleRate / (float)FftSize)), b0, FftSize / 2 - 1);
                float sumSqBin = 0f;
                for (int b = b0; b <= b1; b++)
                    sumSqBin += _re[b] * _re[b] + _im[b] * _im[b];
                return MathF.Sqrt(sumSqBin);
            }

            // Speech formant bands (with gentle high-frequency boost for natural -6dB/oct vocal rolloff):
            //   low   (150-430 Hz)   : F0 / low F1 (U "oo", I "ee")
            //   f1Lo  (430-660 Hz)   : Mid-low F1 (O "oh", E "eh")
            //   f1Hi  (660-1150 Hz)  : High F1 / low F2 (A "ah", O "oh")
            //   f2Mid (1150-1750 Hz) : Mid F2 (A "ah", E "eh")
            //   f2Hi  (1750-3400 Hz) : High F2 (I "ee", E "eh")
            //   hf    (3600-7500 Hz) : Fricatives & sibilants (S, SH, F, T)
            float eLow = BandRms(150, 430);
            float eF1Lo = BandRms(430, 660);
            float eF1Hi = BandRms(660, 1150) * 1.15f;
            float eF2Mid = BandRms(1150, 1750) * 1.35f;
            float eF2Hi = BandRms(1750, 3400) * 1.65f;
            float eHf = BandRms(3600, 7500) * 1.50f;

            float voicedTotal = eLow + eF1Lo + eF1Hi + eF2Mid + eF2Hi + 1e-6f;
            float rLow = eLow / voicedTotal;
            float rF1Lo = eF1Lo / voicedTotal;
            float rF1Hi = eF1Hi / voicedTotal;
            float rF2Mid = eF2Mid / voicedTotal;
            float rF2Hi = eF2Hi / voicedTotal;
            float hfRatio = eHf / (voicedTotal + eHf + 1e-6f);

            // Score each viseme from normalized formant ratios
            float sS = Math.Clamp((hfRatio - 0.24f) * 3.0f + Math.Max(0f, zcrRate - 0.28f) * 2.2f, 0f, 1.5f);
            float sA = Math.Max(0f, rF1Hi * 2.0f + rF2Mid * 1.5f - rLow * 1.0f - rF1Lo * 0.6f - rF2Hi * 0.8f - sS * 0.6f);
            float sO = Math.Max(0f, rF1Lo * 2.1f + rF1Hi * 1.2f - rF2Hi * 2.0f - rF2Mid * 0.7f - sS * 0.6f);
            float sU = Math.Max(0f, rLow * 2.3f + rF1Lo * 0.5f - rF1Hi * 0.8f - rF2Hi * 2.2f - rF2Mid * 1.2f - sS * 0.6f);
            float sE = Math.Max(0f, rF1Lo * 1.5f + rF2Hi * 1.8f + rF2Mid * 0.6f - rLow * 1.2f - sS * 0.5f);
            float sI = Math.Max(0f, rF2Hi * 2.0f + rLow * 1.4f - rF1Lo * 1.5f - rF1Hi * 1.5f - sS * 0.4f);

            // Sharpen winner-take-most so vowel shapes look crisp instead of muddy averages
            sA *= sA;
            sI *= sI;
            sU *= sU;
            sE *= sE;
            sO *= sO;
            sS *= sS;

            float scoreSum = sA + sI + sU + sE + sO + sS + 1e-6f;
            float wA = (sA / scoreSum) * env;
            float wI = (sI / scoreSum) * env;
            float wU = (sU / scoreSum) * env;
            float wE = (sE / scoreSum) * env;
            float wO = (sO / scoreSum) * env;
            float wS = (sS / scoreSum) * env;

            string dom = "A";
            float best = wA;
            if (wI > best) { best = wI; dom = "I"; }
            if (wU > best) { best = wU; dom = "U"; }
            if (wE > best) { best = wE; dom = "E"; }
            if (wO > best) { best = wO; dom = "O"; }
            if (wS > best) { best = wS; dom = "S"; }

            return new VisemeFrame
            {
                IsSpeaking = true,
                Volume = Math.Clamp(vol, 0f, 1f),
                LevelDb = levelDb,
                A = wA,
                I = wI,
                U = wU,
                E = wE,
                O = wO,
                S = wS,
                Dominant = dom,
            };
        }

        /// <summary>Advances asymmetric attack/release smoothing for the current render frame.</summary>
        public void Step(float dt)
        {
            VisemeFrame target;
            bool fresh;
            lock (_lock)
            {
                fresh = (DateTime.UtcNow - _lastSampleUtc).TotalSeconds < 0.4;
                target = fresh ? _raw : new VisemeFrame { LevelDb = -80f, Dominant = "-" };
            }

            dt = Math.Clamp(dt, 1f / 240f, 0.1f);
            // Snappy 22ms attack so syllables pop on-beat, natural 85ms release so mouth closes cleanly
            float aAttack = 1f - MathF.Exp(-dt / 0.022f);
            float aRelease = 1f - MathF.Exp(-dt / 0.085f);
            float Follow(float cur, float tgt) => cur + (tgt - cur) * (tgt > cur ? aAttack : aRelease);

            Smoothed.LevelDb = target.LevelDb;
            Smoothed.Volume = Follow(Smoothed.Volume, target.Volume);
            Smoothed.A = Follow(Smoothed.A, target.A);
            Smoothed.I = Follow(Smoothed.I, target.I);
            Smoothed.U = Follow(Smoothed.U, target.U);
            Smoothed.E = Follow(Smoothed.E, target.E);
            Smoothed.O = Follow(Smoothed.O, target.O);
            Smoothed.S = Follow(Smoothed.S, target.S);
            Smoothed.IsSpeaking = Smoothed.Volume > 0.04f;
            Smoothed.Dominant = Smoothed.IsSpeaking ? target.Dominant : "-";
        }

        // Standard iterative radix-2 Cooley-Tukey FFT
        static void FftInPlace(float[] re, float[] im)
        {
            int n = re.Length;
            for (int i = 1, j = 0; i < n; i++)
            {
                int bit = n >> 1;
                for (; (j & bit) != 0; bit >>= 1)
                    j ^= bit;
                j ^= bit;
                if (i < j)
                {
                    (re[i], re[j]) = (re[j], re[i]);
                    (im[i], im[j]) = (im[j], im[i]);
                }
            }

            for (int len = 2; len <= n; len <<= 1)
            {
                float ang = -2f * MathF.PI / len;
                float wLenRe = MathF.Cos(ang);
                float wLenIm = MathF.Sin(ang);
                int half = len >> 1;
                for (int i = 0; i < n; i += len)
                {
                    float wRe = 1f,
                        wIm = 0f;
                    for (int j = 0; j < half; j++)
                    {
                        int u = i + j;
                        int v = u + half;
                        float tRe = re[v] * wRe - im[v] * wIm;
                        float tIm = re[v] * wIm + im[v] * wRe;
                        re[v] = re[u] - tRe;
                        im[v] = im[u] - tIm;
                        re[u] += tRe;
                        im[u] += tIm;
                        float nextRe = wRe * wLenRe - wIm * wLenIm;
                        wIm = wRe * wLenIm + wIm * wLenRe;
                        wRe = nextRe;
                    }
                }
            }
        }

        public void Dispose() => Stop();
    }
}
