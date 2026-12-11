"""Procedural asteroids beyond the view distance (SE-2173).

The game's Empty World with its procedural asteroids (density 0.35, seed SEED) and nothing
saved: no asteroid pack and no asteroid built before. The player waits at HOME. Within the
view distance (15 km) the game generates and draws the real asteroids; beyond it only the
impostors that ProceduralSource builds from the generator's seeds can show them.

Offline the client plugin builds them for the local player. With IMP_MODE=server a Magnetar
server runs the world and builds them, and a client with only the mod joins it: a player on
a normal server. One client launch per phase, and the client test probe (FrameTimes) records
the update and render frame times for DURATION seconds from when the service serves the
player:

    off    ProceduralAsteroids false: the frame times without the feature
    cold   on with empty shape caches: every asteroid is built while the player plays
    warm   on again with the caches of the last cold: the same impostors, nothing to build

The client runs without the renderer's debug stats (4000 lines a second would be in the
frame times); the counts come from the service's log: when each asteroid was built or taken
from the cache, and how many the player was shown. Prints the numbers and one PASS or FAIL
line per check, writes them to ~/.se-test/<task>-procedural[-server]/result.json with a
screenshot per phase (<phase>.png, taken after the frame times), and exits with the number
of failures.

    IMP_TASK=se2173 uv run --no-project --with httpx --with numpy --with pillow \\
        python tests/procedural.py
    IMP_BENCH=1 ...          # alone with SE1 on the machine, for frame times worth reporting
    IMP_MODE=server ...      # on a Magnetar server, the client has only the mod
    IMP_PHASES=cold,warm ... # only these phases
    IMP_DURATION=120 ...     # seconds per phase (90)

Checks:
- off: nothing procedural built or shown
- cold and warm: at least MIN_SHOWN procedural impostors shown, by the server's pick or the
  client's (the client picks its asteroids' levels by its view, the server sends it levels up
  to 32 of each and 64 of the near ones), and every asteroid the game generated near the
  player sits where the source put it (its self-check in the log)
- warm: the client has at least the coarsest level of every asteroid it picks, and offline
  every level it may show. Over the network the finer levels take longer: all the levels it
  may show of 4000 asteroids are tens of MB at ShapeBytesPerSecond (32 KB/s), coarsest
  first; the count still missing is printed
- cold and warm: none drawn coarser than its on-screen size wants to fit the client's quad
  budget, the smallest procedural ones are left out instead; squeezed evenly, thousands of
  them came out as boxes of level 2
- cold against warm, when both ran: building in the background adds no hitches, the 99th
  percentile of the update frames at most P99_SLACK ms higher and no more frames over 50 ms
  than OVER50_SLACK more
- cold and warm: no update frame over 100 ms, and the 99th percentile under 33.4 ms (two
  frames at 60 Hz)
The render frame times are printed, not checked: a headless client renders on whatever GPU
it gets, the iGPU on sirius.
"""

from __future__ import annotations

import json
import os
import re
import sys
import time
from datetime import datetime
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))

import local  # noqa: E402
import rig  # noqa: E402
import world  # noqa: E402
from level_views import offline_client  # noqa: E402

SEED = 1234
DURATION = float(os.environ.get("IMP_DURATION", "90"))
PHASES = os.environ.get("IMP_PHASES", "off,cold,warm").split(",")
MIN_SHOWN = int(os.environ.get("IMP_MIN_SHOWN", "200"))
P99_SLACK = float(os.environ.get("IMP_P99_SLACK", "2.0"))
OVER50_SLACK = int(os.environ.get("IMP_OVER50_SLACK", "1"))
SERVER_MODE = os.environ.get("IMP_MODE") == "server"
OUT = rig.TEST_ROOT / f"{rig.TASK}-procedural{'-server' if SERVER_MODE else ''}"

SERVER = rig.Server()
if SERVER_MODE:
    CLIENT = rig.Client(1, "Alpha", quality="minimal", probe=True)
else:
    CLIENT = offline_client()
    CLIENT.quality = "minimal"
WORLD = (
    SERVER.world if SERVER_MODE else CLIENT.appdata / "Saves" / "Impostors procedural"
)

failures = 0


def check(name: str, ok: bool, detail="") -> bool:
    global failures
    failures += 0 if ok else 1
    print(f"{'PASS' if ok else 'FAIL'} {name}{': ' + str(detail) if detail else ''}")
    return ok


def prepare_world() -> None:
    world.prepare(
        WORLD, CLIENT.steam_id, CLIENT.name, grids=(), asteroids=(), mod=SERVER_MODE
    )
    for file in ("Sandbox.sbc", "Sandbox_config.sbc"):
        f = WORLD / file
        text = f.read_text(encoding="utf-8")
        for key, value in (
            ("ProceduralDensity", "0.35"),
            ("ProceduralSeed", str(SEED)),
            ("RandomizeSeed", "false"),
        ):
            text = world._set(text, key, value)
        f.write_text(text, encoding="utf-8")


