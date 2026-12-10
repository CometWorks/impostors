"""Shapes in chunks across a cluster (SE-2527), on the cluster's scenario bench (se1/cluster,
Test/): a Gateway (gateway-rs), the World Authority and two nodes, all with the Impostors server
plugin, and one headless Direct Transport client with only the Impostors mod, cold caches on
both sides.

The world is the cluster's Cluster-Simple with a field 30 km from the spawn: asteroids 4.5 km
around it, near enough for their finest levels (about 150 KB each), and a small static pad. The
field's impostors show only once the player is there (MaxDistance, ViewDistance), so the client
teleports onto the pad and gets all the shapes at once. While they arrive it places small cargo
containers on the pad one after another, and times each from the request to the block showing on
the client: the reliable game traffic the shapes share the connection with. After all of them
came, it places IMP_PLACE more for the baseline.

    IMP_CHUNKS     ChunkBytesPerSecond on every process, 32768 by default; 0 sends every shape
                   reliably, as before SE-2527
    IMP_FAULTS     IMPOSTORS_CHUNK_FAULTS for the nodes, like loss=0.2,dup=0.1,reorder=0.2,corrupt=0.05
    IMP_LINK       netem on the Gateway's Direct Transport port, like "delay 50ms rate 4mbit" for
                   what goes to the client (the client's packets get the delay only). Needs the run
                   inside tests/netns_link.sh, which gives it a network namespace of its own.
    IMP_ASTEROIDS  how many asteroids, 6 by default
    IMP_PLACE      blocks to place in each phase, 20 by default
    IMP_MOD        the client's mod folder instead of this checkout's, like an older release's
                   ImpostorsMod/Mod; with IMP_EXPECT=inline the run checks that every shape came
                   inline, as for a mod or a server (CLUSTER_EXTRA_PLUGINS) without chunks

Checks: every far impostor ends with a shape at the level its state names, and nothing is left
pending; chunks came only with IMP_CHUNKS; with IMP_FAULTS, damaged chunks were caught and
missing ones asked for. Prints the placement times (median, 95th percentile, most) of both
phases, the time from the spawn to the first and to the last shape, and the chunk and request
counts, and writes them to measurements.json in the evidence folder.

Run it from the cluster repository's Test folder, with its host.env naming the package, ports and
roots, and CLUSTER_EXTRA_PLUGINS naming the built server plugin (a folder Impostors/ with
Impostors.dll and Impostors.xml):

    cd <cluster>/Test && uv run python <impostors>/tests/cluster_chunks.py
    <impostors>/tests/netns_link.sh <state> -- uv run python <impostors>/tests/cluster_chunks.py
"""

from __future__ import annotations

import json
import os
import re
import shutil
import statistics
import subprocess
import sys
import time
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))

import cluster_scenario as cs  # noqa: E402  (activates the bench's host environment)
from cluster_scenario import HOST, MOD_ID, CLIENT_ID, PROCESSES  # noqa: E402

from bench import Bench  # noqa: E402

CHUNKS = int(os.environ.get("IMP_CHUNKS", "32768"))
FAULTS = os.environ.get("IMP_FAULTS", "")
LINK = os.environ.get("IMP_LINK", "")
ASTEROIDS = int(os.environ.get("IMP_ASTEROIDS", "6"))
PLACE = int(os.environ.get("IMP_PLACE", "20"))
INLINE = os.environ.get("IMP_EXPECT") == "inline"
if os.environ.get("IMP_MOD"):
    cs.MOD = Path(os.environ["IMP_MOD"])

PAD_ID = 130000000000000301
# The field: the pad and the asteroids around it, far from the spawn, so the shapes come at once
# when the player is teleported there
FIELD = (30000.0, 0.0, 0.0)
PAD = (FIELD[0] + 40.0, FIELD[1], FIELD[2] + 60.0)
PAD_SIZE = 6
ASTEROID_BASE = 130000000000000400
ASTEROID_DISTANCE = 4500.0
# Unedited asteroids replicate out to about ViewDistance / sqrt(3), 3.5 km: the asteroids stay
# outside of that, so the client gets their impostors
VIEW_DISTANCE = 6000
MAX_DISTANCE = 10000
# A block the Remote API can read back (it fails on armor blocks)
BLOCK = "LargeBlockSmallContainer"


