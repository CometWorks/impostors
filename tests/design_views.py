"""Views of the Octahedron design world from about where the SE-2108 screenshots were taken:
inside the ring, 126 km from the EarthLike planet's center, with the Sun roughly behind the
player. Four views, each shot after the eye adaptation settled:

- ring-left: sideways along the ring, against space
- planet-half: towards the asteroids with more than half of the planet in view
- planet: straight at the planet
- ring-right: the other way along the ring

Runs, offline in a client with the client plugin (the world's Impostors mod taken out, so
the plugin loads the mod of this tree):

- off: the impostors as they are, the world's own view distance (15 km)
- on: the same with the surface pattern (the mod's "detail" storage file)
- real: view distance 50 km and the impostors hidden, the game's own asteroids

    IMP_TASK=se2108d IMP_MOD_FOLDERS="3844217093:<OctahedronOres-Seed1>;3844217183:<pack>" \\
        uv run --no-project --with httpx --with pillow --with numpy \\
        python tests/design_views.py

IMP_SAVE (the design world, by default the worlds repo's), IMP_RUNS (off,on,real),
IMP_SETTLE (seconds per view, 20), IMP_LOAD_SETTLE (more for the first view, 120),
IMP_QUALITY (high), IMP_DETAIL (the pattern's tile in meters, 128).
Files in ~/.se-test/<task>-design: <run>-<view>.png and design-views.png.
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
# The EarthLike planet's center, and where the views are: inside the ring like the
# screenshots, 126 km out on the line through Gamma Station (the save's character stands on
# its design platform) and 300 m over the ring's plane (normal (-0.253, 0.906, -0.338)), the
# nearest asteroid 2.3 km away and 43 within 15 km
PLANET = np.zeros(3)
CHARACTER = np.array([-112105.6, -132.6, 83704.1])
EYE = (
    CHARACTER / np.linalg.norm(CHARACTER) * 126000
    + np.array([-0.253, 0.906, -0.338]) * 300
)
RUNS = os.environ.get("IMP_RUNS", "off,on,real").split(",")
SETTLE = float(os.environ.get("IMP_SETTLE", "20"))
LOAD_SETTLE = float(os.environ.get("IMP_LOAD_SETTLE", "120"))
QUALITY = os.environ.get("IMP_QUALITY", "high")
DETAIL = os.environ.get("IMP_DETAIL", "128")
PITCH = math.radians(-8)
OUT = rig.TEST_ROOT / f"{rig.TASK}-design"


def unit(v):
    return v / np.linalg.norm(v)


def rotate(v, axis, degrees):
    a = math.radians(degrees)
    return (
        v * math.cos(a)
        + np.cross(axis, v) * math.sin(a)
        + axis * np.dot(axis, v) * (1 - math.cos(a))
    )


def ring_normal(world: Path) -> np.ndarray:
    text = (world / "SANDBOX_0_0_0_.sbs").read_text(encoding="utf-8")
    points = []
    for m in re.finditer(r"<StorageName>Octahedron-Asteroid-\d+</StorageName>", text):
        start = text.rfind("<MyObjectBuilder_EntityBase", 0, m.start())
        p = re.search(
            r'<Position x="([^"]+)" y="([^"]+)" z="([^"]+)"', text[start : m.start()]
        )
        points.append([float(v) for v in p.groups()])
    points = np.array(points)
    normal = np.linalg.svd(points - points.mean(0))[2][2]
    return normal if normal[1] > 0 else -normal


def views(up: np.ndarray):
    """(name, forward, up): turned about the ring's normal from the planet's direction,
    positive to the left, then pitched down a little like the screenshots"""
    inward = PLANET - EYE
    inward = unit(inward - up * np.dot(inward, up))
    out = []
    for name, angle, pitch in (
        ("ring-left", 90, PITCH),
        ("planet-half", 30, PITCH),
        ("planet", 0, 0.0),
        ("ring-right", -90, PITCH),
    ):
        f = rotate(inward, up, angle)
        right = unit(np.cross(f, up))
        forward = unit(f * math.cos(pitch) + up * math.sin(pitch))
        out.append((name, forward, unit(np.cross(right, forward))))
    return out


def sun(up: np.ndarray) -> np.ndarray:
    """Roughly behind the player in all four views: from the planet towards the player,
    turned a little towards the ring-left view's back, and up"""
    outward = unit(EYE - PLANET)
    outward = unit(outward - up * np.dot(outward, up))
    return unit(outward + rotate(outward, up, 90) * 0.4 + up * 0.25)


