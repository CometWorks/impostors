"""SE-3298 on a cluster: a buried grid gets no impostor whichever nodes it and the player are on,
and an update from 1.1.7 clears the ones that players already had.

The cluster's scenario bench runs the WA and two nodes, one headless client draws impostors
through the mod. Two asteroids 12 km out: Buried is a station in the middle of the first, Open one
beside it. A room is cut into the middle of the second and a shaft from there into the open, and
Ship moves between them without touching the rock.

1. pack     with the 1.1.7 plugin a node writes the grid pack of the world
2. before   1.1.7, everyone has the pack: the client has the impostor of Buried, so has the WA's
            saved index
3. update   the same data with this version: Buried is gone from both and never shows up, the
            client's caches and the pack notwithstanding; Open and Ship are there
4. nodes    Buried and the player on different nodes, on the same one after a node change of
            Buried, and apart again
5. ship     Ship, on the player's node and then on the other one, goes into the room (hidden, and
            off the WA's index), changes nodes in there (stays hidden) and comes out (shown)
6. hover    after a minute in the open Ship goes into the room again (hidden), then up and down
            across the limit every few seconds: no switching

    cd <cluster>/Test && IMP_OLD=<folder with 1.1.7> IMP_NEW=<folder with this version> \\
        uv run python <impostors>/tests/cluster_buried.py

Both folders have Impostors/ (the built server plugin and its XML) and Mod/ (the mod). Set
CLUSTER_EXTRA_PLUGINS to an own, empty folder named Impostors: the script puts the plugin there.
"""

from __future__ import annotations

import os
import re
import shutil
import sys
import time
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))

import cluster_removal as cr  # noqa: E402
import cluster_scenario as cs  # noqa: E402  (activates the bench's host environment)
import hostenv  # noqa: E402
from bench import Bench  # noqa: E402
from scenarios_core import _client_node, _move_unit  # noqa: E402

N1, N2 = cr.N1, cr.N2
OLD, NEW = Path(os.environ["IMP_OLD"]), Path(os.environ["IMP_NEW"])
PLUGIN = Path(os.environ["CLUSTER_EXTRA_PLUGINS"])
PACK_ID = 900000203
ROCK_SHIP = (130000000000000202, (-256.0, 11744.0, -256.0), "RockShip")
PROTOCOL = NEW / "Mod/Data/Scripts/Impostors/Common/Protocol.cs"
RELEASE = re.search(r'string Release = "([^"]+)"', PROTOCOL.read_text())[1]
ROOM = (0.0, 12000.0, 0.0)  # the center of RockShip
OUT = (0.0, 12000.0, -600.0)
IDS = {
    "Buried": 130000000000004001,
    "Open": 130000000000004002,
    "Ship": 130000000000004003,
}
SPOTS = {"Buried": (-12000.0, 0.0, 0.0), "Open": (-12000.0, 245.0, 0.0), "Ship": OUT}
SIZE = (6, 4, 6)
CUT = 32
SHOWN = 45  # a check, a report, a publication and a client update


def grid_xml(name: str) -> str:
    text = cr.cd.grid_xml(name, IDS[name], SPOTS[name])
    blocks = "".join(
        '<MyObjectBuilder_CubeBlock xsi:type="MyObjectBuilder_CubeBlock">'
        f'<SubtypeName>LargeBlockArmorBlock</SubtypeName><Min x="{x}" y="{y}" z="{z}" />'
        f'<ColorMaskHSV x="0.{list(IDS).index(name) + 1}" y="0" z="0" />'
        "</MyObjectBuilder_CubeBlock>"
        for x in range(SIZE[0])
        for y in range(SIZE[1])
        for z in range(SIZE[2])
    )
    text = re.sub(
        r"<CubeBlocks>.*</CubeBlocks>", f"<CubeBlocks>{blocks}</CubeBlocks>", text
    )
    if name != "Ship":
        text = text.replace(
            "<DisplayName>",
            "<IsStatic>true</IsStatic><IsUnsupportedStation>true</IsUnsupportedStation><DisplayName>",
        )
    return text


