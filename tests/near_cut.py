"""Near asteroid impostors under a full quad budget (SE-2465): where the ring fills the budget,
the nearest impostors must be drawn too. Since the surface pattern (#74) an asteroid quad is
drawn as one billboard per detail texture tile it crosses, and each counts against the
budget. While the pick counted quads only, the draw, which goes far to near, ran out of
budget before it reached the nearest ones: the far ring showed, the near asteroids didn't.

Offline in a client with the client plugin, in the Octahedron design world from
design_views.py's spot (inside the ring, 126 km from EarthLike's center, where the report's
screenshots were taken), its four views. The pattern is on at its default tile. Per view,
after it settled, the renderer's stats are sampled for a few seconds:

- cut: impostors picked for the frame whose drawing stopped at the budget, must stay 0
- near: of the NEAR nearest impostors on screen and not behind the planet, those not drawn
  or cut, must be 0
- dropped: impostors in view left out of the pick for the budget, must be 0. The ring fits
  in the budget one quad per quad; the surface pattern only takes the room left.

PASS per view when all three hold in every sample; the line also has the budget, the quads
drawn, the impostors in view and how many of them have the pattern. Screenshots and the
samples as JSON in ~/.se-test/<task>-near.

    IMP_TASK=se2465 IMP_MOD_FOLDERS="3844217093:<OctahedronOres-Seed1>;3844217183:<pack>" \\
        uv run --no-project --with httpx --with pillow --with numpy \\
        python tests/near_cut.py

The world's other mods come from the Steam Workshop folder; on a host without them, copy
them over and list them in IMP_MOD_FOLDERS too.

IMP_SAVE (the design world, by default the worlds repo's), IMP_SETTLE (seconds per view, 20),
IMP_LOAD_SETTLE (more for the first view, 120), IMP_QUALITY (medium), IMP_NEAR (20),
IMP_SAMPLES (5), IMP_TAG (names the files). Exits with the number of failed views.
"""

from __future__ import annotations

import json
import os
import sys
import time
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))

import design_views as dv  # noqa: E402
import local  # noqa: E402
import rig  # noqa: E402
from level_views import offline_client, write_mode  # noqa: E402

SETTLE = float(os.environ.get("IMP_SETTLE", "20"))
LOAD_SETTLE = float(os.environ.get("IMP_LOAD_SETTLE", "120"))
QUALITY = os.environ.get("IMP_QUALITY", "medium")
NEAR = int(os.environ.get("IMP_NEAR", "20"))
SAMPLES = int(os.environ.get("IMP_SAMPLES", "5"))
TAG = os.environ.get("IMP_TAG", "run")
OUT = rig.TEST_ROOT / f"{rig.TASK}-near"


def on_screen(row: dict) -> bool:
    if row.get("screen", "behind") == "behind" or row.get("occluded") == "1":
        return False
    x, y = (float(v) for v in row["screen"].split(","))
    w, h = (float(v) for v in row["viewport"].split("x"))
    return 0 <= x < w and 0 <= y < h


def check(totals: dict, impostors: dict[int, dict]) -> dict:
    """A sample's numbers: the cut ones, and the near ones on screen not drawn"""
    shown = sorted(
        (r for r in impostors.values() if on_screen(r)),
        key=lambda r: float(r["distance"]),
    )
    near = shown[:NEAR]
    missing = [r for r in near if r.get("drawn") != "1" or r.get("cut") == "1"]
    return {
        "cut": int(totals.get("cut", -1)),
        "budget": int(totals.get("budget", 0)),
        "quads": int(totals.get("quads", 0)),
        "inview": int(totals.get("inview", 0)),
        "picked": int(totals.get("drawn", 0)),
        "dropped": int(totals.get("overbudget", -1)),
        "patterned": sum(
            1
            for r in impostors.values()
            if r.get("drawn") == "1" and r.get("detail") == "1"
        ),
        "onscreen": len(shown),
        "near": len(near),
        "missing": len(missing),
        "missing_at": [round(float(r["distance"])) for r in missing],
        "nearest": round(float(near[0]["distance"])) if near else None,
    }


def main() -> int:
    OUT.mkdir(parents=True, exist_ok=True)
    client = offline_client()
    client.quality = QUALITY
    world = client.appdata / "Saves" / dv.WORLD_NAME
    ids = dv.prepare(world, 15000)
    up = dv.ring_normal(world)
    client.appdata.mkdir(parents=True, exist_ok=True)
    (client.appdata / "Impostors.cfg").write_text(
        rig.plugin_config(MaxDistance=300000, MaxImpostorsPerPlayer=4000),
        encoding="utf-8",
    )
    for name in ("camera.txt", "exposure.txt"):
        (client.appdata / name).unlink(missing_ok=True)
    client.launch(0)
    dv.stage_mods(client.appdata / "Mods", ids)
    write_mode(client, "")
    # The pattern at its default tile: no override
    for folder in (client.mod_storage, client.loaded_mod_storage):
        (folder / "detail").unlink(missing_ok=True)
    (client.plugin_storage / "Impostors.detail").unlink(missing_ok=True)
    failures = 0
    try:
        api = client.wait_api()
        api.load(str(world), online_mode="OFFLINE")
        local.wait(lambda: local.past_questions(api), 900, 2)
        rig.wait_world(api, timeout=2400)
        rig.ensure_character(api)
        rig.focus_gameplay(api)
        first = True
        for name, forward, view_up in dv.views(up):
            values = list(dv.EYE) + [0, 0, 0, 0, 0, 0] + list(forward) + list(view_up)
            (client.appdata / "camera.txt").write_text(
                " ".join(f"{v:.6f}" for v in values)
            )
            time.sleep(SETTLE + (LOAD_SETTLE if first else 0))
            first = False
            samples = []
            for _ in range(SAMPLES):
                samples.append(check(*client.stats()))
                time.sleep(1)
            (OUT / f"{TAG}-{name}.png").write_bytes(
                api.screenshot_bytes(ignore_sprites=True)
            )
            (OUT / f"{TAG}-{name}.json").write_text(json.dumps(samples, indent=1))
            ok = all(
                s["cut"] == 0 and s["missing"] == 0 and s["dropped"] == 0
                for s in samples
            )
            failures += not ok
            last = samples[-1]
            print(
                f"{'PASS' if ok else 'FAIL'} {name}: cut {max(s['cut'] for s in samples)},"
                f" near missing {max(s['missing'] for s in samples)} of {last['near']}"
                f" (at {last['missing_at'][:8]} m, nearest {last['nearest']} m),"
                f" budget {last['budget']}, quads {last['quads']}, in view {last['inview']},"
                f" picked {last['picked']}, on screen {last['onscreen']},"
                f" dropped {max(s['dropped'] for s in samples)},"
                f" with the pattern {last['patterned']}",
                flush=True,
            )
        (client.appdata / "camera.txt").unlink(missing_ok=True)
    finally:
        client.stop()
    return failures


if __name__ == "__main__":
    sys.exit(main())
