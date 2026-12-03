#!/usr/bin/env python3
"""
LOCAL-DWSIM 3D Asset Creator API Server (port 8001)

Same local-API pattern as voice_server_gpu3.py:
  GET  /health          -> backend, GPU & loaded model readiness
  GET  /categories      -> supported chemical equipment categories
  GET  /last_preview    -> latest generated concept image (PNG) when using hunyuan3d
  POST /v1/3d/generate  -> JSON { "category": "column", "prompt": "...", "image_base64": "..." }
                           returns binary model/gltf-binary (.glb)

Backends:
  --backend cad        (zero heavy weights: instant procedural CAD PBR .glb generator)
  --backend hunyuan3d  (local GPU SD-Turbo + Tencent Hunyuan3D-2mini-turbo text/image -> .glb)
  --backend trellis    (local GPU Microsoft TRELLIS -> .glb pipeline)
"""

import argparse
import base64
import io
import json
import os
import sys
import tempfile
import threading
import time
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

from cad_glb_builder import BUILDERS, build_category_glb


CATEGORY_PBR = {
    "column":    ([0.74, 0.78, 0.84, 1.0], 0.76, 0.26),
    "pump":      ([0.20, 0.56, 0.86, 1.0], 0.72, 0.28),
    "exchanger": ([0.82, 0.60, 0.26, 1.0], 0.74, 0.28),
    "heater":    ([0.86, 0.38, 0.22, 1.0], 0.66, 0.32),
    "cooler":    ([0.24, 0.70, 0.84, 1.0], 0.68, 0.28),
    "reactor":   ([0.56, 0.44, 0.82, 1.0], 0.72, 0.28),
    "vessel":    ([0.66, 0.74, 0.80, 1.0], 0.74, 0.26),
    "valve":     ([0.84, 0.28, 0.26, 1.0], 0.70, 0.30),
    "manifold":  ([0.36, 0.66, 0.54, 1.0], 0.72, 0.28),
    "unit":      ([0.68, 0.74, 0.82, 1.0], 0.70, 0.30),
}

CATEGORY_PROMPTS = {
    "column": "one single solitary vertical cylindrical industrial stainless steel fractional distillation column tower with domed top, bolted flange rings and skirt base, centered single cylinder",
    "pump": "one single compact industrial blue horizontal centrifugal process pump with electric motor on rectangular skid baseplate, centered single unit",
    "exchanger": "one single industrial horizontal cylindrical shell and tube heat exchanger on two steel support saddles with bolted end bonnets",
    "heater": "one single industrial chemical reboiler heater vessel with insulated stainless steel cylinder and flanged ends",
    "cooler": "one single industrial cylindrical overhead condenser cooler unit with steel cooling fins and flanged ports",
    "reactor": "one single vertical cylindrical pressurized chemical reactor vessel with top agitator motor, bolted dome head and steel support legs",
    "vessel": "one single vertical stainless steel cylindrical pressure separator drum tank with domed top and bottom on steel legs",
    "valve": "one single heavy duty red flanged industrial pneumatic control valve with round top actuator",
}


