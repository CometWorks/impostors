"""Impostors seen from inside an atmosphere (SE-2139): standing on the EarthLike planet of the
Octahedron design world in daylight, the asteroid ring rises over the horizon about 95 km
away, behind the atmosphere. The real asteroids there would get the air's scattered light
added on top and the clouds drawn over them. The impostors must too: drawn over the sky
instead, they show as dark specks on the blue.

Offline in a client with the client plugin (the world's Impostors mod taken out, so the
plugin loads the mod of this tree), from a spectator camera 4 km over sea level looking
south at the ring, the Sun 25 degrees up in front. Per view two shots a few seconds apart:
"none" with the impostors hidden (the mod's "real" mode, the real asteroids are too far to
draw) and "impostors" with them drawn. Where an impostor covers the sky, the second shot must
not be darker than the first: a pixel of a sky brighter than BRIGHT (luminance 0-1) that is
more than DARK darker than in the first shot and than the median around it counts as a dark
speck. The second test keeps out the clouds, which move between the shots: a headless client
renders without the GPU and takes seconds per frame. PASS when a view has at most MAX_DARK
dark speck pixels, and the plugin's stats say impostors were drawn.

    IMP_TASK=se2139 IMP_MOD_FOLDERS="3844217093:<OctahedronOres-Seed1>;3844217183:<pack>" \\
        uv run --no-project --with httpx --with pillow --with numpy \\
        python tests/atmosphere_views.py

IMP_SAVE (the design world, by default the worlds repo's), IMP_SETTLE (seconds per view, 20),
IMP_LOAD_SETTLE (more for the first view, 150), IMP_QUALITY (high).
IMP_ANALYZE=1 only analyzes the shots of an earlier run.
Files in ~/.se-test/<task>-atmosphere: <view>-none.png, <view>-impostors.png, <view>-diff.png
(dark specks red, brighter impostor pixels green) and atmosphere-views.png.
"""

from __future__ import annotations

import math
import os
import re
import shutil
import sys
import time
from pathlib import Path

import numpy as np

sys.path.insert(0, str(Path(__file__).resolve().parent))

import local  # noqa: E402
import rig  # noqa: E402
from level_views import offline_client, set_world, write_mode  # noqa: E402

SAVE = Path(
    os.environ.get("IMP_SAVE", Path.home() / "ws/se/se1/worlds/octahedron/design-world")
)
WORKSHOP = Path.home() / ".steam/steam/steamapps/workshop/content/244850"
# Local copies of mods the Workshop folder lacks: "id:folder;..."
MOD_FOLDERS = {
    int(k): Path(v).expanduser()
    for k, v in (
        m.split(":", 1) for m in os.environ.get("IMP_MOD_FOLDERS", "").split(";") if m
    )
}
WORLD_NAME = "Octahedron Design"
SETTLE = float(os.environ.get("IMP_SETTLE", "20"))
LOAD_SETTLE = float(os.environ.get("IMP_LOAD_SETTLE", "150"))
QUALITY = os.environ.get("IMP_QUALITY", "high")
OUT = rig.TEST_ROOT / f"{rig.TASK}-atmosphere"

# The planet's center is the origin, sea level 60 km, hills to 67.2 km, atmosphere 105 km.
# From here the ring (104 to 136 km from the center) is 0.5 to 12 degrees over the horizon
# to the south, 96 km away on average
EYE_RADIUS = 64000.0
LATITUDE, LONGITUDE = 26.0, 318.0
SUN_ELEVATION, SUN_AZIMUTH = 25.0, 195.0
# (name, pitch over the horizon, azimuth from north)
VIEWS = [("south", 4.0, 180.0), ("south-west", 4.0, 205.0)]

DARK = 0.04
BRIGHT = 0.2
MAX_DARK = 20
# A median this wide (pixels) is the sky around an impostor
SPECK = 9
# The spectator's help panel, translucent over the clouds: top, left and right edges as parts
# of the screen
PANEL = (0.14, 0.54, 0.86)
# Impostors drawn per view, from the plugin's stats
DRAWN: dict[str, int] = {}


def unit(v):
    return v / np.linalg.norm(v)


def frame():
    """Eye, local up, north along the ground. Looking north or south (in the plane of world Y
    and the local up) the spectator's world-up roll keeps the horizon level, upright on the
    northern half."""
    la, lo = math.radians(LATITUDE), math.radians(LONGITUDE)
    up = np.array(
        [math.cos(la) * math.sin(lo), math.sin(la), -math.cos(la) * math.cos(lo)]
    )
    y = np.array([0.0, 1.0, 0.0])
    north = unit(y - up * np.dot(y, up))
    return up * EYE_RADIUS, up, north


