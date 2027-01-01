"""SE-1145, SE-2989, SE-3162: a grid removed from the game loses its impostor on every node and
for every client, and no other grid does.

A node reports the grids it removed to the World Authority, which publishes the change to every
node. Some removals reach no report: a node crashes, or a parked grid is loaded and removed
before the node has reported it. The WA's reconcile clears those records. It asks the nodes which
of its grids they hold, leaves out the parked ones, which the gateway lists, and drops a record
nobody has had for a while. Plugin 1.1.6 read the parked grids from the partition table, which a
units-only cluster no longer has, so it never dropped any (SE-3162: a taxi at a station).

The cluster's scenario bench runs the WA and two nodes. The cluster timers of the plugin come from
the environment (IMPOSTORS_CLUSTER_*_SECONDS), so the test waits seconds. node-2 keeps the
plugin's own 5 s between reports: a grid can be removed there before it was reported. The WA's
saved index gets three records of grids that never existed. Cluster-Simple gets 27-block grids
40 km out, each a unit of its own, and the cluster's test plugin adds pairs of small ones.

1. seed      the reconcile drops the three made-up records
2. parked    two grids parked by the cluster keep their records
3. away      a grid moves on node-2 and parks before node-2 reported it: the record goes where it
             parked. Loaded again, its node's reports count
4. removed   Carrier by the admin delete, Drone by a plain close (cut, ground down, Hangar), Ghost
             parked, then loaded on node-2 and removed there before node-2 reported it
5. split     a grid splits in two, then the smaller part is removed
6. merge     two grids merge into one
7. dock      a ship docks and shows as part of the station, undocks, moves to node-2 and has one
             record, at its new place, until it is removed there. A second ship is removed next to
             a station, whose unit it had joined
8. fast dock a ship docks on node-2 between two reports, so its old unit ended before the WA heard
             of it: no record stays where the ship was before
9. restart   the WA restarts on its saved index, with grids parked and loaded
10. crash    node-2 is killed with a grid of its own, which node-1 takes over
11. client   a client that joins now gets the impostors of the grids that exist and no other

After each step the WA's saved index has to hold exactly the grids that nodes simulate or the
gateway lists as parked, of those the test made.

Run it from the Test folder of the cluster repository (0.4.46 or later), as
tests/cluster_scenario.py:

    cd <cluster>/Test && uv run python <impostors>/tests/cluster_removal.py

Prints one PASS or FAIL line per check and the times; the evidence goes to the bench's results
root. IMP_CLIENT=0 leaves the client out. IMP_STEPS runs only the named steps, the
names of their functions here with commas between.
"""

from __future__ import annotations

import os
import re
import struct
import sys
import time
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))

import cluster_delete as cd  # noqa: E402
import cluster_scenario as cs  # noqa: E402  (activates the bench's host environment)
import hostenv  # noqa: E402
from bench import Bench  # noqa: E402
from scenarios_core import _move_unit, _offline_grids, _owners, _unpin  # noqa: E402

N1, N2 = "node-1", "node-2"
PROCESSES = ("wa-1", N1, N2)
TIMERS = {"REPORT": 0.01, "RECONCILE": 1, "ORPHAN": 5, "INDEX_SAVE": 1}
ORPHAN_WAIT = 2 * (TIMERS["ORPHAN"] + TIMERS["RECONCILE"]) + 5
SETTLE = 90
Z = 40000.0
NAMES = ("Parked-1", "Parked-2", "Carrier", "Drone", "Ghost", "Freighter")
IDS = {n: 130000000000003001 + i for i, n in enumerate(NAMES)}
SPOTS = {n: (3000.0 * i, 0.0, Z) for i, n in enumerate(NAMES)}
MADE_UP = (130000000000003901, 130000000000003902, 130000000000003903)
CONFIG = {
    "npc.sweepSeconds": "0",  # it would delete these ownerless grids
    "unit.idleSeconds": "3600",  # only the test parks a unit
}
# The pairs of the test plugin have three blocks, and at 40 km a grid is under a pixel
PLUGIN_CONFIG = (
    '<?xml version="1.0" encoding="utf-8"?>\n<PluginConfig '
    'xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance" '
    'xmlns:xsd="http://www.w3.org/2001/XMLSchema">'
    "<MinBlocks>1</MinBlocks><MinPixels>0.01</MinPixels></PluginConfig>\n"
)


