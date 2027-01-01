"""SE-3054: a node that starts while the index keeps changing gets it, and reports its grids.

A node reports nothing until it has the World Authority's index, which it loads in pages of 500
records. Up to plugin 1.1.9 it started over whenever the WA published between two pages. On a
large world a distant node ran for hours like that: its grids had no record, so they had no
impostor for players on the other nodes, and once parked they had none until they were loaded
again.

The cluster's scenario bench runs the WA and two nodes without players. The WA's saved index gets
20,000 records of grids that don't exist, 40 pages, and the reconcile that would drop them is
turned off. Cruiser moves back and forth on node-1 all the time, which reports it with every tick,
so the WA publishes several times while a node loads the index. Then node-2 is started again.

1. node-2 has the index soon after its service started
2. it needed one load, and the publications it missed meanwhile were applied
3. Freighter, loaded on node-2, gets its record
4. the record stays when Freighter parks

Run it from the Test folder of the cluster repository, as tests/cluster_removal.py:

    cd <cluster>/Test && uv run python <impostors>/tests/cluster_snapshot.py

Prints one PASS or FAIL line per check; the evidence goes to the bench's results root.
"""

from __future__ import annotations

import re
import sys
import threading
import time
from datetime import datetime
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))

import cluster_removal as cr  # noqa: E402  (activates the bench's host environment)
import cluster_scenario as cs  # noqa: E402
import hostenv  # noqa: E402
from bench import Bench  # noqa: E402

N1, N2 = cr.N1, cr.N2
RECORDS = 20000
FIRST = 130000000001000000
TIMERS = {"REPORT": 0.01, "RECONCILE": 3600, "INDEX_SAVE": 1}
LIMIT = (
    30  # seconds from the service's start to the index, half a minute of publications
)
CRUISER, FREIGHTER = cr.IDS["Carrier"], cr.IDS["Freighter"]
STARTED = "Impostors service started"
LOADED = r"Impostors: cluster index loaded, (\d+) records"


def log_lines(bench: Bench, node: str, pattern: str) -> list[str]:
    return [
        line
        for log in sorted(
            (bench.run_root / f"{node}-data").glob("SpaceEngineersDedicated_*.log")
        )
        for line in log.read_text(errors="replace").splitlines()
        if re.search(pattern, line)
    ]


def at(line: str) -> float:
    return datetime.strptime(line[:23], "%Y-%m-%d %H:%M:%S.%f").timestamp()


class Mover(threading.Thread):
    """Moves Cruiser between two places on node-1 until it is stopped"""

    def __init__(self, bench: Bench):
        super().__init__(daemon=True)
        self.bench, self.done, self.moves = bench, threading.Event(), 0

    def run(self) -> None:
        x, y, z = cr.SPOTS["Carrier"]
        while not self.done.wait(0.05):
            self.moves += 1
            place = f"x={x}&y={y + 100 * (self.moves % 2)}&z={z}"
            try:
                self.bench.cluster.node(
                    N1, f"/grid-move?entityId={CRUISER}&{place}", "POST"
                )
            except Exception:  # noqa: BLE001 -- a slow answer, the next move follows
                pass


def run(bench: Bench) -> None:
    env = bench.cluster.config.node_env_by_id
    for process in cr.PROCESSES:
        env[process] = {
            **env.get(process, {}),
            **{f"IMPOSTORS_CLUSTER_{k}_SECONDS": str(v) for k, v in TIMERS.items()},
        }
    bench.cluster.start()
    bench.cluster.wait_ready(serving=True)
    bench.cluster.handover_config(cr.CONFIG)
    rig = cr.Rig(bench)
    rig.load(CRUISER, N1)
    ready = cs.wait(lambda: rig.held().get(CRUISER) == N1, 120, 1)
    bench.check("Cruiser is loaded on node-1", bool(ready), str(rig.held()))
    filled = cs.wait(lambda: len(cr.index(bench)) > RECORDS, 120, 1)
    bench.check("the WA has the saved records and Cruiser's", bool(filled))

    mover = Mover(bench)
    mover.start()
    try:
        starts = len(log_lines(bench, N2, STARTED))
        loads = len(log_lines(bench, N2, LOADED))
        bench.cluster.restart_node(N2)
        cs.wait(lambda: len(log_lines(bench, N2, STARTED)) > starts, 300, 0.5)
        started = log_lines(bench, N2, STARTED)[starts]
        cs.wait(lambda: len(log_lines(bench, N2, LOADED)) > loads, LIMIT, 0.5)
        loaded = log_lines(bench, N2, LOADED)[loads:]
        seconds = at(loaded[0]) - at(started) if loaded else None
        bench.check(
            f"node-2 has the index within {LIMIT} s of its start",
            bool(loaded) and seconds < LIMIT,
            f"{seconds} s; {loaded[0][24:] if loaded else 'no load finished'}",
        )
        time.sleep(15)  # with more publications, one missed would start another load
        loaded = log_lines(bench, N2, LOADED)[loads:]
        bench.check(
            "one load was enough", len(loaded) == 1, f"{len(loaded)} finished loads"
        )

        bench.cluster.wait_ready(serving=True)
        rig.load(FREIGHTER, N2)
        held = cs.wait(lambda: rig.held().get(FREIGHTER) == N2, 120, 0.5)
        bench.check("Freighter is loaded on node-2", bool(held), str(rig.held()))
        reported = cs.wait(lambda: FREIGHTER in cr.index(bench), 60, 0.5)
        bench.check("the index has node-2's Freighter", bool(reported))
        rig.park(FREIGHTER)
        cs.wait(lambda: rig.row(FREIGHTER).get("Offline"), 60, 0.5)
        time.sleep(5)
        kept = cs.wait(lambda: FREIGHTER in cr.index(bench), 5, 0.5)
        bench.check("Freighter, parked, keeps its record", bool(kept))
    finally:
        mover.done.set()
        mover.join(30)
        bench.record("moves", mover.moves)


def main() -> None:
    results = cs.HOST.results / time.strftime("impostors-snapshot-%Y%m%d-%H%M%S")
    results.mkdir(parents=True, exist_ok=True)
    world = cr.template(results)
    bench = Bench(
        "IMPOSTORS-CLUSTER-SNAPSHOT",
        "A node that starts while the index changes gets it and reports its grids",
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
        cs.PROCESSES = cr.PROCESSES
        cs.stage(bench)
        for process in cr.PROCESSES:
            path = bench.run_root / f"{process}-data" / "Impostors.cfg"
            path.write_text(cr.PLUGIN_CONFIG)
        cr.seed(bench, world, range(FIRST, FIRST + RECORDS))
        run(bench)
    except Exception as error:  # noqa: BLE001 -- reported as a failed check
        bench.check("no error", False, f"{type(error).__name__}: {error}")
    finally:
        bench.cluster.kill()
        bench.close()
    failed = [c for c in bench.result.checks if not c.passed]
    print(f"  [INFO] {time.time() - started:.0f} s in all")
    print(
        f"{'PASSED' if not failed else 'FAILED'}: {len(failed)} failure(s), evidence in {bench.dir}"
    )
    sys.exit(len(failed))


if __name__ == "__main__":
    main()