def asteroid_xml(index: int, position) -> str:
    x, y, z = position
    return (
        '<MyObjectBuilder_EntityBase xsi:type="MyObjectBuilder_VoxelMap">'
        f"<SubtypeName /><EntityId>{ASTEROID_BASE + index}</EntityId>"
        "<PersistentFlags>CastShadows InScene</PersistentFlags>"
        f'<PositionAndOrientation><Position x="{x}" y="{y}" z="{z}" />'
        '<Forward x="0" y="0" z="-1" /><Up x="0" y="1" z="0" /></PositionAndOrientation>'
        f"<StorageName>Rock{index}</StorageName><MutableStorage>true</MutableStorage>"
        "</MyObjectBuilder_EntityBase>"
    )


def pad_xml() -> str:
    blocks = "".join(
        '<MyObjectBuilder_CubeBlock xsi:type="MyObjectBuilder_CubeBlock">'
        f'<SubtypeName>LargeBlockArmorBlock</SubtypeName><Min x="{x}" y="0" z="{z}" />'
        "</MyObjectBuilder_CubeBlock>"
        for x in range(PAD_SIZE)
        for z in range(PAD_SIZE)
    )
    x, y, z = PAD
    return (
        '<MyObjectBuilder_EntityBase xsi:type="MyObjectBuilder_CubeGrid">'
        f"<SubtypeName /><EntityId>{PAD_ID}</EntityId>"
        "<PersistentFlags>CastShadows InScene</PersistentFlags>"
        f'<PositionAndOrientation><Position x="{x}" y="{y}" z="{z}" />'
        '<Forward x="0" y="0" z="-1" /><Up x="0" y="1" z="0" /></PositionAndOrientation>'
        "<GridSizeEnum>Large</GridSizeEnum>"
        f"<CubeBlocks>{blocks}</CubeBlocks>"
        "<IsStatic>true</IsStatic><IsUnsupportedStation>true</IsUnsupportedStation>"
        "<DisplayName>Pad</DisplayName><DestructibleBlocks>true</DestructibleBlocks>"
        "</MyObjectBuilder_EntityBase>"
    )


def asteroid_positions():
    """On a ring around the spawn, alternately above and below it, outside the sync distance"""
    import math

    for i in range(ASTEROIDS):
        angle = 2 * math.pi * i / ASTEROIDS
        yield (
            FIELD[0] + ASTEROID_DISTANCE * math.cos(angle) - 256,
            FIELD[1] + (300 if i % 2 else -300) - 256,
            FIELD[2] + ASTEROID_DISTANCE * math.sin(angle) - 256,
        )


def template(root: Path) -> Path:
    target = root / "Cluster-Simple-chunks"
    if target.exists():
        shutil.rmtree(target)
    shutil.copytree(HOST.package / "examples/Cluster-Simple", target)
    for cache in target.glob("*B5"):
        cache.unlink()
    sector = target / "SANDBOX_0_0_0_.sbs"
    objects = pad_xml()
    for i, position in enumerate(asteroid_positions()):
        objects += asteroid_xml(i, position)
        shutil.copy(cs.VOXEL_MAPS / "Asteroid512-001.vx2", target / f"Rock{i}.vx2")
    text = sector.read_text().replace("<SectorObjects>", "<SectorObjects>" + objects, 1)
    sector.write_text(text)
    mod = (
        f'<Mods><ModItem FriendlyName="Impostors"><Name>{MOD_ID}.sbm</Name>'
        f"<PublishedFileId>{MOD_ID}</PublishedFileId>"
        "<PublishedServiceName>Steam</PublishedServiceName></ModItem></Mods>"
    )
    for name in ("Sandbox.sbc", "Sandbox_config.sbc"):
        path = target / name
        text, n = re.subn(r"<Mods\s*/>", mod, path.read_text(), count=1)
        assert n == 1, f"{name}: no empty <Mods />"
        text = re.sub(
            r"<ViewDistance>\d+</ViewDistance>",
            f"<ViewDistance>{VIEW_DISTANCE}</ViewDistance>",
            text,
        )
        path.write_text(text)
    return target


def stage(bench: Bench) -> Path:
    stats_file = cs.stage(bench)
    for p in PROCESSES:
        (bench.run_root / f"{p}-data" / "Impostors.cfg").write_text(
            '<?xml version="1.0" encoding="utf-8"?>\n<PluginConfig '
            'xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance" '
            'xmlns:xsd="http://www.w3.org/2001/XMLSchema">'
            f"<ChunkBytesPerSecond>{CHUNKS}</ChunkBytesPerSecond>"
            # The field shows only once the player is there
            f"<MaxDistance>{MAX_DISTANCE}</MaxDistance></PluginConfig>\n"
        )
    return stats_file


def header(path: Path) -> dict:
    try:
        line = path.read_text().splitlines()[0]
    except (FileNotFoundError, IndexError):
        return {}
    return dict(kv.split("=", 1) for kv in line.split() if "=" in kv)


