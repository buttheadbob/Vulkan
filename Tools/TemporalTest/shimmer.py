#!/usr/bin/env python3
"""Temporal stability (shimmer) and sharpness of a consecutive-frame burst.

Usage: shimmer.py <prefix> [count] [--crop x0,y0,x1,y1 (fractions)] [--tiles cols,rows] [--static]

For each consecutive pair the per-tile sub-pixel translation is estimated by phase correlation, frame i is
Fourier-shifted onto frame i+1 and the residual is measured on the tile interior. A perfectly stable, band-limited
renderer gives ~0 under a pure camera yaw (no parallax); shimmer, crawling edges and aliasing show up as residual.
--static skips the motion compensation (stationary camera).
Reports: mean |residual| (0-255 sRGB luma), p99 residual, edge residual (pixels on strong gradients only) and
sharpness (mean gradient magnitude) for the crop.
"""
import sys, glob, os
import numpy as np
from PIL import Image
from scipy import ndimage


def load(path):
    img = np.asarray(Image.open(path).convert('RGB'), dtype=np.float32)
    return 0.2126 * img[..., 0] + 0.7152 * img[..., 1] + 0.0722 * img[..., 2]


def phase_shift(a, b):
    """Translation (dy, dx) that maps a onto b (b(x) ~ a(x - d))."""
    win = np.outer(np.hanning(a.shape[0]), np.hanning(a.shape[1]))
    fa = np.fft.fft2((a - a.mean()) * win)
    fb = np.fft.fft2((b - b.mean()) * win)
    r = fb * np.conj(fa)
    r /= np.abs(r) + 1e-9
    c = np.real(np.fft.ifft2(r))
    py, px = np.unravel_index(np.argmax(c), c.shape)
    h, w = c.shape

    def sub(cm, c0, cp):
        d = cm - 2 * c0 + cp
        return 0.0 if abs(d) < 1e-12 else 0.5 * (cm - cp) / d

    dy = py + sub(c[(py - 1) % h, px], c[py, px], c[(py + 1) % h, px])
    dx = px + sub(c[py, (px - 1) % w], c[py, px], c[py, (px + 1) % w])
    if dy > h / 2: dy -= h
    if dx > w / 2: dx -= w
    return dy, dx, c[py, px]


def main():
    args, opts = [], {}
    it = iter(sys.argv[1:])
    for a in it:
        if a.startswith('--'):
            opts[a] = next(it) if a in ('--crop', '--tiles') else True
        else:
            args.append(a)
    prefix = args[0]
    files = sorted([f for f in glob.glob(prefix + '_*.png') if f[len(prefix) + 1:-4].isdigit()], key=lambda f: int(f.rsplit('_', 1)[1].split('.')[0]))
    if len(args) > 1:
        files = files[:int(args[1])]
    crop = [float(v) for v in opts.get('--crop', '0.15,0.2,0.85,0.8').split(',')]
    cols, rows = [int(v) for v in opts.get('--tiles', '6,4').split(',')]
    static = '--static' in opts
    frames = [load(f) for f in files]
    H, W = frames[0].shape
    x0, y0, x1, y1 = int(crop[0] * W), int(crop[1] * H), int(crop[2] * W), int(crop[3] * H)
    tw, th = (x1 - x0) // cols, (y1 - y0) // rows
    margin = 24
    means, p99s, edge, shifts = [], [], [], []
    for i in range(len(frames) - 1):
        a, b = frames[i], frames[i + 1]
        for ty in range(rows):
            for tx in range(cols):
                ys, xs = y0 + ty * th, x0 + tx * tw
                ta, tb = a[ys:ys + th, xs:xs + tw], b[ys:ys + th, xs:xs + tw]
                if ta.std() < 2.0:
                    continue  # flat (sky): nothing to measure
                if static:
                    dy = dx = 0.0
                    moved = ta
                else:
                    dy, dx, conf = phase_shift(ta, tb)
                    if abs(dx) > margin - 4 or abs(dy) > margin - 4:
                        continue
                    moved = np.real(np.fft.ifft2(ndimage.fourier_shift(np.fft.fft2(ta), (dy, dx))))
                    shifts.append((dy, dx))
                res = np.abs(moved - tb)[margin:-margin, margin:-margin]
                gy, gx = np.gradient(tb)
                g = np.hypot(gx, gy)[margin:-margin, margin:-margin]
                means.append(res.mean())
                p99s.append(np.percentile(res, 99))
                strong = g > 12.0
                if strong.any():
                    edge.append(res[strong].mean())
    sharp = []
    for f in frames:
        gy, gx = np.gradient(f[y0:y1, x0:x1])
        sharp.append(np.hypot(gx, gy).mean())
    sh = np.array(shifts) if shifts else np.zeros((1, 2))
    print(f'{os.path.basename(prefix)}: frames={len(frames)} residual mean={np.mean(means):.3f} p99={np.mean(p99s):.2f} '
          f'edge={np.mean(edge) if edge else 0:.3f} sharpness={np.mean(sharp):.3f} '
          f'shift dx={np.median(sh[:, 1]):.2f}px (|dy| {np.median(np.abs(sh[:, 0])):.2f})')


if __name__ == '__main__':
    main()
