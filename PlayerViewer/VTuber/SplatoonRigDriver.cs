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
    public sealed class SplatoonRigDriver
    {
        public VTuberExpression Expression = VTuberExpression.Auto;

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
        /// Applies the smoothed tracking frame onto <paramref name="scene"/>'s human skeleton
        /// and facial materials.
        /// </summary>
        public void Apply(PlayerScene scene, in FaceTrackFrame track, VTuberConfig cfg, float dt)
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
            // Swap L/R blendshapes when mirrored so raising your right eyebrow raises the
            // eyebrow on the right side of the screen (character's left!).
            float smileL = (cfg.Mirror ? track.MouthSmileRight : track.MouthSmileLeft) * cfg.MouthSmileGain;
            float smileR = (cfg.Mirror ? track.MouthSmileLeft : track.MouthSmileRight) * cfg.MouthSmileGain;
            float frownL = (cfg.Mirror ? track.MouthFrownRight : track.MouthFrownLeft) * cfg.MouthSmileGain;
            float frownR = (cfg.Mirror ? track.MouthFrownLeft : track.MouthFrownRight) * cfg.MouthSmileGain;
            float cheekL = cfg.Mirror ? track.CheekSquintRight : track.CheekSquintLeft;
            float cheekR = cfg.Mirror ? track.CheekSquintLeft : track.CheekSquintRight;
            float browDownL = cfg.Mirror ? track.BrowDownRight : track.BrowDownLeft;
            float browDownR = cfg.Mirror ? track.BrowDownLeft : track.BrowDownRight;
            float browOutL = cfg.Mirror ? track.BrowOuterUpRight : track.BrowOuterUpLeft;
            float browOutR = cfg.Mirror ? track.BrowOuterUpLeft : track.BrowOuterUpRight;
            float browInner = track.BrowInnerUp;

            float jawRaw = Math.Max(0f, track.JawOpen - 0.04f) / 0.96f;
            float jawOpen = Math.Clamp(jawRaw * cfg.MouthOpenGain, 0f, 1f);
            float funnel = Math.Clamp(track.MouthFunnel, 0f, 1f);
            float pucker = Math.Clamp(track.MouthPucker, 0f, 1f);
            float smileAvg = Math.Clamp((smileL + smileR) * 0.5f, 0f, 1.2f);
            float squintAvg = (track.EyeSquintLeft + track.EyeSquintRight) * 0.5f;

            // Expression overrides bias facial bones & eyelids cleanly
            switch (Expression)
            {
                case VTuberExpression.Happy:
                    smileL = Math.Max(smileL, 0.85f);
                    smileR = Math.Max(smileR, 0.85f);
                    cheekL = Math.Max(cheekL, 0.7f);
                    cheekR = Math.Max(cheekR, 0.7f);
                    break;
                case VTuberExpression.Angry:
                    browDownL = Math.Max(browDownL, 0.9f);
                    browDownR = Math.Max(browDownR, 0.9f);
                    frownL = Math.Max(frownL, 0.5f);
                    frownR = Math.Max(frownR, 0.5f);
                    break;
                case VTuberExpression.Surprised:
                    browInner = Math.Max(browInner, 0.9f);
                    browOutL = Math.Max(browOutL, 0.85f);
                    browOutR = Math.Max(browOutR, 0.85f);
                    jawOpen = Math.Max(jawOpen, 0.65f);
                    funnel = Math.Max(funnel, 0.7f);
                    break;
                case VTuberExpression.Smirk:
                    smileL = Math.Max(smileL, 0.8f);
                    smileR = Math.Min(smileR, 0.15f);
                    browOutL = Math.Max(browOutL, 0.55f);
                    break;
            }

            // Jaw bone (Mouth_Joe): positive local Z rotates chin downward (0..48 deg)
            if (skel.SearchBone("Mouth_Joe") is STBone jaw)
            {
                float jawDeg = jawOpen * 46f;
                var jawRot = Quaternion.FromAxisAngle(Vector3.UnitZ, MathHelper.DegreesToRadians(jawDeg));
                jaw.AnimationController.Rotation = jaw.Rotation * jawRot;
            }

            // Mouth corners (local X = UP, local Z = OUTWARD for both L and R)
            ApplyMouthCorner(skel, "Mouth_Corner_L", smileL, frownL, funnel, pucker, jawOpen);
            ApplyMouthCorner(skel, "Mouth_Corner_R", smileR, frownR, funnel, pucker, jawOpen);

            // Cheeks (local X = UP, range 0..0.036)
            ApplyCheek(skel, "Head_Cheek_L", Math.Clamp(cheekL * 0.65f + smileL * 0.45f, 0f, 1f));
            ApplyCheek(skel, "Head_Cheek_R", Math.Clamp(cheekR * 0.65f + smileR * 0.45f, 0f, 1f));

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
            ApplyMouthShape(scene, cfg, jawOpen, smileAvg, funnel, pucker, dt);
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
            float smile,
            float frown,
            float funnel,
            float pucker,
            float jawOpen
        )
        {
            var bone = skel.SearchBone(name);
            if (bone == null)
                return;

            float upDown = Math.Clamp(smile * 0.9f - frown * 0.8f, -1f, 1.1f);
            float roundness = Math.Clamp(Math.Max(funnel, pucker * 0.9f), 0f, 1f);
            float widen = Math.Clamp(smile * 0.65f - roundness * 0.95f - jawOpen * 0.15f, -1f, 1f);

            // Measured safe Splatoon range: dPos.X in [-0.028..+0.036], dPos.Z in [-0.045..+0.045]
            var dp = new Vector3(
                upDown * 0.030f - jawOpen * 0.008f,
                roundness * 0.014f,
                widen * 0.032f
            );
            bone.AnimationController.Position = bone.Position + dp;

            // Slight rotation for crisp smile upturn
            float rotY = upDown * 18f;
            bone.AnimationController.Rotation =
                bone.Rotation
                * Quaternion.FromAxisAngle(Vector3.UnitY, MathHelper.DegreesToRadians(rotY));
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

            // Splatoon's M_Eyelids covers both eyes symmetrically via a single opacity texture.
            float blinkRaw = Math.Max(track.BlinkLeft, track.BlinkRight) * 0.65f
                           + Math.Min(track.BlinkLeft, track.BlinkRight) * 0.35f;
            float blink = Math.Clamp(blinkRaw * cfg.BlinkSensitivity, 0f, 1f);

            string alb = "M_Eyelids_Alb.0";
            string opa;

            if (Expression == VTuberExpression.Happy)
            {
                alb = "M_Eyelids_Alb.1";
                opa = "M_Eyelids_Opa.5"; // ^ ^ happy eyes
            }
            else if (Expression == VTuberExpression.Wince)
            {
                alb = "M_Eyelids_Alb.1";
                opa = "M_Eyelids_Opa.4"; // > < wince eyes
            }
            else if (Expression == VTuberExpression.Surprised)
            {
                opa = "M_Eyelids_Opa.0";
            }
            else if (
                Expression == VTuberExpression.Auto
                && cfg.AutoHappyEyes
                && smileAvg > 0.68f
                && (blink > 0.45f || squintAvg > 0.55f)
            )
            {
                alb = "M_Eyelids_Alb.1";
                opa = "M_Eyelids_Opa.5";
            }
            else
            {
                // 4-step Blink sequence matching Nintendo's Blink TPA: Opa.0 -> .1 -> .2 -> .3
                opa = blink switch
                {
                    >= 0.72f => "M_Eyelids_Opa.3",
                    >= 0.48f => "M_Eyelids_Opa.2",
                    >= 0.25f => "M_Eyelids_Opa.1",
                    _ => "M_Eyelids_Opa.0",
                };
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
            float funnel,
            float pucker,
            float dt
        )
        {
            int targetIdx = 0; // Mouth00_Model: smoothly deformed rigged mouth
            switch (Expression)
            {
                case VTuberExpression.Happy:
                    targetIdx = jawOpen > 0.35f ? 3 : 2;
                    break;
                case VTuberExpression.Smirk:
                    targetIdx = 1;
                    break;
                case VTuberExpression.Surprised:
                    targetIdx = 4;
                    break;
                case VTuberExpression.Wince:
                    targetIdx = 0;
                    break;
                case VTuberExpression.Auto when cfg.AutoMouthShapes:
                    if (jawOpen > 0.58f && smileAvg > 0.52f)
                        targetIdx = 3; // big happy open shout
                    else if (jawOpen > 0.25f && (funnel > 0.55f || pucker > 0.65f))
                        targetIdx = 4; // surprised O-mouth
                    else if (smileAvg > 0.65f && jawOpen > 0.15f)
                        targetIdx = 2; // cheerful open smile
                    else
                        targetIdx = 0;
                    break;
            }

            if (targetIdx != _activeMouthIdx)
            {
                _mouthHoldTimer += dt;
                // Brief 60ms debounce prevents flicker between mesh variants during speech
                if (_mouthHoldTimer >= 0.06f || Expression != VTuberExpression.Auto)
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
