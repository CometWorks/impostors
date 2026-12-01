"""Surface texture of real asteroids and their impostors, from the shots of compare.py.

For every shot pair it takes the pixels the asteroid covers (brighter than the sky at the
border of the square around it, see compare.covered), drops a few pixels along the
silhouette, and splits the luma into bands of spatial scale with differences of Gaussians:
band s holds the detail between s and 2s pixels. Each band's root mean square over the
smooth surface brightness (a Gaussian of 16 pixels) is the contrast of the surface at that
scale. The scale also goes in meters on the surface: the pixel size at the shot's distance.

If the real asteroid's contrast depends on the scale in meters alone, the same at every
distance, a pattern fixed on the asteroid could stand in for it: it would shrink with the
distance the way the rock's texture does.

    uv run --no-project --with numpy --with pillow --with scipy python \\
        tests/asteroid_texture.py ~/.se-test/<task>-shots/compare-<name>.json
"""

from __future__ import annotations

import json
import math
import sys
from pathlib import Path

import numpy as np
from PIL import Image
from scipy import ndimage

# Over the sky by this much (luma 0..1) counts as the asteroid, as in compare.py
COVERED = 0.04
# Pixels dropped along the silhouette: its edge against the sky isn't surface texture
ERODE = 3
# Band scales in pixels, and the smooth surface brightness the contrast is relative to
SCALES = [1, 2, 4, 8]
SMOOTH = 16
LUMA = np.array([0.2126, 0.7152, 0.0722], dtype=np.float32)


def luma(path: Path, row: dict, size: int):
    image = Image.open(path).convert("RGB")
    vw, vh = (int(v) for v in row["viewport"].split("x"))
    sx, sy = image.size[0] / vw, image.size[1] / vh
    x, y = (float(v) for v in row["screen"].split(","))
    cx, cy = int(x * sx), int(y * sy)
    half = int(size * sy)
    box = (cx - half, cy - half, cx + half, cy + half)
    lum = np.asarray(image.crop(box), dtype=np.float32) / 255 @ LUMA
    border = np.concatenate(
        [lum[:3].ravel(), lum[-3:].ravel(), lum[:, :3].ravel(), lum[:, -3:].ravel()]
    )
    mask = lum - np.median(border) > COVERED
    mask = ndimage.binary_erosion(mask, iterations=ERODE)
    return lum, mask, image.size[1]


def blur(lum, mask, sigma):
    """Gaussian of the luma within the mask, normalized by the mask's own blur"""
    m = mask.astype(np.float32)
    num = ndimage.gaussian_filter(lum * m, sigma)
    den = ndimage.gaussian_filter(m, sigma)
    return np.where(den > 1e-3, num / np.maximum(den, 1e-3), 0)


def bands(lum, mask):
    """Contrast per band: rms of the band over the smooth brightness, within the mask"""
    base = blur(lum, mask, SMOOTH)
    ok = mask & (base > 0.02)
    out = {}
    if ok.sum() < 200:
        return None, int(ok.sum())
    for s in SCALES:
        band = blur(lum, mask, s / 2) - blur(lum, mask, s)
        out[s] = float(np.sqrt(np.mean((band[ok] / base[ok]) ** 2)))
    out["all"] = float(np.std(lum[ok] / base[ok]))
    out["mean"] = float(np.mean(lum[ok]))
    return out, int(ok.sum())


def main() -> None:
    data = json.loads(Path(sys.argv[1]).read_text())
    shots = Path(sys.argv[1]).parent
    name = Path(sys.argv[1]).stem
    rows = []
    for shot in data["shots"]:
        real, imp = shot["real"], shot["impostor"]
        if "screen" not in real or "lod" not in imp:
            continue
        d, i = shot["distance"], shot["direction"]
        base = shots / f"{name}-{i}-{int(d)}"
        real_shot = Path(f"{base}-real.png")
        imp_shot = Path(f"{base}-x{shot['zoom']:g}-impostor.png")
        if not real_shot.exists() or not imp_shot.exists():
            continue
        radius = float(real["radius"])
        size = max(16, int(radius * 1.3))
        r_lum, r_mask, height = luma(real_shot, real, size)
        i_lum, i_mask, _ = luma(imp_shot, real, size)
        r, rn = bands(r_lum, r_mask)
        m, mn = bands(i_lum, i_mask)
        if not r or not m:
            continue
        # Meters per pixel at the distance, 70 degree vertical field of view
        mpp = 2 * d * math.tan(math.radians(35)) / height
        rows.append((i, d, imp["lod"], radius, mpp, rn, r, m))
    print(
        "| Dir | Distance | Level | Radius px | m/px | Pixels | Mean real/imp | "
        + " | ".join(f"{s}-{2 * s} px real/imp" for s in SCALES)
        + " | All real/imp |"
    )
    print("|" + "---:|" * (8 + len(SCALES)))
    for i, d, lod, radius, mpp, n, r, m in rows:
        print(
            f"| {i} | {d:.0f} | {lod} | {radius:.0f} | {mpp:.2f} | {n} | "
            f"{r['mean']:.2f}/{m['mean']:.2f} | "
            + " | ".join(f"{r[s]:.3f}/{m[s]:.3f}" for s in SCALES)
            + f" | {r['all']:.3f}/{m['all']:.3f} |"
        )
    # The real contrast against the band's scale in meters, all shots together
    print("\nReal and impostor contrast by band scale in meters (median over shots):")
    by = {}
    for i, d, lod, radius, mpp, n, r, m in rows:
        for s in SCALES:
            k = round(math.log2(s * mpp) * 2) / 2
            by.setdefault(k, []).append((r[s], m[s], d))
    for k in sorted(by):
        v = np.array([(a, b) for a, b, _ in by[k]])
        ds = sorted({int(d) for *_, d in by[k]})
        print(
            f"  {2 ** k:7.1f} m: real {np.median(v[:, 0]):.3f} impostor "
            f"{np.median(v[:, 1]):.3f}  shots {len(v)}  distances {ds}"
        )


if __name__ == "__main__":
    main()