class HunyuanEngine:
    def __init__(self, device: str = "cuda", face_limit: int = 5500):
        self.device = device
        self.face_limit = face_limit
        self.lock = threading.Lock()
        self.loaded = False
        self.t2i = None
        self.rembg = None
        self.shape_pipe = None
        self.last_preview_png = b""
        self.generated_count = 0
        self.gpu_name = "CPU"
        self.model_info = "SD-Turbo + Hunyuan3D-2mini-turbo"

    def ensure_loaded(self):
        with self.lock:
            if self.loaded:
                return
            import torch
            from diffusers import AutoPipelineForText2Image
            from hy3dgen.rembg import BackgroundRemover
            from hy3dgen.shapegen import Hunyuan3DDiTFlowMatchingPipeline

            if self.device == "cuda" and torch.cuda.is_available():
                self.gpu_name = torch.cuda.get_device_name(0)
            else:
                self.device = "cpu"
                self.gpu_name = "CPU"

            dtype = torch.float16 if self.device == "cuda" else torch.float32
            print(f"[hunyuan3d] Loading stabilityai/sd-turbo on {self.gpu_name}...", flush=True)
            self.t2i = AutoPipelineForText2Image.from_pretrained(
                "stabilityai/sd-turbo",
                torch_dtype=dtype,
                variant="fp16" if self.device == "cuda" else None,
            ).to(self.device)
            self.t2i.set_progress_bar_config(disable=True)

            print("[hunyuan3d] Loading BackgroundRemover (rembg)...", flush=True)
            self.rembg = BackgroundRemover()

            print(f"[hunyuan3d] Loading tencent/Hunyuan3D-2mini (hunyuan3d-dit-v2-mini-turbo) on {self.gpu_name}...", flush=True)
            self.shape_pipe = Hunyuan3DDiTFlowMatchingPipeline.from_pretrained(
                "tencent/Hunyuan3D-2mini",
                subfolder="hunyuan3d-dit-v2-mini-turbo",
                use_safetensors=True,
                device=self.device,
            )
            try:
                self.shape_pipe.enable_flashvdm(mc_algo="mc")
            except Exception as exc:
                print(f"[hunyuan3d] enable_flashvdm skipped: {exc}", flush=True)

            self.loaded = True
            print(f"[hunyuan3d] Ready on {self.gpu_name}!", flush=True)

    def generate(self, category: str, prompt: str, image_b64: str = "", seed: int = 42) -> bytes:
        self.ensure_loaded()
        import torch
        import trimesh
        from PIL import Image
        from hy3dgen.shapegen import FloaterRemover, DegenerateFaceRemover, FaceReducer

        with self.lock:
            t0 = time.time()
            if image_b64:
                img = Image.open(io.BytesIO(base64.b64decode(image_b64))).convert("RGBA")
            else:
                base_desc = prompt.strip() if prompt and len(prompt.strip()) > 12 else CATEGORY_PROMPTS.get(category, f"industrial chemical {category}")
                studio_prompt = (
                    f"3D CAD studio product render of {base_desc}, "
                    f"isometric three-quarter view, single centered clean object, "
                    f"pure solid white background, crisp metallic edges, no text, no watermark"
                )
                gen = torch.Generator(device=self.device).manual_seed(int(seed))
                img = self.t2i(
                    prompt=studio_prompt,
                    num_inference_steps=4,
                    guidance_scale=0.0,
                    width=512,
                    height=512,
                    generator=gen,
                ).images[0]

            # Save studio concept image for /last_preview inspection
            preview_buf = io.BytesIO()
            img.save(preview_buf, format="PNG")
            self.last_preview_png = preview_buf.getvalue()

            if img.mode != "RGBA":
                rgba = self.rembg(img.convert("RGB"))
            else:
                rgba = img

            t_img = time.time() - t0
            print(f"[hunyuan3d] Concept image ready ({t_img:.2f}s) -> generating 3D mesh for '{category}'...", flush=True)

            gen3d = torch.Generator(device=self.device).manual_seed(int(seed))
            mesh = self.shape_pipe(
                image=rgba,
                num_inference_steps=5,
                guidance_scale=5.0,
                octree_resolution=192,
                generator=gen3d,
                output_type="trimesh",
            )[0]

            # Clean & decimate so real-time 3D Flow Explorer renders smoothly at 60 FPS
            try:
                mesh = FloaterRemover()(mesh)
                mesh = DegenerateFaceRemover()(mesh)
                if len(mesh.faces) > self.face_limit:
                    mesh = FaceReducer()(mesh, max_facenum=self.face_limit)
            except Exception as exc:
                print(f"[hunyuan3d] Post-process note: {exc}", flush=True)

            # Apply crisp metallic PBR material tinted by chemical equipment category
            rgba_col, metal, rough = CATEGORY_PBR.get(category.lower(), CATEGORY_PBR["unit"])
            try:
                mat = trimesh.visual.material.PBRMaterial(
                    baseColorFactor=rgba_col,
                    metallicFactor=metal,
                    roughnessFactor=rough,
                )
                mesh.visual = trimesh.visual.TextureVisuals(material=mat)
            except Exception:
                pass

            with tempfile.NamedTemporaryFile(suffix=".glb", delete=False) as tf:
                tmp_path = tf.name
            try:
                mesh.export(tmp_path, file_type="glb")
                with open(tmp_path, "rb") as f:
                    glb = f.read()
            finally:
                if os.path.exists(tmp_path):
                    os.remove(tmp_path)

            self.generated_count += 1
            total_s = time.time() - t0
            print(
                f"[hunyuan3d] Generated '{category}' .glb: {len(glb):,} bytes, "
                f"{len(mesh.faces):,} faces in {total_s:.2f}s",
                flush=True,
            )
            return glb


ENGINE = HunyuanEngine()


