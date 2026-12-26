using System;
using System.Linq;
using BfresEditor;
using BfresLibrary;
using OpenTK;
using PlayerViewer.Player;
using Syroot.Maths;
using Toolbox.Core;
using Vector3 = OpenTK.Vector3;

namespace PlayerViewer.VTuber
{
    /// <summary>
    /// Applies calibrated <see cref="FaceTrackFrame"/> data onto a Splatoon 3 or Splatoon Raiders
    /// <see cref="PlayerScene"/>: spine/neck/head tracking, jaw &amp; mouth corners, eyebrows,
    /// cheeks, eyelid texture-pattern blinking/expressions, eye UV gaze, and mouth mesh shapes.
    /// Runs right after base animation evaluation and before part welding + hair cloth physics,
    /// so headgear, eyebrows, and bphcl hair physics automatically react to every movement.
    /// </summary>
    public sealed class SplatoonRigDriver : IDisposable
    {
        public VTuberExpression Expression = VTuberExpression.Auto;

        readonly EyelidCompositor _eyelids = new();

        public void DisposeGlResources() => _eyelids.ClearCache();
        public void Dispose() => _eyelids.Dispose();

        // Bones that we touch on the human skeleton; reset to rest before animation evaluation
        // so bones absent from the active animation (e.g. Wait has no mouth corner tracks)
        // never accumulate deltas across frames.
        static readonly string[] ControlledBones =
        {
            "Skl_Root",
            "Spine_1",
            "Spine_2",
            "Spine_3",
            "Neck",
            "Head",
            "Head_Eyeblow_L",
            "Head_Eyeblow_R",
            "Head_Intercostal",
            "Head_Cheek_L",
            "Head_Cheek_R",
            "Mouth_Corner_L",
            "Mouth_Corner_R",
            "Mouth_Joe",
            "Teeth_Upper",
            "Teeth_Lower",
        };

        static readonly string[] MouthModels =
        {
            "Mouth00_Model",
            "Mouth01_Model",
            "Mouth02_Model",
            "Mouth03_Model",
            "Mouth04_Model",
        };

        // Hysteresis state for mouth shape auto-switching so rapid speech doesn't flicker
        int _activeMouthIdx;
        float _mouthHoldTimer;

        /// <summary>
        /// Resets VTuber-controlled bone controllers to rest before the base skeletal animation
        /// writes its tracks for this frame.
        /// </summary>
        public void PrepareFrame(PlayerScene scene)
        {
            var skel = scene?.Human?.Skeleton;
            if (skel == null)
                return;

            foreach (var name in ControlledBones)
            {
                var bone = skel.SearchBone(name);
                if (bone == null)
                    continue;
                var ctrl = bone.AnimationController;
                ctrl.Position = bone.Position;
                ctrl.Rotation = bone.Rotation;
                ctrl.Scale = bone.Scale;
                ctrl.UseSegmentScaleCompensate = bone.UseSegmentScaleCompensate;
            }
        }