def no_debug() -> None:
    """The renderer's stats.txt would cost the client frames: the counts come from the log"""
    for f in (
        CLIENT.mod_storage / "debug",
        CLIENT.loaded_mod_storage / "debug",
        CLIENT.plugin_storage / "Impostors.debug",
    ):
        f.unlink(missing_ok=True)


def frames(label: str) -> dict:
    """The probe's frame times of this label: per thread, its numbers"""
    result = {}
    try:
        text = (CLIENT.appdata / f"frames-{label}.txt").read_text()
    except FileNotFoundError:
        return result
    for line in text.splitlines():
        name, *pairs = line.split()
        result[name] = {k: float(v) for k, v in (p.split("=") for p in pairs)}
    return result


def stamp(line: str) -> float:
    """Epoch seconds of a game log line's local time stamp"""
    return datetime.strptime(line[:23], "%Y-%m-%d %H:%M:%S.%f").timestamp()


def log_numbers(text: str, start: float) -> dict:
    lines = text.splitlines()
    built = [l for l in lines if "Impostor build: " in l and "procedural=" in l]
    cached = [
        l for l in lines if "Impostor from the cache: " in l and "procedural=" in l
    ]
    cpu = sorted(float(re.search(r" cpu=([\d.]+)", l).group(1)) for l in built)
    ready = sorted(max(0.0, stamp(l) - start) for l in built + cached)
    shown = re.findall(
        r"Impostors of player \d+ in the last minute: [^\n]* (\d+) shown", text
    )
    placed = re.findall(r"(\d+) placed as the game placed them, (\d+) not", text)
    picked = re.findall(
        r"(\d+) asteroids picked by the client, (\d+) of them missing levels, (\d+) without",
        text,
    )
    budget = re.findall(
        r"(\d+) squeezed and (\d+) procedural ones left out for the quad budget", text
    )
    return {
        "built": len(built),
        "cached": len(cached),
        "build_cpu_ms": cpu,
        # Seconds from when the player was at HOME until the n-th was ready
        "ready_s": {
            n: round(ready[n - 1], 1)
            for n in (100, 1000, 2000, 4000)
            if len(ready) >= n
        },
        "shown": (int(shown[-1]) if shown else 0)
        + (int(picked[-1][0]) if picked else 0),
        "missing_levels": int(picked[-1][1]) if picked else -1,
        "without_levels": int(picked[-1][2]) if picked else -1,
        "placed": int(placed[-1][0]) if placed else 0,
        "misplaced": int(placed[-1][1]) if placed else 0,
        "squeezed": max((int(b[0]) for b in budget), default=-1),
        "left_out": max((int(b[1]) for b in budget), default=-1),
        "stats": re.findall(r"Procedural asteroids in the last minute: [^\n]*", text)
        + re.findall(r"Impostors of player \d+ in the last minute: [^\n]*", text),
        "errors": re.findall(
            r"[^\n]*(?:Procedural asteroids: a pass failed|Failed to build impostor|"
            r"Procedural asteroids get no impostors)[^\n]*",
            text,
        ),
    }


def rss_gib() -> dict:
    """Resident memory of the client's and the server's process groups, GiB"""
    result = {}
    for name, pid_file in (("client", CLIENT.pid_file), ("server", SERVER.pid_file)):
        try:
            group = int(pid_file.read_text().strip())
        except (OSError, ValueError):
            continue
        total = 0
        for status in Path("/proc").glob("[0-9]*/stat"):
            try:
                fields = status.read_text().rsplit(")", 1)[1].split()
                if int(fields[2]) == group:
                    total += int(fields[21]) * os.sysconf("SC_PAGE_SIZE")
            except (OSError, ValueError, IndexError):
                continue
        result[name] = round(total / 2**30, 2)
    return result


def run_phase(phase: str) -> dict:
    config = rig.plugin_config(ProceduralAsteroids=phase != "off")
    CLIENT.appdata.mkdir(parents=True, exist_ok=True)
    (CLIENT.appdata / "Impostors.cfg").write_text(config, encoding="utf-8")
    if phase == "cold":
        rig.clear_cache(CLIENT.appdata)
        for f in CLIENT.mod_storage.glob("cache-*"):
            f.unlink()
    (CLIENT.appdata / "frames.txt").unlink(missing_ok=True)
    (CLIENT.appdata / f"frames-{phase}.txt").unlink(missing_ok=True)

    if SERVER_MODE:
        SERVER.prepare([CLIENT.steam_id])
        prepare_world()
        SERVER.write_plugin_config(config)
        if phase == "cold":
            rig.clear_cache(SERVER.data)
        SERVER.start()
        CLIENT.launch(SERVER.port)
        log = lambda: SERVER.game_log().read_text(errors="replace")
        started = f"Player {CLIENT.steam_id} draws impostors"
    else:
        prepare_world()
        CLIENT.launch(0)
        log = lambda: CLIENT.log.read_text(errors="replace")
        started = "The local player draws impostors"
    no_debug()
    try:
        api = CLIENT.wait_api()
        if SERVER_MODE:
            rig.wait_world(api)
            rig.ensure_character(api)
        else:
            api.load(str(WORLD), online_mode="OFFLINE")
            local.wait(lambda: local.past_questions(api), 900, 2)
            rig.ensure_character(api)
            rig.wait_world(api)
        rig.focus_gameplay(api)
        api.character_teleport(*world.HOME)
        local.wait(lambda: started in log(), 180, 2)

        (CLIENT.appdata / "frames.txt").write_text(phase)
        start = time.time()
        time.sleep(DURATION)
        result = {"frames": frames(phase)}
        (CLIENT.appdata / "frames.txt").unlink(missing_ok=True)
        # What the player sees from HOME, after the frames: a shot stalls the game
        try:
            (OUT / f"{phase}.png").write_bytes(
                api.screenshot_bytes(ignore_sprites=True)
            )
        except Exception as e:  # noqa: BLE001 -- a shot is for the PR only
            print(f"screenshot failed: {e}", flush=True)
        # The service's lines of the minute, at least one after the measurement
        minutes = log().count("Impostor shapes in the last minute")
        local.wait(
            lambda: log().count("Impostor shapes in the last minute") > minutes, 70, 2
        )
        result.update(log_numbers(log(), start))
        result["rss_gib"] = rss_gib()
        return result
    finally:
        CLIENT.stop()
        if SERVER_MODE:
            SERVER.stop()


