"""The asteroid ring from Gamma Station in both directions (SE-3381), where most asteroids
came out as boxes: the Octahedron world offline with the client plugin and the asteroid
pack, the spectator camera at the reported spot. The world gets IMP_ZONES (40) safe zones on
the far side of the planet, stand-ins for the impostors a cluster node sends which the
client doesn't draw but charged to the frame. Per view, once the levels stopped changing: a
screenshot, the stats, the update and render frame times, the GPU's load and the CPU time of
the busiest threads.

    IMP_TASK=se3381 IMP_RESOLUTION=3840x2032 IMP_SAVE=<Octahedron save> \\
        IMP_WORKSHOP=<folder with the world's mods> \\
        uv run --no-project --with httpx --with pillow --with numpy \\
        python tests/gamma_view.py <tag>

IMP_BENCH=1 runs it alone on the machine, for the frame times; IMP_CLIENT is the slot client. The pack is taken from
~/.se-test/<task>-pack. Files in ~/.se-test/<task>-gamma/<tag>. Fails when an asteroid in
view of 40 pixels or more is drawn as a box, or one of 80 or more coarser than level 8.
"""

from __future__ import annotations

import json
import os
import statistics
import sys
import time
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))

import asteroid_pack as ap  # noqa: E402
import local  # noqa: E402
import rig  # noqa: E402
import ring  # noqa: E402
import ring_levels as rl  # noqa: E402
import world  # noqa: E402

OUT = rig.TEST_ROOT / f"{rig.TASK}-gamma"
ZONES = int(os.environ.get("IMP_ZONES", "40"))
SAMPLE = float(os.environ.get("IMP_SAMPLE", "20"))
EYE = (-111331.22, 609.78, 83737.46)
FOV = 70.0
VIEWS = {
    "right": ((0.976069, 0.194877, -0.096499), (-0.215438, 0.926956, -0.307147)),
    "left": ((0.276661, -0.243939, -0.929490), (-0.210688, 0.928313, -0.306341)),
}
if "IMP_WORKSHOP" in os.environ:
    ring.WORKSHOP = Path(os.environ["IMP_WORKSHOP"])


def add_zones(folder: Path) -> None:
    """Large safe zones opposite the spot, behind the planet at the origin in both views"""
    zones = "".join(
        world.zone_xml(
            world.SafeZone(
                name=f"Hidden {i}",
                entity_id=880000000000000000 + i,
                position=tuple(-c * (1 + i * 0.002) for c in EYE),
                radius=500,
            )
        )
        for i in range(ZONES)
    )
    sector = folder / "SANDBOX_0_0_0_.sbs"
    text = sector.read_text(encoding="utf-8")
    sector.write_text(world._insert(text, "SectorObjects", zones), encoding="utf-8")
    # The game prefers the binary copy
    (folder / "SANDBOX_0_0_0_.sbsB5").unlink(missing_ok=True)


copy_save = ring.copy_world
add_pack = ap.add_pack


def copy_world(target: Path) -> list[int]:
    ids = copy_save(target)
    if ZONES:
        add_zones(target)
    return ids


def add_missing_pack(folder: Path) -> None:
    if str(ap.PACK_ID) not in (folder / "Sandbox_config.sbc").read_text("utf-8"):
        add_pack(folder)


ring.copy_world = copy_world
ap.add_pack = add_missing_pack


def plugin_config(**settings) -> str:
    """With IMP_MAX_QUADS as MaxQuadsPerFrame, the client may draw half more"""
    if "IMP_MAX_QUADS" in os.environ:
        settings["MaxQuadsPerFrame"] = int(os.environ["IMP_MAX_QUADS"])
    return base_config(**settings)


base_config = rig.plugin_config
rig.plugin_config = plugin_config


def gpu_load() -> list[float]:
    return [
        float(f.read_text())
        for f in Path("/sys/class/drm").glob("card*/device/gpu_busy_percent")
    ]