        /// <summary>
        /// Applies the smoothed tracking frame (and optional real-time microphone audio visemes)
        /// onto <paramref name="scene"/>'s human skeleton and facial materials.
        /// </summary>
        public void Apply(
            PlayerScene scene,
            in FaceTrackFrame track,
            in VisemeFrame audioVisemes,
            VTuberConfig cfg,
            float dt
        )
        {
            if (scene?.Human?.Skeleton == null || scene.Human.ModelAsset == null)
                return;

            var skel = scene.Human.Skeleton;
            float mirrorSign = cfg.Mirror ? 1f : -1f;

            // --- 1. Head, Neck, and Upper Body Rotation + Subtle Lean ---
            // Verified rest local axes for Spine_1..3, Neck, Head:
            //   local X = world +Y (UP)    -> +rotX turns nose toward char LEFT (viewer RIGHT)
            //   local Y = world +Z (FWD)   -> +rotY tilts top toward char RIGHT (viewer LEFT)
            //   local Z = world +X (LEFT)  -> +rotZ nods nose DOWN
            float yawDeg = Math.Clamp(track.Yaw * cfg.HeadYawGain * mirrorSign, -52f, 52f);
            float pitchDeg = Math.Clamp(track.Pitch * cfg.HeadPitchGain, -38f, 38f);
            float rollDeg = Math.Clamp(track.Roll * cfg.HeadRollGain * mirrorSign, -35f, 35f);

            // Body lean from head translation in camera frame
            float leanX = Math.Clamp(track.HeadX * cfg.BodyLeanGain * mirrorSign, -0.35f, 0.35f);
            float leanY = Math.Clamp(track.HeadY * cfg.BodyLeanGain, -0.25f, 0.25f);
            float leanZ = Math.Clamp(track.HeadZ * cfg.BodyLeanGain, -0.25f, 0.25f);

            // Optionally neutralize the base animation's head/neck rotation so Wait's idle head
            // turns don't fight the webcam while body/arms/breathing stay alive.
            if (cfg.NeutralizeAnimHead)
            {
                ResetBoneRotation(skel, "Neck");
                ResetBoneRotation(skel, "Head");
            }

            // Distribute rotation smoothly down the spine chain so the neck never kinks
            ApplySpineHeadRot(skel, "Spine_1", yawDeg * 0.06f, pitchDeg * 0.05f - leanZ * 10f, rollDeg * 0.08f + leanX * 14f);
            ApplySpineHeadRot(skel, "Spine_2", yawDeg * 0.10f, pitchDeg * 0.10f - leanZ * 8f, rollDeg * 0.12f + leanX * 10f);
            ApplySpineHeadRot(skel, "Spine_3", yawDeg * 0.16f, pitchDeg * 0.15f, rollDeg * 0.15f);
            ApplySpineHeadRot(skel, "Neck", yawDeg * 0.28f, pitchDeg * 0.28f, rollDeg * 0.25f);
            ApplySpineHeadRot(skel, "Head", yawDeg * 0.40f, pitchDeg * 0.42f, rollDeg * 0.40f);

            // Subtle body sway/bob on Skl_Root (world-aligned axes)
            if (skel.SearchBone("Skl_Root") is STBone sklRoot)
            {
                sklRoot.AnimationController.Position += new Vector3(
                    leanX * 0.14f,
                    leanY * 0.06f,
                    leanZ * 0.08f
                );
            }

            // --- 2. Facial Expressions & Bones ---
            // Swap L/R blendshapes when mirrored so raising your right eyebrow or smirking right
            // moves the right side of the screen (character's left!).
            float rawSmileL = cfg.Mirror ? track.MouthSmileRight : track.MouthSmileLeft;
            float rawSmileR = cfg.Mirror ? track.MouthSmileLeft : track.MouthSmileRight;
            float rawFrownL = cfg.Mirror ? track.MouthFrownRight : track.MouthFrownLeft;
            float rawFrownR = cfg.Mirror ? track.MouthFrownLeft : track.MouthFrownRight;
            float rawStretchL = cfg.Mirror ? track.MouthStretchRight : track.MouthStretchLeft;
            float rawStretchR = cfg.Mirror ? track.MouthStretchLeft : track.MouthStretchRight;
            float cheekL = cfg.Mirror ? track.CheekSquintRight : track.CheekSquintLeft;
            float cheekR = cfg.Mirror ? track.CheekSquintLeft : track.CheekSquintRight;
            float browDownL = cfg.Mirror ? track.BrowDownRight : track.BrowDownLeft;
            float browDownR = cfg.Mirror ? track.BrowDownLeft : track.BrowDownRight;
            float browOutL = cfg.Mirror ? track.BrowOuterUpRight : track.BrowOuterUpLeft;
            float browOutR = cfg.Mirror ? track.BrowOuterUpLeft : track.BrowOuterUpRight;
            float browInner = track.BrowInnerUp;

            // Proportional webcam mouth opening: slight jaw opening opens the model slightly,
            // half-open opens halfway, and full open reaches the model's full range cleanly.
            float lipSeal = Math.Clamp(
                track.MouthClose * 0.55f + 0.5f * (track.MouthPressLeft + track.MouthPressRight) * 0.30f,
                0f,
                0.85f
            );
            float camOpenRaw = Math.Max(0f, track.JawOpen - lipSeal * 0.45f);
            float camOpenNorm = Math.Clamp((camOpenRaw - 0.04f) / 0.72f, 0f, 1.15f);
            float camOpen = Math.Clamp(MathF.Pow(camOpenNorm, 0.90f) * cfg.MouthOpenGain, 0f, 1.10f);

            // Proportional webcam expression curves (natural smiles, frowns, smirks, puckers)
            float smileL = Math.Clamp(ShapeCurve(rawSmileL, 0.06f, 0.74f, 0.88f) * cfg.MouthSmileGain, 0f, 1.15f);
            float smileR = Math.Clamp(ShapeCurve(rawSmileR, 0.06f, 0.74f, 0.88f) * cfg.MouthSmileGain, 0f, 1.15f);
            float frownL = Math.Clamp(ShapeCurve(rawFrownL, 0.05f, 0.62f, 0.88f) * cfg.MouthSmileGain, 0f, 1.15f);
            float frownR = Math.Clamp(ShapeCurve(rawFrownR, 0.05f, 0.62f, 0.88f) * cfg.MouthSmileGain, 0f, 1.15f);
            float camStretchL = Math.Clamp(ShapeCurve(rawStretchL, 0.06f, 0.68f, 0.90f) * cfg.MouthSmileGain, 0f, 1.0f);
            float camStretchR = Math.Clamp(ShapeCurve(rawStretchR, 0.06f, 0.68f, 0.90f) * cfg.MouthSmileGain, 0f, 1.0f);
            float camFunnel = Math.Clamp(ShapeCurve(track.MouthFunnel, 0.06f, 0.65f, 0.88f) * cfg.MouthSmileGain, 0f, 1.10f);
            float camPucker = Math.Clamp(ShapeCurve(track.MouthPucker, 0.08f, 0.70f, 0.90f) * cfg.MouthSmileGain, 0f, 1.10f);
            float mouthShift = Math.Clamp((track.MouthRight - track.MouthLeft) * mirrorSign * cfg.MouthSmileGain, -1f, 1f);
            float pout = Math.Clamp(track.MouthShrugLower * cfg.MouthSmileGain, 0f, 1f);

            // Real-time microphone audio visemes (A / I / U / E / O / S)
            // Blended smoothly with webcam: audio drives crisp vowel/syllable shapes while
            // webcam preserves your smile, frown, smirk, and silent mouth expressions!
            float audioOpen = 0f,
                audioWide = 0f,
                audioRound = 0f,
                audioPucker = 0f;
            if (cfg.AudioLipSyncEnabled && audioVisemes.Volume > 0.01f)
            {
                audioOpen = Math.Clamp(
                    audioVisemes.A * 0.95f
                        + audioVisemes.O * 0.76f
                        + audioVisemes.E * 0.56f
                        + audioVisemes.U * 0.34f
                        + audioVisemes.I * 0.26f
                        + audioVisemes.S * 0.18f,
                    0f,
                    1.05f
                );
                audioWide = Math.Clamp(
                    audioVisemes.I * 0.90f
                        + audioVisemes.E * 0.60f
                        + audioVisemes.S * 0.32f
                        + audioVisemes.A * 0.18f,
                    0f,
                    1.0f
                );
                audioRound = Math.Clamp(audioVisemes.O * 0.88f + audioVisemes.U * 1.0f, 0f, 1.05f);
                audioPucker = Math.Clamp(audioVisemes.U * 1.0f + audioVisemes.O * 0.45f, 0f, 1.0f);
            }

            float jawOpen = Math.Clamp(Math.Max(camOpen, audioOpen), 0f, 1.10f);
            float funnel = Math.Clamp(Math.Max(camFunnel, audioRound), 0f, 1.10f);
            float pucker = Math.Clamp(Math.Max(camPucker, audioPucker), 0f, 1.10f);
            float stretchL = Math.Clamp(Math.Max(camStretchL, audioWide * 0.85f), 0f, 1.05f);
            float stretchR = Math.Clamp(Math.Max(camStretchR, audioWide * 0.85f), 0f, 1.05f);

            float smileAvg = Math.Clamp((smileL + smileR) * 0.5f, 0f, 1.15f);
            float frownAvg = Math.Clamp((frownL + frownR) * 0.5f, 0f, 1.15f);
            float squintAvg = (track.EyeSquintLeft + track.EyeSquintRight) * 0.5f;

            // Expression overrides bias facial bones & eyelids cleanly
            switch (Expression)
            {
                case VTuberExpression.Happy:
                    smileL = Math.Max(smileL, 0.90f);
                    smileR = Math.Max(smileR, 0.90f);
                    cheekL = Math.Max(cheekL, 0.75f);
                    cheekR = Math.Max(cheekR, 0.75f);
                    break;
                case VTuberExpression.Angry:
                    browDownL = Math.Max(browDownL, 0.9f);
                    browDownR = Math.Max(browDownR, 0.9f);
                    frownL = Math.Max(frownL, 0.75f);
                    frownR = Math.Max(frownR, 0.75f);
                    break;
                case VTuberExpression.Surprised:
                    browInner = Math.Max(browInner, 0.9f);
                    browOutL = Math.Max(browOutL, 0.85f);
                    browOutR = Math.Max(browOutR, 0.85f);
                    jawOpen = Math.Max(jawOpen, 0.75f);
                    funnel = Math.Max(funnel, 0.80f);
                    break;
                case VTuberExpression.Smirk:
                    smileL = Math.Max(smileL, 0.90f);
                    smileR = Math.Min(smileR, 0.10f);
                    frownR = Math.Max(frownR, 0.25f);
                    browOutL = Math.Max(browOutL, 0.55f);
                    break;
            }

            // Jaw bone (Mouth_Joe): proportional 0..62 deg (subtle when slightly open, full when wide)
            if (skel.SearchBone("Mouth_Joe") is STBone jaw)
            {
                float tuckDeg =
                    (1f - Math.Min(jawOpen * 3f, 1f))
                    * Math.Clamp(frownAvg * 0.45f + lipSeal * 0.45f + pout * 0.35f, 0f, 1f)
                    * 7f;
                float jawDeg = Math.Clamp(jawOpen * 62f - tuckDeg, -8f, 70f);
                var jawRot = Quaternion.FromAxisAngle(Vector3.UnitZ, MathHelper.DegreesToRadians(jawDeg));
                jaw.AnimationController.Rotation = jaw.Rotation * jawRot;
            }

            // Mouth corners in Head space:
            //   dP.X = UP/DOWN, dP.Y = FORWARD/BACK, dP.Z = CHAR LEFT (+ for L outward, - for R outward!)
            //   rotY = corner upturn (+ for L, - for R!)
            ApplyMouthCorner(skel, "Mouth_Corner_L", +1f, smileL, frownL, stretchL, funnel, pucker, pout, jawOpen, mouthShift);
            ApplyMouthCorner(skel, "Mouth_Corner_R", -1f, smileR, frownR, stretchR, funnel, pucker, pout, jawOpen, mouthShift);

            // Cheeks (local X = UP, range 0..0.036)
            ApplyCheek(skel, "Head_Cheek_L", Math.Clamp(cheekL * 0.65f + smileL * 0.50f, 0f, 1.1f));
            ApplyCheek(skel, "Head_Cheek_R", Math.Clamp(cheekR * 0.65f + smileR * 0.50f, 0f, 1.1f));

            // Eyebrows (local X = UP, range -0.020..+0.020; welded Eyebrow part follows!)
            float browLiftL = Math.Clamp((browOutL * 0.65f + browInner * 0.45f - browDownL * 0.9f) * cfg.BrowGain, -1f, 1f);
            float browLiftR = Math.Clamp((browOutR * 0.65f + browInner * 0.45f - browDownR * 0.9f) * cfg.BrowGain, -1f, 1f);
            ApplyEyebrow(skel, "Head_Eyeblow_L", browLiftL);
            ApplyEyebrow(skel, "Head_Eyeblow_R", browLiftR);

            // Brow center / furrow (Head_Intercostal: local X = UP, local Y = tilt)
            if (skel.SearchBone("Head_Intercostal") is STBone browMid)
            {
                float furrow = Math.Clamp((browDownL + browDownR) * 0.5f, 0f, 1f);
                float lift = Math.Clamp((browInner - furrow) * cfg.BrowGain, -1f, 1f);
                browMid.AnimationController.Position =
                    browMid.Position + new Vector3(lift * 0.019f, 0f, 0f);
                float asymDeg = Math.Clamp((browLiftL - browLiftR) * 16f, -20f, 20f);
                browMid.AnimationController.Rotation =
                    browMid.Rotation
                    * Quaternion.FromAxisAngle(Vector3.UnitY, MathHelper.DegreesToRadians(asymDeg));
            }

            // Recompute human bone world matrices once after all skeletal edits
            skel.Update();

            // --- 3. Eyelids (M_Eyelids Texture Pattern) ---
            ApplyEyelids(scene, track, cfg, smileAvg, squintAvg);

            // --- 4. Eye Gaze (M_Eye tex_mtx0 UV Scroll) ---
            ApplyEyeGaze(scene, track, cfg, mirrorSign);

            // --- 5. Mouth Shape Visibility (Mouth00..Mouth04) ---
            ApplyMouthShape(scene, cfg, jawOpen, smileAvg, frownAvg, funnel, pucker, MathF.Abs(smileL - smileR), dt);
        }

