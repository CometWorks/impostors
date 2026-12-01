"""The asteroid ring over a sunrise (SE-2139), from a fixed spot of the Octahedron design world
with a fixed view, the Sun stepped from deep night through dawn to day. The client probe's
sun.txt sets the direction to the Sun at once, so the steps don't wait for the day to turn.
The steps are degrees of the Sun over the horizon the eye sees, the sea level sphere's: on
this small planet it is 20 degrees below level 4 km up.

Spots (IMP_SPOT):

- surface: atmosphere_views.py's, 4 km over sea level, looking south at the ring 96 km away
- air: 25 km up, looking south 60 degrees up at the part of the ring 16 to 45 km away, where
  the game draws the real asteroids at a 50 km view distance

Runs, offline in a client with the client plugin:

- impostors (default): per step a shot with the impostors hidden ("none") and one with them
  drawn ("impostors"). Prints per step the pixels the impostors make darker or brighter
  than both the hidden shot and their own surroundings, the median sky brightness and the
  impostors drawn.
- real (IMP_DAWN_RUN=real): the impostors hidden and the world's view distance at
  IMP_VIEW_DISTANCE (50 km), to show the real asteroids where the game draws them.

    IMP_TASK=se2139 IMP_MOD_FOLDERS="..." uv run --no-project --with httpx --with pillow \\
        --with numpy python tests/atmosphere_dawn.py

IMP_STEPS (the Sun over the horizon per step, degrees), IMP_SUN_AZIMUTH (150, from north,
the views look south at 180), IMP_SETTLE (seconds per step, 20). Files in
~/.se-test/<task>-dawn: <step>-<kind>.png and dawn.txt.

    python tests/atmosphere_dawn.py sheet before:<dir> after:<dir> real:<dir> <out.png>

puts the runs side by side, a row per step.
"""

from __future__ import annotations

import math
import os
import sys
import time
from pathlib import Path

import numpy as np

sys.path.insert(0, str(Path(__file__).resolve().parent))

import atmosphere_views as av  # noqa: E402
import local  # noqa: E402
import rig  # noqa: E402
from level_views import offline_client, write_mode  # noqa: E402

RUN = os.environ.get("IMP_DAWN_RUN", "impostors")
STEPS = [
    float(e)
    for e in os.environ.get("IMP_STEPS", "-25,-12,-6,-3,0,3,6,12,25,50").split(",")
]
SUN_AZIMUTH = float(os.environ.get("IMP_SUN_AZIMUTH", "150"))
VIEW_DISTANCE = int(os.environ.get("IMP_VIEW_DISTANCE", "50000"))
SETTLE = float(os.environ.get("IMP_SETTLE", "20"))
SPOT = os.environ.get("IMP_SPOT", "surface")
# Distance from the planet's center, latitude, longitude, view pitch and azimuth
SPOTS = {
    "surface": (64000.0, 26.0, 318.0, 4.0, 180.0),
    "air": (85000.0, 32.0, 164.0, 60.0, 180.0),
}
av.EYE_RADIUS, av.LATITUDE, av.LONGITUDE, PITCH, AZIMUTH = SPOTS[SPOT]
SEA_LEVEL = 60000.0
DIP = math.degrees(math.acos(SEA_LEVEL / av.EYE_RADIUS))
OUT = rig.TEST_ROOT / f"{rig.TASK}-dawn-{SPOT}"


def step_name(i: int, step: float) -> str:
    return f"{i:02d}-sun{step:+05.1f}"


def sun_line(step: float) -> str:
    _, up, north = av.frame()
    s = av.direction(up, north, step - DIP, SUN_AZIMUTH)
    return f"{s[0]:.6f} {s[1]:.6f} {s[2]:.6f}"


def run() -> None:
    client = offline_client()
    client.quality = av.QUALITY
    world = client.appdata / "Saves" / av.WORLD_NAME
    _, up, north = av.frame()
    first_sun = av.direction(up, north, STEPS[0] - DIP, SUN_AZIMUTH)
    ids = av.prepare(world, VIEW_DISTANCE if RUN == "real" else 15000, first_sun)
    client.appdata.mkdir(parents=True, exist_ok=True)
    (client.appdata / "Impostors.cfg").write_text(
        rig.plugin_config(MaxDistance=300000, MaxImpostorsPerPlayer=4000),
        encoding="utf-8",
    )
    for name in ("camera.txt", "exposure.txt", "sun.txt"):
        (client.appdata / name).unlink(missing_ok=True)
    (client.appdata / "sun.txt").write_text(sun_line(STEPS[0]))
    client.launch(0)
    av.stage_mods(client.appdata / "Mods", ids)
    write_mode(client, "real" if RUN == "real" else "")
    eye, up, north = av.frame()
    try:
        api = client.wait_api()
        api._client.timeout = 300
        api.load(str(world), online_mode="OFFLINE")
        local.wait(lambda: local.past_questions(api), 900, 2)
        rig.wait_world(api, timeout=2400)
        rig.ensure_character(api)
        rig.focus_gameplay(api)
        forward = av.direction(up, north, PITCH, AZIMUTH)
        (client.appdata / "camera.txt").write_text(av.camera_line(eye, forward))
        time.sleep(av.LOAD_SETTLE)
        kinds = (
            [("real", "real")]
            if RUN == "real"
            else [("real", "none"), ("", "impostors")]
        )
        for i, elevation in enumerate(STEPS):
            (client.appdata / "sun.txt").write_text(sun_line(elevation))
            # The eye adaptation follows the new light
            time.sleep(SETTLE)
            for mode, kind in kinds:
                write_mode(client, mode)
                time.sleep(3)
                shot = OUT / f"{step_name(i, elevation)}-{kind}.png"
                shot.write_bytes(av.screenshot(api))
                print(f"{step_name(i, elevation)} {kind}: {shot}", flush=True)
            if RUN != "real":
                drawn = av.drawn_count(client)
                (OUT / f"{step_name(i, elevation)}-drawn.txt").write_text(str(drawn))
        for name in ("camera.txt", "sun.txt"):
            (client.appdata / name).unlink(missing_ok=True)
    finally:
        client.stop()


