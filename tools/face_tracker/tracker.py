#!/usr/bin/env python3
"""
RGB Webcam Face Tracker for HoianViewer VTuber mode.
Uses OpenCV + MediaPipe FaceLandmarker (478 3D landmarks + 52 ARKit blendshapes + 4x4 head pose)
on any standard RGB webcam (no infrared required).
Outputs newline-delimited JSON packets on stdout for PlayerViewer.
"""

import argparse
import base64
import json
import math
import os
import sys
import time
import urllib.request

MODEL_URL = (
    "https://storage.googleapis.com/mediapipe-models/"
    "face_landmarker/face_landmarker/float16/1/face_landmarker.task"
)

# Sparse landmark subsets for clean low-overhead preview drawing
FACE_OVAL_IDX = [
    10, 338, 297, 332, 284, 251, 389, 356, 454, 323, 361, 288,
    397, 365, 379, 378, 400, 377, 152, 148, 176, 149, 150, 136,
    172, 58, 132, 93, 234, 127, 162, 21, 54, 103, 67, 109, 10,
]
LEFT_EYE_IDX = [33, 160, 158, 133, 153, 144, 33]
RIGHT_EYE_IDX = [362, 385, 387, 263, 373, 380, 362]
MOUTH_IDX = [61, 146, 91, 181, 84, 17, 314, 405, 321, 375, 291, 409, 270, 269, 267, 0, 37, 39, 40, 185, 61]
LEFT_BROW_IDX = [70, 63, 105, 66, 107]
RIGHT_BROW_IDX = [336, 296, 334, 293, 300]


def emit(obj):
    sys.stdout.write(json.dumps(obj, separators=(",", ":")) + "\n")
    sys.stdout.flush()


def ensure_model(model_path: str) -> str:
    if os.path.isfile(model_path) and os.path.getsize(model_path) > 100_000:
        return model_path
    os.makedirs(os.path.dirname(os.path.abspath(model_path)), exist_ok=True)
    emit({"type": "status", "message": "Downloading MediaPipe face_landmarker.task (~3.7 MB)..."})
    tmp = model_path + ".part"
    urllib.request.urlretrieve(MODEL_URL, tmp)
    os.replace(tmp, model_path)
    emit({"type": "status", "message": "Model ready."})
    return model_path


def open_camera(device: str, width: int, height: int, fps: int):
    import cv2

    cap = None
    if sys.platform.startswith("linux"):
        src = device
        if device.isdigit():
            src = int(device)
        elif not device:
            src = 0
        cap = cv2.VideoCapture(src, cv2.CAP_V4L2)
        if not cap.isOpened():
            cap = cv2.VideoCapture(src)
    elif sys.platform == "win32":
        idx = int(device) if device.isdigit() else 0
        cap = cv2.VideoCapture(idx, cv2.CAP_DSHOW)
        if not cap.isOpened():
            cap = cv2.VideoCapture(idx)
    else:
        idx = int(device) if device.isdigit() else 0
        cap = cv2.VideoCapture(idx)

    if not cap or not cap.isOpened():
        raise RuntimeError(f"Could not open webcam '{device or '0'}'")

    # Request MJPG when available on Linux UVC cameras so 30/60fps stays snappy
    try:
        cap.set(cv2.CAP_PROP_FOURCC, cv2.VideoWriter_fourcc(*"MJPG"))
    except Exception:
        pass
    cap.set(cv2.CAP_PROP_FRAME_WIDTH, width)
    cap.set(cv2.CAP_PROP_FRAME_HEIGHT, height)
    cap.set(cv2.CAP_PROP_FPS, fps)
    cap.set(cv2.CAP_PROP_BUFFERSIZE, 1)
    return cap


def extract_head_pose(mat):
    """
    Extract (yaw, pitch, roll) in degrees and normalized (hx, hy, hz) from MediaPipe's
    4x4 facial transformation matrix (canonical face -> OpenGL camera space: +X right,
    +Y up, +Z toward camera).
    Convention returned (before mirror):
      yaw   > 0 : user turns head to their RIGHT (moves left in raw cam, right in mirror)
      pitch > 0 : user looks UP
      roll  > 0 : user tilts right ear down (top of head tilts right in mirror)
      hx    > 0 : user leans to their RIGHT
      hy    > 0 : user moves UP
      hz    > 0 : user leans CLOSER to camera
    """
    r01, r11 = float(mat[0, 1]), float(mat[1, 1])
    r02, r12, r22 = float(mat[0, 2]), float(mat[1, 2]), float(mat[2, 2])
    tx, ty, tz = float(mat[0, 3]), float(mat[1, 3]), float(mat[2, 3])

    yaw = -math.degrees(math.atan2(r02, max(1e-6, r22) if r22 >= 0 else r22))
    pitch = math.degrees(math.atan2(r12, math.hypot(r02, r22)))
    roll = -math.degrees(math.atan2(r01, r11))

    # MediaPipe translation is in centimeters (typical distance ~45-65 cm)
    hx = -tx / 25.0
    hy = ty / 25.0
    hz = tz / 25.0
    return yaw, pitch, roll, hx, hy, hz