def template(root: Path) -> Path:
    cs.STATIONS.clear()
    target = cs.template(root)
    sector = target / "SANDBOX_0_0_0_.sbs"
    added = "".join(cd.grid_xml(n, IDS[n], SPOTS[n]) for n in NAMES)
    sector.write_text(
        sector.read_text().replace("<SectorObjects>", "<SectorObjects>" + added, 1)
    )
    return target


def seed(bench: Bench, world: Path, ids=MADE_UP) -> None:
    """The WA's saved index with only the made-up records, as ClusterBridge.SaveIndex writes it"""
    path = bench.run_root / "wa-1-data" / cs.CACHE_FOLDER / "index.bin"
    path.parent.mkdir(parents=True, exist_ok=True)
    save = str(bench.run_root / "wa-1-data" / "Saves" / world.name).encode()
    data = struct.pack("<iH", 0x31584449, len(save)) + save
    data += struct.pack("<i", len(ids))
    for k, made_up in enumerate(ids):
        x, z = 1000.0 * k, -Z
        shape = (made_up, 1, 1000 + k, x, 0, z, 0, 0, 0, 1, 0, 0, 0, x, 0, z, 4, 4, 4)
        data += struct.pack("<qBi3d4f3f3d3fq", *shape, 987654321)
    path.write_bytes(data)


def index(bench: Bench) -> dict[int, tuple[float, float, float]]:
    """The WA's saved index: grid id to position; empty while it is missing or half written"""
    path = bench.run_root / "wa-1-data" / cs.CACHE_FOLDER / "index.bin"
    try:
        data = path.read_bytes()
        offset = 6 + struct.unpack_from("<H", data, 4)[0]
        count = struct.unpack_from("<i", data, offset)[0]
        rows = [
            struct.unpack_from("<qBi3d", data, offset + 4 + k * cd.RECORD)
            for k in range(count)
        ]
    except (FileNotFoundError, struct.error):
        return {}
    return {r[0]: r[3:6] for r in rows if r[1] == 1}


def wa_lines(bench: Bench, pattern: str) -> list[str]:
    return [
        line
        for log in (bench.run_root / "wa-1-data").glob("SpaceEngineersDedicated_*.log")
        for line in log.read_text(errors="replace").splitlines()
        if re.search(pattern, line)
    ]


