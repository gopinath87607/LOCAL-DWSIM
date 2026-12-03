# LOCAL-DWSIM 3D Model Creator Server

Pluggable local HTTP API (`http://127.0.0.1:8001`) that generates `.glb` 3D equipment models
for LOCAL-DWSIM's **3D Flow** tab (configured in **Assistant Settings -> 3D Model Creator**).

## Quick Start

```bash
# Instant CAD-grade PBR .glb generator (needs only numpy)
python3 tools/DWSIM.Model3DServer/model3d_server.py --backend cad --port 8001

# Or plug in local GPU AI 3D generators:
CUDA_VISIBLE_DEVICES=2 python3 tools/DWSIM.Model3DServer/model3d_server.py --backend hunyuan3d --port 8001
CUDA_VISIBLE_DEVICES=2 python3 tools/DWSIM.Model3DServer/model3d_server.py --backend trellis --port 8001
```

## API Contract (compatible with custom or cloud 3D APIs)

- `GET /health` -> `{ "status": "ok", "backend": "..." }`
- `POST /v1/3d/generate`
  - Request JSON: `{ "category": "column", "prompt": "...", "format": "glb" }`
  - Response: raw binary `model/gltf-binary` (`.glb`) OR JSON `{ "glb_base64": "..." }`

## Regenerate Built-in CAD `.glb` Library

```bash
python3 tools/DWSIM.Model3DServer/cad_glb_builder.py --out ui/DWSIM.UI.Desktop.Avalonia/Assets/Models3D
```
