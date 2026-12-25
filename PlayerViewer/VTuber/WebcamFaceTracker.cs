using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using PlayerViewer.Core;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;

namespace PlayerViewer.VTuber
{
    public readonly record struct CameraDeviceInfo(string Id, string DisplayName);

    /// <summary>
    /// Manages the local RGB webcam face tracker (MediaPipe FaceLandmarker + OpenCV via a
    /// self-contained Python helper in <see cref="AppPaths.DataDir"/>). Handles camera
    /// enumeration, one-click venv setup, background JSON packet ingestion, and optional
    /// live preview decoding for the VTuber Studio panel.
    /// </summary>
    public sealed class WebcamFaceTracker : IDisposable
    {
        readonly FaceTrackState _state;
        readonly object _previewLock = new();

        Process _proc;
        CancellationTokenSource _cts;
        byte[] _previewRgba;
        int _previewW, _previewH;
        long _previewSeq;

        public bool IsRunning => _proc != null && !_proc.HasExited;
        public bool IsInstalling { get; private set; }
        public string StatusMessage { get; private set; } = "Idle";
        public string ErrorMessage { get; private set; }

        public static string VenvDir => Path.Combine(AppPaths.DataDir, "vtuber-venv");
        public static string ModelPath => Path.Combine(AppPaths.DataDir, "face_landmarker.task");

        public static string VenvPython =>
            OperatingSystem.IsWindows()
                ? Path.Combine(VenvDir, "Scripts", "python.exe")
                : Path.Combine(VenvDir, "bin", "python");

        public WebcamFaceTracker(FaceTrackState state)
        {
            _state = state;
        }

        /// <summary>Checks whether the managed tracker venv is ready.</summary>
        public static bool IsEnvironmentReady() => File.Exists(VenvPython);