def far(rows: dict[int, dict]) -> dict[int, dict]:
    """The asteroids' impostors"""
    return {
        i: r for i, r in rows.items() if ASTEROID_BASE <= i < ASTEROID_BASE + ASTEROIDS
    }


def settled(rows: dict[int, dict], head: dict) -> bool:
    """Every asteroid has a shape of the level its state names, nothing on its way"""
    asteroids = far(rows)
    return (
        len(asteroids) == ASTEROIDS
        and all(
            r["shape"] != "none" and r["shape"].split("/")[1] == r["lod"]
            for r in asteroids.values()
        )
        and head.get("chunkpending", "0") == "0"
    )


def shape_link(bench: Bench) -> None:
    """netem on lo: what the Gateway's Direct Transport port sends gets IMP_LINK, what goes to it
    the delay of IMP_LINK only"""
    port = int(bench.cluster.config.gateway_listen.rsplit(":", 1)[1])
    delay = re.search(r"delay \S+", LINK)
    commands = [
        "tc qdisc add dev lo root handle 1: prio bands 4 priomap 1 1 1 1 1 1 1 1 1 1 1 1 1 1 1 1",
        f"tc qdisc add dev lo parent 1:3 handle 30: netem {LINK} limit 100000",
        f"tc qdisc add dev lo parent 1:4 handle 40: netem {delay.group(0) if delay else 'delay 0ms'} limit 100000",
        f"tc filter add dev lo parent 1:0 protocol ip prio 1 u32 match ip protocol 17 0xff match ip sport {port} 0xffff flowid 1:3",
        f"tc filter add dev lo parent 1:0 protocol ip prio 2 u32 match ip protocol 17 0xff match ip dport {port} 0xffff flowid 1:4",
    ]
    for command in commands:
        subprocess.run(command.split(), check=True)
    bench.record("link", {"port": port, "commands": commands})


def place(bench: Bench, api, spots: list, start: float, until=None) -> list[dict]:
    """Places blocks on the pad one after another, until says stop or the spots ran out; for
    each the seconds from the request to the block on the client"""
    times = []
    for spot in spots:
        if until and until():
            break
        sent = time.monotonic()
        result = api.character_build_block(PAD_ID, spot, subtype=BLOCK)
        if not result.get("sent"):
            times.append({"spot": spot, "at": sent - start, "error": result})
            continue
        seen = None
        while time.monotonic() - sent < 30:
            try:
                if api.get_block(PAD_ID, spot):
                    seen = time.monotonic()
                    break
            except Exception:  # noqa: BLE001 -- not there yet
                pass
            time.sleep(0.02)
        times.append(
            {
                "spot": spot,
                "at": round(sent - start, 2),
                "seconds": round(seen - sent, 3) if seen else None,
            }
        )
    return times


def summary(times: list[dict]) -> dict:
    seconds = sorted(t["seconds"] for t in times if t.get("seconds") is not None)
    if not seconds:
        return {"count": 0, "failed": len(times)}
    return {
        "count": len(seconds),
        "failed": len(times) - len(seconds),
        "median": round(statistics.median(seconds), 3),
        "p95": round(seconds[min(len(seconds) - 1, int(0.95 * len(seconds)))], 3),
        "max": round(seconds[-1], 3),
    }