def template(root: Path) -> Path:
    cs.STATIONS.clear()
    target = cs.template(root)
    entity_id, corner, name = ROCK_SHIP
    rock = cs.asteroid_xml().replace(str(cs.ASTEROID[0]), str(entity_id))
    rock = rock.replace("RockWest", name)
    rock = re.sub(
        r"<Position [^>]*/>", '<Position x="%s" y="%s" z="%s" />' % corner, rock
    )
    shutil.copy(cs.VOXEL_MAPS / cs.ASTEROID[2], target / f"{name}.vx2")
    sector = target / "SANDBOX_0_0_0_.sbs"
    added = rock + "".join(grid_xml(n) for n in IDS)
    sector.write_text(
        sector.read_text().replace("<SectorObjects>", "<SectorObjects>" + added, 1)
    )
    pack = (
        f'<ModItem FriendlyName="ImpostorsGridPack"><Name>{PACK_ID}.sbm</Name>'
        f"<PublishedFileId>{PACK_ID}</PublishedFileId>"
        "<PublishedServiceName>Steam</PublishedServiceName></ModItem></Mods>"
    )
    for file in ("Sandbox.sbc", "Sandbox_config.sbc"):
        path = target / file
        path.write_text(path.read_text().replace("</Mods>", pack, 1))
    return target


def data(bench: Bench, process: str) -> Path:
    return bench.run_root / f"{process}-data"


def client_data(bench: Bench) -> Path:
    return bench.run_root / f"client-{cs.CLIENT_ID}" / "home/.config/SpaceEngineers"


def install(bench: Bench, version: Path, write_pack: bool = False) -> None:
    """The plugin and the mod of one version everywhere"""
    shutil.rmtree(PLUGIN, ignore_errors=True)
    shutil.copytree(version / "Impostors", PLUGIN)
    for folder in [data(bench, p) for p in cr.PROCESSES] + [client_data(bench)]:
        mod = folder / "Mods" / f"{cs.MOD_ID}.sbm"
        shutil.rmtree(mod, ignore_errors=True)
        shutil.copytree(version / "Mod", mod)
    for process in cr.PROCESSES:
        config = cr.PLUGIN_CONFIG
        if write_pack and process == N1:
            config = config.replace(
                "</PluginConfig>", "<WriteGridPack>true</WriteGridPack></PluginConfig>"
            )
        (data(bench, process) / "Impostors.cfg").write_text(config)


def install_pack(bench: Bench, source: Path | None) -> None:
    for folder in [data(bench, p) for p in cr.PROCESSES] + [client_data(bench)]:
        mod = folder / "Mods" / f"{PACK_ID}.sbm"
        shutil.rmtree(mod, ignore_errors=True)
        (mod / "Data").mkdir(parents=True)
        (mod / "Data" / "README.txt").write_text("Impostors pack\n")
        if source:
            shutil.copytree(source, mod, dirs_exist_ok=True)


def log_lines(bench: Bench, process: str, pattern: str) -> list[str]:
    return [
        line
        for log in sorted(data(bench, process).glob("SpaceEngineersDedicated_*.log"))
        for line in log.read_text(errors="replace").splitlines()
        if re.search(pattern, line)
    ]


