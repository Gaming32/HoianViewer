using System;

namespace PlayerViewer.VTuber
{
    /// <summary>Persisted settings for VTuber face tracking and OBS output.</summary>
    public class VTuberConfig
    {
        public bool Enabled = false;
        public string CameraDevice = ""; // e.g. "/dev/video4" on Linux or "0" on Windows
        public int CameraWidth = 640;
        public int CameraHeight = 480;
        public int CameraFps = 30;
        public bool ShowWebcamPreview = true;

        // Tracking tuning
        public bool Mirror = true;
        public float Smoothing = 0.35f; // 0 = raw/snappy, 1 = heavy smoothing
        public float HeadYawGain = 1.15f;
        public float HeadPitchGain = 1.15f;
        public float HeadRollGain = 1.0f;
        public float BodyLeanGain = 0.45f;
        public bool NeutralizeAnimHead = true; // cancel base animation's head bob so webcam owns the head
        public float EyeGazeGain = 1.1f;
        public float BlinkSensitivity = 1.15f;
        public bool LinkEyeBlinks = false; // false = track left/right eyes independently for winking!
        public float MouthOpenGain = 1.0f;
        public float MouthSmileGain = 1.0f;
        public float BrowGain = 1.1f;
        public bool AutoMouthShapes = true;  // auto-switch Mouth00..Mouth04 on big smiles/O-mouths
        public bool AutoHappyEyes = true;    // ^ ^ eyes on big smile + eye squint
        public bool AutoBlinkWhenIdle = true;

        // Microphone Audio Lip-Sync (Visemes: A / I / U / E / O / S)
        public bool AudioLipSyncEnabled = false;
        public string AudioDevice = ""; // empty = default system microphone
        public float AudioGateDb = -40f;
        public float AudioGain = 1.2f;

        // OBS Browser Source Web Server
        public bool ObsAutoStart = false;
        public int ObsPort = 8765;
        public int ObsResIndex = 0; // 0=1280x720, 1=960x960, 2=1920x1080, 3=720x1280, 4=Match Viewport
        public int ObsFps = 30;     // 30 or 60
        public int ObsSupersample = 1; // 1 or 2
        public bool ObsTransparent = true;

        public void Normalize()
        {
            CameraDevice ??= "";
            CameraWidth = Math.Clamp(CameraWidth, 160, 1920);
            CameraHeight = Math.Clamp(CameraHeight, 120, 1080);
            CameraFps = Math.Clamp(CameraFps, 15, 60);
            Smoothing = Math.Clamp(Smoothing, 0f, 1f);
            HeadYawGain = Math.Clamp(HeadYawGain, 0f, 2.5f);
            HeadPitchGain = Math.Clamp(HeadPitchGain, 0f, 2.5f);
            HeadRollGain = Math.Clamp(HeadRollGain, 0f, 2.5f);
            BodyLeanGain = Math.Clamp(BodyLeanGain, 0f, 2.0f);
            EyeGazeGain = Math.Clamp(EyeGazeGain, 0f, 2.5f);
            BlinkSensitivity = Math.Clamp(BlinkSensitivity, 0.25f, 2.5f);
            MouthOpenGain = Math.Clamp(MouthOpenGain, 0f, 2.5f);
            MouthSmileGain = Math.Clamp(MouthSmileGain, 0f, 2.5f);
            BrowGain = Math.Clamp(BrowGain, 0f, 2.5f);
            AudioDevice ??= "";
            AudioGateDb = Math.Clamp(AudioGateDb, -65f, -5f);
            AudioGain = Math.Clamp(AudioGain, 0.2f, 3.0f);
            ObsPort = Math.Clamp(ObsPort, 1024, 65535);
            ObsResIndex = Math.Clamp(ObsResIndex, 0, 4);
            ObsFps = ObsFps >= 45 ? 60 : 30;
            ObsSupersample = Math.Clamp(ObsSupersample, 1, 2);
        }
    }
}