        static float ShapeCurve(float raw, float deadzone, float fullAt, float gamma)
        {
            float n = Math.Clamp((raw - deadzone) / Math.Max(0.05f, fullAt - deadzone), 0f, 1.25f);
            return MathF.Pow(n, gamma);
        }

        static void ResetBoneRotation(STSkeleton skel, string name)
        {
            if (skel.SearchBone(name) is STBone bone)
                bone.AnimationController.Rotation = bone.Rotation;
        }

        static void ApplySpineHeadRot(
            STSkeleton skel,
            string boneName,
            float yawDeg,
            float pitchDeg,
            float rollDeg
        )
        {
            var bone = skel.SearchBone(boneName);
            if (bone == null)
                return;

            // Local frame: X=Yaw (+left/viewer-right), Y=Roll (-tilt viewer-right), Z=Pitch (-look up)
            var qYaw = Quaternion.FromAxisAngle(Vector3.UnitX, MathHelper.DegreesToRadians(yawDeg));
            var qPitch = Quaternion.FromAxisAngle(Vector3.UnitZ, MathHelper.DegreesToRadians(-pitchDeg));
            var qRoll = Quaternion.FromAxisAngle(Vector3.UnitY, MathHelper.DegreesToRadians(-rollDeg));
            var delta = qYaw * qPitch * qRoll;
            bone.AnimationController.Rotation = bone.AnimationController.Rotation * delta;
        }