def prepare(world: Path, view_distance: int) -> list[int]:
    if world.exists():
        shutil.rmtree(world)
    shutil.copytree(SAVE, world, ignore=shutil.ignore_patterns("Backup"))
    set_world(world, view_distance)
    s = sun(ring_normal(world))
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


def write_detail(client, value: str) -> None:
    for folder in (client.mod_storage, client.loaded_mod_storage):
        folder.mkdir(parents=True, exist_ok=True)
        (folder / "detail").write_text(value)
    (client.plugin_storage / "Impostors.detail").write_text(value)


def run(kind: str) -> None:
    client = offline_client()
    client.quality = QUALITY
    world = client.appdata / "Saves" / WORLD_NAME
    ids = prepare(world, 50000 if kind == "real" else 15000)
    up = ring_normal(world)
    client.appdata.mkdir(parents=True, exist_ok=True)
    (client.appdata / "Impostors.cfg").write_text(
        rig.plugin_config(MaxDistance=300000, MaxImpostorsPerPlayer=4000),
        encoding="utf-8",
    )
    for name in ("camera.txt", "exposure.txt"):
        (client.appdata / name).unlink(missing_ok=True)
    client.launch(0)
    stage_mods(client.appdata / "Mods", ids)
    write_mode(client, "real" if kind == "real" else "")
    write_detail(client, DETAIL if kind == "on" else "0")
    try:
        api = client.wait_api()
        api.load(str(world), online_mode="OFFLINE")
        local.wait(lambda: local.past_questions(api), 900, 2)
        rig.wait_world(api, timeout=2400)
        rig.ensure_character(api)
        rig.focus_gameplay(api)
        first = True
        for name, forward, view_up in views(up):
            values = list(EYE) + [0, 0, 0, 0, 0, 0] + list(forward) + list(view_up)
            (client.appdata / "camera.txt").write_text(
                " ".join(f"{v:.6f}" for v in values)
            )
            time.sleep(SETTLE + (LOAD_SETTLE if first else 0))
            first = False
            shot = OUT / f"{kind}-{name}.png"
            shot.write_bytes(api.screenshot_bytes(ignore_sprites=True))
            print(f"{kind} {name}: {shot}", flush=True)
        (client.appdata / "camera.txt").unlink(missing_ok=True)
    finally:
        client.stop()


def sheet() -> None:
    from PIL import Image, ImageDraw, ImageFont

    names = [v[0] for v in views(np.array([0.0, 1.0, 0.0]))]
    width = 960
    font = ImageFont.load_default(size=22)
    cells = {}
    for kind in RUNS:
        for name in names:
            path = OUT / f"{kind}-{name}.png"
            if path.exists():
                image = Image.open(path).convert("RGB")
                cells[kind, name] = image.resize(
                    (width, image.size[1] * width // image.size[0])
                )
    if not cells:
        return
    height = next(iter(cells.values())).size[1]
    out = Image.new("RGB", (width * len(RUNS), 32 + height * len(names)), "white")
    draw = ImageDraw.Draw(out)
    for c, kind in enumerate(RUNS):
        draw.text((c * width + 8, 4), kind, fill="black", font=font)
        for r, name in enumerate(names):
            if (kind, name) in cells:
                out.paste(cells[kind, name], (c * width, 32 + r * height))
                draw.text(
                    (c * width + 8, 32 + r * height + height - 30),
                    name,
                    fill="yellow",
                    font=font,
                )
    out.save(OUT / "design-views.png")
    print("sheet", OUT / "design-views.png", flush=True)


def main() -> None:
    OUT.mkdir(parents=True, exist_ok=True)
    if os.environ.get("IMP_ANALYZE") != "1":
        for kind in RUNS:
            run(kind)
    sheet()


if __name__ == "__main__":
    main()
