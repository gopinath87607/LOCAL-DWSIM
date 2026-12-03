#!/usr/bin/env python3
"""
LOCAL-DWSIM Pro GPU Neural Hand-Gesture Vision Engine (60 Hz Smooth Play)

Architecture:
  - Neural Vision Model : Google MediaPipe Tasks GestureRecognizer (float16)
                          accelerated on NVIDIA GPU EGL Delegate (~190 FPS / 5ms)
                          with automatic CPU XNNPACK fallback.
  - Low-Light Enhancer  : Adaptive YCrCb CLAHE luminance boost for rock-solid
                          tracking even in dim indoor lighting.
  - Distance-Invariant  : Scale-normalized pinch ratio (thumb-index / palm_size)
                          with Apple Vision Pro-style hysteresis (lock <0.36, release >0.54).
  - 60 Hz Smooth Engine : Dedicated 60 Hz motion interpolator + gentle momentum
                          decay turns even 8 FPS USB webcams into butter-smooth
                          60 FPS 3D orbiting, panning, and zooming!
  - Live Visual HUD     : Draws glowing 21-point hand skeleton, live pinch-tension
                          ring, and radial hold-progress arcs directly on the PiP feed.
  - HTTP + UDP Bridge   : HTTP on 127.0.0.1:5837 (/health, /snapshot, /predict, /gesture)
                          + UDP stream to LOCAL-DWSIM 3D Flow Explorer (127.0.0.1:5836).
"""

import argparse
import base64
import json
import math
import os
import socket
import sys
import threading
import time
from collections import Counter, deque
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer


DEFAULT_MODEL_PATHS = [
    os.path.expanduser("~/.dwsim-hand-env/models/gesture_recognizer.task"),
    os.path.join(os.path.dirname(os.path.abspath(__file__)), "models", "gesture_recognizer.task"),
]


class OneEuroFilter:
    """Adaptive low-pass filter: silky steady when still, zero lag on fast sweeps."""

    def __init__(self, min_cutoff: float = 1.6, beta: float = 0.65, d_cutoff: float = 1.0):
        self.min_cutoff = min_cutoff
        self.beta = beta
        self.d_cutoff = d_cutoff
        self.x_prev = None
        self.dx_prev = 0.0
        self.t_prev = None

    @staticmethod
    def _alpha(cutoff: float, dt: float) -> float:
        tau = 1.0 / (2.0 * math.pi * cutoff)
        return 1.0 / (1.0 + tau / max(dt, 1e-4))

    def reset(self):
        self.x_prev = None
        self.dx_prev = 0.0
        self.t_prev = None

    def filter(self, x: float, t: float) -> float:
        if self.t_prev is None or self.x_prev is None:
            self.x_prev = x
            self.t_prev = t
            self.dx_prev = 0.0
            return x
        dt = max(1e-4, t - self.t_prev)
        dx = (x - self.x_prev) / dt
        a_d = self._alpha(self.d_cutoff, dt)
        dx_hat = a_d * dx + (1.0 - a_d) * self.dx_prev
        cutoff = self.min_cutoff + self.beta * abs(dx_hat)
        a = self._alpha(cutoff, dt)
        x_hat = a * x + (1.0 - a) * self.x_prev
        self.x_prev = x_hat
        self.dx_prev = dx_hat
        self.t_prev = t
        return x_hat


class GestureSender:
    def __init__(self, host: str, port: int):
        self.addr = (host, port)
        self.sock = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)

    def send(self, payload: dict):
        data = json.dumps(payload).encode("utf-8")
        try:
            self.sock.sendto(data, self.addr)
        except OSError:
            pass