        static void ApplyMouthCorner(
            STSkeleton skel,
            string name,
            float sideSign, // +1 for Mouth_Corner_L (outward = +Z), -1 for Mouth_Corner_R (outward = -Z)
            float smile,
            float frown,
            float stretch,
            float funnel,
            float pucker,
            float pout,
            float jawOpen,
            float mouthShift
        )
        {
            var bone = skel.SearchBone(name);
            if (bone == null)
                return;

            float upDown = Math.Clamp(smile * 1.0f - frown * 0.95f - pout * 0.35f, -1.1f, 1.15f);
            float roundness = Math.Clamp(Math.Max(funnel, pucker), 0f, 1.15f);
            // Wide smile/stretch pulls outward (+sideSign*Z) and curves back along cheek (-Y);
            // O/U funnel & pucker pull inward (-sideSign*Z) and forward (+Y).
            float widen = Math.Clamp(
                smile * 0.80f + stretch * 0.65f + jawOpen * 0.18f - roundness * 1.15f - frown * 0.25f,
                -1.0f,
                1.05f
            );

            // Verified Nintendo ranges (Head space):
            //   dP.X in [-0.028..+0.036] (vertical corner lift/drop)
            //   dP.Y in [-0.018..+0.016] (follows cheek curve back when wide, forward when puckered)
            //   dP.Z in [-0.060..+0.060] (symmetric outward/inward width!)
            float dpX = Math.Clamp(upDown * 0.030f + jawOpen * (smile * 0.010f - 0.006f), -0.028f, 0.036f);
            float dpY = Math.Clamp(-widen * 0.015f + roundness * 0.013f, -0.018f, 0.016f);
            float dpZ = Math.Clamp(sideSign * widen * 0.056f + mouthShift * 0.018f, -0.066f, 0.066f);

            bone.AnimationController.Position = bone.Position + new Vector3(dpX, dpY, dpZ);

            // Symmetric corner upturn/downturn matching Nintendo's rotY and rotZ
            float rotYDeg = sideSign * Math.Clamp(upDown * 22f - roundness * 10f, -26f, 26f);
            float rotZDeg = Math.Clamp(upDown * 5f, -7f, 7f);
            var deltaRot =
                Quaternion.FromAxisAngle(Vector3.UnitY, MathHelper.DegreesToRadians(rotYDeg))
                * Quaternion.FromAxisAngle(Vector3.UnitZ, MathHelper.DegreesToRadians(rotZDeg));
            bone.AnimationController.Rotation = bone.Rotation * deltaRot;
        }