def draw_preview(frame_bgr, landmarks, mirror: bool):
    import cv2
    import numpy as np

    h, w = frame_bgr.shape[:2]
    pw = 256
    ph = max(96, int(round(h * (pw / float(w)))))
    small = cv2.resize(frame_bgr, (pw, ph), interpolation=cv2.INTER_AREA)

    if landmarks is not None and len(landmarks) >= 468:
        def draw_chain(indices, color, thickness=1):
            pts = np.array(
                [[int(landmarks[i].x * pw), int(landmarks[i].y * ph)] for i in indices],
                dtype=np.int32,
            )
            cv2.polylines(small, [pts], False, color, thickness, cv2.LINE_AA)

        draw_chain(FACE_OVAL_IDX, (80, 210, 255), 1)
        draw_chain(LEFT_EYE_IDX, (120, 255, 160), 1)
        draw_chain(RIGHT_EYE_IDX, (120, 255, 160), 1)
        draw_chain(LEFT_BROW_IDX, (255, 220, 100), 1)
        draw_chain(RIGHT_BROW_IDX, (255, 220, 100), 1)
        draw_chain(MOUTH_IDX, (130, 170, 255), 1)

        # Iris centers if present (landmarks 468 and 473)
        if len(landmarks) >= 474:
            for iris_i in (468, 473):
                ix = int(landmarks[iris_i].x * pw)
                iy = int(landmarks[iris_i].y * ph)
                cv2.circle(small, (ix, iy), 2, (255, 255, 255), -1, cv2.LINE_AA)

    if mirror:
        small = cv2.flip(small, 1)

    ok, buf = cv2.imencode(".jpg", small, [int(cv2.IMWRITE_JPEG_QUALITY), 70])
    if not ok:
        return None
    return base64.b64encode(buf.tobytes()).decode("ascii")


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--device", default="0", help="Camera index or /dev/videoX path")
    parser.add_argument("--width", type=int, default=640)
    parser.add_argument("--height", type=int, default=480)
    parser.add_argument("--fps", type=int, default=30)
    parser.add_argument("--model", required=True, help="Path to face_landmarker.task")
    parser.add_argument("--preview", action="store_true")
    parser.add_argument("--mirror", action="store_true")
    args = parser.parse_args()

    try:
        import cv2
        import mediapipe as mp
        from mediapipe.tasks import python as mp_python
        from mediapipe.tasks.python import vision as mp_vision
    except Exception as ex:
        emit({"type": "error", "message": f"Missing Python dependency: {ex}"})
        return 2

    try:
        model_path = ensure_model(args.model)
    except Exception as ex:
        emit({"type": "error", "message": f"Failed to download face_landmarker.task: {ex}"})
        return 3

    try:
        cap = open_camera(args.device, args.width, args.height, args.fps)
    except Exception as ex:
        emit({"type": "error", "message": str(ex)})
        return 4

    base_options = mp_python.BaseOptions(model_asset_path=model_path)
    options = mp_vision.FaceLandmarkerOptions(
        base_options=base_options,
        running_mode=mp_vision.RunningMode.VIDEO,
        num_faces=1,
        min_face_detection_confidence=0.45,
        min_face_presence_confidence=0.45,
        min_tracking_confidence=0.45,
        output_face_blendshapes=True,
        output_facial_transformation_matrixes=True,
    )

    emit({"type": "ready", "device": args.device})

    last_ts_ms = -1
    fps_count = 0
    fps_t0 = time.monotonic()
    measured_fps = float(args.fps)
    last_preview_t = 0.0

    with mp_vision.FaceLandmarker.create_from_options(options) as landmarker:
        while True:
            ok, frame_bgr = cap.read()
            if not ok or frame_bgr is None:
                time.sleep(0.01)
                continue

            now = time.monotonic()
            ts_ms = int(now * 1000.0)
            if ts_ms <= last_ts_ms:
                ts_ms = last_ts_ms + 1
            last_ts_ms = ts_ms

            frame_rgb = cv2.cvtColor(frame_bgr, cv2.COLOR_BGR2RGB)
            mp_image = mp.Image(image_format=mp.ImageFormat.SRGB, data=frame_rgb)
            result = landmarker.detect_for_video(mp_image, ts_ms)

            fps_count += 1
            if now - fps_t0 >= 0.5:
                measured_fps = fps_count / (now - fps_t0)
                fps_count = 0
                fps_t0 = now

            pkt = {
                "type": "frame",
                "ok": False,
                "fps": round(measured_fps, 1),
            }

            landmarks = None
            if (
                result.face_landmarks
                and result.face_blendshapes
                and result.facial_transformation_matrixes
            ):
                landmarks = result.face_landmarks[0]
                bs = {c.category_name: c.score for c in result.face_blendshapes[0]}
                yaw, pitch, roll, hx, hy, hz = extract_head_pose(
                    result.facial_transformation_matrixes[0]
                )

                # Gaze from MediaPipe blendshapes (positive X = user looks right / viewer right in mirror)
                gaze_x = 0.5 * (
                    (bs.get("eyeLookOutRight", 0.0) + bs.get("eyeLookInLeft", 0.0))
                    - (bs.get("eyeLookOutLeft", 0.0) + bs.get("eyeLookInRight", 0.0))
                )
                gaze_y = 0.5 * (
                    (bs.get("eyeLookUpLeft", 0.0) + bs.get("eyeLookUpRight", 0.0))
                    - (bs.get("eyeLookDownLeft", 0.0) + bs.get("eyeLookDownRight", 0.0))
                )

                pkt.update(
                    {
                        "ok": True,
                        "yaw": round(yaw, 3),
                        "pitch": round(pitch, 3),
                        "roll": round(roll, 3),
                        "hx": round(hx, 4),
                        "hy": round(hy, 4),
                        "hz": round(hz, 4),
                        "bl": round(bs.get("eyeBlinkLeft", 0.0), 4),
                        "br": round(bs.get("eyeBlinkRight", 0.0), 4),
                        "sql": round(bs.get("eyeSquintLeft", 0.0), 4),
                        "sqr": round(bs.get("eyeSquintRight", 0.0), 4),
                        "wl": round(bs.get("eyeWideLeft", 0.0), 4),
                        "wr": round(bs.get("eyeWideRight", 0.0), 4),
                        "gx": round(gaze_x, 4),
                        "gy": round(gaze_y, 4),
                        "jaw": round(bs.get("jawOpen", 0.0), 4),
                        "sml": round(bs.get("mouthSmileLeft", 0.0), 4),
                        "smr": round(bs.get("mouthSmileRight", 0.0), 4),
                        "frl": round(bs.get("mouthFrownLeft", 0.0), 4),
                        "frr": round(bs.get("mouthFrownRight", 0.0), 4),
                        "fnl": round(bs.get("mouthFunnel", 0.0), 4),
                        "pck": round(bs.get("mouthPucker", 0.0), 4),
                        "mcl": round(bs.get("mouthClose", 0.0), 4),
                        "mul": round(bs.get("mouthUpperUpLeft", 0.0), 4),
                        "mur": round(bs.get("mouthUpperUpRight", 0.0), 4),
                        "mdl": round(bs.get("mouthLowerDownLeft", 0.0), 4),
                        "mdr": round(bs.get("mouthLowerDownRight", 0.0), 4),
                        "msl": round(bs.get("mouthStretchLeft", 0.0), 4),
                        "msr": round(bs.get("mouthStretchRight", 0.0), 4),
                        "mpl": round(bs.get("mouthPressLeft", 0.0), 4),
                        "mpr": round(bs.get("mouthPressRight", 0.0), 4),
                        "mshl": round(bs.get("mouthShrugLower", 0.0), 4),
                        "mshu": round(bs.get("mouthShrugUpper", 0.0), 4),
                        "ml": round(bs.get("mouthLeft", 0.0), 4),
                        "mr": round(bs.get("mouthRight", 0.0), 4),
                        "cp": round(bs.get("cheekPuff", 0.0), 4),
                        "csl": round(bs.get("cheekSquintLeft", 0.0), 4),
                        "csr": round(bs.get("cheekSquintRight", 0.0), 4),
                        "biu": round(bs.get("browInnerUp", 0.0), 4),
                        "bdl": round(bs.get("browDownLeft", 0.0), 4),
                        "bdr": round(bs.get("browDownRight", 0.0), 4),
                        "bol": round(bs.get("browOuterUpLeft", 0.0), 4),
                        "bor": round(bs.get("browOuterUpRight", 0.0), 4),
                    }
                )

            if args.preview and (now - last_preview_t) >= 0.066:
                last_preview_t = now
                jpg = draw_preview(frame_bgr, landmarks, args.mirror)
                if jpg:
                    pkt["preview"] = jpg

            try:
                emit(pkt)
            except BrokenPipeError:
                break

    cap.release()
    return 0


if __name__ == "__main__":
    sys.exit(main())