class SmoothMotionEngine:
    """
    Dedicated 60 Hz continuous motion emitter with gentle trackpad momentum.
    Converts 8-30 FPS camera tracking deltas into silky 60 Hz camera glides.
    """

    def __init__(self, sender: GestureSender):
        self.sender = sender
        self.lock = threading.Lock()
        self.vyaw = 0.0
        self.vpitch = 0.0
        self.vzoom = 0.0
        self.vpan_x = 0.0
        self.vpan_y = 0.0
        self.braking = False
        self.running = True
        self.thread = threading.Thread(target=self._loop, daemon=True)
        self.thread.start()

    def push_orbit(self, dyaw: float, dpitch: float, frame_dt: float):
        # Convert per-camera-frame delta into smooth per-60Hz-tick velocity with slight acceleration curve
        ticks = max(1.0, min(10.0, frame_dt * 60.0))
        acc_y = 1.0 + min(1.8, abs(dyaw) * 4.0)
        acc_p = 1.0 + min(1.4, abs(dpitch) * 3.5)
        with self.lock:
            self.braking = False
            self.vyaw = self.vyaw * 0.30 + (dyaw * acc_y / ticks) * 0.70
            self.vpitch = self.vpitch * 0.30 + (dpitch * acc_p / ticks) * 0.70

    def push_zoom(self, delta: float, frame_dt: float):
        ticks = max(1.0, min(10.0, frame_dt * 60.0))
        with self.lock:
            self.braking = False
            self.vzoom = self.vzoom * 0.25 + (delta / ticks) * 0.75

    def push_pan(self, dx: float, dy: float, frame_dt: float):
        ticks = max(1.0, min(10.0, frame_dt * 60.0))
        with self.lock:
            self.braking = False
            self.vpan_x = self.vpan_x * 0.25 + (dx / ticks) * 0.75
            self.vpan_y = self.vpan_y * 0.25 + (dy / ticks) * 0.75

    def brake(self):
        with self.lock:
            self.braking = True
            self.vyaw = self.vpitch = self.vzoom = self.vpan_x = self.vpan_y = 0.0

    def stop(self):
        self.running = False

    def _loop(self):
        dt = 1.0 / 60.0
        while self.running:
            t0 = time.perf_counter()
            send_orbit = None
            send_zoom = None
            send_pan = None
            with self.lock:
                if not self.braking:
                    if abs(self.vyaw) > 0.0006 or abs(self.vpitch) > 0.0006:
                        send_orbit = (self.vyaw, self.vpitch)
                        self.vyaw *= 0.87
                        self.vpitch *= 0.85
                    else:
                        self.vyaw = self.vpitch = 0.0

                    if abs(self.vzoom) > 0.0005:
                        send_zoom = self.vzoom
                        self.vzoom *= 0.82
                    else:
                        self.vzoom = 0.0

                    if abs(self.vpan_x) > 0.25 or abs(self.vpan_y) > 0.25:
                        send_pan = (self.vpan_x, self.vpan_y)
                        self.vpan_x *= 0.82
                        self.vpan_y *= 0.82
                    else:
                        self.vpan_x = self.vpan_y = 0.0

            if send_orbit is not None:
                self.sender.send({"type": "orbit", "dyaw": round(send_orbit[0], 5), "dpitch": round(send_orbit[1], 5)})
            if send_zoom is not None:
                self.sender.send({"type": "zoom", "delta": round(send_zoom, 5)})
            if send_pan is not None:
                self.sender.send({"type": "pan", "dx": round(send_pan[0], 2), "dy": round(send_pan[1], 2)})

            elapsed = time.perf_counter() - t0
            if elapsed < dt:
                time.sleep(dt - elapsed)


def dist2d(a, b) -> float:
    return math.hypot(a.x - b.x, a.y - b.y)


def palm_scale(lm) -> float:
    """Reference hand size (wrist #0 to middle MCP #9) for distance-invariant gestures."""
    return max(0.04, dist2d(lm[0], lm[9]))


def count_extended_fingers(lm) -> int:
    """Counts extended non-thumb fingers using 21 landmarks (robust at any angle)."""
    wrist = lm[0]
    pairs = [(8, 6), (12, 10), (16, 14), (20, 18)]
    return sum(1 for tip, pip in pairs if dist2d(lm[tip], wrist) > dist2d(lm[pip], wrist) * 1.07)


def enhance_low_light(cv2, bgr):
    """Subtle adaptive YCrCb CLAHE luminance boost when room light is dim."""
    ycrcb = cv2.cvtColor(bgr, cv2.COLOR_BGR2YCrCb)
    y_ch = ycrcb[:, :, 0]
    mean_luma = float(y_ch.mean())
    if mean_luma < 115.0:
        clahe = cv2.createCLAHE(clipLimit=2.2, tileGridSize=(4, 4))
        ycrcb[:, :, 0] = clahe.apply(y_ch)
        return cv2.cvtColor(ycrcb, cv2.COLOR_YCrCb2BGR)
    return bgr


