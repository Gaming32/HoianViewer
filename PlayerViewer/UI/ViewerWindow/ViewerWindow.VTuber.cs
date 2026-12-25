using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using ImGuiNET;
using OpenTK.Graphics.OpenGL;
using PlayerViewer.VTuber;
using Vector2 = System.Numerics.Vector2;
using Vector4 = System.Numerics.Vector4;

namespace PlayerViewer.UI
{
    // VTuber Studio floating window: RGB webcam face tracking, OBS Browser Source web server,
    // rig tuning, expression controls, and live meters.
    public partial class ViewerWindow
    {
        bool _showVTuber;
        bool _vtDirty;

        FaceTrackState _vtuberState;
        SplatoonRigDriver _vtuberRig;
        WebcamFaceTracker _webcamTracker;
        ObsStreamServer _obsServer;

        List<CameraDeviceInfo> _cameras = new();
        int _selectedCamIdx;

        // Live webcam preview GL texture
        int _camPreviewTex;
        int _camPreviewW, _camPreviewH;
        long _camPreviewSeq;

        // OBS frame pacing timer
        readonly Stopwatch _obsFrameClock = Stopwatch.StartNew();
        double _obsNextFrameTime;

        // Manual test pose (lets the user test/tune the Splatoon facial rig even without a camera)
        bool _vtuberManualTest;
        FaceTrackFrame _manualTestFrame;

        // Short status feedback for "Copy URL" button
        string _obsCopyNote;
        double _obsCopyNoteUntil;

        static readonly (string Label, int W, int H)[] ObsResolutions =
        {
            ("1280 x 720 (720p)", 1280, 720),
            ("960 x 960 (Square)", 960, 960),
            ("1920 x 1080 (1080p)", 1920, 1080),
            ("720 x 1280 (Portrait)", 720, 1280),
            ("Match Viewport", 0, 0),
        };

        static readonly string[] ObsResLabels = Array.ConvertAll(ObsResolutions, r => r.Label);

        static readonly (string Label, VTuberExpression Expr)[] ExpressionButtons =
        {
            ("Auto", VTuberExpression.Auto),
            ("Neutral", VTuberExpression.Neutral),
            ("Happy ^ ^", VTuberExpression.Happy),
            ("Wince > <", VTuberExpression.Wince),
            ("Angry", VTuberExpression.Angry),
            ("Surprised", VTuberExpression.Surprised),
            ("Smirk", VTuberExpression.Smirk),
        };

        VTuberConfig VT => _config.VTuber;

        bool ObsStreamingActive =>
            _obsServer != null && _obsServer.IsRunning && (_obsServer.ClientCount > 0 || _vtuberState?.FaceActive == true);

        void InitVTuber()
        {
            _vtuberState = new FaceTrackState();
            _vtuberRig = new SplatoonRigDriver();
            _webcamTracker = new WebcamFaceTracker(_vtuberState);
            _obsServer = new ObsStreamServer(_vtuberState);
            RefreshCameras();

            if (VT.ObsAutoStart)
                _obsServer.Start(VT.ObsPort);
        }

        void RefreshCameras()
        {
            _cameras = WebcamFaceTracker.EnumerateCameras();
            _selectedCamIdx = 0;
            if (!string.IsNullOrEmpty(VT.CameraDevice))
            {
                int found = _cameras.FindIndex(c => c.Id == VT.CameraDevice);
                if (found >= 0)
                    _selectedCamIdx = found;
            }
            else if (_cameras.Count > 0)
            {
                // On Linux skip capture cards if a real webcam is present
                int webcamIdx = _cameras.FindIndex(c =>
                    c.DisplayName.Contains("Webcam", StringComparison.OrdinalIgnoreCase)
                    || c.DisplayName.Contains("Camera", StringComparison.OrdinalIgnoreCase)
                    || c.DisplayName.Contains("PowerConf", StringComparison.OrdinalIgnoreCase)
                    || c.DisplayName.Contains("C920", StringComparison.OrdinalIgnoreCase)
                    || c.DisplayName.Contains("C922", StringComparison.OrdinalIgnoreCase)
                    || c.DisplayName.Contains("Brio", StringComparison.OrdinalIgnoreCase)
                );
                _selectedCamIdx = webcamIdx >= 0 ? webcamIdx : 0;
                VT.CameraDevice = _cameras[_selectedCamIdx].Id;
            }
        }