class Rig:
    def __init__(self, bench: Bench):
        self.bench = bench
        self.made = set(IDS.values()) | set(MADE_UP)
        self.dead: set[str] = set()
        self.docked: set[int] = set()  # these show as part of what they are docked to

    def held(self) -> dict[int, str]:
        """Grid id to the node that simulates it"""
        return {
            m["id"]: node
            for node in (N1, N2)
            if node not in self.dead
            for row in self.bench.cluster.node(node, "/lifecycle-test-units")
            for m in row["members"]
        }

    def unit(self, grid: int) -> int:
        for node in (N1, N2):
            if node not in self.dead:
                answer = self.bench.cluster.node(node, f"/partition-of?entity={grid}")
                if answer.get("unit"):
                    return answer["unit"]
        return grid

    def row(self, unit: int) -> dict:
        return next((r for r in _owners(self.bench) if r["Unit"] == unit), {})

    def existing(self) -> set[int]:
        parked = {g for grids in _offline_grids(self.bench).values() for g in grids}
        return ((set(self.held()) | parked) & self.made) - self.docked

    def load(self, unit: int, node: str) -> None:
        if self.row(unit).get("Offline"):
            self.bench.cluster.post(f"/registry/units/load?unit={unit}&node={node}")

    def park(self, unit: int) -> None:
        self.bench.cluster.post(f"/registry/units/unload?unit={unit}")

    def spawn(self, kind: str, x: float, node: str = N1) -> list[int]:
        query = f"/rich-test-spawn?kind={kind}&x={x}&y=0&z={Z + 6000}"
        answer = self.bench.cluster.node(node, query, "POST")
        self.bench.record(f"spawn-{kind}-{x:.0f}", answer)
        ids = [g["grid"] for g in answer["grids"]]
        self.made |= set(ids)
        return ids

    def act(self, grid: int, action: str) -> dict:
        query = f"/rich-test-act?grid={grid}&action={action}"
        return self.bench.cluster.node(self.held()[grid], query, "POST")

    def close(self, node: str, grid: int) -> None:
        self.bench.cluster.node(node, f"/test-close-entity?entity={grid}", "POST")

    def in_step(self, step: str, gone=(), kept=()) -> None:
        """The saved index has exactly the test's grids that exist, and still has after the time in
        which the reconcile would have dropped one it wrongly took for gone"""
        started = time.monotonic()

        def same():
            saved = set(index(self.bench)) & self.made
            exist = self.existing()
            return saved == exist and not saved & set(gone) and set(kept) <= saved

        reached = cs.wait(same, SETTLE, 0.5)
        seconds = time.monotonic() - started
        time.sleep(ORPHAN_WAIT)
        stayed = cs.wait(same, 5, 0.5)
        saved, exist = set(index(self.bench)) & self.made, self.existing()
        detail = (
            f"{len(saved)} records, {len(exist)} grids; left over {sorted(saved - exist)}, "
            f"missing {sorted(exist - saved)}, "
            f"not removed {sorted(exist & set(gone))}, lost {sorted(set(kept) - exist)}"
        )
        self.bench.record(f"step-{step}", {"seconds": seconds, "detail": detail})
        self.bench.check(
            f"{step}: the index has every grid that exists and no other",
            bool(reached and stayed),
            detail,
        )
        print(f"  [INFO] {step}: in step after {seconds:.1f} s; {detail}", flush=True)


def seeded(rig: Rig) -> None:
    dropped = cs.wait(
        lambda: wa_lines(rig.bench, "cluster index: reconcile dropped"), 120, 0.5
    )  # an empty node ticks at 4 Hz, so node-2 takes a minute to answer its first question
    rig.bench.check("seed: the reconcile dropped the made-up records", bool(dropped))
    rig.in_step("seed", gone=MADE_UP, kept=IDS.values())


def parked(rig: Rig) -> None:
    for name in ("Parked-1", "Parked-2", "Ghost"):
        rig.park(IDS[name])
    names = [IDS[n] for n in ("Parked-1", "Parked-2", "Ghost")]
    away = cs.wait(lambda: all(rig.row(i).get("Offline") for i in names), 60, 0.5)
    rig.bench.check("parked: the units are offline", bool(away))
    rig.in_step("parked", kept=names)