def run(bench: Bench, stats_file: Path) -> None:
    if FAULTS:
        bench.cluster.config.node_env["IMPOSTORS_CHUNK_FAULTS"] = FAULTS
    bench.cluster.start()
    bench.cluster.wait_ready()
    if LINK:
        shape_link(bench)
    api = bench.start_client(CLIENT_ID)
    character = bench.wait_spawned(CLIENT_ID)
    bench.ensure_gameplay_focus(CLIENT_ID)

    def node():
        owner = bench.entity_owner(bench.diag("entities"), character["entityId"])
        return owner[0][0] if owner else None

    before = node()
    time.sleep(5)
    bench.check(
        "no asteroid impostors before the teleport",
        not far(cs.stats(stats_file)),
        str(far(cs.stats(stats_file)))[:300],
    )
    x, y, z = PAD
    middle = PAD_SIZE * 2.5 / 2
    api.character_teleport(x + middle, y + 6, z - middle)
    spawned = time.monotonic()  # the shapes' clock starts at the arrival

    # Ticks of the client's stats against our clock, for the shapes' arrival
    clock = []
    first = None

    def sample():
        nonlocal first
        rows, head = cs.stats(stats_file), header(stats_file)
        if head.get("tick"):
            clock.append((time.monotonic() - spawned, int(head["tick"])))
        if (
            first is None
            and far(rows)
            and all(r["shape"] != "none" for r in far(rows).values())
        ):
            first = time.monotonic() - spawned
        return rows, head

    # Up to four layers on the pad: while the shapes arrive, then IMP_PLACE more
    spots = [
        (i % PAD_SIZE, 1 + i // PAD_SIZE**2, (i // PAD_SIZE) % PAD_SIZE)
        for i in range(4 * PAD_SIZE**2)
    ]
    burst = place(bench, api, spots[:-PLACE], spawned, until=lambda: settled(*sample()))
    sample()

    done = cs.wait(lambda: settled(*sample()), 600, 0.5)
    rows, head = sample()
    last_tick = int(head.get("lastshapetick", "-1"))
    last = next((t for t, tick in clock if tick >= last_tick), None)
    bench.check(
        "every asteroid got the level its state names",
        bool(done),
        json.dumps(far(rows))[:600],
    )

    settled_times = place(bench, api, spots[len(burst) :][:PLACE], spawned)
    time.sleep(3)
    rows, head = sample()
    bench.record("nodes", {"before": before, "after": node()})
    counts = {
        k: int(head.get(k, "0"))
        for k in (
            "shapes",
            "shapekb",
            "recvkb",
            "chunks",
            "chunkkb",
            "chunkdups",
            "chunkstale",
            "chunkcorrupt",
            "chunkrequests",
            "chunkwholes",
            "chunkdone",
            "chunkabandoned",
            "chunkpending",
        )
    }
    measurements = {
        "chunkBytesPerSecond": CHUNKS,
        "faults": FAULTS,
        "link": LINK,
        "asteroids": ASTEROIDS,
        "firstShapes": round(first, 1) if first else None,
        "lastShape": round(last, 1) if last else None,
        "duringShapes": summary(burst),
        "afterShapes": summary(settled_times),
        "client": counts,
        "placements": {"during": burst, "after": settled_times},
    }
    bench.record("measurements", measurements)
    print(
        json.dumps({k: v for k, v in measurements.items() if k != "placements"}),
        flush=True,
    )

    bench.check("no shape left on its way", counts["chunkpending"] == 0, str(counts))
    if CHUNKS > 0 and not INLINE:
        bench.check("shapes came in chunks", counts["chunkdone"] > 0, str(counts))
    else:
        bench.check(
            "no chunks with ChunkBytesPerSecond 0", counts["chunks"] == 0, str(counts)
        )
    if FAULTS:
        bench.check(
            "missing chunks were asked for", counts["chunkrequests"] > 0, str(counts)
        )
        if "corrupt" in FAULTS:
            bench.check(
                "damaged chunks were caught", counts["chunkcorrupt"] > 0, str(counts)
            )
    bench.check(
        "every placement showed on the client",
        all(t.get("seconds") is not None for t in burst + settled_times),
        json.dumps([t for t in burst + settled_times if t.get("seconds") is None])[
            :400
        ],
    )
    lines = [
        l
        for p in PROCESSES
        for log in (bench.run_root / f"{p}-data").glob("SpaceEngineersDedicated_*.log")
        for l in log.read_text(errors="replace").splitlines()
        if "chunks (" in l or "chunk faults" in l
    ]
    bench.record("server-chunk-lines", lines)
    if INLINE and lines:  # an older server logs no chunk counts
        sent = [
            int(m.group(1)) for l in lines if (m := re.search(r"; (\d+) chunks \(", l))
        ]
        bench.check(
            "the server sent no chunks",
            sent and not any(sent),
            " | ".join(l[-200:] for l in lines[:3]),
        )


def main() -> None:
    results = HOST.results / time.strftime("impostors-chunks-%Y%m%d-%H%M%S")
    results.mkdir(parents=True, exist_ok=True)
    bench = Bench(
        "IMPOSTORS-CHUNKS",
        "Impostor shapes in chunks across a cluster",
        "1",
        results_root=results,
        world_template=template(results),
        administrators=[CLIENT_ID],
    )
    try:
        bench.cluster.kill()
        bench.cluster.prepare(wipe=True)
        stats_file = stage(bench)
        run(bench, stats_file)
    except Exception as error:  # noqa: BLE001 -- reported as a failed check
        bench.check("no error", False, f"{type(error).__name__}: {error}")
    finally:
        bench.close()
    failed = [c for c in bench.result.checks if not c.passed]
    print(
        f"{'PASSED' if not failed else 'FAILED'}: {len(failed)} failure(s), evidence in {bench.dir}"
    )
    sys.exit(len(failed))


if __name__ == "__main__":
    main()
