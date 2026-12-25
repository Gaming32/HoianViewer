using System;

namespace PlayerViewer.VTuber
{
    /// <summary>Manual or auto expression overrides supported by Splatoon's facial rig.</summary>
    public enum VTuberExpression
    {
        Auto = 0,
        Neutral = 1,
        Happy = 2,      // ^ ^ eyelids (M_Eyelids_Opa.5) + smile
        Wince = 3,      // > < eyelids (M_Eyelids_Opa.4)
        Angry = 4,      // Furrowed brows + tight mouth
        Surprised = 5,  // Wide eyes + raised brows + Mouth04
        Smirk = 6,      // Mouth01 + asymmetric brow
    }

    /// <summary>
    /// Raw face tracking sample delivered by any tracker backend (native MediaPipe webcam,
    /// browser MediaPipe WebSocket, or manual test controls). Angles are in degrees;
    /// blendshapes are normalized 0..1; gaze is -1..1.
    /// </summary>
    public struct FaceTrackFrame
    {
        public bool FaceDetected;
        public double Timestamp;
        public float TrackerFps;

        // 3D head pose in degrees (camera/user space before mirroring)
        public float Yaw;    // + = turning user's head left
        public float Pitch;  // + = looking up
        public float Roll;   // + = tilting head counter-clockwise (ear toward left shoulder)

        // Head position relative to camera frame (roughly -1..1, Z = scale/depth)
        public float HeadX;
        public float HeadY;
        public float HeadZ;

        // Eyes
        public float BlinkLeft;
        public float BlinkRight;
        public float EyeSquintLeft;
        public float EyeSquintRight;
        public float EyeWideLeft;
        public float EyeWideRight;
        public float GazeX; // -1 = left, +1 = right
        public float GazeY; // -1 = down, +1 = up

        // Mouth & cheeks
        public float JawOpen;
        public float MouthSmileLeft;
        public float MouthSmileRight;
        public float MouthFrownLeft;
        public float MouthFrownRight;
        public float MouthFunnel;
        public float MouthPucker;
        public float MouthClose;
        public float CheekPuff;
        public float CheekSquintLeft;
        public float CheekSquintRight;

        // Eyebrows
        public float BrowInnerUp;
        public float BrowDownLeft;
        public float BrowDownRight;
        public float BrowOuterUpLeft;
        public float BrowOuterUpRight;
    }

    /// <summary>
    /// Holds calibrated, One-Euro smoothed tracking state consumed every frame by the
    /// Splatoon rig driver. Also runs gentle idle auto-blink when no face is detected.
    /// </summary>
    public sealed class FaceTrackState
    {
        readonly object _lock = new();
        FaceTrackFrame _latestRaw;
        long _rawSeq;
        long _appliedSeq;
        DateTime _lastPacketUtc = DateTime.MinValue;

        // Neutral calibration offsets captured on "Recenter"
        public float NeutralYaw { get; private set; }
        public float NeutralPitch { get; private set; }
        public float NeutralRoll { get; private set; }
        public float NeutralX { get; private set; }
        public float NeutralY { get; private set; }
        public float NeutralZ { get; private set; }
        bool _hasAutoCalibrated;

        // One-Euro filters for each channel
        readonly OneEuroFilter _fYaw = new();
        readonly OneEuroFilter _fPitch = new();
        readonly OneEuroFilter _fRoll = new();
        readonly OneEuroFilter _fHeadX = new();
        readonly OneEuroFilter _fHeadY = new();
        readonly OneEuroFilter _fHeadZ = new();
        readonly OneEuroFilter _fBlinkL = new();
        readonly OneEuroFilter _fBlinkR = new();
        readonly OneEuroFilter _fGazeX = new();
        readonly OneEuroFilter _fGazeY = new();
        readonly OneEuroFilter _fJaw = new();
        readonly OneEuroFilter _fSmileL = new();
        readonly OneEuroFilter _fSmileR = new();
        readonly OneEuroFilter _fFrownL = new();
        readonly OneEuroFilter _fFrownR = new();
        readonly OneEuroFilter _fFunnel = new();
        readonly OneEuroFilter _fPucker = new();
        readonly OneEuroFilter _fCheekL = new();
        readonly OneEuroFilter _fCheekR = new();
        readonly OneEuroFilter _fBrowInner = new();
        readonly OneEuroFilter _fBrowDownL = new();
        readonly OneEuroFilter _fBrowDownR = new();
        readonly OneEuroFilter _fBrowOutL = new();
        readonly OneEuroFilter _fBrowOutR = new();
        readonly OneEuroFilter _fSquintL = new();
        readonly OneEuroFilter _fSquintR = new();