        void AttachVTuberToScene()
        {
            if (_scene == null || _vtuberRig == null)
                return;

            _scene.OnBeforeAnimUpdate = scene =>
            {
                if (VT.Enabled && _standalone == null && _effect == null)
                    _vtuberRig.PrepareFrame(scene);
            };
            _scene.OnPostAnimUpdate = (scene, dt) =>
            {
                if (VT.Enabled && _standalone == null && _effect == null)
                    _vtuberRig.Apply(scene, in _vtuberState.Smoothed, VT, dt);
            };
        }

        void StepVTuber(float dt)
        {
            if (_vtuberState == null)
                return;

            // Global F9 shortcut to recenter neutral head pose while VTuber tracking is active
            if (VT.Enabled && Focused && !ImGui.GetIO().WantTextInput)
            {
                var kb = OpenTK.Input.Keyboard.GetState();
                bool f9 = kb.IsKeyDown(OpenTK.Input.Key.F9);
                if (f9 && !_prevF9)
                    _vtuberState.CalibrateNeutral();
                _prevF9 = f9;
            }

            if (!VT.Enabled)
                return;

            _vtuberState.Step(dt, VT, _vtuberManualTest ? _manualTestFrame : null);
        }

        bool _prevF9;

        void PumpObsStream()
        {
            if (_obsServer == null || !_obsServer.IsRunning || _pipeline == null || ActiveScene == null || _animExporting)
                return;

            // Render a stream frame when any OBS client is connected, or at 2 FPS when idle
            // so /frame.png stays fresh for quick preview/checks without wasting GPU.
            bool hasClients = _obsServer.ClientCount > 0;
            double interval = hasClients ? (1.0 / Math.Max(1, VT.ObsFps)) : 0.5;
            double now = _obsFrameClock.Elapsed.TotalSeconds;
            if (now < _obsNextFrameTime)
                return;
            _obsNextFrameTime = now + interval;

            var (_, presetW, presetH) = ObsResolutions[Math.Clamp(VT.ObsResIndex, 0, ObsResolutions.Length - 1)];
            int w = presetW > 0 ? presetW : Math.Max(64, _pipeline.Width);
            int h = presetH > 0 ? presetH : Math.Max(64, _pipeline.Height);

            var bg = VT.ObsTransparent ? _pipeline.BackgroundColor : BgColorVec;
            _pipeline.CaptureStreamFrame(
                ActiveScene,
                w,
                h,
                VT.ObsSupersample,
                bg,
                VT.ObsTransparent,
                (rgba, fw, fh) => _obsServer.PushFrame(rgba, fw, fh)
            );
        }