def direction(up, north, elevation, azimuth):
    """Elevation over the horizon, azimuth from north towards the east, in degrees"""
    east = np.cross(north, up)
    e, a = math.radians(elevation), math.radians(azimuth)
    flat = north * math.cos(a) + east * math.sin(a)
    return unit(flat * math.cos(e) + up * math.sin(e))


def camera_line(eye, forward) -> str:
    yaw = math.degrees(math.atan2(forward[0], -forward[2]))
    pitch = math.degrees(math.asin(forward[1]))
    return f"{eye[0]:.1f} {eye[1]:.1f} {eye[2]:.1f} {yaw:.4f} {pitch:.4f} 0 0 0 0"


def prepare(world: Path, view_distance: int = 15000, sun=None) -> list[int]:
    if world.exists():
        shutil.rmtree(world)
    shutil.copytree(SAVE, world, ignore=shutil.ignore_patterns("Backup"))
    set_world(world, view_distance)
    _, up, north = frame()
    s = direction(up, north, SUN_ELEVATION, SUN_AZIMUTH) if sun is None else sun
    vector = f'x="{s[0]}" y="{s[1]}" z="{s[2]}"'
    ids = []
    for name in ("Sandbox.sbc", "Sandbox_config.sbc"):
        f = world / name
        text = f.read_text(encoding="utf-8")
        text = text.replace(
            "<OnlineMode>PUBLIC</OnlineMode>", "<OnlineMode>OFFLINE</OnlineMode>"
        )
        # The client plugin loads the mod of this tree instead
        text = re.sub(
            r'\s*<ModItem FriendlyName="Impostors">.*?</ModItem>', "", text, flags=re.S
        )
        text = re.sub(
            r"<(BaseSunDirection|SunDirectionNormalized) [^/]*/>",
            rf"<\1 {vector} />",
            text,
        )
        f.write_text(text, encoding="utf-8")
        ids += [int(i) for i in re.findall(r"<PublishedFileId>(\d+)<", text)]
    return sorted(set(ids))


def stage_mods(mods: Path, ids: list[int]) -> None:
    mods.mkdir(parents=True, exist_ok=True)
    for i in ids:
        source = MOD_FOLDERS.get(i, WORKSHOP / str(i))
        link = mods / f"{i}.sbm"
        if link.is_symlink() or link.exists():
            link.unlink()
        if source.exists():
            link.symlink_to(source)
        else:
            print(f"missing mod {i}: {source}", flush=True)


def run() -> None:
    client = offline_client()
    client.quality = QUALITY
    world = client.appdata / "Saves" / WORLD_NAME
    ids = prepare(world)
    client.appdata.mkdir(parents=True, exist_ok=True)
    (client.appdata / "Impostors.cfg").write_text(
        rig.plugin_config(MaxDistance=300000, MaxImpostorsPerPlayer=4000),
        encoding="utf-8",
    )
    for name in ("camera.txt", "exposure.txt"):
        (client.appdata / name).unlink(missing_ok=True)
    client.launch(0)
    stage_mods(client.appdata / "Mods", ids)
    write_mode(client, "")
    eye, up, north = frame()
    try:
        api = client.wait_api()
        # A frame of this view takes seconds to render without a GPU
        api._client.timeout = 300
        api.load(str(world), online_mode="OFFLINE")
        local.wait(lambda: local.past_questions(api), 900, 2)
        rig.wait_world(api, timeout=2400)
        rig.ensure_character(api)
        rig.focus_gameplay(api)
        first = True
        for name, pitch, yaw in VIEWS:
            forward = direction(up, north, pitch, yaw)
            (client.appdata / "camera.txt").write_text(camera_line(eye, forward))
            time.sleep(SETTLE + (LOAD_SETTLE if first else 0))
            first = False
            # The mod reads its mode once a second
            for mode, kind in (("real", "none"), ("", "impostors")):
                write_mode(client, mode)
                time.sleep(3)
                shot = OUT / f"{name}-{kind}.png"
                shot.write_bytes(screenshot(api))
                print(f"{name} {kind}: {shot}", flush=True)
            drawn = drawn_count(client)
            (OUT / f"{name}-drawn.txt").write_text(str(drawn))
        (client.appdata / "camera.txt").unlink(missing_ok=True)
    finally:
        client.stop()