def generate_with_backend(backend: str, category: str, prompt: str, image_b64: str = "", seed: int = 42) -> bytes:
    if backend == "cad":
        return build_category_glb(category)

    if backend == "hunyuan3d":
        return ENGINE.generate(category, prompt, image_b64=image_b64, seed=seed)

    if backend == "trellis":
        try:
            from trellis.pipelines import TrellisTextTo3DPipeline
            from trellis.utils import postprocessing_utils
            pipe = getattr(generate_with_backend, "_tr_pipe", None)
            if pipe is None:
                pipe = TrellisTextTo3DPipeline.from_pretrained("JeffreyXiang/TRELLIS-text-xlarge")
                pipe.cuda()
                generate_with_backend._tr_pipe = pipe
            outputs = pipe.run(prompt, seed=seed)
            glb = postprocessing_utils.to_glb(outputs["gaussian"][0], outputs["mesh"][0])
            buf = io.BytesIO()
            glb.export(buf, file_type="glb")
            return buf.getvalue()
        except Exception as exc:
            raise RuntimeError(f"TRELLIS backend error: {exc}") from exc

    raise ValueError(f"Unknown backend: {backend}")


def make_handler(backend: str):
    class Handler(BaseHTTPRequestHandler):
        def _send_json(self, code: int, obj: dict):
            raw = json.dumps(obj).encode("utf-8")
            self.send_response(code)
            self.send_header("Content-Type", "application/json")
            self.send_header("Content-Length", str(len(raw)))
            self.end_headers()
            self.wfile.write(raw)

        def do_GET(self):
            path = self.path.split("?", 1)[0].rstrip("/")
            if path in ("", "/health"):
                info = {
                    "status": "ok",
                    "backend": backend,
                    "categories": sorted(BUILDERS.keys()),
                }
                if backend == "hunyuan3d":
                    info["model"] = ENGINE.model_info
                    info["loaded"] = ENGINE.loaded
                    info["gpu"] = ENGINE.gpu_name
                    info["generated_count"] = ENGINE.generated_count
                self._send_json(200, info)
            elif path == "/categories":
                self._send_json(200, {"categories": sorted(BUILDERS.keys())})
            elif path == "/last_preview":
                if not ENGINE.last_preview_png:
                    self._send_json(404, {"error": "No preview image generated yet"})
                    return
                self.send_response(200)
                self.send_header("Content-Type", "image/png")
                self.send_header("Content-Length", str(len(ENGINE.last_preview_png)))
                self.end_headers()
                self.wfile.write(ENGINE.last_preview_png)
            else:
                self._send_json(404, {"error": "not found"})

        def do_POST(self):
            path = self.path.split("?", 1)[0].rstrip("/")
            if path != "/v1/3d/generate":
                self._send_json(404, {"error": "not found"})
                return
            length = int(self.headers.get("Content-Length", "0"))
            body = self.rfile.read(length) if length > 0 else b"{}"
            try:
                req = json.loads(body.decode("utf-8"))
                category = str(req.get("category") or "unit")
                prompt = str(req.get("prompt") or "")
                image_b64 = str(req.get("image_base64") or "")
                seed = int(req.get("seed") or 42)
                glb = generate_with_backend(backend, category, prompt, image_b64=image_b64, seed=seed)
                self.send_response(200)
                self.send_header("Content-Type", "model/gltf-binary")
                self.send_header("Content-Length", str(len(glb)))
                self.end_headers()
                self.wfile.write(glb)
            except Exception as exc:
                import traceback
                traceback.print_exc()
                self._send_json(500, {"error": str(exc)})

        def log_message(self, fmt, *args):
            print(f"[model3d-server] {fmt % args}", flush=True)

    return Handler


def main():
    parser = argparse.ArgumentParser(description="LOCAL-DWSIM 3D Asset Creator API Server")
    parser.add_argument("--host", default="127.0.0.1")
    parser.add_argument("--port", type=int, default=8001)
    parser.add_argument("--backend", choices=["cad", "hunyuan3d", "trellis"], default="cad")
    parser.add_argument("--preload", action="store_true", help="Preload GPU weights on startup")
    parser.add_argument("--face-limit", type=int, default=5500, help="Target triangle budget for real-time rendering")
    args = parser.parse_args()

    ENGINE.face_limit = args.face_limit
    if args.backend == "hunyuan3d" and args.preload:
        ENGINE.ensure_loaded()

    server = ThreadingHTTPServer((args.host, args.port), make_handler(args.backend))
    print(f"[model3d-server] Listening on http://{args.host}:{args.port} (backend={args.backend})", flush=True)
    try:
        server.serve_forever()
    except KeyboardInterrupt:
        pass
    finally:
        server.server_close()


if __name__ == "__main__":
    main()