def parked_away(rig: Rig) -> None:
    """A grid moves on node-2 and parks before node-2 reports it, then loads and moves on node-1"""
    grid = IDS["Parked-2"]
    x, _, z = SPOTS["Parked-2"]

    def at(y: float):
        return lambda: abs(index(rig.bench).get(grid, (0, 1e9, 0))[1] - y) < 5

    def move(node: str, y: float) -> None:
        query = f"/grid-move?entityId={grid}&x={x}&y={y}&z={z}"
        rig.bench.cluster.node(node, query, "POST")

    rig.load(grid, N2)
    loaded = cs.wait(lambda: rig.held().get(grid) == N2, 60, 0.5)
    rig.bench.check("parked away: loaded on node-2", bool(loaded))
    # Parking takes 2 s and node-2 reports every 5 s: right after a report there is time for both
    move(N2, 100)
    reported = cs.wait(at(100), 60, 0.05)
    rig.bench.check("parked away: node-2 reported the grid", bool(reported))
    move(N2, 3000)
    rig.park(grid)
    away = cs.wait(lambda: rig.row(grid).get("Offline"), 60, 0.2)
    rig.bench.check("parked away: the unit is offline", bool(away))
    placed = cs.wait(at(3000), SETTLE, 0.5)
    rig.bench.check(
        "parked away: the record is where the grid parked",
        bool(placed),
        f"{index(rig.bench).get(grid)}, "
        + " | ".join(wa_lines(rig.bench, r"cluster index: placed \d+")),
    )
    rig.load(grid, N1)
    cs.wait(lambda: rig.held().get(grid) == N1, 60, 0.05)
    move(N1, 6000)
    followed = cs.wait(at(6000), 30, 0.2)
    wrong = cs.wait(lambda: not at(6000)(), ORPHAN_WAIT, 0.2)
    rig.bench.check(
        "parked away: loaded again, the node's report counts and not the list",
        bool(followed) and not wrong,
        str(index(rig.bench).get(grid)),
    )
    rig.park(grid)
    cs.wait(lambda: rig.row(grid).get("Offline"), 60, 0.5)
    rig.in_step("parked away", kept=[grid])


def removed(rig: Rig) -> None:
    query = f"/grid-delete?entityId={IDS['Carrier']}&name=Carrier"
    rig.bench.cluster.node(N1, query, "POST")
    rig.close(N1, IDS["Drone"])

    ghost = IDS["Ghost"]
    rig.load(ghost, N2)

    loaded = cs.wait(lambda: rig.held().get(ghost) == N2, 60, 0.05)
    rig.close(N2, ghost)
    rig.bench.check("removed: Ghost loaded on node-2, then closed", bool(loaded))
    rig.in_step("removed", gone=[IDS[n] for n in ("Carrier", "Drone", "Ghost")])
    told = wa_lines(rig.bench, rf"cluster index: \S+ deleted {ghost}\b")
    rig.bench.check(
        "removed: no node reported Ghost's removal, only the reconcile could clear it",
        not told,
        " | ".join(told),
    )


def split(rig: Rig) -> None:
    before = set(rig.held())
    query = f"/lifecycle-test-bar?x=-3000&y=0&z={Z}"
    bar = rig.bench.cluster.node(N1, query, "POST")
    rig.bench.record("bar", bar)
    first = cs.wait(lambda: set(rig.held()) - before, 30, 0.5)
    rig.made |= first
    rig.in_step("split, whole", kept=first)
    rig.bench.cluster.node(N1, f"/test-remove-block?entity={bar['middle']}", "POST")
    parts = cs.wait(lambda: (p := set(rig.held()) - before) and len(p) == 2 and p, 30)
    rig.bench.check("split: two grids", bool(parts), str(parts))
    rig.made |= parts or set()
    rig.in_step("split", kept=parts or ())
    part = next(iter((parts or set()) - first))
    rig.close(N1, part)
    rig.in_step("split, part removed", gone=[part], kept=first)


def merge(rig: Rig) -> None:
    pair = rig.spawn("mergepair", 0)
    rig.in_step("merge, apart", kept=pair)
    rig.act(pair[1], "merge-enable")
    merged = cs.wait(lambda: len(set(pair) & set(rig.held())) == 1, 60, 0.5)
    rig.bench.check("merge: one grid", bool(merged))
    rig.in_step("merge")