def compare(none_path: Path, imp_path: Path) -> tuple[int, int, float]:
    """Pixels the impostors make darker and brighter than both the hidden shot and their
    surroundings, and the median brightness of the hidden shot's upper half"""
    from PIL import Image, ImageFilter

    none, imp = av.luminance(none_path), av.luminance(imp_path)
    around = (
        np.asarray(
            Image.fromarray((imp * 255).astype(np.uint8)).filter(
                ImageFilter.MedianFilter(av.SPECK)
            ),
            dtype=np.float32,
        )
        / 255
    )
    mask = np.ones(none.shape, dtype=bool)
    h, w = mask.shape
    p = av.PANEL
    mask[: int(p[0] * h), int(p[1] * w) : int(p[2] * w)] = False
    dark = mask & (imp < none - av.DARK) & (imp < around - av.DARK)
    brighter = mask & (imp > none + av.DARK) & (imp > around + av.DARK)
    return int(dark.sum()), int(brighter.sum()), float(np.median(none[: h // 2]))


def analyze() -> None:
    lines = []
    for i, elevation in enumerate(STEPS):
        name = step_name(i, elevation)
        none, imp = OUT / f"{name}-none.png", OUT / f"{name}-impostors.png"
        if not (none.exists() and imp.exists()):
            continue
        dark, brighter, sky = compare(none, imp)
        drawn_file = OUT / f"{name}-drawn.txt"
        drawn = drawn_file.read_text() if drawn_file.exists() else "?"
        lines.append(
            f"sun {elevation:+5.1f}: {dark} darker, {brighter} brighter, "
            f"sky {sky:.3f}, {drawn} impostors drawn"
        )
    (OUT / "dawn.txt").write_text("\n".join(lines) + "\n")
    print("\n".join(lines), flush=True)


def sheet(columns: list[tuple[str, Path]], out: Path) -> None:
    """A row per step, a column per run: the impostors shot, or the real one"""
    from PIL import Image, ImageDraw, ImageFont

    font = ImageFont.load_default(size=20)
    width = 640
    cells = {}
    for label, folder in columns:
        for i, elevation in enumerate(STEPS):
            name = step_name(i, elevation)
            for kind in ("impostors", "real"):
                path = folder / f"{name}-{kind}.png"
                if path.exists():
                    image = Image.open(path).convert("RGB")
                    cells[label, i] = image.resize(
                        (width, image.size[1] * width // image.size[0])
                    )
                    break
    height = next(iter(cells.values())).size[1]
    image = Image.new("RGB", (width * len(columns), 30 + height * len(STEPS)), "white")
    draw = ImageDraw.Draw(image)
    for c, (label, _) in enumerate(columns):
        draw.text((c * width + 8, 4), label, fill="black", font=font)
        for r, elevation in enumerate(STEPS):
            if (label, r) in cells:
                image.paste(cells[label, r], (c * width, 30 + r * height))
                y = 30 + r * height + height - 30
                draw.rectangle(
                    (c * width, y - 2, c * width + 300, y + 26), fill="black"
                )
                draw.text(
                    (c * width + 6, y),
                    f"sun {elevation:+.0f} deg over the horizon",
                    fill="white",
                    font=font,
                )
    image.save(out)
    print("sheet", out, flush=True)


def main() -> int:
    if len(sys.argv) > 1 and sys.argv[1] == "sheet":
        columns = [
            (label, Path(folder).expanduser())
            for label, folder in (a.split(":", 1) for a in sys.argv[2:-1])
        ]
        sheet(columns, Path(sys.argv[-1]))
        return 0
    OUT.mkdir(parents=True, exist_ok=True)
    if os.environ.get("IMP_ANALYZE") != "1":
        run()
    if RUN != "real":
        analyze()
    return 0


if __name__ == "__main__":
    sys.exit(main())