class Test:
    def __init__(self, bench: Bench, stats_file: Path):
        self.bench = bench
        self.stats_file = stats_file
        self.rig = cr.Rig(bench)

    def check(self, name: str, ok, detail="") -> None:
        self.bench.check(name, bool(ok), str(detail))

    def fresh(self) -> None:
        self.bench.cluster.kill()
        self.bench.cluster.prepare(wipe=True)
        hostenv.repoint_cached_assets()
        cs.stage(self.bench)

    def start(self) -> None:
        self.bench.cluster.start()
        self.bench.cluster.wait_ready(serving=True)
        self.bench.cluster.handover_config(cr.CONFIG)
        for unit in IDS.values():
            self.rig.load(unit, N1)
        ready = cs.wait(lambda: set(IDS.values()) <= set(self.rig.held()), 120, 1)
        self.check("every grid is loaded", ready, self.rig.held())

    def stop(self) -> None:
        self.bench.kill_client(cs.CLIENT_ID)
        clean = self.bench.cluster.stop(120)
        print(f"  [INFO] cluster stopped, clean: {clean}", flush=True)

    def join(self) -> None:
        self.stats_file.unlink(missing_ok=True)
        self.bench.start_client(cs.CLIENT_ID)
        self.bench.wait_spawned(cs.CLIENT_ID)

    def client(self) -> set[str]:
        """Read until two reads agree, the mod may be writing the file"""
        last = None
        while True:
            rows = cs.stats(self.stats_file)
            names = {n for n, i in IDS.items() if cs.drawn(rows, i)}
            if names == last:
                return names
            last = names
            time.sleep(0.05)

    def index(self) -> set[str]:
        saved = cr.index(self.bench)
        return {n for n, i in IDS.items() if i in saved}

    def shows(self, step: str, want: set[str], timeout: float = SHOWN) -> None:
        start = time.monotonic()
        # For two seconds in a row: a node change can take an impostor away for a moment
        ok, since = False, None
        while not ok and time.monotonic() - start < timeout:
            since = (since or time.monotonic()) if self.client() == want else None
            ok = since is not None and time.monotonic() - since >= 2
            time.sleep(0.2)
        seconds = (since or time.monotonic()) - start
        self.check(
            f"{step}: the client has {', '.join(sorted(want))}",
            ok,
            f"{sorted(self.client())} after {seconds:.0f} s",
        )

    def stays(self, step: str, want: set[str], seconds: float) -> None:
        """Every sample, about two a second"""
        seen = {frozenset(want)}
        end = time.monotonic() + seconds
        while time.monotonic() < end:
            seen.add(frozenset(self.client()))
            time.sleep(0.5)
        self.check(
            f"{step}: no change for {seconds:.0f} s",
            len(seen) == 1,
            [sorted(s) for s in seen],
        )

    def gap(self, step: str, want: set[str], never=frozenset()) -> float:
        """The longest time in the 75 s after a join that one of these was missing: the player
        soon goes to another node, and the client starts over with it"""
        longest, since, seen = 0.0, None, set()
        end = time.monotonic() + 75
        while (now := time.monotonic()) < end:
            has = self.client()
            seen |= has
            if want <= has:
                since = None
            else:
                since = since or now
                longest = max(longest, now - since + 0.25)
            time.sleep(0.2)
        if never:
            self.check(f"{step}: never {', '.join(never)}", not seen & never, seen)
        return longest

    def indexed(self, step: str, want: set[str], timeout: float = 60) -> None:
        ok = cs.wait(lambda: self.index() == want, timeout, 0.5)
        self.check(
            f"{step}: the WA's index has {', '.join(sorted(want))}",
            ok,
            sorted(self.index()),
        )

    def move(self, z: float) -> None:
        """Ship, in the line of the room and the shaft"""
        ship = IDS["Ship"]
        query = f"/grid-move?entityId={ship}&x={ROOM[0]}&y={ROOM[1]}&z={z}"
        node = self.rig.held()[ship]
        answer = self.bench.cluster.node(node, query, "POST")
        if not answer.get("moved"):
            raise RuntimeError(f"Ship did not move: {answer}")

    def carve(self) -> None:
        """The room, 64 m wide, and the shaft from it, 32 m wide, to the border at -Z"""
        cubes = [
            (224 + x * CUT, 224 + y * CUT, 224 + z * CUT)
            for x in range(2)
            for y in range(2)
            for z in range(2)
        ]
        cubes += [(240, 240, z) for z in range(0, 224, CUT)]
        for x, y, z in cubes:
            query = f"/voxel-test-write?storage=RockShip&x={x}&y={y}&z={z}&size={CUT}&content=0"
            self.bench.cluster.node(N1, query, "POST")

    def run(self) -> None:
        # The writer takes the grids of its first second, a node may get its units later: again
        # with a fresh world then
        for _ in range(5):
            self.fresh()
            install(self.bench, OLD, write_pack=True)
            install_pack(self.bench, None)
            before = len(log_lines(self.bench, N1, "Grid pack written"))
            self.start()
            wrote = cs.wait(
                lambda: log_lines(self.bench, N1, "Grid pack written")[before:], 180, 1
            )
            if wrote and "3 shapes" in wrote[-1]:
                break
            self.stop()
        self.check(
            "pack: written with every grid",
            wrote and "3 shapes" in wrote[-1],
            wrote and wrote[-1][-150:],
        )
        self.stop()
        packs = data(self.bench, N1) / "Storage" / "Impostors" / "GridPack"
        source = next(packs.iterdir())
        shutil.copytree(source, self.bench.dir / "pack")

        # The writer closed the grids that came after its first second: a fresh world again
        self.fresh()
        install(self.bench, OLD)
        install_pack(self.bench, self.bench.dir / "pack")

        self.start()
        self.join()
        self.shows("before, 1.1.7", set(IDS), 180)
        usual = self.gap("before, 1.1.7", {"Open", "Ship"})
        self.indexed("before, 1.1.7", set(IDS))
        self.carve()
        time.sleep(10)
        self.stop()

        install(self.bench, NEW)
        self.start()
        self.join()
        for process in cr.PROCESSES:
            pin = log_lines(self.bench, process, "Impostors pin: release")
            ids = re.search(r"grid pack (\w+)", pin[-1]) if pin else None
            self.check(
                f"update: {process} runs the new version with the pack",
                ids and f"release {RELEASE}," in pin[-1] and int(ids.group(1), 16),
                pin and pin[-1][-120:],
            )
        want = {"Open", "Ship"}
        self.shows("update", want, 180)
        gap = self.gap("update", want, never={"Buried"})
        self.check(
            "update: the gap at the player's node change is no longer than usual",
            gap <= usual + 3,
            f"{gap:.1f} s, {usual:.1f} s with 1.1.7",
        )
        self.indexed("update", want)

        player = _client_node(self.bench)
        other = N2 if player == N1 else N1
        for step, node in (
            ("nodes, apart", other),
            ("nodes, together", player),
            ("nodes, apart again", other),
        ):
            for name in ("Buried", "Open"):
                _move_unit(self.bench, IDS[name], node)
            self.stays(f"{step} (player {player}, grids {node})", want, 45)
            self.indexed(step, want)

        # The other node has no players and ticks at a few Hz, everything takes longer there
        for node, name, timeout in (
            (player, "the player's node", 75),
            (other, "a node without players", 300),
        ):
            _move_unit(self.bench, IDS["Ship"], node)
            self.move(ROOM[2])
            self.shows(f"ship on {name}, in the room", {"Open"}, timeout)
            self.indexed(f"ship on {name}, in the room", {"Open"}, 150)
            _move_unit(self.bench, IDS["Ship"], other if node == player else player)
            self.stays(f"ship from {name}, node change in the room", {"Open"}, 40)
            _move_unit(self.bench, IDS["Ship"], node)
            self.move(OUT[2])
            self.shows(f"ship on {name}, out", want, timeout)
            self.indexed(f"ship on {name}, out", want, 150)
        _move_unit(self.bench, IDS["Ship"], player)
        self.hover(player)

    def hover(self, node: str) -> None:
        def switches() -> list[str]:
            pattern = rf"Impostor shown again: id={IDS['Ship']}"
            return log_lines(self.bench, node, pattern)

        # Longer in the open than RecheckSeconds first: it was then not checked for 10 minutes
        time.sleep(70)
        self.move(ROOM[2])
        self.shows("ship after a long stay outside, in the room", {"Open"}, 75)
        z = ROOM[2]
        before = len(switches())
        while len(switches()) == before and z > -400:
            z -= 12
            self.move(z)
            time.sleep(8)
        self.check("hover: found the limit", len(switches()) > before, f"z={z}")
        self.shows("hover, just out", {"Open", "Ship"})
        start = len(
            log_lines(
                self.bench, node, rf"Impostor (hidden|shown again): id={IDS['Ship']}"
            )
        )
        deep = 0
        for i in range(16):
            self.move(z + (24 if i % 2 == 0 else 0))
            for _ in range(12):
                deep += "Ship" not in self.client()
                time.sleep(0.5)
        flips = log_lines(
            self.bench, node, rf"Impostor (hidden|shown again): id={IDS['Ship']}"
        )
        flips = flips[start:]
        self.check(
            "hover: up and down for 100 s, the impostor stays",
            not flips and not deep,
            f"{len(flips)} switches on the node, missing in {deep} of 192 samples",
        )


def main() -> None:
    results = cs.HOST.results / time.strftime("impostors-buried-%Y%m%d-%H%M%S")
    results.mkdir(parents=True, exist_ok=True)
    bench = Bench(
        "IMPOSTORS-CLUSTER-BURIED",
        "Buried grids have no impostor across a cluster",
        "1",
        results_root=results,
        regular_nodes=2,
        world_template=template(results),
    )
    started = time.time()
    try:
        bench.cluster.kill()
        bench.cluster.prepare(wipe=True)
        cs.PROCESSES = cr.PROCESSES
        stats_file = cs.stage(bench)
        env = bench.cluster.config.node_env_by_id
        for process in cr.PROCESSES:
            env[process] = {
                **env.get(process, {}),
                "IMPOSTORS_CLUSTER_INDEX_SAVE_SECONDS": "1",
                "IMPOSTORS_CLUSTER_RECONCILE_SECONDS": "1",
                "IMPOSTORS_CLUSTER_ORPHAN_SECONDS": "5",
            }
        Test(bench, stats_file).run()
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