        // Smoothed output exposed to the rig & UI meters
        public FaceTrackFrame Smoothed;
        public FaceTrackFrame LatestRaw
        {
            get
            {
                lock (_lock)
                    return _latestRaw;
            }
        }

        public bool HasRecentSignal => (DateTime.UtcNow - _lastPacketUtc).TotalSeconds < 1.5;
        public bool FaceActive => HasRecentSignal && Smoothed.FaceDetected;
        public string ActiveSource { get; private set; } = "None";

        // Auto-blink state used when face tracking is idle/lost
        float _autoBlinkTimer = 2.5f;
        float _autoBlinkPhase = -1f;
        readonly Random _rng = new();

        /// <summary>Thread-safe ingestion of a new frame from any tracker source.</summary>
        public void PushFrame(in FaceTrackFrame frame, string source)
        {
            lock (_lock)
            {
                _latestRaw = frame;
                _rawSeq++;
                _lastPacketUtc = DateTime.UtcNow;
                ActiveSource = source;
            }
        }

        /// <summary>Sets the current raw head pose/position as neutral forward.</summary>
        public void CalibrateNeutral()
        {
            lock (_lock)
            {
                if (!_latestRaw.FaceDetected)
                    return;
                NeutralYaw = _latestRaw.Yaw;
                NeutralPitch = _latestRaw.Pitch;
                NeutralRoll = _latestRaw.Roll;
                NeutralX = _latestRaw.HeadX;
                NeutralY = _latestRaw.HeadY;
                NeutralZ = _latestRaw.HeadZ;
                _hasAutoCalibrated = true;
            }
        }

        public void ResetCalibration()
        {
            NeutralYaw = NeutralPitch = NeutralRoll = 0f;
            NeutralX = NeutralY = NeutralZ = 0f;
            _hasAutoCalibrated = false;
        }

        public void ClearSignal()
        {
            lock (_lock)
            {
                _latestRaw = default;
                _lastPacketUtc = DateTime.MinValue;
                ActiveSource = "None";
            }
            _hasAutoCalibrated = false;
        }