def dock(rig: Rig) -> None:
    # The connectors are 0.3 m apart: each pair is one unit before they connect
    base, ship = rig.spawn("connectorpair", 3000)
    base2, ship2 = rig.spawn("connectorpair", 6000)
    pairs = [base, ship, base2, ship2]
    rig.in_step("dock, near", kept=pairs)
    units = [rig.unit(g) for g in pairs]
    rig.bench.check(
        "dock: the ship is in the station's unit",
        units == [base, base, base2, base2],
        str(units),
    )
    rig.act(ship, "connect")
    rig.docked.add(ship)
    rig.in_step("dock, connected", kept=[base, base2, ship2])
    rig.close(N1, ship2)
    rig.in_step("dock, removed in the station's unit", gone=[ship2], kept=[base, base2])

    rig.act(ship, "disconnect")
    rig.docked.discard(ship)
    query = f"/grid-move?entityId={ship}&x=3000&y=9000&z={Z + 6000}"
    rig.bench.cluster.node(N1, query, "POST")
    apart = cs.wait(lambda: rig.unit(ship) == ship, 60, 0.5)
    rig.bench.check("dock: the ship that left is a unit of its own", bool(apart))
    _move_unit(rig.bench, ship, N2)
    rig.in_step("dock, left", kept=[base, ship, base2])
    place = index(rig.bench).get(ship)
    rig.bench.check(
        "dock: the record of the ship that left is at its new place",
        bool(place) and abs(place[1] - 9000) < 50,
        str(place),
    )
    rig.bench.check(
        "dock: node-2 has the ship", rig.held().get(ship) == N2, str(rig.held())
    )
    rig.close(N2, ship)
    rig.in_step("dock, left and removed", gone=[ship], kept=[base, base2])


def fast_dock(rig: Rig) -> None:
    """A ship docks between two reports of its node: the node has not told the WA yet that the ship
    is in the station's unit when the ship becomes part of the station's impostor"""
    base, ship = rig.spawn("connectorpair", 9000, N2)
    rig.in_step("fast dock, near", kept=[base, ship])
    move = f"/grid-move?entityId={ship}&x=9000&z={Z + 6000 - 2.8}&y="
    rig.bench.cluster.node(N2, move + "2000", "POST")
    apart = cs.wait(lambda: rig.unit(ship) == ship, 60, 0.5)
    rig.bench.check("fast dock: the ship is a unit of its own", bool(apart))
    there = cs.wait(lambda: index(rig.bench).get(ship, (0, 0, 0))[1] > 1990, 60, 0.5)
    rig.bench.check("fast dock: its record is where it is", bool(there))
    time.sleep(6)  # the unit it is in now is in a report too
    rig.bench.cluster.node(N2, move + "0", "POST")
    locked = cs.wait(
        lambda: rig.act(ship, "connect").get("status") == "Connected", 20, 0.1
    )
    rig.bench.check("fast dock: the ship docked", bool(locked))
    rig.docked.add(ship)
    rig.in_step("fast dock, connected", kept=[base])
    rig.close(N2, ship)
    rig.docked.discard(ship)
    rig.in_step("fast dock, removed", gone=[ship], kept=[base])
    # The unit's last save still has the ship, and would bring it back after the crash
    rig.close(N2, base)
    rig.in_step("fast dock, station removed", gone=[base, ship])


def restart(rig: Rig) -> None:
    dropped = len(wa_lines(rig.bench, "cluster index: reconcile dropped"))
    loads = len(wa_lines(rig.bench, r"cluster index: loaded \d+ saved records"))
    before = rig.existing()
    rig.bench.cluster.restart_node("wa-1")
    loaded = cs.wait(
        lambda: (
            len(l := wa_lines(rig.bench, r"cluster index: loaded \d+ saved records"))
            > loads
            and l
        ),
        300,
        1,
    )
    rig.bench.check("restart: the WA loaded its saved index", bool(loaded))
    rig.in_step("restart", kept=before)
    now = wa_lines(rig.bench, "cluster index: reconcile dropped")
    rig.bench.check(
        "restart: the reconcile dropped nothing", len(now) == dropped, str(now)
    )


def crash(rig: Rig) -> None:
    freighter = IDS["Freighter"]
    _move_unit(rig.bench, freighter, N2)
    _unpin(rig.bench, freighter)
    before = rig.existing()
    rig.bench.cluster.kill(N2)
    rig.dead.add(N2)
    taken = cs.wait(lambda: rig.held().get(freighter) == N1, 240, 1)
    rig.bench.check("crash: node-1 took the grid over", bool(taken))
    rig.in_step("crash", kept=before)


