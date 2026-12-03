# LOCAL-DWSIM Hand Control (MediaPipe)

Webcam ML hand-gesture controller for LOCAL-DWSIM's built-in **3D Flow** tab.

## Quick Setup

```bash
python3 -m venv ~/.dwsim-hand-env
source ~/.dwsim-hand-env/bin/activate
pip install -r tools/DWSIM.HandControl/requirements.txt
```

Once installed in `~/.dwsim-hand-env` (or `~/hand_env` or `~/voice_env`), you can simply click
**Hand Control** inside LOCAL-DWSIM's **3D Flow** tab, or launch it manually:

```bash
source ~/.dwsim-hand-env/bin/activate
python3 tools/DWSIM.HandControl/hand_gesture_server.py --preview
```

## Gestures

| Gesture | Action in 3D Flow |
| --- | --- |
| **Open palm** (move) | Orbit / rotate 3D flowsheet |
| **Pinch** (thumb + index, move up/down) | Zoom in / out |
| **Two-hand spread / pinch** | Natural two-hand zoom |
| **Index finger swipe** (left / right) | Previous / Next process step |
| **Peace sign** (hold ~0.8s) | Toggle Auto-Tour |
| **Closed fist** (hold ~1.0s) | Reset / Fit camera |

## Testing Without a Webcam

```bash
python3 tools/DWSIM.HandControl/hand_gesture_server.py --demo
```
