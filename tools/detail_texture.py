"""Writes the impostors' surface detail texture: tileable grayscale noise with a power law
spectrum, as an uncompressed DDS with mipmaps (A8R8G8B8, the legacy header the game reads).

The quads map it by their position on the asteroid, one tile per TILE meters (see
ImpostorRenderer). Its mean is MEAN, the quads' color is divided by it, so the pattern
leaves the average brightness alone.

    uv run --no-project --with numpy python tools/detail_texture.py <out.dds> \\
        [size] [rms] [slope] [seed] [cutoff] [veins: cycles,width,depth]

rms: the relative contrast (standard deviation over the mean) of the full resolution
texture. slope: the power spectrum falls as frequency^-slope; 2 is natural rock-like
noise, lower puts more of the contrast into the fine detail. cutoff: cycles per tile below
which the noise fades, 0 for none.

The textures in the mod were made with these, 256 m tiles in the renderer:

    ImpostorDetail.dds     512 0.35 2.0 1 0 6,0.12,0.6
    ImpostorDetailLdr.dds  512 0.18 2.0 1 0 6,0.12,0.3
"""

import struct
import sys

import numpy as np

MEAN = 0.75


def noise(size: int, rms: float, slope: float, seed: int, cutoff: float) -> np.ndarray:
    rng = np.random.default_rng(seed)
    f = np.fft.fftfreq(size)
    fx, fy = np.meshgrid(f, f)
    k = np.sqrt(fx * fx + fy * fy)
    k[0, 0] = 1
    amplitude = k ** (-slope / 2)
    amplitude[0, 0] = 0
    # Nothing coarser than cutoff cycles per tile: the cells draw those shapes already
    amplitude *= 1 / (1 + (cutoff / size / k) ** 4)
    spectrum = amplitude * np.exp(2j * np.pi * rng.random((size, size)))
    field = np.real(np.fft.ifft2(spectrum))
    field = (field - field.mean()) / field.std()
    # Multiplicative: a log-normal pattern keeps dark spots from going negative
    t = np.exp(field * rms)
    t = t / t.mean() * MEAN
    # Clipping the bright spots lowers the mean: scale until the clipped mean is MEAN
    scale = 1.0
    for _ in range(50):
        clipped = np.clip(t * scale, 0, 1)
        scale *= MEAN / clipped.mean()
    return np.clip(t * scale, 0, 1)


def veins(
    size: int, cycles: float, width: float, depth: float, seed: int
) -> np.ndarray:
    """Thin dark lines, like the crevices of the rock: where band limited noise around
    cycles per tile crosses zero, width its share of the noise's spread, depth how dark
    """
    rng = np.random.default_rng(seed + 1000)
    f = np.fft.fftfreq(size) * size
    fx, fy = np.meshgrid(f, f)
    k = np.sqrt(fx * fx + fy * fy)
    # From cycles up, falling with frequency: crack-like lines, not smooth loops
    ratio = np.maximum(k, 1e-6) / cycles
    band = np.where(
        ratio >= 1,
        ratio**-1.5 * np.exp(-((ratio / 5) ** 4)),
        np.exp(-(((ratio - 1) / 0.5) ** 2)),
    )
    band[0, 0] = 0
    field = np.real(np.fft.ifft2(band * np.exp(2j * np.pi * rng.random((size, size)))))
    field /= field.std()
    return 1 - depth * np.exp(-((field / width) ** 2))


def mips(t: np.ndarray):
    levels = [t]
    while levels[-1].shape[0] > 1:
        a = levels[-1]
        levels.append(
            (a[0::2, 0::2] + a[1::2, 0::2] + a[0::2, 1::2] + a[1::2, 1::2]) / 4
        )
    return levels


def write_dds(path: str, levels) -> None:
    size = levels[0].shape[0]
    flags = (
        0x1 | 0x2 | 0x4 | 0x1000 | 0x20000 | 0x8
    )  # caps, height, width, pf, mips, pitch
    header = struct.pack(
        "<4s7I44x",
        b"DDS ",
        124,
        flags,
        size,
        size,
        size * 4,
        0,
        len(levels),
    )
    pixel_format = struct.pack(
        "<2I4s5I", 32, 0x41, b"\0\0\0\0", 32, 0xFF0000, 0xFF00, 0xFF, 0xFF000000
    )
    caps = struct.pack("<4I4x", 0x1000 | 0x8 | 0x400000, 0, 0, 0)
    with open(path, "wb") as f:
        f.write(header + pixel_format + caps)
        for level in levels:
            g = np.clip(np.round(level * 255), 0, 255).astype(np.uint8)
            bgra = np.stack([g, g, g, np.full_like(g, 255)], axis=-1)
            f.write(bgra.tobytes())


def main() -> None:
    out = sys.argv[1]
    size = int(sys.argv[2]) if len(sys.argv) > 2 else 512
    rms = float(sys.argv[3]) if len(sys.argv) > 3 else 0.15
    slope = float(sys.argv[4]) if len(sys.argv) > 4 else 1.5
    seed = int(sys.argv[5]) if len(sys.argv) > 5 else 1
    cutoff = float(sys.argv[6]) if len(sys.argv) > 6 else 0
    # Veins: "cycles,width,depth"
    vein = sys.argv[7] if len(sys.argv) > 7 else ""
    t = noise(size, rms, slope, seed, cutoff)
    if vein:
        cycles, width, depth = (float(v) for v in vein.split(","))
        t = t * veins(size, cycles, width, depth, seed)
        scale = 1.0
        for _ in range(50):
            scale *= MEAN / np.clip(t * scale, 0, 1).mean()
        t = np.clip(t * scale, 0, 1)
    write_dds(out, mips(t))
    print(f"{out}: {size}px mean {t.mean():.3f} rms/mean {t.std() / t.mean():.3f}")


if __name__ == "__main__":
    main()