        static void ApplyCheek(STSkeleton skel, string name, float lift)
        {
            if (skel.SearchBone(name) is STBone bone)
                bone.AnimationController.Position =
                    bone.Position + new Vector3(lift * 0.034f, lift * 0.0018f, 0f);
        }

        static void ApplyEyebrow(STSkeleton skel, string name, float lift)
        {
            if (skel.SearchBone(name) is STBone bone)
                bone.AnimationController.Position =
                    bone.Position + new Vector3(lift * 0.020f, 0f, 0f);
        }

        void ApplyEyelids(
            PlayerScene scene,
            in FaceTrackFrame track,
            VTuberConfig cfg,
            float smileAvg,
            float squintAvg
        )
        {
            var eyelidMat = FindMaterial(scene, "M_Eyelids");
            if (eyelidMat == null)
                return;

            // Map tracked user eyes to Character's RIGHT eye (viewer left, texture left half)
            // and Character's LEFT eye (viewer right, texture right half):
            //   Mirror ON:  user's left eye  -> viewer left  (char RIGHT)
            //               user's right eye -> viewer right (char LEFT)
            //   Mirror OFF: user's left eye  -> char LEFT
            //               user's right eye -> char RIGHT
            float rawR = cfg.Mirror ? track.BlinkLeft : track.BlinkRight;
            float rawL = cfg.Mirror ? track.BlinkRight : track.BlinkLeft;
            float sqR = cfg.Mirror ? track.EyeSquintLeft : track.EyeSquintRight;
            float sqL = cfg.Mirror ? track.EyeSquintRight : track.EyeSquintLeft;

            // Map raw MediaPipe eyeBlink [0.07..0.63] -> [0..1] so normal blinks and winks
            // glide smoothly through all intermediate stages and seal cleanly at 1.0.
            float closeR = Math.Clamp((rawR - 0.07f) / 0.56f, 0f, 1.3f) * cfg.BlinkSensitivity;
            float closeL = Math.Clamp((rawL - 0.07f) / 0.56f, 0f, 1.3f) * cfg.BlinkSensitivity;

            if (cfg.LinkEyeBlinks)
            {
                float linked = Math.Max(closeR, closeL) * 0.65f
                             + Math.Min(closeR, closeL) * 0.35f;
                closeR = closeL = linked;
            }
            else
            {
                // MediaPipe reports lower eyeBlink on a single-eye wink (~0.45-0.60) because
                // cheek/squint muscles absorb part of the signal, while the open eye picks up
                // minor sympathy bleed. Boost the winking eye and suppress bleed on the open eye
                // so a full single-eye wink reaches 1.0 (completely closed) cleanly.
                float diff = MathF.Abs(closeR - closeL);
                if (diff > 0.14f)
                {
                    float winkBoost = (diff - 0.14f) * 0.70f;
                    if (closeR > closeL)
                    {
                        closeR += winkBoost + sqR * 0.35f;
                        closeL = Math.Max(0f, closeL - diff * 0.50f);
                    }
                    else
                    {
                        closeL += winkBoost + sqL * 0.35f;
                        closeR = Math.Max(0f, closeR - diff * 0.50f);
                    }
                }
            }

            closeR = Math.Clamp(closeR, 0f, 1f);
            closeL = Math.Clamp(closeL, 0f, 1f);

            string alb = "M_Eyelids_Alb.0";
            string opa;

            switch (Expression)
            {
                case VTuberExpression.Happy:
                    alb = "M_Eyelids_Alb.1";
                    opa = "M_Eyelids_Opa.3";
                    break;
                case VTuberExpression.WinkLeft:
                    // Viewer-left (char RIGHT) closed, other open
                    alb = "M_Eyelids_Alb.1";
                    opa = "M_Eyelids_Opa.5";
                    break;
                case VTuberExpression.WinkRight:
                    // Viewer-right (char LEFT) closed, other open
                    alb = "M_Eyelids_Alb.1";
                    opa = "M_Eyelids_Opa.4";
                    break;
                case VTuberExpression.Surprised:
                    opa = "M_Eyelids_Opa.0";
                    break;
                default:
                    if (
                        Expression == VTuberExpression.Auto
                        && cfg.AutoHappyEyes
                        && smileAvg > 0.78f
                        && (closeR >= 0.92f || closeL >= 0.92f || squintAvg > 0.52f)
                    )
                    {
                        alb = "M_Eyelids_Alb.1";
                        float hr = squintAvg > 0.52f ? Math.Max(closeR, 1f) : closeR;
                        float hl = squintAvg > 0.52f ? Math.Max(closeL, 1f) : closeL;
                        opa = _eyelids.ResolveOpacityTexture(scene.Human, hr, hl);
                    }
                    else
                    {
                        opa = _eyelids.ResolveOpacityTexture(scene.Human, closeR, closeL);
                    }
                    break;
            }

            eyelidMat.AnimatedSamplers["_a0"] = alb;
            eyelidMat.AnimatedSamplers["_o0"] = opa;
        }