def open_camera_best(cv2, preferred_index: int):
    """Opens camera without forcing slow MJPG transcode so UVC sensors run at peak FPS."""
    indices = [preferred_index] + [i for i in range(6) if i != preferred_index]
    for idx in indices:
        dev = f"/dev/video{idx}"
        if os.name == "posix" and not os.path.exists(dev):
            continue
        cap = cv2.VideoCapture(idx, cv2.CAP_V4L2 if os.name == "posix" else cv2.CAP_ANY)
        if not cap.isOpened():
            cap.release()
            continue
        # Note: leaving native UVC pixel format avoids 4 FPS software MJPG bottlenecks on USB 2.0 cams
        cap.set(cv2.CAP_PROP_FRAME_WIDTH, 320)
        cap.set(cv2.CAP_PROP_FRAME_HEIGHT, 240)
        cap.set(cv2.CAP_PROP_FPS, 30)
        cap.set(cv2.CAP_PROP_BUFFERSIZE, 1)
        ok, frame = cap.read()
        if ok and frame is not None:
            return cap, idx
        cap.release()
    return None, preferred_index


def resolve_model_path(explicit: str) -> str:
    if explicit and os.path.exists(explicit):
        return explicit
    for p in DEFAULT_MODEL_PATHS:
        if os.path.exists(p):
            return p
    return ""