def drawn_count(client) -> int:
    """Impostors drawn, from the stats the mod or the plugin's copy writes every second"""
    for f in client.stats_files():
        if f.exists():
            m = re.search(r"\bdrawn=(\d+)", f.read_text(encoding="utf-8"))
            if m:
                return int(m.group(1))
    return 0


def screenshot(api) -> bytes:
    """The game's main thread is slow to answer while rendering without a GPU"""
    for attempt in range(5):
        try:
            return api.screenshot_bytes(ignore_sprites=True)
        except Exception as e:  # noqa: BLE001
            print(f"screenshot failed ({e}), again", flush=True)
            time.sleep(5)
    return api.screenshot_bytes(ignore_sprites=True)


def luminance(path: Path) -> np.ndarray:
    from PIL import Image

    rgb = np.asarray(Image.open(path).convert("RGB"), dtype=np.float32) / 255
    return rgb @ np.array([0.2126, 0.7152, 0.0722], dtype=np.float32)


def analyze() -> bool:
    from PIL import Image, ImageFilter

    for name, _, _ in VIEWS:
        f = OUT / f"{name}-drawn.txt"
        if f.exists():
            DRAWN[name] = int(f.read_text())

    ok = True
    for name, _, _ in VIEWS:
        none_path, imp_path = OUT / f"{name}-none.png", OUT / f"{name}-impostors.png"
        if not (none_path.exists() and imp_path.exists()):
            print(f"FAIL {name}: shots missing", flush=True)
            ok = False
            continue
        none, imp = luminance(none_path), luminance(imp_path)
        around = (
            np.asarray(
                Image.fromarray((imp * 255).astype(np.uint8)).filter(
                    ImageFilter.MedianFilter(SPECK)
                ),
                dtype=np.float32,
            )
            / 255
        )
        sky = none > BRIGHT
        h, w = sky.shape
        y1, x0, x1 = (int(v) for v in (PANEL[0] * h, PANEL[1] * w, PANEL[2] * w))
        sky[:y1, x0:x1] = False
        dark = sky & (imp < none - DARK) & (imp < around - DARK)
        brighter = (imp > none + DARK) & (imp > around + DARK)
        diff = np.repeat((none * 90).astype(np.uint8)[..., None], 3, axis=2)
        diff[dark] = (255, 0, 0)
        diff[brighter] = (0, 255, 0)
        Image.fromarray(diff).save(OUT / f"{name}-diff.png")
        drawn = DRAWN.get(name, 0)
        passed = dark.sum() <= MAX_DARK and drawn > 0
        ok &= passed
        median = float(np.median(none[sky])) if sky.any() else 0.0
        print(
            f"{'PASS' if passed else 'FAIL'} {name}: {int(dark.sum())} dark speck pixels "
            f"(at most {MAX_DARK}), {int(brighter.sum())} brighter, sky {median:.3f}, "
            f"{drawn} impostors drawn",
            flush=True,
        )
    return ok


def sheet() -> None:
    from PIL import Image, ImageDraw, ImageFont

    kinds = ("none", "impostors", "diff")
    width = 960
    font = ImageFont.load_default(size=22)
    cells = {}
    for name, _, _ in VIEWS:
        for kind in kinds:
            path = OUT / f"{name}-{kind}.png"
            if path.exists():
                image = Image.open(path).convert("RGB")
                cells[name, kind] = image.resize(
                    (width, image.size[1] * width // image.size[0])
                )
    if not cells:
        return
    height = next(iter(cells.values())).size[1]
    out = Image.new("RGB", (width * len(kinds), 32 + height * len(VIEWS)), "white")
    draw = ImageDraw.Draw(out)
    for c, kind in enumerate(kinds):
        draw.text((c * width + 8, 4), kind, fill="black", font=font)
        for r, (name, _, _) in enumerate(VIEWS):
            if (name, kind) in cells:
                out.paste(cells[name, kind], (c * width, 32 + r * height))
                draw.text(
                    (c * width + 8, 32 + r * height + height - 30),
                    name,
                    fill="yellow",
                    font=font,
                )
    out.save(OUT / "atmosphere-views.png")
    print("sheet", OUT / "atmosphere-views.png", flush=True)


def main() -> int:
    OUT.mkdir(parents=True, exist_ok=True)
    if os.environ.get("IMP_ANALYZE") != "1":
        run()
    ok = analyze()
    sheet()
    return 0 if ok else 1


if __name__ == "__main__":
    sys.exit(main())