def thread_cpu(client) -> dict[str, float]:
    """CPU seconds so far of each thread of the client's game process"""
    found = {}
    for cmdline in Path("/proc").glob("[0-9]*/cmdline"):
        try:
            if not cmdline.read_bytes().startswith(str(client.launcher).encode()):
                continue
            for task in (cmdline.parent / "task").iterdir():
                name, stat = (task / "stat").read_text().rsplit(")", 1)
                user, system = stat.split()[11:13]
                kind = "game" if task.name == cmdline.parent.name else name[-15:]
                found[f"{kind} {task.name}"] = (int(user) + int(system)) / 100
        except OSError:
            continue
    return found


def frame_times(client, label: str) -> dict:
    """The update and render frame times over SAMPLE seconds, with the GPU's load"""
    file = client.appdata / "frames.txt"
    file.write_text(label)
    time.sleep(3)
    loads = []
    cpu, start = thread_cpu(client), time.monotonic()
    end = time.monotonic() + SAMPLE
    while time.monotonic() < end:
        loads += gpu_load()[:1]
        time.sleep(0.2)
    seconds = time.monotonic() - start
    busy = {k: (v - cpu.get(k, v)) / seconds for k, v in thread_cpu(client).items()}
    text = (client.appdata / f"frames-{label}.txt").read_text()
    file.unlink()
    return {
        # CPU milliseconds per second, the busiest threads
        "cpu": {
            k: round(1000 * busy[k])
            for k in sorted(busy, key=busy.get, reverse=True)[:5]
        },
        "gpu": statistics.mean(loads) if loads else None,
        **{
            line.split()[0]: dict(kv.split("=") for kv in line.split()[1:])
            for line in text.splitlines()
        },
    }


def levels(impostors: dict) -> dict[str, dict[int, int]]:
    """Asteroids drawn per level, by their diameter in pixels on the screen"""
    found = {}
    for r in rl.drawn(impostors).values():
        pixels = 2 * float(r.get("radius", 0))
        size = next(s for s in (80, 40, 20, 0) if pixels >= s)
        lods = found.setdefault(f"{size}+", {})
        lod = int(r["shape"].split("/")[1])
        lods[lod] = lods.get(lod, 0) + 1
    return {k: dict(sorted(v.items())) for k, v in sorted(found.items())}


def main() -> int:
    if len(sys.argv) != 2:
        raise SystemExit(__doc__)
    out = OUT / sys.argv[1]
    out.mkdir(parents=True, exist_ok=True)
    client = rig.Client(
        int(os.environ.get("IMP_CLIENT", "2")),
        "Viktor",
        plugin=True,
        quality="medium",
        probe=True,
    )
    args = client.args
    client.args = lambda port: [*args(port), "--max-fps", "240"]
    folder = rl.launch(client)
    failures = 0
    try:
        api = client.wait_api()
        api.load(str(folder), online_mode="OFFLINE")
        local.wait(lambda: local.past_questions(api), 900, 2)
        rig.ensure_character(api)
        rig.wait_world(api, timeout=1200)
        rig.focus_gameplay(api)
        client.set_fov(FOV)
        for name, (forward, up) in VIEWS.items():
            (client.appdata / "camera.txt").write_text(
                " ".join(str(v) for v in (*EYE, 0, 0, 0, 0, 0, 0, *forward, *up))
            )
            time.sleep(5)
            totals, impostors, settled = rl.settle(client)
            times = frame_times(client, name)
            (out / f"{name}.png").write_bytes(api.screenshot_bytes(ignore_sprites=True))
            found = levels(impostors)
            boxes = found.get("40+", {}).get(2, 0) + found.get("80+", {}).get(2, 0)
            coarse = found.get("80+", {}).get(4, 0)
            ok = bool(found) and not boxes and not coarse
            failures += not ok
            (out / f"{name}.json").write_text(
                json.dumps(
                    {
                        "totals": totals,
                        "impostors": impostors,
                        "settled": settled,
                        "times": times,
                        "levels": found,
                    }
                )
            )
            print(
                f"{'PASS' if ok else 'FAIL'} {name}: quads={totals.get('quads')} "
                f"maxquads={totals.get('maxquads')} settled={settled:.0f}s\n"
                f"  levels {found}\n  times {times}",
                flush=True,
            )
    finally:
        client.stop()
    return failures


if __name__ == "__main__":
    sys.exit(main())
