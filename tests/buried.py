"""Buried grids get no impostor (SE-3298): a server with the EarthLike planet of planet_shadow.py
and an asteroid, and one client that looks at the planet from space. The server probe puts each
grid at its depth under the real surface and digs its cavity. Checks, each PASS or FAIL:

- hidden: a base in a room dug for it, one stuck in solid ground, a 600 m deep shaft open at the
  top, a base in a room inside an asteroid
- shown: a grid on the surface, one half sunk, a space elevator whose base underground has
  almost as many blocks as the tower, a ship in an open pit, one half out of a hangar, a grid on
  the asteroid
- the client has impostors of the shown ones only
- a base that is dug out later is shown again, a grid that moves underground gets hidden
- HideBuriedPercent=100 shows them all

    IMP_TASK=se3298 uv run --no-project --with httpx --with pillow python tests/buried.py

IMP_LIMIT=100 runs with the option off (the "before" shot), IMP_MANY=2000 adds that many small
static grids, half of them underground, to measure the cost, IMP_KEEP=1 leaves the game running.
The shot lands in ~/.se-test/<task>-shots/buried-<limit>.png.
"""

from __future__ import annotations

import os
import random
import re
import sys
import time
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))

import planet_shadow as ps  # noqa: E402
import rig  # noqa: E402
import world  # noqa: E402

LIMIT = int(os.environ.get("IMP_LIMIT", "50"))
MANY = int(os.environ.get("IMP_MANY", "0"))

ROCK = world.Asteroid(
    "Rock", 130000000000000031, (30000.0, 0.0, -200000.0), "Asteroid512-001.vx2"
)
BOX = (12, 8, 16)
FIRST = 120000000000000200

# Name, size in blocks, on the asteroid, direction from the center, depth of the grid's center
# under the surface, what is dug, hidden
CASES = [
    ("surface", BOX, False, (0.10, 0.0, 1.0), -8, "none", False),
    ("sunk", BOX, False, (0.12, 0.0, 1.0), -2, "none", False),
    ("room", BOX, False, (0.14, 0.0, 1.0), 45, "room", True),
    ("solid", BOX, False, (0.0, 0.0, 1.0), 45, "none", True),
    ("shaft", (4, 240, 4), False, (0.16, 0.0, 1.0), 302, "shaft", True),
    ("elevator", (4, 400, 4), False, (0.18, 0.0, 1.0), -460, "none", False),
    ("pit", BOX, False, (0.20, 0.0, 1.0), 25, "pit", False),
    ("mouth", BOX, False, (0.22, 0.0, 1.0), 45, "mouth", False),
    ("rock-room", (6, 4, 6), True, (0.0, 0.0, 1.0), 60, "room", True),
    ("rock-top", (6, 4, 6), True, (0.0, 1.0, 0.0), -6, "none", False),
]
IDS = {case[0]: FIRST + i for i, case in enumerate(CASES)}

failures = 0


def check(name: str, ok: bool, detail="") -> bool:
    global failures
    failures += not ok
    print(f"{'PASS' if ok else 'FAIL'} {name}: {detail}", flush=True)
    return ok


def wait(predicate, timeout: float, interval: float = 2.0):
    deadline = time.monotonic() + timeout
    while True:
        value = predicate()
        if value or time.monotonic() > deadline:
            return value
        time.sleep(interval)


def command(api, text: str, timeout: float = 30.0) -> str:
    """A chat command of the probe and its reply"""
    last = api.get_chat_messages().get("latest") or 0
    api.send_chat(text)

    def reply():
        for m in api.get_chat_messages().get("messages") or []:
            if m["Sequence"] > last and m["Sender"] == "iprobe":
                return m["Text"]

    text = wait(reply, timeout, 0.3)
    if not text:
        raise TimeoutError("No reply to the probe command")
    return text


def grids() -> list[world.Grid]:
    out = [
        world.Grid(
            name,
            IDS[name],
            ps.add(ps.PLANET, (3000.0 * i, 0.0, 90000.0)),
            size,
            True,
            world.YELLOW,
            forward=(1, 0, 0) if up[0] == 0 else ps.normalize((up[2], 0, -up[0])),
            up=ps.normalize(up),
            foot=(40, 8, 40) if name == "elevator" else None,
        )
        for i, (name, size, _, up, *_) in enumerate(CASES)
    ]
    dice = random.Random(1)
    for i in range(MANY):
        v = ps.normalize([dice.gauss(0, 1) for _ in range(3)])
        radius = 58500 if i % 2 else dice.uniform(75000, 95000)
        out.append(
            world.Grid(
                f"Many{i}",
                FIRST + 1000 + i,
                ps.add(ps.PLANET, v, radius),
                (3, 3, 3),
                True,
                world.RED,
            )
        )
    return out


def planet_id() -> int:
    entry, _ = ps.planet_xml()
    return int(re.search(r"<EntityId>(-?\d+)</EntityId>", entry).group(1))


def hidden(api) -> tuple[set[int], int, int]:
    reply = command(api, "!iprobe hidden")
    ids = re.search(r" ids=([\d,]*)", reply).group(1)
    return (
        {int(i) for i in ids.split(",") if i},
        int(re.search(r"undecided=(\d+)", reply).group(1)),
        int(re.search(r" count=(\d+)", reply).group(1)),
    )


