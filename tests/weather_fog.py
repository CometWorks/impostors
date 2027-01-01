"""Impostors in weather fog (SE-3089): the asteroid ring seen from EarthLike's surface must fade
as the fog covers the sky, instead of standing out as dark specks on it.

The world, the spot, the daylight and the client are those of atmosphere_views.py (see there for
the variables). The client probe holds the fog at three strengths: none, half, and the whole of
the game's FogLight weather. At each there is a shot with the impostors hidden and one with them
drawn. An impostor pixel differs from the hidden shot and from the median around it, which
leaves the drifting clouds out.

PASS when the clear sky shows impostors, half the fog leaves fewer or fainter ones, and the whole
fog leaves none.

    IMP_TASK=se3089 IMP_MOD_FOLDERS="..." \\
        uv run --no-project --with httpx --with pillow --with numpy python tests/weather_fog.py

IMP_ANALYZE=1 only analyzes the shots of an earlier run, in ~/.se-test/<task>-fog.
"""

from __future__ import annotations

import os
import sys
import time
from pathlib import Path

import numpy as np

sys.path.insert(0, str(Path(__file__).resolve().parent))

import atmosphere_views as views  # noqa: E402
import local  # noqa: E402
import rig  # noqa: E402

OUT = rig.TEST_ROOT / f"{rig.TASK}-fog"
COLOR = "0.81 0.81 0.81"
# Name to the fog's share of the sky, its multiplier and density (FogLight: 1, 1, 0.0055)
FOGS = {
    "clear": "0 0 0",
    "half": "0.5 0.5 0.0055",
    "fog": "1 1 0.0055",
}
# An impostor pixel is this much darker or brighter, luminance 0 to 1
VISIBLE = 0.02
MIN_CLEAR = 200
MAX_FOG = 20


def run() -> None:
    OUT.mkdir(parents=True, exist_ok=True)
    client = views.offline_client()
    client.quality = views.QUALITY
    world = client.appdata / "Saves" / views.WORLD_NAME
    ids = views.prepare(world)
    client.appdata.mkdir(parents=True, exist_ok=True)
    (client.appdata / "Impostors.cfg").write_text(
        rig.plugin_config(MaxDistance=300000, MaxImpostorsPerPlayer=4000),
        encoding="utf-8",
    )
    for name in ("camera.txt", "exposure.txt", "fog.txt"):
        (client.appdata / name).unlink(missing_ok=True)
    client.launch(0)
    views.stage_mods(client.appdata / "Mods", ids)
    views.write_mode(client, "")
    eye, up, north = views.frame()
    try:
        api = client.wait_api()
        api._client.timeout = 300
        api.load(str(world), online_mode="OFFLINE")
        local.wait(lambda: local.past_questions(api), 900, 2)
        rig.wait_world(api, timeout=2400)
        rig.ensure_character(api)
        rig.focus_gameplay(api)
        _, pitch, yaw = views.VIEWS[0]
        (client.appdata / "camera.txt").write_text(
            views.camera_line(eye, views.direction(up, north, pitch, yaw))
        )
        time.sleep(views.LOAD_SETTLE)
        for name, fog in FOGS.items():
            (client.appdata / "fog.txt").write_text(f"{fog} {COLOR}")
            time.sleep(views.SETTLE)
            for mode, kind in (("real", "none"), ("", "impostors")):
                views.write_mode(client, mode)
                time.sleep(3)
                (OUT / f"{name}-{kind}.png").write_bytes(views.screenshot(api))
                print(f"{name} {kind}: {views.drawn_count(client)} drawn", flush=True)
    finally:
        client.stop()


def visible(name: str) -> tuple[int, float]:
    """Impostor pixels and their mean contrast"""
    from PIL import Image, ImageFilter

    none = views.luminance(OUT / f"{name}-none.png")
    shot = views.luminance(OUT / f"{name}-impostors.png")
    image = Image.fromarray((shot * 255).astype(np.uint8))
    around = np.asarray(image.filter(ImageFilter.MedianFilter(views.SPECK))) / 255.0
    contrast = np.minimum(np.abs(shot - none), np.abs(shot - around))
    h, w = contrast.shape
    top, left, right = views.PANEL
    contrast[: int(top * h), int(left * w) : int(right * w)] = 0
    seen = contrast > VISIBLE
    return int(seen.sum()), float(contrast[seen].mean()) if seen.any() else 0.0


def analyze() -> bool:
    found = {name: visible(name) for name in FOGS}
    for name, (pixels, contrast) in found.items():
        print(f"{name}: {pixels} impostor pixels, mean contrast {contrast:.3f}")
    total = {name: pixels * contrast for name, (pixels, contrast) in found.items()}
    checks = {
        f"the clear sky shows impostors (>= {MIN_CLEAR} pixels)": found["clear"][0]
        >= MIN_CLEAR,
        "half the fog leaves between 5% and 80% of them": 0.05 * total["clear"]
        < total["half"]
        < 0.8 * total["clear"],
        f"the fog hides them (<= {MAX_FOG} pixels)": found["fog"][0] <= MAX_FOG,
    }
    for text, ok in checks.items():
        print(f"{'PASS' if ok else 'FAIL'} {text}")
    return all(checks.values())


if __name__ == "__main__":
    if os.environ.get("IMP_ANALYZE") != "1":
        run()
    sys.exit(0 if analyze() else 1)