        void UpdateCamPreviewTexture()
        {
            if (_webcamTracker == null || !VT.ShowWebcamPreview)
                return;
            if (!_webcamTracker.TryTakePreview(ref _camPreviewSeq, out var rgba, out int w, out int h))
                return;

            if (_camPreviewTex == 0)
            {
                _camPreviewTex = GL.GenTexture();
                GL.BindTexture(TextureTarget.Texture2D, _camPreviewTex);
                GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter, (int)TextureMinFilter.Linear);
                GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter, (int)TextureMagFilter.Linear);
                GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapS, (int)TextureWrapMode.ClampToEdge);
                GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapT, (int)TextureWrapMode.ClampToEdge);
            }
            else
            {
                GL.BindTexture(TextureTarget.Texture2D, _camPreviewTex);
            }

            GL.PixelStore(PixelStoreParameter.UnpackAlignment, 1);
            if (w != _camPreviewW || h != _camPreviewH)
            {
                GL.TexImage2D(
                    TextureTarget.Texture2D,
                    0,
                    PixelInternalFormat.Rgba8,
                    w,
                    h,
                    0,
                    PixelFormat.Rgba,
                    PixelType.UnsignedByte,
                    rgba
                );
                _camPreviewW = w;
                _camPreviewH = h;
            }
            else
            {
                GL.TexSubImage2D(
                    TextureTarget.Texture2D,
                    0,
                    0,
                    0,
                    w,
                    h,
                    PixelFormat.Rgba,
                    PixelType.UnsignedByte,
                    rgba
                );
            }
            GL.PixelStore(PixelStoreParameter.UnpackAlignment, 4);
            GL.BindTexture(TextureTarget.Texture2D, 0);
        }

        void DisposeVTuberGl()
        {
            if (_camPreviewTex != 0)
            {
                GL.DeleteTexture(_camPreviewTex);
                _camPreviewTex = 0;
            }
        }

        void DisposeVTuber()
        {
            _webcamTracker?.Dispose();
            _obsServer?.Dispose();
        }

        void DrawVTuberWindow()
        {
            if (!_showVTuber)
                return;

            UpdateCamPreviewTexture();

            ImGui.SetNextWindowSize(new Vector2(460, 680), ImGuiCond.FirstUseEver);
            if (
                !BeginCardWindow(
                    "VTuber Studio",
                    ref _showVTuber,
                    ImGuiWindowFlags.NoCollapse | ImGuiWindowFlags.NoDocking
                )
            )
            {
                ImGui.End();
                return;
            }

            _vtDirty = false;

            // --- Master Enable + Framing Bar ---
            Widgets.Checkbox(
                "Enable VTuber Face Tracking",
                VT.Enabled,
                v =>
                {
                    VT.Enabled = v;
                    if (!v && _scene != null)
                        _scene.PlayAnim(_scene.CurrentAnimName ?? "Wait", resetHair: false);
                },
                () => _vtDirty = true
            );
            if (_standalone != null || _effect != null)
                Widgets.ColoredText(Theme.Gold, "Switch back to Player view to drive the Splatoon rig.");

            float third = (ImGui.GetContentRegionAvail().X - 2 * ImGui.GetStyle().ItemSpacing.X) / 3f;
            if (Widgets.Button("Bust Shot", new Vector2(third, 0)))
                _pipeline.FramePlayerBust();
            ImGui.SameLine();
            if (Widgets.Button("Face Close-Up", new Vector2(third, 0)))
                _pipeline.FramePlayerFace();
            ImGui.SameLine();
            if (Widgets.Button("Full Body", new Vector2(third, 0)))
                _pipeline.FramePlayer();

            ImGui.Spacing();

            if (Widgets.BeginTabBar("##vtubertabs"))
            {
                if (Widgets.BeginTabItem("Tracking"))
                {
                    DrawVTuberTrackingTab();
                    ImGui.EndTabItem();
                }
                if (Widgets.BeginTabItem("OBS Output"))
                {
                    DrawVTuberObsTab();
                    ImGui.EndTabItem();
                }
                if (Widgets.BeginTabItem("Rig & Tuning"))
                {
                    DrawVTuberTuningTab();
                    ImGui.EndTabItem();
                }
                if (Widgets.BeginTabItem("Expressions"))
                {
                    DrawVTuberExpressionsTab();
                    ImGui.EndTabItem();
                }
                Widgets.EndTabBar();
            }

            if (_vtDirty)
                _config.Save();

            ImGui.End();
        }

        void DrawVTuberTrackingTab()
        {
            Widgets.SectionHeader("Webcam (RGB Video)");

            string[] camLabels = _cameras.Select(c => c.DisplayName).ToArray();
            if (camLabels.Length > 0)
            {
                float btnW = Widgets.ButtonWidth("Refresh");
                ImGui.SetNextItemWidth(-(btnW + ImGui.GetStyle().ItemSpacing.X));
                if (Widgets.ComboIndex("##cam", ref _selectedCamIdx, camLabels))
                {
                    VT.CameraDevice = _cameras[_selectedCamIdx].Id;
                    _vtDirty = true;
                    if (_webcamTracker.IsRunning)
                        _webcamTracker.Start(VT);
                }
                ImGui.SameLine();
                if (Widgets.Button("Refresh"))
                    RefreshCameras();
            }

            bool envReady = WebcamFaceTracker.IsEnvironmentReady();
            bool running = _webcamTracker.IsRunning;

            if (!envReady)
            {
                Widgets.WrappedText(
                    "First-time setup installs MediaPipe + OpenCV into a local folder for RGB webcam tracking (no infrared needed)."
                );
                if (
                    Widgets.Button(
                        _webcamTracker.IsInstalling ? "Installing..." : "Install Webcam Tracker",
                        new Vector2(-1, 0),
                        accent: true
                    ) && !_webcamTracker.IsInstalling
                )
                {
                    _ = _webcamTracker.InstallEnvironmentAsync();
                }
            }
            else
            {
                float half = (ImGui.GetContentRegionAvail().X - ImGui.GetStyle().ItemSpacing.X) * 0.5f;
                if (
                    Widgets.Button(
                        running ? "Stop Webcam" : "Start Webcam",
                        new Vector2(half, 0),
                        accent: !running
                    )
                )
                {
                    if (running)
                    {
                        _webcamTracker.Stop();
                    }
                    else
                    {
                        VT.Enabled = true;
                        _vtDirty = true;
                        _vtuberManualTest = false;
                        _webcamTracker.Start(VT);
                    }
                }
                ImGui.SameLine();
                if (Widgets.Button("Recenter Neutral (F9)", new Vector2(half, 0)))
                    _vtuberState.CalibrateNeutral();
                Widgets.ItemTooltip("Sets your current head pose & position as neutral forward.");
            }

            // Status readout
            var statusColor = _vtuberState.FaceActive
                ? new Vector4(0.35f, 0.90f, 0.52f, 1f)
                : running
                    ? Theme.Gold
                    : Theme.TextDim;
            string statusLine = _vtuberState.HasRecentSignal
                ? $"{_vtuberState.ActiveSource}: {(_vtuberState.FaceActive ? $"Face Locked ({_vtuberState.Smoothed.TrackerFps:F0} FPS)" : "Searching for face...")}"
                : _webcamTracker.StatusMessage;
            Widgets.ColoredText(statusColor, statusLine);

            if (!string.IsNullOrEmpty(_webcamTracker.ErrorMessage))
                Widgets.ErrorText(_webcamTracker.ErrorMessage);

            // Live webcam preview checkbox + image
            Widgets.Checkbox(
                "Show webcam preview & landmarks",
                VT.ShowWebcamPreview,
                v =>
                {
                    VT.ShowWebcamPreview = v;
                    if (_webcamTracker.IsRunning)
                        _webcamTracker.Start(VT);
                },
                () => _vtDirty = true
            );

            if (VT.ShowWebcamPreview && _camPreviewTex != 0 && _camPreviewW > 0 && _camPreviewH > 0 && running)
            {
                float availW = Math.Min(ImGui.GetContentRegionAvail().X, 320f);
                float aspect = (float)_camPreviewH / _camPreviewW;
                var imgSize = new Vector2(availW, availW * aspect);
                ImGui.Image((IntPtr)_camPreviewTex, imgSize);
            }

            Widgets.SectionHeader("Browser Webcam Tracker (Zero-Install Fallback)");
            Widgets.WrappedText(
                "Runs MediaPipe FaceLandmarker directly in Firefox/Chrome and streams to HoianViewer over WebSocket."
            );
            if (Widgets.Button("Open Browser Tracker", new Vector2(-1, 0)))
            {
                if (!_obsServer.IsRunning)
                    _obsServer.Start(VT.ObsPort);
                if (_obsServer.IsRunning)
                {
                    VT.Enabled = true;
                    _vtDirty = true;
                    _vtuberManualTest = false;
                    OpenUrl(_obsServer.TrackerUrl);
                }
            }

            // Live tracking meters
            Widgets.SectionHeader("Live Tracking Telemetry");
            var s = _vtuberState.Smoothed;
            DrawMeter("Head Yaw", (s.Yaw + 45f) / 90f, $"{s.Yaw:+0.0;-0.0;0.0} deg");
            DrawMeter("Head Pitch", (s.Pitch + 35f) / 70f, $"{s.Pitch:+0.0;-0.0;0.0} deg");
            DrawMeter("Head Roll", (s.Roll + 35f) / 70f, $"{s.Roll:+0.0;-0.0;0.0} deg");
            DrawMeter("Blink L / R", Math.Max(s.BlinkLeft, s.BlinkRight), $"L:{s.BlinkLeft:0.00} R:{s.BlinkRight:0.00}");
            DrawMeter("Jaw Open", s.JawOpen, $"{s.JawOpen * 100f:0}%");
            DrawMeter("Smile", (s.MouthSmileLeft + s.MouthSmileRight) * 0.5f, $"{(s.MouthSmileLeft + s.MouthSmileRight) * 50f:0}%");
            DrawMeter("Brow Raise", s.BrowInnerUp, $"{s.BrowInnerUp * 100f:0}%");
        }

        void DrawVTuberObsTab()
        {
            Widgets.SectionHeader("OBS Browser Source Server");
            Widgets.WrappedText(
                "Streams the rendered Splatoon character with true alpha transparency to an OBS Browser Source over localhost (no chroma key needed)."
            );

            bool running = _obsServer.IsRunning;
            if (
                Widgets.Button(
                    running ? "Stop OBS Server" : "Start OBS Server",
                    new Vector2(-1, 0),
                    accent: !running
                )
            )
            {
                if (running)
                    _obsServer.Stop();
                else
                    _obsServer.Start(VT.ObsPort);
            }

            if (!string.IsNullOrEmpty(_obsServer.ErrorMessage))
                Widgets.ErrorText(_obsServer.ErrorMessage);

            if (running)
            {
                Widgets.ColoredText(
                    new Vector4(0.35f, 0.90f, 0.52f, 1f),
                    $"Running on port {_obsServer.Port} | {_obsServer.ClientCount} OBS client(s) | {_obsServer.StreamFps:F0} FPS"
                );

                ImGui.Spacing();
                Widgets.DimText("OBS Browser Source URL:");
                string url = _obsServer.ObsUrl;
                ImGui.SetNextItemWidth(-1);
                Widgets.LabelPill(url);

                float half = (ImGui.GetContentRegionAvail().X - ImGui.GetStyle().ItemSpacing.X) * 0.5f;
                if (Widgets.Button("Copy OBS URL", new Vector2(half, 0), accent: true))
                {
                    ImGui.SetClipboardText(url);
                    _obsCopyNote = "Copied to clipboard!";
                    _obsCopyNoteUntil = _obsFrameClock.Elapsed.TotalSeconds + 2.5;
                }
                ImGui.SameLine();
                if (Widgets.Button("Preview in Browser", new Vector2(half, 0)))
                    OpenUrl(url + "?debug=1");

                if (_obsCopyNote != null && _obsFrameClock.Elapsed.TotalSeconds < _obsCopyNoteUntil)
                    Widgets.ColoredText(Theme.Gold, _obsCopyNote);
            }

            Widgets.SectionHeader("Stream Settings");

            Widgets.LabeledRow(
                "Port",
                () =>
                {
                    bool portChanged = running && VT.ObsPort != _obsServer.Port;
                    float applyW = portChanged ? Widgets.ButtonWidth("Apply") + ImGui.GetStyle().ItemSpacing.X : 0f;
                    ImGui.SetNextItemWidth(applyW > 0 ? -applyW : -1);
                    Widgets.InputInt(
                        "##obsport",
                        VT.ObsPort,
                        v => VT.ObsPort = Math.Clamp(v, 1024, 65535),
                        () => _vtDirty = true
                    );
                    if (portChanged)
                    {
                        ImGui.SameLine();
                        if (Widgets.Button("Apply"))
                            _obsServer.Start(VT.ObsPort);
                    }
                }
            );

            Widgets.LabeledRow(
                "Resolution",
                () =>
                {
                    ImGui.SetNextItemWidth(-1);
                    int idx = VT.ObsResIndex;
                    if (Widgets.ComboIndex("##obsres", ref idx, ObsResLabels))
                    {
                        VT.ObsResIndex = idx;
                        _vtDirty = true;
                    }
                }
            );

            Widgets.LabeledRow(
                "Frame Rate",
                () =>
                {
                    if (Widgets.RadioButton("30 FPS", VT.ObsFps <= 30))
                    {
                        VT.ObsFps = 30;
                        _vtDirty = true;
                    }
                    ImGui.SameLine();
                    if (Widgets.RadioButton("60 FPS", VT.ObsFps >= 60))
                    {
                        VT.ObsFps = 60;
                        _vtDirty = true;
                    }
                }
            );

            Widgets.LabeledRow(
                "Anti-Aliasing",
                () =>
                {
                    if (Widgets.RadioButton("1x (Fast)", VT.ObsSupersample == 1))
                    {
                        VT.ObsSupersample = 1;
                        _vtDirty = true;
                    }
                    ImGui.SameLine();
                    if (Widgets.RadioButton("2x (Crisp)", VT.ObsSupersample >= 2))
                    {
                        VT.ObsSupersample = 2;
                        _vtDirty = true;
                    }
                }
            );

            Widgets.Checkbox(
                "Transparent Background (Alpha)",
                VT.ObsTransparent,
                v => VT.ObsTransparent = v,
                () => _vtDirty = true
            );

            Widgets.Checkbox(
                "Auto-start OBS Server on launch",
                VT.ObsAutoStart,
                v => VT.ObsAutoStart = v,
                () => _vtDirty = true
            );

            Widgets.SectionHeader("OBS Setup Steps");
            var (_, rw, rh) = ObsResolutions[Math.Clamp(VT.ObsResIndex, 0, ObsResolutions.Length - 1)];
            string sizeHint = rw > 0 ? $"{rw} x {rh}" : "your viewport size";
            Widgets.WrappedText(
                $"1. In OBS Studio, click + under Sources -> Browser.\n"
                + $"2. Paste: http://127.0.0.1:{VT.ObsPort}/obs\n"
                + $"3. Set Width & Height to {sizeHint}.\n"
                + $"4. You can minimize HoianViewer while streaming — OBS will keep updating!"
            );
        }

        void DrawVTuberTuningTab()
        {
            Widgets.SectionHeader("Orientation & Filtering");

            Widgets.Checkbox(
                "Mirror Left / Right",
                VT.Mirror,
                v =>
                {
                    VT.Mirror = v;
                    if (_webcamTracker.IsRunning)
                        _webcamTracker.Start(VT);
                },
                () => _vtDirty = true
            );

            Widgets.Checkbox(
                "Override Animation Head Motion",
                VT.NeutralizeAnimHead,
                v => VT.NeutralizeAnimHead = v,
                () => _vtDirty = true
            );
            Widgets.ItemTooltip("Cancels the base animation's idle head turns while keeping body breathing and arms alive.");

            Widgets.Checkbox(
                "Auto-Blink when no face detected",
                VT.AutoBlinkWhenIdle,
                v => VT.AutoBlinkWhenIdle = v,
                () => _vtDirty = true
            );

            ImGui.SetNextItemWidth(-1);
            Widgets.SliderFloat(
                "##vtsmooth",
                VT.Smoothing,
                0f,
                1f,
                v => VT.Smoothing = v,
                () => _vtDirty = true,
                "Smoothing %.2f"
            );

            Widgets.SectionHeader("Head & Body Gains");
            ImGui.SetNextItemWidth(-1);
            Widgets.SliderFloat("##vtyaw", VT.HeadYawGain, 0f, 2.2f, v => VT.HeadYawGain = v, () => _vtDirty = true, "Head Yaw %.2fx");
            ImGui.SetNextItemWidth(-1);
            Widgets.SliderFloat("##vtpitch", VT.HeadPitchGain, 0f, 2.2f, v => VT.HeadPitchGain = v, () => _vtDirty = true, "Head Pitch %.2fx");
            ImGui.SetNextItemWidth(-1);
            Widgets.SliderFloat("##vtroll", VT.HeadRollGain, 0f, 2.0f, v => VT.HeadRollGain = v, () => _vtDirty = true, "Head Roll %.2fx");
            ImGui.SetNextItemWidth(-1);
            Widgets.SliderFloat("##vtlean", VT.BodyLeanGain, 0f, 1.5f, v => VT.BodyLeanGain = v, () => _vtDirty = true, "Body Sway / Lean %.2fx");

            Widgets.SectionHeader("Face & Expression Gains");
            ImGui.SetNextItemWidth(-1);
            Widgets.SliderFloat("##vtgaze", VT.EyeGazeGain, 0f, 2.2f, v => VT.EyeGazeGain = v, () => _vtDirty = true, "Eye Gaze %.2fx");
            ImGui.SetNextItemWidth(-1);
            Widgets.SliderFloat("##vtblink", VT.BlinkSensitivity, 0.3f, 2.2f, v => VT.BlinkSensitivity = v, () => _vtDirty = true, "Blink Sensitivity %.2fx");
            ImGui.SetNextItemWidth(-1);
            Widgets.SliderFloat("##vtjaw", VT.MouthOpenGain, 0f, 2.2f, v => VT.MouthOpenGain = v, () => _vtDirty = true, "Mouth Open %.2fx");
            ImGui.SetNextItemWidth(-1);
            Widgets.SliderFloat("##vtsmile", VT.MouthSmileGain, 0f, 2.0f, v => VT.MouthSmileGain = v, () => _vtDirty = true, "Mouth Smile %.2fx");
            ImGui.SetNextItemWidth(-1);
            Widgets.SliderFloat("##vtbrow", VT.BrowGain, 0f, 2.0f, v => VT.BrowGain = v, () => _vtDirty = true, "Eyebrows %.2fx");

            Widgets.Checkbox(
                "Auto Mouth Shapes (Mouth00..04)",
                VT.AutoMouthShapes,
                v => VT.AutoMouthShapes = v,
                () => _vtDirty = true
            );
            Widgets.Checkbox(
                "Auto Happy Eyes (^ ^ on big smile)",
                VT.AutoHappyEyes,
                v => VT.AutoHappyEyes = v,
                () => _vtDirty = true
            );

            ImGui.Spacing();
            if (Widgets.Button("Reset Tracking Gains", new Vector2(-1, 0)))
            {
                var def = new VTuberConfig();
                VT.Smoothing = def.Smoothing;
                VT.HeadYawGain = def.HeadYawGain;
                VT.HeadPitchGain = def.HeadPitchGain;
                VT.HeadRollGain = def.HeadRollGain;
                VT.BodyLeanGain = def.BodyLeanGain;
                VT.EyeGazeGain = def.EyeGazeGain;
                VT.BlinkSensitivity = def.BlinkSensitivity;
                VT.MouthOpenGain = def.MouthOpenGain;
                VT.MouthSmileGain = def.MouthSmileGain;
                VT.BrowGain = def.BrowGain;
                _vtDirty = true;
            }
        }

        void DrawVTuberExpressionsTab()
        {
            Widgets.SectionHeader("Expression Override");
            float half = (ImGui.GetContentRegionAvail().X - ImGui.GetStyle().ItemSpacing.X) * 0.5f;
            for (int i = 0; i < ExpressionButtons.Length; i++)
            {
                var (label, expr) = ExpressionButtons[i];
                bool active = _vtuberRig.Expression == expr;
                if (i % 2 == 1)
                    ImGui.SameLine();
                if (Widgets.Button(label, new Vector2(half, 0), accent: active))
                    _vtuberRig.Expression = expr;
            }

            Widgets.SectionHeader("Manual Rig Test (No Camera Needed)");
            Widgets.Checkbox(
                "Test sliders directly on character",
                _vtuberManualTest,
                v =>
                {
                    _vtuberManualTest = v;
                    if (v)
                    {
                        VT.Enabled = true;
                        _vtDirty = true;
                    }
                }
            );

            if (_vtuberManualTest)
            {
                ImGui.SetNextItemWidth(-1);
                Widgets.SliderFloat("##tyaw", _manualTestFrame.Yaw, -40f, 40f, v => _manualTestFrame.Yaw = v, null, "Yaw %.1f deg");
                ImGui.SetNextItemWidth(-1);
                Widgets.SliderFloat("##tpitch", _manualTestFrame.Pitch, -30f, 30f, v => _manualTestFrame.Pitch = v, null, "Pitch %.1f deg");
                ImGui.SetNextItemWidth(-1);
                Widgets.SliderFloat("##troll", _manualTestFrame.Roll, -30f, 30f, v => _manualTestFrame.Roll = v, null, "Roll %.1f deg");
                ImGui.SetNextItemWidth(-1);
                Widgets.SliderFloat("##tblink", _manualTestFrame.BlinkLeft, 0f, 1f, v => { _manualTestFrame.BlinkLeft = v; _manualTestFrame.BlinkRight = v; }, null, "Blink %.2f");
                ImGui.SetNextItemWidth(-1);
                Widgets.SliderFloat("##tgx", _manualTestFrame.GazeX, -1f, 1f, v => _manualTestFrame.GazeX = v, null, "Eye Gaze X %.2f");
                ImGui.SetNextItemWidth(-1);
                Widgets.SliderFloat("##tgy", _manualTestFrame.GazeY, -1f, 1f, v => _manualTestFrame.GazeY = v, null, "Eye Gaze Y %.2f");
                ImGui.SetNextItemWidth(-1);
                Widgets.SliderFloat("##tjaw", _manualTestFrame.JawOpen, 0f, 1f, v => _manualTestFrame.JawOpen = v, null, "Jaw Open %.2f");
                ImGui.SetNextItemWidth(-1);
                Widgets.SliderFloat("##tsmile", _manualTestFrame.MouthSmileLeft, 0f, 1f, v => { _manualTestFrame.MouthSmileLeft = v; _manualTestFrame.MouthSmileRight = v; }, null, "Smile %.2f");
                ImGui.SetNextItemWidth(-1);
                Widgets.SliderFloat("##tfunnel", _manualTestFrame.MouthFunnel, 0f, 1f, v => _manualTestFrame.MouthFunnel = v, null, "O-Mouth (Funnel) %.2f");
                ImGui.SetNextItemWidth(-1);
                Widgets.SliderFloat("##tbrow", _manualTestFrame.BrowInnerUp, 0f, 1f, v => { _manualTestFrame.BrowInnerUp = v; _manualTestFrame.BrowOuterUpLeft = v; _manualTestFrame.BrowOuterUpRight = v; }, null, "Brow Raise %.2f");
                ImGui.SetNextItemWidth(-1);
                Widgets.SliderFloat("##tbrowd", _manualTestFrame.BrowDownLeft, 0f, 1f, v => { _manualTestFrame.BrowDownLeft = v; _manualTestFrame.BrowDownRight = v; }, null, "Brow Furrow %.2f");

                if (Widgets.Button("Reset Test Sliders", new Vector2(-1, 0)))
                    _manualTestFrame = default;
            }
        }

        static void DrawMeter(string label, float fraction, string overlay)
        {
            Widgets.LabeledRow(
                label,
                () => Widgets.ProgressBar(Math.Clamp(fraction, 0f, 1f), new Vector2(-1, 0), overlay)
            );
        }

        static void OpenUrl(string url)
        {
            try
            {
                if (OperatingSystem.IsWindows())
                    Process.Start(new ProcessStartInfo { FileName = url, UseShellExecute = true });
                else if (OperatingSystem.IsMacOS())
                    Process.Start("open", url);
                else
                    Process.Start("xdg-open", url);
            }
            catch { }
        }
    }
}
