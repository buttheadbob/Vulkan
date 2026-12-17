# Temporal image-quality tests (TAA / FSR / shadows)

Scripts used on 2026-12-17 to turn "FSR shimmers / is soft" into numbers. Linux, game at
`~/.local/share/PulsarRelease` (Pulsar Interim), the user's save; test runs never save the world (`VULKAN_AUTOLOAD`).

- `run_test.sh <name> <count> [ENV=VALUE ...]` launches the game with the env, waits for the last capture
  `<name>_<count-1>.png` (or `<name>.png` for count 1) and stops the game. Output folder: `$TEMPORAL_TEST_OUT`
  (default `~/vulkan-test-runs`). It checks that the save's `Sandbox.sbc` is unchanged.
- `shimmer.py <prefix> [count] [--crop x0,y0,x1,y1] [--tiles cols,rows] [--static]` reads a consecutive-frame burst,
  estimates every tile's sub-pixel shift by phase correlation, Fourier-shifts frame i onto i+1 and reports the mean
  residual, its 99th percentile, the residual on strong edges and the gradient energy ("sharpness"). `--static`
  skips the motion compensation. Needs numpy, scipy, pillow (a venv: `python3 -m venv v && v/bin/pip install numpy
  scipy pillow`).

Typical runs (grid region of the user's cruiser view: `--crop 0.73,0.12,0.98,0.82 --tiles 2,4`):

```sh
C="VULKAN_SCREENSHOT_DELAY=60 VULKAN_SCREENSHOT_INTERVAL=0 VULKAN_UPSCALING=0"
./run_test.sh taa_pan 32 $C VULKAN_UPSCALER=taau VULKAN_TEST_PAN=2,200   # 2 deg/s yaw, ~2 px/frame at 4K
./run_test.sh fsr_pan 32 $C VULKAN_UPSCALER=fsr  VULKAN_TEST_PAN=2,200
./run_test.sh fsr_static 12 $C VULKAN_UPSCALER=fsr VULKAN_TEST_PAN=0,200 # fixed spectator camera
```

`VULKAN_SCREENSHOT_INTERVAL=0` = consecutive frames (stall-free burst), `-k` = every k-th frame (time-lapse).
Add `VULKAN_SCREENSHOT_FROM_TEST=1` and a delay of ~8 s: the delay then counts from the start of `VULKAN_TEST_PAN`, so
repeated runs capture the same view (+-2 %; without it the world-load time varies and runs differ by 10-20 %). In the
user's cruiser save the ship is in `--crop 0.45,0.3,0.9,0.85 --tiles 3,3` at that point. Do not capture during the first
~3 s after the pan starts (the world is still fading in).