def bury(api, name: str, planet: int, depth=None, dig=None) -> None:
    _, _, rock, direction, deep, how, _ = next(c for c in CASES if c[0] == name)
    target = ROCK.entity_id if rock else planet
    x, y, z = direction
    print(
        name,
        command(
            api,
            f"!iprobe bury {IDS[name]} {target} {x} {y} {z} "
            f"{deep if depth is None else depth} {dig or how}",
            120,
        ),
        flush=True,
    )


def names(ids) -> str:
    return ", ".join(n for n, i in IDS.items() if i in ids) or "none"


def main() -> int:
    world.SETTINGS.update(SyncDistance="3000", ViewDistance="15000")
    ps.CLIENT.probe = True  # for the zoom
    ps.GRIDS = grids()
    prepare = world.prepare
    world.prepare = lambda *a, **k: prepare(*a, **{**k, "asteroids": (ROCK,)})
    # A game left running by IMP_KEEP=1 is used again
    fresh = not ps.SERVER.pid()
    if fresh:
        ps.prepare_world()
        ps.SERVER.prepare([ps.CLIENT.steam_id])
    ps.SERVER.write_plugin_config(
        rig.plugin_config(
            MinPixels=0,
            MaxDistance=400000,
            MinBlocks=1,
            HideBuriedPercent=LIMIT,
            NewGridBuildsPerMinute=0,
        )
    )
    ps.SHOTS.mkdir(parents=True, exist_ok=True)
    planet = planet_id()
    try:
        if fresh:
            ps.SERVER.start()
            ps.CLIENT.launch(ps.SERVER.port)
        api = ps.CLIENT.wait_api()
        rig.wait_world(api)
        rig.ensure_character(api)
        rig.focus_gameplay(api)
        eye = ps.add(ps.PLANET, (0.0, -40000.0, 100000.0))
        api.character_teleport(*eye)
        time.sleep(5)
        character = api.get_character()
        if not character.get("jetpack"):
            api.key("X")
        for name in IDS:
            bury(api, name, planet)

        expected = {IDS[c[0]] for c in CASES if c[6]} if LIMIT < 100 else set()
        state = {}

        def settled():
            state["hidden"], state["undecided"], state["count"] = hidden(api)
            return state["hidden"] == expected and not state["undecided"]

        wait(settled, 180)
        for name, i in IDS.items():
            check(
                name,
                (i in state["hidden"]) == (i in expected),
                "hidden" if i in state["hidden"] else "shown",
            )
        check("all decided", not state["undecided"], f"{state['undecided']} undecided")
        if MANY:
            want = MANY // 2 + len(expected) if LIMIT < 100 else 0
            check("many", state["count"] == want, f"{state['count']} hidden of {want}")

        def rows():
            api.character_look_at(
                *ps.add(ps.PLANET, (0.0, 0.0, 59000.0)), tolerance=0.5
            )
            stats = ps.CLIENT.stats()[1]
            return {
                i
                for i in IDS.values()
                if stats.get(i, {}).get("shape", "none") != "none"
            }

        shown = set(IDS.values()) - expected
        got = wait(lambda: (r := rows()) == shown and r, 90) or rows()
        check("client", got == shown, f"has impostors of {names(got)}")
        # As in the ticket: from 78 km out in space, where the terrain is too coarse to cover
        # what is under a hilltop
        api.character_teleport(*ps.add(ps.PLANET, (9500.0, -60000.0, 110000.0)))
        ps.CLIENT.set_fov(8)
        time.sleep(3)
        api.character_look_at(*ps.add(ps.PLANET, (9500.0, 0.0, 59700.0)), tolerance=0.2)
        time.sleep(15)
        shot = ps.SHOTS / f"buried-{LIMIT}.png"
        shot.write_bytes(api.screenshot_bytes(ignore_sprites=True))
        print(f"shot {shot}", flush=True)
        ps.CLIENT.set_fov(None)

        if LIMIT < 100:
            bury(api, "room", planet, dig="pit")
            api.character_teleport(*eye)
            start = time.monotonic()
            ok = wait(lambda: IDS["room"] not in hidden(api)[0], 120)
            check("dug out", bool(ok), f"after {time.monotonic() - start:.0f} s")
            bury(api, "surface", planet, depth=45, dig="room")
            start = time.monotonic()
            ok = wait(lambda: IDS["surface"] in hidden(api)[0], 60)
            check(
                "moved underground", bool(ok), f"after {time.monotonic() - start:.0f} s"
            )
            got = wait(lambda: IDS["surface"] not in (r := rows()) and r, 20)
            check(
                "client lost it", bool(got), f"has impostors of {names(got or rows())}"
            )
        # Past the minute's log line
        time.sleep(65 if MANY else 5)
        for line in ps.SERVER.game_log().read_text(errors="replace").splitlines():
            if (
                "Buried grids in the last" in line
                or "Impostor hidden: id=1200000000000002" in line
            ):
                print(line[-190:], flush=True)
        if os.environ.get("IMP_KEEP") == "1":
            return failures
    finally:
        if os.environ.get("IMP_KEEP") != "1":
            ps.CLIENT.stop()
            ps.SERVER.stop()
    print(f"{failures} failures", flush=True)
    return failures


if __name__ == "__main__":
    sys.exit(main())