def summary(results: dict) -> None:
    for phase, r in results.items():
        u, rd = r["frames"].get("update", {}), r["frames"].get("render", {})
        cpu = r["build_cpu_ms"]
        median = cpu[len(cpu) // 2] if cpu else 0
        print(
            f"{phase}: update n={u.get('n', 0):.0f} p50={u.get('p50', 0)} p95={u.get('p95', 0)} "
            f"p99={u.get('p99', 0)} max={u.get('max', 0)} over33={u.get('over33', 0):.0f} "
            f"over50={u.get('over50', 0):.0f}; render n={rd.get('n', 0):.0f} p50={rd.get('p50', 0)} "
            f"p99={rd.get('p99', 0)} max={rd.get('max', 0)}; procedural shown={r['shown']}, "
            f"built={r['built']} (median {median} ms CPU), from the cache={r['cached']}, "
            f"left out for the quad budget={r['left_out']}, missing levels={r['missing_levels']}, ready after {r['ready_s']} s; RSS {r['rss_gib']} GiB"
        )
        for line in r["stats"]:
            print(f"  {line}")


def checks(results: dict) -> None:
    for phase, r in results.items():
        u = r["frames"].get("update", {})
        check(f"{phase}: no errors in the log", not r["errors"], r["errors"][:3])
        check(f"{phase}: frames recorded", u.get("n", 0) > DURATION * 30, u.get("n"))
        if phase == "off":
            check(
                "off: nothing procedural built or shown",
                r["built"] + r["cached"] + r["shown"] == 0,
                f"{r['built']} built, {r['cached']} cached, {r['shown']} shown",
            )
            continue
        check(
            f"{phase}: procedural impostors shown", r["shown"] >= MIN_SHOWN, r["shown"]
        )
        check(
            f"{phase}: placed where the game places them",
            r["placed"] > 0 and r["misplaced"] == 0,
            f"{r['placed']} match, {r['misplaced']} differ",
        )
        if phase == "warm":
            check(
                "warm: the client has a level of every asteroid it picks",
                r["without_levels"] == 0,
                f"{r['without_levels']} without any, {r['missing_levels']} missing levels",
            )
            if not SERVER_MODE:
                check(
                    "warm: offline the client has every level it may show",
                    r["missing_levels"] == 0,
                    f"{r['missing_levels']} missing levels",
                )
        check(
            f"{phase}: none squeezed below the level its size wants",
            r["squeezed"] == 0,
            f"{r['squeezed']} squeezed, {r['left_out']} left out at most",
        )
        check(
            f"{phase}: no update frame over 100 ms",
            u.get("over100", 1) == 0,
            f"max {u.get('max')} ms",
        )
        check(
            f"{phase}: update p99 under two frames",
            u.get("p99", 1e9) < 33.4,
            f"{u.get('p99')} ms",
        )
    if "cold" in results and "warm" in results:
        cold, warm = (results[p]["frames"].get("update", {}) for p in ("cold", "warm"))
        check(
            f"building adds at most {P99_SLACK} ms to the update p99",
            cold.get("p99", 1e9) <= warm.get("p99", 0) + P99_SLACK,
            f"cold {cold.get('p99')} ms, warm {warm.get('p99')} ms",
        )
        check(
            "building adds no frames over 50 ms",
            cold.get("over50", 1e9) <= warm.get("over50", 0) + OVER50_SLACK,
            f"cold {cold.get('over50')}, warm {warm.get('over50')}",
        )


def main() -> int:
    OUT.mkdir(parents=True, exist_ok=True)
    results = {}
    for phase in PHASES:
        print(f"phase {phase}", flush=True)
        results[phase] = run_phase(phase)
        (OUT / "result.json").write_text(json.dumps(results, indent=1))
    summary(results)
    checks(results)
    print(f"{'PASSED' if failures == 0 else 'FAILED'}: {failures} failure(s)")
    return failures


if __name__ == "__main__":
    sys.exit(main())