        static void ApplyEyeGaze(
            PlayerScene scene,
            in FaceTrackFrame track,
            VTuberConfig cfg,
            float mirrorSign
        )
        {
            var eyeMat = FindMaterial(scene, "M_Eye");
            if (eyeMat == null || !eyeMat.ShaderParams.TryGetValue("tex_mtx0", out var baseParam))
                return;

            // Verified Eye_Scroll range:
            //   transX in [-0.14..+0.14] (+ = char LEFT / viewer RIGHT)
            //   transY in [-0.14..+0.045] (+ = UP, - = DOWN)
            float gx = Math.Clamp(track.GazeX * cfg.EyeGazeGain * mirrorSign, -1f, 1f);
            float gy = Math.Clamp(track.GazeY * cfg.EyeGazeGain, -1f, 1f);

            float tx = gx * 0.135f;
            float ty = gy >= 0f ? gy * 0.045f : gy * 0.135f;

            var baseSrt = baseParam.DataValue is TexSrt s
                ? s
                : new TexSrt { Mode = TexSrtMode.ModeMaya, Scaling = new Vector2F(1, 1) };

            eyeMat.AnimatedParams["tex_mtx0"] = new ShaderParam
            {
                Name = "tex_mtx0",
                Type = baseParam.Type,
                DataValue = new TexSrt
                {
                    Mode = baseSrt.Mode,
                    Scaling = baseSrt.Scaling,
                    Rotation = baseSrt.Rotation,
                    Translation = new Vector2F(tx, ty),
                },
            };
        }