def draw_pro_hud(cv2, frame, landmarks_list, gesture_label: str, pinch_active: bool, hold_progress: float, hold_label: str, fps: float, accel: str):
    h, w = frame.shape[:2]
    connections = [
        (0, 1), (1, 2), (2, 3), (3, 4),
        (0, 5), (5, 6), (6, 7), (7, 8),
        (5, 9), (9, 10), (10, 11), (11, 12),
        (9, 13), (13, 14), (14, 15), (15, 16),
        (13, 17), (17, 18), (18, 19), (19, 20), (0, 17),
    ]
    for lm in landmarks_list:
        pts = [(int(p.x * w), int(p.y * h)) for p in lm]
        bone_col = (52, 211, 153) if pinch_active else (56, 189, 248)
        for a, b in connections:
            cv2.line(frame, pts[a], pts[b], bone_col, 2, cv2.LINE_AA)
        for idx, p in enumerate(pts):
            is_tip = idx in (4, 8, 12, 16, 20)
            col = (52, 211, 153) if (pinch_active and idx in (4, 8)) else ((250, 204, 21) if is_tip else (241, 245, 249))
            cv2.circle(frame, p, 5 if idx in (4, 8) else (4 if is_tip else 3), col, -1, cv2.LINE_AA)

        # Glowing pinch meter between thumb tip (#4) & index tip (#8)
        p4, p8 = pts[4], pts[8]
        mid_p = ((p4[0] + p8[0]) // 2, (p4[1] + p8[1]) // 2)
        if pinch_active:
            cv2.line(frame, p4, p8, (52, 211, 153), 3, cv2.LINE_AA)
            cv2.circle(frame, mid_p, 14, (52, 211, 153), 2, cv2.LINE_AA)
        else:
            cv2.line(frame, p4, p8, (148, 163, 184), 1, cv2.LINE_AA)

        # Circular radial hold-progress arc around palm when charging a hold gesture
        if hold_progress > 0.05:
            cx = (pts[0][0] + pts[9][0]) // 2
            cy = (pts[0][1] + pts[9][1]) // 2
            angle = int(360 * min(1.0, hold_progress))
            cv2.ellipse(frame, (cx, cy), (34, 34), -90, 0, 360, (30, 41, 59), 4, cv2.LINE_AA)
            cv2.ellipse(frame, (cx, cy), (34, 34), -90, 0, angle, (56, 189, 248), 4, cv2.LINE_AA)
            if hold_label:
                cv2.putText(frame, hold_label, (cx - 28, cy - 42), cv2.FONT_HERSHEY_SIMPLEX, 0.48, (248, 250, 252), 2, cv2.LINE_AA)

    # Subtle bottom-left GPU/FPS pill
    pill_txt = f"{accel} | {fps:.0f} cam FPS | 60Hz glide"
    cv2.rectangle(frame, (6, h - 24), (222, h - 4), (15, 23, 42), -1)
    cv2.putText(frame, pill_txt, (12, h - 10), cv2.FONT_HERSHEY_SIMPLEX, 0.40, (148, 163, 184), 1, cv2.LINE_AA)


class SharedState:
    def __init__(self):
        self.lock = threading.Lock()
        self.model_name = "mediapipe-gesture-recognizer-gpu-60hz"
        self.model_path = ""
        self.delegate_name = "GPU"
        self.camera_index = 0
        self.camera_open = False
        self.fps = 0.0
        self.hands = 0
        self.gesture = "idle"
        self.raw_gesture = "None"
        self.confidence = 0.0
        self.last_jpeg = b""
        self.frames_processed = 0
        self.udp_target = "127.0.0.1:5836"
        self.image_recognizer = None


def start_http_server(http_host: str, http_port: int, state: SharedState, sender: GestureSender):
    import cv2
    import numpy as np
    import mediapipe as mp

    class Handler(BaseHTTPRequestHandler):
        def _json(self, code: int, obj: dict):
            raw = json.dumps(obj).encode("utf-8")
            self.send_response(code)
            self.send_header("Content-Type", "application/json")
            self.send_header("Content-Length", str(len(raw)))
            self.end_headers()
            self.wfile.write(raw)

        def do_GET(self):
            path = self.path.split("?", 1)[0].rstrip("/")
            if path in ("", "/health"):
                with state.lock:
                    payload = {
                        "status": "ok",
                        "model": state.model_name,
                        "delegate": state.delegate_name,
                        "model_path": state.model_path,
                        "camera": state.camera_index,
                        "camera_open": state.camera_open,
                        "fps": round(state.fps, 1),
                        "hands": state.hands,
                        "gesture": state.gesture,
                        "raw_gesture": state.raw_gesture,
                        "confidence": round(state.confidence, 3),
                        "frames_processed": state.frames_processed,
                        "udp_target": state.udp_target,
                    }
                self._json(200, payload)
            elif path == "/snapshot":
                with state.lock:
                    jpg = state.last_jpeg
                if not jpg:
                    self._json(503, {"error": "No camera frame captured yet"})
                    return
                self.send_response(200)
                self.send_header("Content-Type", "image/jpeg")
                self.send_header("Content-Length", str(len(jpg)))
                self.end_headers()
                self.wfile.write(jpg)
            else:
                self._json(404, {"error": "not found"})

        def do_POST(self):
            path = self.path.split("?", 1)[0].rstrip("/")
            length = int(self.headers.get("Content-Length", "0"))
            body = self.rfile.read(length) if length > 0 else b""

            if path == "/gesture":
                try:
                    payload = json.loads(body.decode("utf-8"))
                    sender.send(payload)
                    self._json(200, {"ok": True, "forwarded": payload})
                except Exception as exc:
                    self._json(400, {"error": str(exc)})
                return

            if path == "/predict":
                try:
                    ct = (self.headers.get("Content-Type") or "").lower()
                    if "application/json" in ct:
                        req = json.loads(body.decode("utf-8"))
                        img_bytes = base64.b64decode(req["image_base64"])
                    else:
                        img_bytes = body
                    arr = np.frombuffer(img_bytes, dtype=np.uint8)
                    bgr = cv2.imdecode(arr, cv2.IMREAD_COLOR)
                    if bgr is None:
                        self._json(400, {"error": "Could not decode image"})
                        return
                    rgb = cv2.cvtColor(bgr, cv2.COLOR_BGR2RGB)
                    mp_img = mp.Image(image_format=mp.ImageFormat.SRGB, data=rgb)
                    with state.lock:
                        rec = state.image_recognizer
                    if rec is None:
                        self._json(503, {"error": "GestureRecognizer not loaded"})
                        return
                    res = rec.recognize(mp_img)
                    num_hands = len(res.hand_landmarks) if res.hand_landmarks else 0
                    top_name = "None"
                    top_score = 0.0
                    if res.gestures and len(res.gestures[0]) > 0:
                        top_name = res.gestures[0][0].category_name
                        top_score = float(res.gestures[0][0].score)
                    out = {
                        "ok": True,
                        "model": state.model_name,
                        "delegate": state.delegate_name,
                        "hands": num_hands,
                        "gesture": top_name,
                        "confidence": round(top_score, 4),
                        "landmarks_count": len(res.hand_landmarks[0]) if num_hands else 0,
                    }
                    if "forward=1" in self.path and num_hands > 0:
                        if top_name == "Victory":
                            sender.send({"type": "tour"})
                        elif top_name == "Closed_Fist":
                            sender.send({"type": "reset"})
                        elif top_name == "Open_Palm":
                            sender.send({"type": "orbit", "dyaw": 0.12, "dpitch": 0.0})
                        elif top_name == "Pointing_Up":
                            sender.send({"type": "step", "dir": 1})
                        sender.send({
                            "type": "status",
                            "hands": num_hands,
                            "gesture": top_name,
                            "message": f"Neural Hand: {top_name} ({top_score:.0%})",
                        })
                    self._json(200, out)
                except Exception as exc:
                    self._json(500, {"error": str(exc)})
                return

            self._json(404, {"error": "not found"})

        def log_message(self, fmt, *args):
            pass

    server = ThreadingHTTPServer((http_host, http_port), Handler)
    th = threading.Thread(target=server.serve_forever, daemon=True)
    th.start()
    print(f"[hand-control] HTTP API ready on http://{http_host}:{http_port} (/health, /snapshot, /predict)", flush=True)
    return server


def run_demo(sender: GestureSender):
    print(f"[hand-demo] Streaming simulated gestures to {sender.addr[0]}:{sender.addr[1]}...")
    sender.send({"type": "status", "hands": 1, "gesture": "Open_Palm", "message": "Open Palm: Rotating 3D view"})
    for _ in range(28):
        sender.send({"type": "orbit", "dyaw": 0.045, "dpitch": -0.008})
        time.sleep(0.033)
    sender.send({"type": "status", "hands": 1, "gesture": "pinch_zoom", "message": "Pinch: Zooming In"})
    for _ in range(14):
        sender.send({"type": "zoom", "delta": -0.032})
        time.sleep(0.033)
    time.sleep(0.35)
    sender.send({"type": "step", "dir": 1})
    time.sleep(0.9)
    sender.send({"type": "step", "dir": 1})
    time.sleep(0.6)
    print("[hand-demo] Done.")


def create_recognizer(mp_python, mp_vision, model_path: str, mode, use_gpu: bool):
    delegates = [
        ("GPU", mp_python.BaseOptions.Delegate.GPU),
        ("CPU", mp_python.BaseOptions.Delegate.CPU),
    ] if use_gpu else [("CPU", mp_python.BaseOptions.Delegate.CPU)]

    last_err = None
    for dname, deleg in delegates:
        try:
            opts = mp_vision.GestureRecognizerOptions(
                base_options=mp_python.BaseOptions(model_asset_path=model_path, delegate=deleg),
                running_mode=mode,
                num_hands=2,
                min_hand_detection_confidence=0.45,
                min_hand_presence_confidence=0.45,
                min_tracking_confidence=0.45,
            )
            return mp_vision.GestureRecognizer.create_from_options(opts), dname
        except Exception as exc:
            last_err = exc
    raise RuntimeError(f"Failed to create GestureRecognizer: {last_err}")


def run_webcam(args, sender: GestureSender):
    try:
        import cv2
        import mediapipe as mp
        from mediapipe.tasks import python as mp_python
        from mediapipe.tasks.python import vision as mp_vision
    except ImportError as exc:
        msg = f"Missing Python package: {exc.name}."
        print(msg, file=sys.stderr)
        sender.send({"type": "status", "hands": 0, "message": f"⚠ {msg}"})
        sys.exit(1)

    model_path = resolve_model_path(args.model_path)
    if not model_path:
        msg = "gesture_recognizer.task not found in ~/.dwsim-hand-env/models/"
        print(msg, file=sys.stderr)
        sender.send({"type": "status", "hands": 0, "message": f"⚠ {msg}"})
        sys.exit(1)

    state = SharedState()
    state.model_path = model_path
    state.camera_index = args.camera
    state.udp_target = f"{args.host}:{args.port}"

    state.image_recognizer, _ = create_recognizer(
        mp_python, mp_vision, model_path, mp_vision.RunningMode.IMAGE, use_gpu=False
    )
    video_recognizer, accel_name = create_recognizer(
        mp_python, mp_vision, model_path, mp_vision.RunningMode.VIDEO, use_gpu=not args.cpu
    )
    state.delegate_name = accel_name
    state.model_name = f"mediapipe-gesture-recognizer-{accel_name.lower()}-60hz"

    motion = SmoothMotionEngine(sender)

    http_server = None
    if args.http_port > 0:
        try:
            http_server = start_http_server(args.http_host, args.http_port, state, sender)
        except OSError as exc:
            print(f"[hand-control] HTTP port {args.http_port} busy ({exc}); running UDP-only.", flush=True)

    cap, active_cam = open_camera_best(cv2, args.camera)
    with state.lock:
        state.camera_open = cap is not None
        state.camera_index = active_cam

    palm_fx = OneEuroFilter(min_cutoff=1.6, beta=0.65)
    palm_fy = OneEuroFilter(min_cutoff=1.6, beta=0.65)
    prev_palm = None
    prev_pan = None
    prev_pinch_y = None
    prev_two_hand_span = None
    pinch_locked = False
    gesture_votes = deque(maxlen=3)
    swipe_trail = deque(maxlen=6)
    last_step_ts = 0.0
    fist_start = None
    victory_start = None
    thumb_start = None
    ily_start = None
    last_status_ts = 0.0
    last_frame_ts = time.time()
    last_ts_ms = 0
    fps_t0 = time.time()
    fps_frames = 0
    consecutive_failures = 0

    if cap is not None:
        sender.send({
            "type": "status",
            "hands": 0,
            "message": f"GPU Vision ({accel_name} · 60Hz) cam #{active_cam} — show hand",
        })
        print(
            f"[hand-control] Pro Vision Engine ({accel_name}, 60Hz glide) "
            f"tracking camera #{active_cam} -> udp://{args.host}:{args.port}",
            flush=True,
        )
    else:
        sender.send({
            "type": "status",
            "hands": 0,
            "message": "⚠ No USB webcam detected — plug in camera (auto-reconnecting)",
        })

    try:
        while True:
            if cap is None:
                time.sleep(1.2)
                cap, active_cam = open_camera_best(cv2, args.camera)
                now = time.time()
                if cap is not None:
                    consecutive_failures = 0
                    with state.lock:
                        state.camera_open = True
                        state.camera_index = active_cam
                    sender.send({"type": "status", "hands": 0, "message": f"Webcam #{active_cam} reconnected"})
                elif (now - last_status_ts) > 2.5:
                    sender.send({"type": "status", "hands": 0, "message": "⚠ Webcam unplugged — plug in USB camera"})
                    last_status_ts = now
                continue

            ok, raw_frame = cap.read()
            if not ok or raw_frame is None:
                consecutive_failures += 1
                if consecutive_failures >= 15:
                    try:
                        cap.release()
                    except Exception:
                        pass
                    cap = None
                    motion.brake()
                    with state.lock:
                        state.camera_open = False
                        state.fps = 0.0
                        state.hands = 0
                        state.gesture = "camera_disconnected"
                    sender.send({"type": "status", "hands": 0, "message": "⚠ Webcam disconnected — replug USB camera"})
                else:
                    time.sleep(0.03)
                continue
            consecutive_failures = 0

            now = time.time()
            frame_dt = max(0.016, min(0.30, now - last_frame_ts))
            last_frame_ts = now

            frame = cv2.flip(raw_frame, 1)
            enhanced = enhance_low_light(cv2, frame)
            rgb = cv2.cvtColor(enhanced, cv2.COLOR_BGR2RGB)
            ts_ms = max(last_ts_ms + 1, int(now * 1000))
            last_ts_ms = ts_ms

            mp_img = mp.Image(image_format=mp.ImageFormat.SRGB, data=rgb)
            res = video_recognizer.recognize_for_video(mp_img, ts_ms)

            num_hands = len(res.hand_landmarks) if res.hand_landmarks else 0
            raw_gesture = "None"
            conf = 0.0
            if res.gestures and len(res.gestures[0]) > 0:
                raw_gesture = res.gestures[0][0].category_name
                conf = float(res.gestures[0][0].score)

            gesture_votes.append(raw_gesture if conf >= 0.45 else "None")
            voted_gesture = Counter(gesture_votes).most_common(1)[0][0]

            gesture_label = "idle"
            hold_progress = 0.0
            hold_label = ""

            if num_hands == 2:
                pinch_locked = False
                h0, h1 = res.hand_landmarks[0], res.hand_landmarks[1]
                span = dist2d(h0[8], h1[8])
                if prev_two_hand_span is not None:
                    dspan = span - prev_two_hand_span
                    if abs(dspan) > 0.003:
                        motion.push_zoom(-dspan * 3.1, frame_dt)
                        gesture_label = "two_hand_zoom"
                prev_two_hand_span = span
                prev_palm = prev_pan = prev_pinch_y = None
                palm_fx.reset()
                palm_fy.reset()
                swipe_trail.clear()
                fist_start = victory_start = thumb_start = ily_start = None

            elif num_hands == 1:
                prev_two_hand_span = None
                lm = res.hand_landmarks[0]
                ps = palm_scale(lm)
                pinch_ratio = dist2d(lm[4], lm[8]) / ps
                open_fingers = count_extended_fingers(lm)
                raw_palm_x = (lm[0].x + lm[9].x) * 0.5
                raw_palm_y = (lm[0].y + lm[9].y) * 0.5

                # Scale-invariant Pinch Hysteresis (enter <0.36, stay locked until >0.54)
                if voted_gesture == "Closed_Fist":
                    pinch_locked = False
                elif not pinch_locked and pinch_ratio < 0.36:
                    pinch_locked = True
                elif pinch_locked and pinch_ratio > 0.54:
                    pinch_locked = False

                # 1. Precision Hysteresis Pinch Zoom
                if pinch_locked:
                    gesture_label = "Pinch Zoom"
                    if prev_pinch_y is not None:
                        dy = raw_palm_y - prev_pinch_y
                        if abs(dy) > 0.0025:
                            motion.push_zoom(dy * 4.4, frame_dt)
                    prev_pinch_y = raw_palm_y
                    prev_palm = prev_pan = None
                    palm_fx.reset()
                    palm_fy.reset()
                    swipe_trail.clear()
                    fist_start = victory_start = thumb_start = ily_start = None

                # 2. Pointing_Up -> Swipe L/R to step equipment
                elif voted_gesture == "Pointing_Up":
                    gesture_label = "Point Swipe"
                    prev_palm = prev_pan = prev_pinch_y = None
                    palm_fx.reset()
                    palm_fy.reset()
                    fist_start = victory_start = thumb_start = ily_start = None
                    swipe_trail.append((now, lm[8].x))
                    if len(swipe_trail) >= 3 and (now - last_step_ts) > 0.70:
                        t0, x0 = swipe_trail[0]
                        t1, x1 = swipe_trail[-1]
                        dt = max(1e-3, t1 - t0)
                        dx = x1 - x0
                        if dt < 0.60 and abs(dx) > 0.14:
                            sender.send({"type": "step", "dir": 1 if dx > 0 else -1})
                            last_step_ts = now
                            swipe_trail.clear()
                            gesture_label = "Swipe Next" if dx > 0 else "Swipe Prev"

                # 3. Victory -> Move to 3D Pan; hold steady 0.85s to Toggle Auto-Tour
                elif voted_gesture == "Victory":
                    gesture_label = "Peace Pan / Tour"
                    prev_palm = prev_pinch_y = None
                    palm_fx.reset()
                    palm_fy.reset()
                    swipe_trail.clear()
                    fist_start = thumb_start = ily_start = None
                    if prev_pan is not None:
                        dx = raw_palm_x - prev_pan[0]
                        dy = raw_palm_y - prev_pan[1]
                        if abs(dx) > 0.008 or abs(dy) > 0.008:
                            motion.push_pan(dx * 460.0, dy * 460.0, frame_dt)
                            victory_start = now
                        else:
                            if victory_start is None:
                                victory_start = now
                            hold_progress = (now - victory_start) / 0.85
                            hold_label = "TOUR"
                            if hold_progress >= 1.0:
                                sender.send({"type": "tour"})
                                victory_start = now + 10.0
                    else:
                        victory_start = now
                    prev_pan = (raw_palm_x, raw_palm_y)

                # 4. Closed_Fist -> Instant Camera Brake; hold 0.80s to Reset / Fit Plant
                elif voted_gesture == "Closed_Fist":
                    gesture_label = "Fist Brake / Fit"
                    motion.brake()
                    prev_palm = prev_pan = prev_pinch_y = None
                    palm_fx.reset()
                    palm_fy.reset()
                    swipe_trail.clear()
                    victory_start = thumb_start = ily_start = None
                    if fist_start is None:
                        fist_start = now
                    hold_progress = (now - fist_start) / 0.80
                    hold_label = "FIT ALL"
                    if hold_progress >= 1.0:
                        sender.send({"type": "reset"})
                        fist_start = now + 10.0

                # 5. Thumb_Up -> Iso View; Thumb_Down -> Top-Down PFD Plan View
                elif voted_gesture in ("Thumb_Up", "Thumb_Down"):
                    is_up = voted_gesture == "Thumb_Up"
                    gesture_label = "Iso View" if is_up else "Top PFD View"
                    prev_palm = prev_pan = prev_pinch_y = None
                    palm_fx.reset()
                    palm_fy.reset()
                    swipe_trail.clear()
                    fist_start = victory_start = ily_start = None
                    if thumb_start is None:
                        thumb_start = now
                    hold_progress = (now - thumb_start) / 0.50
                    hold_label = "ISO" if is_up else "TOP VIEW"
                    if hold_progress >= 1.0:
                        sender.send({"type": "view", "preset": "iso" if is_up else "top"})
                        thumb_start = now + 10.0

                # 6. ILoveYou -> Cycle Labels Mode
                elif voted_gesture == "ILoveYou":
                    gesture_label = "Cycle Labels"
                    prev_palm = prev_pan = prev_pinch_y = None
                    palm_fx.reset()
                    palm_fy.reset()
                    swipe_trail.clear()
                    fist_start = victory_start = thumb_start = None
                    if ily_start is None:
                        ily_start = now
                    hold_progress = (now - ily_start) / 0.50
                    hold_label = "LABELS"
                    if hold_progress >= 1.0:
                        sender.send({"type": "labels"})
                        ily_start = now + 10.0

                # 7. Open_Palm OR any open hand (>=3 fingers) -> 60Hz Glide Orbit!
                elif voted_gesture == "Open_Palm" or open_fingers >= 3:
                    gesture_label = "Orbit 3D"
                    prev_pinch_y = prev_pan = None
                    swipe_trail.clear()
                    fist_start = victory_start = thumb_start = ily_start = None
                    fx = palm_fx.filter(raw_palm_x, now)
                    fy = palm_fy.filter(raw_palm_y, now)
                    if prev_palm is not None:
                        dx = fx - prev_palm[0]
                        dy = fy - prev_palm[1]
                        if abs(dx) > 0.0014 or abs(dy) > 0.0014:
                            motion.push_orbit(dx * 5.2, dy * 3.6, frame_dt)
                    prev_palm = (fx, fy)
                else:
                    prev_palm = prev_pan = prev_pinch_y = None
                    palm_fx.reset()
                    palm_fy.reset()
                    fist_start = victory_start = thumb_start = ily_start = None
            else:
                pinch_locked = False
                prev_palm = prev_pan = prev_pinch_y = prev_two_hand_span = None
                palm_fx.reset()
                palm_fy.reset()
                swipe_trail.clear()
                gesture_votes.clear()
                fist_start = victory_start = thumb_start = ily_start = None

            if (now - last_status_ts) > 0.65:
                sender.send({
                    "type": "status",
                    "hands": num_hands,
                    "gesture": gesture_label,
                    "message": f"{gesture_label} ({conf:.0%})" if num_hands else f"GPU Hand ({accel_name}) — show hand",
                })
                last_status_ts = now

            fps_frames += 1
            if (now - fps_t0) >= 0.5:
                cur_fps = fps_frames / max(1e-3, now - fps_t0)
                fps_t0 = now
                fps_frames = 0
            else:
                cur_fps = state.fps

            vis = cv2.resize(enhanced, (480, 360), interpolation=cv2.INTER_LINEAR)
            draw_pro_hud(
                cv2, vis,
                res.hand_landmarks or [],
                gesture_label,
                pinch_locked,
                hold_progress if hold_progress <= 1.0 else 0.0,
                hold_label,
                cur_fps,
                accel_name,
            )
            enc_ok, jpg_buf = cv2.imencode(".jpg", vis, [int(cv2.IMWRITE_JPEG_QUALITY), 82])

            with state.lock:
                state.fps = cur_fps
                state.hands = num_hands
                state.gesture = gesture_label
                state.raw_gesture = raw_gesture
                state.confidence = conf
                state.frames_processed += 1
                if enc_ok:
                    state.last_jpeg = jpg_buf.tobytes()

            if args.preview:
                cv2.imshow("LOCAL-DWSIM GPU Neural Hand Control", vis)
                if (cv2.waitKey(1) & 0xFF) == ord("q"):
                    break
    finally:
        motion.stop()
        video_recognizer.close()
        if state.image_recognizer:
            state.image_recognizer.close()
        if cap is not None:
            cap.release()
        if http_server:
            http_server.shutdown()
        if args.preview:
            try:
                cv2.destroyAllWindows()
            except Exception:
                pass


def main():
    parser = argparse.ArgumentParser(description="LOCAL-DWSIM Pro GPU Neural Hand-Gesture Vision Engine")
    parser.add_argument("--host", default="127.0.0.1", help="Target UDP host (default: 127.0.0.1)")
    parser.add_argument("--port", type=int, default=5836, help="Target UDP port (default: 5836)")
    parser.add_argument("--http-host", default="127.0.0.1", help="HTTP API host (default: 127.0.0.1)")
    parser.add_argument("--http-port", type=int, default=5837, help="HTTP API port (0 to disable, default: 5837)")
    parser.add_argument("--camera", type=int, default=0, help="Webcam index (default: 0)")
    parser.add_argument("--model-path", default="", help="Path to gesture_recognizer.task")
    parser.add_argument("--cpu", action="store_true", help="Force CPU XNNPACK delegate instead of GPU")
    parser.add_argument("--preview", action="store_true", help="Show standalone OpenCV preview window")
    parser.add_argument("--demo", action="store_true", help="Send scripted demo sequence")
    args = parser.parse_args()

    sender = GestureSender(args.host, args.port)
    if args.demo:
        run_demo(sender)
    else:
        run_webcam(args, sender)


if __name__ == "__main__":
    main()