def client(rig: Rig, stats_file: Path) -> None:
    rig.bench.start_client(cs.CLIENT_ID)
    rig.bench.wait_spawned(cs.CLIENT_ID)

    def rows():
        return {i for i in cs.stats(stats_file) if i in rig.made}

    # The game's trash collector may take a small grid of the test when a player is online
    cs.wait(lambda: rows() == rig.existing(), 120, 1)
    shown, exist = rows(), rig.existing()
    rig.bench.record("client", cs.stats(stats_file))
    rig.bench.check(
        "client: it has the impostor of every grid that exists and of no other",
        bool(shown) and shown == exist,
        f"{len(shown)} impostors, {len(exist)} grids; left over {sorted(shown - exist)}, "
        f"missing {sorted(exist - shown)}",
    )


def run(bench: Bench, stats_file: Path) -> None:
    env = bench.cluster.config.node_env_by_id
    for process in PROCESSES:
        timers = {k: v for k, v in TIMERS.items() if process != N2 or k != "REPORT"}
        env[process] = {
            **env.get(process, {}),
            **{f"IMPOSTORS_CLUSTER_{k}_SECONDS": str(v) for k, v in timers.items()},
        }
    bench.cluster.start()
    bench.cluster.wait_ready(serving=True)
    bench.cluster.handover_config(CONFIG)
    rig = Rig(bench)
    for unit in IDS.values():
        rig.load(unit, N1)
    ready = cs.wait(lambda: set(IDS.values()) <= set(rig.held()), 120, 1)
    bench.check("every grid is loaded", bool(ready), str(rig.held()))

    steps = [
        seeded,
        parked,
        parked_away,
        removed,
        split,
        merge,
        dock,
        fast_dock,
        restart,
        crash,
    ]
    if os.environ.get("IMP_CLIENT", "1") != "0":

        def joins(rig: Rig) -> None:
            client(rig, stats_file)

        steps.append(joins)
    only = os.environ.get("IMP_STEPS", "")
    if only:
        steps = [s for s in steps if s.__name__ in only.split(",")]
    for step in steps:
        try:
            step(rig)
        except Exception as error:  # noqa: BLE001 -- the other steps stand alone
            bench.check(
                f"{step.__name__}: no error", False, f"{type(error).__name__}: {error}"
            )


def main() -> None:
    results = cs.HOST.results / time.strftime("impostors-removal-%Y%m%d-%H%M%S")
    results.mkdir(parents=True, exist_ok=True)
    world = template(results)
    bench = Bench(
        "IMPOSTORS-CLUSTER-REMOVAL",
        "Removed grids lose their impostors across a cluster, existing ones keep them",
        "1",
        results_root=results,
        regular_nodes=2,
        world_template=world,
    )
    started = time.time()
    try:
        bench.cluster.kill()
        bench.cluster.prepare(wipe=True)
        hostenv.repoint_cached_assets()
        cs.PROCESSES = PROCESSES
        stats_file = cs.stage(bench)
        for process in PROCESSES:
            path = bench.run_root / f"{process}-data" / "Impostors.cfg"
            path.write_text(PLUGIN_CONFIG)
        seed(bench, world)
        run(bench, stats_file)
    except Exception as error:  # noqa: BLE001 -- reported as a failed check
        bench.check("no error", False, f"{type(error).__name__}: {error}")
    finally:
        bench.close()
    failed = [c for c in bench.result.checks if not c.passed]
    print(f"  [INFO] {time.time() - started:.0f} s in all")
    print(
        f"{'PASSED' if not failed else 'FAILED'}: {len(failed)} failure(s), evidence in {bench.dir}"
    )
    sys.exit(len(failed))


if __name__ == "__main__":
    main()