        void ApplyMouthShape(
            PlayerScene scene,
            VTuberConfig cfg,
            float jawOpen,
            float smileAvg,
            float frownAvg,
            float funnel,
            float pucker,
            float smileAsym,
            float dt
        )
        {
            // Verified Splatoon Mouth00..04 sculpted meshes:
            //   Mouth00: closed neutral
            //   Mouth01: closed frown / grimace / smirk
            //   Mouth02: closed happy smile
            //   Mouth03: sculpted open happy smile (ComeOn / Win13 / WaveHands)
            //   Mouth04: sculpted open round/O/talking/worried (TalkOnPhone / WaitDamage)
            int targetIdx = 0;
            float round = Math.Max(funnel, pucker);
            switch (Expression)
            {
                case VTuberExpression.Happy:
                    targetIdx = jawOpen > 0.20f ? 3 : 2;
                    break;
                case VTuberExpression.Smirk:
                    targetIdx = jawOpen > 0.25f ? 3 : 1;
                    break;
                case VTuberExpression.Surprised:
                    targetIdx = 4;
                    break;
                case VTuberExpression.WinkLeft:
                case VTuberExpression.WinkRight:
                    targetIdx = jawOpen > 0.25f ? 3 : 2;
                    break;
                case VTuberExpression.Angry:
                    targetIdx = jawOpen > 0.25f ? 4 : 1;
                    break;
                case VTuberExpression.Auto when cfg.AutoMouthShapes:
                    if (jawOpen > 0.34f)
                    {
                        // Only switch to the sculpted wide-open meshes once genuinely open/speaking
                        // so slight mouth opening stays smooth and subtle on Mouth00..02!
                        if (round > 0.30f || frownAvg > 0.28f)
                            targetIdx = 4; // O-mouth / round vowel / worried open
                        else if (smileAvg > 0.28f)
                            targetIdx = 3; // happy open smile / cheerful speech
                        else
                            targetIdx = 4; // neutral open talking mouth
                    }
                    else
                    {
                        if (frownAvg > 0.32f || (smileAsym > 0.34f && smileAvg < 0.55f))
                            targetIdx = 1; // frown / asymmetric smirk
                        else if (smileAvg > 0.36f)
                            targetIdx = 2; // closed smile
                        else
                            targetIdx = 0; // neutral closed / lightly parted
                    }
                    break;
            }

            if (targetIdx != _activeMouthIdx)
            {
                _mouthHoldTimer += dt;
                // Crisp 35ms debounce prevents single-frame flicker without delaying speech
                if (_mouthHoldTimer >= 0.035f || Expression != VTuberExpression.Auto)
                {
                    _activeMouthIdx = targetIdx;
                    _mouthHoldTimer = 0f;
                }
            }
            else
            {
                _mouthHoldTimer = 0f;
            }

            var skel = scene.Human.Skeleton;
            for (int i = 0; i < MouthModels.Length; i++)
            {
                if (skel.SearchBone(MouthModels[i]) is STBone mb)
                    mb.Visible = i == _activeMouthIdx;
            }
        }

        static FMAT FindMaterial(PlayerScene scene, string matName)
        {
            foreach (var mesh in scene.Human.ModelAsset.Meshes)
                if (mesh.Material is FMAT mat && mat.Name == matName)
                    return mat;
            return null;
        }
    }
}