        /// <summary>Locates the bundled tracker.py script beside the executable or in repo tools/.</summary>
        public static string FindTrackerScript()
        {
            string[] candidates =
            {
                Path.Combine(AppContext.BaseDirectory, "face_tracker", "tracker.py"),
                Path.Combine(AppContext.BaseDirectory, "tools", "face_tracker", "tracker.py"),
                Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "tools", "face_tracker", "tracker.py")),
                Path.GetFullPath(Path.Combine(Environment.CurrentDirectory, "tools", "face_tracker", "tracker.py")),
            };
            return candidates.FirstOrDefault(File.Exists);
        }

        /// <summary>
        /// Enumerates connected video capture devices with human-readable names on Linux
        /// (filtering out V4L2 metadata companion nodes) and numeric indices on Windows/macOS.
        /// </summary>
        public static List<CameraDeviceInfo> EnumerateCameras()
        {
            var list = new List<CameraDeviceInfo>();
            if (OperatingSystem.IsLinux())
            {
                const string sysDir = "/sys/class/video4linux";
                if (Directory.Exists(sysDir))
                {
                    var dirs = Directory
                        .GetDirectories(sysDir, "video*")
                        .OrderBy(d =>
                        {
                            string s = Path.GetFileName(d).Substring(5);
                            return int.TryParse(s, out int n) ? n : 9999;
                        })
                        .ToList();

                    foreach (var d in dirs)
                    {
                        string node = Path.GetFileName(d);
                        string devPath = "/dev/" + node;
                        // Companion UVC metadata nodes report index == 1 in sysfs; real video
                        // streams have index == 0. Keep index 0 (or anything without an index file).
                        string indexFile = Path.Combine(d, "index");
                        if (File.Exists(indexFile))
                        {
                            string idxStr = File.ReadAllText(indexFile).Trim();
                            if (idxStr != "0")
                                continue;
                        }
                        string nameFile = Path.Combine(d, "name");
                        string name = File.Exists(nameFile)
                            ? File.ReadAllText(nameFile).Trim()
                            : node;
                        // Deduplicate trailing colon suffix Linux UVC drivers often repeat
                        int colon = name.IndexOf(':');
                        if (colon > 0)
                            name = name.Substring(0, colon).Trim();
                        list.Add(new CameraDeviceInfo(devPath, $"{name} ({devPath})"));
                    }
                }
            }

            if (list.Count == 0)
            {
                for (int i = 0; i < 6; i++)
                    list.Add(new CameraDeviceInfo(i.ToString(), $"Camera {i}"));
            }
            return list;
        }

        /// <summary>
        /// Picks a suitable system Python interpreter (preferring 3.12 / 3.11 / 3.10 where
        /// official MediaPipe wheels are published).
        /// </summary>
        static string FindBasePython()
        {
            var candidates = new List<string>();
            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (!string.IsNullOrEmpty(home))
            {
                string pyenvDir = Path.Combine(home, ".pyenv", "versions");
                if (Directory.Exists(pyenvDir))
                {
                    foreach (var pref in new[] { "3.12", "3.11", "3.10", "3.9", "3.13" })
                    {
                        foreach (var v in Directory.GetDirectories(pyenvDir, pref + "*").OrderByDescending(x => x))
                        {
                            string p = Path.Combine(v, "bin", "python");
                            if (File.Exists(p))
                                candidates.Add(p);
                        }
                    }
                }
            }

            if (OperatingSystem.IsWindows())
            {
                candidates.AddRange(new[] { "py", "python3", "python" });
            }
            else
            {
                candidates.AddRange(new[] { "python3.12", "python3.11", "python3.10", "python3", "python" });
            }

            foreach (var c in candidates)
            {
                try
                {
                    var psi = new ProcessStartInfo(c, "--version")
                    {
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        UseShellExecute = false,
                        CreateNoWindow = true,
                    };
                    using var p = Process.Start(psi);
                    if (p != null && p.WaitForExit(3000) && p.ExitCode == 0)
                        return c;
                }
                catch { }
            }
            return null;
        }

        /// <summary>Creates the isolated venv and installs mediapipe + opencv-python-headless.</summary>
        public Task<bool> InstallEnvironmentAsync()
        {
            if (IsInstalling)
                return Task.FromResult(false);

            IsInstalling = true;
            ErrorMessage = null;
            StatusMessage = "Finding Python 3.10-3.12...";

            return Task.Run(() =>
            {
                try
                {
                    string basePy = FindBasePython();
                    if (basePy == null)
                    {
                        ErrorMessage = "Python 3 not found on PATH (or use Browser Tracker instead).";
                        StatusMessage = "Install failed";
                        return false;
                    }

                    if (!File.Exists(VenvPython))
                    {
                        StatusMessage = $"Creating venv with {Path.GetFileName(basePy)}...";
                        if (!RunHidden(basePy, $"-m venv \"{VenvDir}\"", out string err))
                        {
                            ErrorMessage = $"venv creation failed: {err}";
                            StatusMessage = "Install failed";
                            return false;
                        }
                    }

                    StatusMessage = "Installing mediapipe & opencv-python-headless...";
                    if (
                        !RunHidden(
                            VenvPython,
                            "-m pip install --upgrade --quiet mediapipe opencv-python-headless",
                            out string pipErr
                        )
                    )
                    {
                        ErrorMessage = $"pip install failed: {pipErr}";
                        StatusMessage = "Install failed";
                        return false;
                    }

                    StatusMessage = "Tracker ready!";
                    return true;
                }
                catch (Exception ex)
                {
                    ErrorMessage = ex.Message;
                    StatusMessage = "Install failed";
                    return false;
                }
                finally
                {
                    IsInstalling = false;
                }
            });
        }

        static bool RunHidden(string exe, string args, out string stderr)
        {
            var psi = new ProcessStartInfo(exe, args)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            using var p = Process.Start(psi);
            string err = p.StandardError.ReadToEnd();
            p.StandardOutput.ReadToEnd();
            p.WaitForExit();
            stderr = string.IsNullOrWhiteSpace(err) ? $"exit code {p.ExitCode}" : err.Trim();
            return p.ExitCode == 0;
        }

        public void Start(VTuberConfig cfg)
        {
            Stop();
            ErrorMessage = null;

            string script = FindTrackerScript();
            if (script == null)
            {
                ErrorMessage = "face_tracker/tracker.py not found.";
                StatusMessage = "Error";
                return;
            }

            string pythonExe = File.Exists(VenvPython) ? VenvPython : FindBasePython();
            if (pythonExe == null)
            {
                ErrorMessage = "Python not found. Click 'Install Tracker' or use Browser Tracker.";
                StatusMessage = "Error";
                return;
            }

            string device = string.IsNullOrWhiteSpace(cfg.CameraDevice) ? "0" : cfg.CameraDevice;
            string previewFlag = cfg.ShowWebcamPreview ? " --preview" : "";
            string mirrorFlag = cfg.Mirror ? " --mirror" : "";
            string args =
                $"\"{script}\" --device \"{device}\" --width {cfg.CameraWidth} --height {cfg.CameraHeight} "
                + $"--fps {cfg.CameraFps} --model \"{ModelPath}\"{previewFlag}{mirrorFlag}";

            try
            {
                var psi = new ProcessStartInfo(pythonExe, args)
                {
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                };
                psi.Environment["PYTHONUNBUFFERED"] = "1";
                // Suppress noisy MediaPipe/TF Lite C++ info logs on stderr
                psi.Environment["GLOG_minloglevel"] = "2";
                psi.Environment["TF_CPP_MIN_LOG_LEVEL"] = "2";

                _cts = new CancellationTokenSource();
                _proc = Process.Start(psi);
                StatusMessage = "Starting webcam...";

                var proc = _proc;
                var ct = _cts.Token;
                Task.Run(() => ReadLoop(proc, ct), ct);
                Task.Run(() => DrainStderr(proc, ct), ct);
            }
            catch (Exception ex)
            {
                ErrorMessage = ex.Message;
                StatusMessage = "Start failed";
                Stop();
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

            _state.ClearSignal();
            StatusMessage = "Stopped";
        }

        void ReadLoop(Process proc, CancellationToken ct)
        {
            try
            {
                using var reader = proc.StandardOutput;
                while (!ct.IsCancellationRequested)
                {
                    string line = reader.ReadLine();
                    if (line == null)
                        break;
                    if (line.Length == 0 || line[0] != '{')
                        continue;

                    try
                    {
                        var jo = JObject.Parse(line);
                        string type = jo.Value<string>("type");
                        if (type == "frame")
                        {
                            var frame = ParseTrackingJson(jo);
                            _state.PushFrame(in frame, "Webcam");
                            StatusMessage = frame.FaceDetected
                                ? $"Tracking ({frame.TrackerFps:F0} FPS)"
                                : "No face detected";

                            string previewB64 = jo.Value<string>("preview");
                            if (!string.IsNullOrEmpty(previewB64))
                                DecodePreview(previewB64);
                        }
                        else if (type == "status")
                        {
                            StatusMessage = jo.Value<string>("message") ?? StatusMessage;
                        }
                        else if (type == "ready")
                        {
                            StatusMessage = "Webcam active";
                        }
                        else if (type == "error")
                        {
                            ErrorMessage = jo.Value<string>("message") ?? "Tracker error";
                            StatusMessage = "Error";
                        }
                    }
                    catch { }
                }
            }
            catch { }
            finally
            {
                if (!ct.IsCancellationRequested && ErrorMessage == null)
                    StatusMessage = "Stopped";
            }
        }

        void DrainStderr(Process proc, CancellationToken ct)
        {
            try
            {
                using var reader = proc.StandardError;
                while (!ct.IsCancellationRequested)
                {
                    string line = reader.ReadLine();
                    if (line == null)
                        break;
                    if (line.Contains("ModuleNotFoundError") || line.Contains("ImportError"))
                        ErrorMessage = "Tracker Python packages missing — click 'Install Tracker'.";
                }
            }
            catch { }
        }

        void DecodePreview(string b64)
        {
            try
            {
                byte[] jpg = Convert.FromBase64String(b64);
                using var img = Image.Load<Rgba32>(jpg);
                int w = img.Width,
                    h = img.Height;
                var rgba = new byte[w * h * 4];
                img.CopyPixelDataTo(rgba);
                lock (_previewLock)
                {
                    _previewRgba = rgba;
                    _previewW = w;
                    _previewH = h;
                    _previewSeq++;
                }
            }
            catch { }
        }

        /// <summary>Returns the latest decoded RGBA webcam preview if newer than <paramref name="lastSeq"/>.</summary>
        public bool TryTakePreview(ref long lastSeq, out byte[] rgba, out int width, out int height)
        {
            lock (_previewLock)
            {
                if (_previewRgba == null || _previewSeq == lastSeq)
                {
                    rgba = null;
                    width = height = 0;
                    return false;
                }
                lastSeq = _previewSeq;
                rgba = _previewRgba;
                width = _previewW;
                height = _previewH;
                return true;
            }
        }

        /// <summary>Parses a shared tracking JSON object (used by both native tracker and browser tracker).</summary>
        public static FaceTrackFrame ParseTrackingJson(JObject jo)
        {
            float F(string k) => jo.Value<float?>(k) ?? 0f;
            return new FaceTrackFrame
            {
                FaceDetected = jo.Value<bool?>("ok") ?? false,
                TrackerFps = F("fps"),
                Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0,
                Yaw = F("yaw"),
                Pitch = F("pitch"),
                Roll = F("roll"),
                HeadX = F("hx"),
                HeadY = F("hy"),
                HeadZ = F("hz"),
                BlinkLeft = F("bl"),
                BlinkRight = F("br"),
                EyeSquintLeft = F("sql"),
                EyeSquintRight = F("sqr"),
                EyeWideLeft = F("wl"),
                EyeWideRight = F("wr"),
                GazeX = F("gx"),
                GazeY = F("gy"),
                JawOpen = F("jaw"),
                MouthSmileLeft = F("sml"),
                MouthSmileRight = F("smr"),
                MouthFrownLeft = F("frl"),
                MouthFrownRight = F("frr"),
                MouthFunnel = F("fnl"),
                MouthPucker = F("pck"),
                MouthClose = F("mcl"),
                MouthUpperUpLeft = F("mul"),
                MouthUpperUpRight = F("mur"),
                MouthLowerDownLeft = F("mdl"),
                MouthLowerDownRight = F("mdr"),
                MouthStretchLeft = F("msl"),
                MouthStretchRight = F("msr"),
                MouthPressLeft = F("mpl"),
                MouthPressRight = F("mpr"),
                MouthShrugLower = F("mshl"),
                MouthShrugUpper = F("mshu"),
                MouthLeft = F("ml"),
                MouthRight = F("mr"),
                CheekPuff = F("cp"),
                CheekSquintLeft = F("csl"),
                CheekSquintRight = F("csr"),
                BrowInnerUp = F("biu"),
                BrowDownLeft = F("bdl"),
                BrowDownRight = F("bdr"),
                BrowOuterUpLeft = F("bol"),
                BrowOuterUpRight = F("bor"),
            };
        }

        public void Dispose() => Stop();
    }
}