        /// <summary>
        /// Advances smoothing and fallback auto-blink for the render frame.
        /// When <paramref name="manualTest"/> is provided and no live camera face is active,
        /// uses those values directly so the user can preview/tune the rig without a webcam.
        /// </summary>
        public void Step(float dt, VTuberConfig cfg, FaceTrackFrame? manualTest = null)
        {
            FaceTrackFrame raw;
            bool live;
            lock (_lock)
            {
                raw = _latestRaw;
                live = (DateTime.UtcNow - _lastPacketUtc).TotalSeconds < 1.5;
                if (live && raw.FaceDetected && !_hasAutoCalibrated && _rawSeq != _appliedSeq)
                {
                    // Auto-center gently on the very first detected face so the user
                    // immediately faces the camera even if the webcam is mounted above the monitor.
                    NeutralYaw = raw.Yaw;
                    NeutralPitch = raw.Pitch;
                    NeutralRoll = raw.Roll;
                    NeutralX = raw.HeadX;
                    NeutralY = raw.HeadY;
                    NeutralZ = raw.HeadZ;
                    _hasAutoCalibrated = true;
                }
                _appliedSeq = _rawSeq;
            }

            if (!live && manualTest.HasValue)
            {
                Smoothed = manualTest.Value;
                Smoothed.FaceDetected = true;
                return;
            }

            // Map Smoothing slider [0..1] (0 = snappy, 1 = very smooth) to One-Euro minCutoff & beta
            float smooth = Math.Clamp(cfg.Smoothing, 0f, 1f);
            float headCutoff = MathHelperLerp(5.0f, 0.55f, smooth);
            float headBeta = MathHelperLerp(0.18f, 0.015f, smooth);
            float faceCutoff = MathHelperLerp(8.0f, 1.4f, smooth);
            float faceBeta = MathHelperLerp(0.25f, 0.04f, smooth);
            float blinkCutoff = MathHelperLerp(14.0f, 4.0f, smooth);

            bool detected = live && raw.FaceDetected;
            Smoothed.FaceDetected = detected;
            Smoothed.TrackerFps = live ? raw.TrackerFps : 0f;
            Smoothed.Timestamp = raw.Timestamp;

            float tYaw = detected ? raw.Yaw - NeutralYaw : 0f;
            float tPitch = detected ? raw.Pitch - NeutralPitch : 0f;
            float tRoll = detected ? raw.Roll - NeutralRoll : 0f;
            float tX = detected ? raw.HeadX - NeutralX : 0f;
            float tY = detected ? raw.HeadY - NeutralY : 0f;
            float tZ = detected ? raw.HeadZ - NeutralZ : 0f;

            // When face is lost, drift smoothly back toward neutral
            float useHeadCutoff = detected ? headCutoff : 0.8f;
            Smoothed.Yaw = _fYaw.Filter(tYaw, dt, useHeadCutoff, headBeta);
            Smoothed.Pitch = _fPitch.Filter(tPitch, dt, useHeadCutoff, headBeta);
            Smoothed.Roll = _fRoll.Filter(tRoll, dt, useHeadCutoff, headBeta);
            Smoothed.HeadX = _fHeadX.Filter(tX, dt, useHeadCutoff, headBeta);
            Smoothed.HeadY = _fHeadY.Filter(tY, dt, useHeadCutoff, headBeta);
            Smoothed.HeadZ = _fHeadZ.Filter(tZ, dt, useHeadCutoff, headBeta);

            if (detected)
            {
                Smoothed.BlinkLeft = _fBlinkL.Filter(raw.BlinkLeft, dt, blinkCutoff, 0.2f);
                Smoothed.BlinkRight = _fBlinkR.Filter(raw.BlinkRight, dt, blinkCutoff, 0.2f);
                Smoothed.EyeSquintLeft = _fSquintL.Filter(raw.EyeSquintLeft, dt, faceCutoff, faceBeta);
                Smoothed.EyeSquintRight = _fSquintR.Filter(raw.EyeSquintRight, dt, faceCutoff, faceBeta);
                Smoothed.GazeX = _fGazeX.Filter(raw.GazeX, dt, faceCutoff, faceBeta);
                Smoothed.GazeY = _fGazeY.Filter(raw.GazeY, dt, faceCutoff, faceBeta);

                Smoothed.JawOpen = _fJaw.Filter(raw.JawOpen, dt, blinkCutoff, 0.15f);
                Smoothed.MouthSmileLeft = _fSmileL.Filter(raw.MouthSmileLeft, dt, faceCutoff, faceBeta);
                Smoothed.MouthSmileRight = _fSmileR.Filter(raw.MouthSmileRight, dt, faceCutoff, faceBeta);
                Smoothed.MouthFrownLeft = _fFrownL.Filter(raw.MouthFrownLeft, dt, faceCutoff, faceBeta);
                Smoothed.MouthFrownRight = _fFrownR.Filter(raw.MouthFrownRight, dt, faceCutoff, faceBeta);
                Smoothed.MouthFunnel = _fFunnel.Filter(raw.MouthFunnel, dt, faceCutoff, faceBeta);
                Smoothed.MouthPucker = _fPucker.Filter(raw.MouthPucker, dt, faceCutoff, faceBeta);
                Smoothed.CheekSquintLeft = _fCheekL.Filter(raw.CheekSquintLeft, dt, faceCutoff, faceBeta);
                Smoothed.CheekSquintRight = _fCheekR.Filter(raw.CheekSquintRight, dt, faceCutoff, faceBeta);

                Smoothed.BrowInnerUp = _fBrowInner.Filter(raw.BrowInnerUp, dt, faceCutoff, faceBeta);
                Smoothed.BrowDownLeft = _fBrowDownL.Filter(raw.BrowDownLeft, dt, faceCutoff, faceBeta);
                Smoothed.BrowDownRight = _fBrowDownR.Filter(raw.BrowDownRight, dt, faceCutoff, faceBeta);
                Smoothed.BrowOuterUpLeft = _fBrowOutL.Filter(raw.BrowOuterUpLeft, dt, faceCutoff, faceBeta);
                Smoothed.BrowOuterUpRight = _fBrowOutR.Filter(raw.BrowOuterUpRight, dt, faceCutoff, faceBeta);
            }
            else
            {
                float autoBlink = cfg.AutoBlinkWhenIdle ? StepAutoBlink(dt) : 0f;
                Smoothed.BlinkLeft = _fBlinkL.Filter(autoBlink, dt, 12f, 0.1f);
                Smoothed.BlinkRight = _fBlinkR.Filter(autoBlink, dt, 12f, 0.1f);
                Smoothed.EyeSquintLeft = _fSquintL.Filter(0f, dt, 2f, 0f);
                Smoothed.EyeSquintRight = _fSquintR.Filter(0f, dt, 2f, 0f);
                Smoothed.GazeX = _fGazeX.Filter(0f, dt, 2f, 0f);
                Smoothed.GazeY = _fGazeY.Filter(0f, dt, 2f, 0f);
                Smoothed.JawOpen = _fJaw.Filter(0f, dt, 4f, 0f);
                Smoothed.MouthSmileLeft = _fSmileL.Filter(0f, dt, 2f, 0f);
                Smoothed.MouthSmileRight = _fSmileR.Filter(0f, dt, 2f, 0f);
                Smoothed.MouthFrownLeft = _fFrownL.Filter(0f, dt, 2f, 0f);
                Smoothed.MouthFrownRight = _fFrownR.Filter(0f, dt, 2f, 0f);
                Smoothed.MouthFunnel = _fFunnel.Filter(0f, dt, 2f, 0f);
                Smoothed.MouthPucker = _fPucker.Filter(0f, dt, 2f, 0f);
                Smoothed.CheekSquintLeft = _fCheekL.Filter(0f, dt, 2f, 0f);
                Smoothed.CheekSquintRight = _fCheekR.Filter(0f, dt, 2f, 0f);
                Smoothed.BrowInnerUp = _fBrowInner.Filter(0f, dt, 2f, 0f);
                Smoothed.BrowDownLeft = _fBrowDownL.Filter(0f, dt, 2f, 0f);
                Smoothed.BrowDownRight = _fBrowDownR.Filter(0f, dt, 2f, 0f);
                Smoothed.BrowOuterUpLeft = _fBrowOutL.Filter(0f, dt, 2f, 0f);
                Smoothed.BrowOuterUpRight = _fBrowOutR.Filter(0f, dt, 2f, 0f);
            }
        }

        float StepAutoBlink(float dt)
        {
            if (_autoBlinkPhase >= 0f)
            {
                _autoBlinkPhase += dt / 0.16f;
                if (_autoBlinkPhase >= 1f)
                {
                    _autoBlinkPhase = -1f;
                    _autoBlinkTimer = 2.2f + (float)_rng.NextDouble() * 3.8f;
                    return 0f;
                }
                return MathF.Sin(_autoBlinkPhase * MathF.PI);
            }
            _autoBlinkTimer -= dt;
            if (_autoBlinkTimer <= 0f)
                _autoBlinkPhase = 0f;
            return 0f;
        }

        static float MathHelperLerp(float a, float b, float t) => a + (b - a) * t;
    }
}
