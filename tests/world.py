"""The test world: the game's Empty World with the test player, the Impostors
mod under its stand-in Workshop id and a few grids at known distances from
HOME, where the player waits."""

from __future__ import annotations

import re
import shutil
from dataclasses import dataclass
from pathlib import Path

import rig

PLAYER = 144115188075870001

HOME = (0.0, 0.0, 0.0)

# Sync distance and view distance of the test world, meters
SYNC_M = 3000
VIEW_M = 15000

SETTINGS = {
    "GameMode": "Creative",
    "OnlineMode": "PUBLIC",
    "MaxPlayers": "8",
    "EnableRespawnShips": "false",
    "EnableSpaceSuitRespawn": "true",
    "TrashRemovalEnabled": "false",
    "EnableCopyPaste": "true",
    "BlockLimitsEnabled": "NONE",
    "EnableResearch": "false",
    "AutoSaveInMinutes": "0",
    "ExperimentalMode": "true",
    "EnableSunRotation": "false",
    "EnableEncounters": "false",
    "GlobalEncounterCap": "0",
    "CargoShipsEnabled": "false",
    "EnableContainerDrops": "false",
    "EnableDrones": "false",
    "EnablePlanetaryEncounters": "false",
    "ProceduralDensity": "0",
    "SyncDistance": str(SYNC_M),
    "ViewDistance": str(VIEW_M),
}

# Hues of ColorMaskHSV (x). Painted with saturation 0.5 and value 0.9 (offsets -0.3 and
# +0.45, see MyColorPickerConstants), bright enough to tell apart on a screenshot.
RED, GREEN, BLUE, YELLOW = 0.0, 0.33, 0.6, 0.15


@dataclass
class Grid:
    name: str
    entity_id: int
    position: tuple[float, float, float]
    size: tuple[int, int, int]
    static: bool
    hue: float
    grid_size: str = "Large"
    forward: tuple[float, float, float] = (0, 0, -1)
    up: tuple[float, float, float] = (0, 1, 0)
    # A wider box around the lowest blocks, like the base of a space elevator
    foot: tuple[int, int, int] | None = None


# Near replicates normally, the others are beyond the sync distance
NEAR = Grid("Near", 120000000000000001, (1500.0, 0.0, 0.0), (4, 3, 6), False, YELLOW)
SHIP = Grid("Ship", 120000000000000002, (0.0, 0.0, -5000.0), (6, 4, 14), False, RED)
STATION = Grid(
    "Station", 120000000000000003, (8000.0, 0.0, 0.0), (60, 16, 40), True, BLUE
)
FAR = Grid("Far", 120000000000000004, (0.0, 2000.0, 12000.0), (10, 8, 24), True, GREEN)
GRIDS = (NEAR, SHIP, STATION, FAR)


@dataclass
class Asteroid:
    name: str
    entity_id: int
    # Its min corner, the voxel map's PositionLeftBottomCorner
    position: tuple[float, float, float]
    file: str
    # Voxels (meters) on a side of its storage: 512 for the Asteroid512-* maps
    size: int = 512

    @property
    def center(self):
        return tuple(c + self.size / 2 for c in self.position)


# Safe zone checks (SE-660): grids 26.9 m in radius, 3 to 8 pixels across from HOME.
# Shielded sits inside Zone, Behind is seen through it, Open is as far as Shielded with nothing
# in between.
SHIELDED = Grid(
    "Shielded", 120000000000000011, (0.0, -9000.0, 0.0), (12, 8, 16), True, YELLOW
)
BEHIND = Grid(
    "Behind", 120000000000000012, (0.0, -12000.0, 0.0), (12, 8, 16), True, YELLOW
)
OPEN = Grid(
    "Open", 120000000000000013, (6000.0, -6000.0, 3000.0), (12, 8, 16), True, YELLOW
)
ZONE_GRIDS = (SHIELDED, BEHIND, OPEN)


@dataclass
class SafeZone:
    name: str
    entity_id: int
    position: tuple[float, float, float]
    # The radius of a sphere, or the size of a box
    radius: float = 0.0
    size: tuple[float, float, float] | None = None
    color: tuple[float, float, float] = (0.53, 0.81, 0.92)
    enabled: bool = True


ZONE = SafeZone("Zone", 140000000000000001, (0.0, -9000.0, 0.0), radius=500)
BOX_ZONE = SafeZone(
    "BoxZone",
    140000000000000002,
    (-6000.0, 6000.0, 0.0),
    size=(600, 300, 400),
    color=(0.3, 0.9, 0.3),
)
OFF_ZONE = SafeZone(
    "OffZone", 140000000000000003, (6000.0, 6000.0, 0.0), radius=400, enabled=False
)
ZONES = (ZONE, BOX_ZONE, OFF_ZONE)

# Saved asteroids replicate to about ViewDistance/sqrt(3) = 8.66 km per axis
ROCK_FAR = Asteroid(
    "RockFar", 130000000000000001, (-11256.0, -256.0, -256.0), "Asteroid512-001.vx2"
)
ROCK_NEAR = Asteroid(
    "RockNear", 130000000000000002, (-4256.0, -256.0, 3000.0), "Asteroid512-013.vx2"
)
ASTEROIDS = (ROCK_FAR, ROCK_NEAR)
VOXEL_MAPS = rig.DS64.parent / "Content" / "VoxelMaps"


def _vec(tag: str, v) -> str:
    return f'<{tag} x="{v[0]}" y="{v[1]}" z="{v[2]}" />'


def _grid_xml(g: Grid) -> str:
    """A hollow box of armor blocks, two tones so the shape reads at a distance"""
    armor = "LargeBlockArmorBlock" if g.grid_size == "Large" else "SmallBlockArmorBlock"
    sx, sy, sz = g.size
    fx, fy, fz = g.foot or (0, 0, 0)
    blocks = []
    for x in range(min(0, (sx - fx) // 2), max(sx, (sx + fx) // 2)):
        for y in range(sy):
            for z in range(min(0, (sz - fz) // 2), max(sz, (sz + fz) // 2)):
                # From the middle of the box this height belongs to
                wx, wz = (fx, fz) if y < fy else (sx, sz)
                x0, z0 = x - (sx - wx) // 2, z - (sz - wz) // 2
                if not (0 <= x0 < wx and 0 <= z0 < wz):
                    continue
                if 0 < x0 < wx - 1 and 0 < y < sy - 1 and 0 < z0 < wz - 1:
                    if y != fy - 1:
                        continue
                # A darker band across the middle
                value = 0.15 if abs(z - sz // 2) <= 1 else 0.45
                blocks.append(
                    '<MyObjectBuilder_CubeBlock xsi:type="MyObjectBuilder_CubeBlock">'
                    f"<SubtypeName>{armor}</SubtypeName>{_vec('Min', (x, y, z))}"
                    f'<ColorMaskHSV x="{g.hue}" y="-0.3" z="{value}" />'
                    "</MyObjectBuilder_CubeBlock>"
                )
    return (
        '<MyObjectBuilder_EntityBase xsi:type="MyObjectBuilder_CubeGrid">'
        f"<SubtypeName /><EntityId>{g.entity_id}</EntityId>"
        "<PersistentFlags>CastShadows InScene</PersistentFlags>"
        "<PositionAndOrientation>"
        + _vec("Position", g.position)
        + _vec("Forward", g.forward)
        + _vec("Up", g.up)
        + "</PositionAndOrientation>"
        f"<GridSizeEnum>{g.grid_size}</GridSizeEnum>"
        f"<CubeBlocks>{''.join(blocks)}</CubeBlocks>"
        f"<IsStatic>{'true' if g.static else 'false'}</IsStatic>"
        f"<IsUnsupportedStation>{'true' if g.static else 'false'}</IsUnsupportedStation>"
        f"<DisplayName>{g.name}</DisplayName>"
        "<DestructibleBlocks>true</DestructibleBlocks>"
        "</MyObjectBuilder_EntityBase>"
    )


def _asteroid_xml(a: Asteroid) -> str:
    return (
        '<MyObjectBuilder_EntityBase xsi:type="MyObjectBuilder_VoxelMap">'
        f"<SubtypeName /><EntityId>{a.entity_id}</EntityId>"
        "<PersistentFlags>CastShadows InScene</PersistentFlags>"
        "<PositionAndOrientation>"
        + _vec("Position", a.position)
        + _vec("Forward", (0, 0, -1))
        + _vec("Up", (0, 1, 0))
        + "</PositionAndOrientation>"
        f"<StorageName>{a.name}</StorageName><MutableStorage>true</MutableStorage>"
        "</MyObjectBuilder_EntityBase>"
    )


def zone_xml(z: SafeZone) -> str:
    """An admin safe zone, as the admin menu makes them"""
    shape = (
        # Size is a Vector3, its parts are elements
        "<Size>"
        + "".join(f"<{a}>{v}</{a}>" for a, v in zip("XYZ", z.size))
        + "</Size><Shape>Box</Shape>"
        if z.size
        else f"<Radius>{z.radius}</Radius><Shape>Sphere</Shape>"
    )
    return (
        '<MyObjectBuilder_EntityBase xsi:type="MyObjectBuilder_SafeZone">'
        "<SubtypeName /><PositionAndOrientation>"
        + _vec("Position", z.position)
        + _vec("Forward", (0, 0, -1))
        + _vec("Up", (0, 1, 0))
        + "</PositionAndOrientation>"
        f"<EntityId>{z.entity_id}</EntityId>"
        "<PersistentFlags>InScene</PersistentFlags>"
        f"<DisplayName>{z.name}</DisplayName>"
        f"<Enabled>{'true' if z.enabled else 'false'}</Enabled>"
        "<AccessTypePlayers>Blacklist</AccessTypePlayers>"
        "<AccessTypeFactions>Blacklist</AccessTypeFactions>"
        "<AccessTypeGrids>Blacklist</AccessTypeGrids>"
        "<AccessTypeFloatingObjects>Blacklist</AccessTypeFloatingObjects>"
        f"{shape}<IsVisible>true</IsVisible>"
        + _vec("ModelColor", z.color)
        + "<Texture>SafeZone_Texture_Default</Texture>"
        "</MyObjectBuilder_EntityBase>"
    )


def _insert(text: str, tag: str, content: str) -> str:
    """Puts content at the start of the first <tag> element, opening an empty
    <tag /> if need be"""
    if f"<{tag}>" in text:
        return text.replace(f"<{tag}>", f"<{tag}>{content}", 1)
    new, count = re.subn(rf"<{tag}\s*/>", f"<{tag}>{content}</{tag}>", text, count=1)
    assert count == 1, tag
    return new


def _set(text: str, name: str, value: str) -> str:
    new, count = re.subn(
        rf"<{name}>[^<]*</{name}>|<{name}\s*/>", f"<{name}>{value}</{name}>", text
    )
    if count:
        return new
    return text.replace("</Settings>", f"<{name}>{value}</{name}></Settings>", 1)


def _mods_xml() -> str:
    return "".join(
        f'<ModItem FriendlyName="{name}">'
        f"<Name>{mod_id}.sbm</Name><PublishedFileId>{mod_id}</PublishedFileId>"
        "<PublishedServiceName>Steam</PublishedServiceName>"
        "</ModItem>"
        for mod_id, name in [(rig.MOD_ID, "Impostors")]
        + [(i, str(i)) for i in rig.EXTRA_MODS]
    )


def prepare(
    world: Path,
    steam_id: int,
    name: str,
    grids=GRIDS,
    asteroids=ASTEROIDS,
    mod: bool = True,
    zones=(),
) -> None:
    """A fresh copy of the Empty World with the player, the grids, the asteroids,
    the safe zones and the mod unless mod is False"""
    if world.exists():
        shutil.rmtree(world)
    shutil.copytree(rig.EMPTY_WORLD, world)
    (world / "SANDBOX_0_0_0_.sbsB5").unlink(missing_ok=True)
    (world / "Sandbox.sbcB5").unlink(missing_ok=True)

    sector = world / "SANDBOX_0_0_0_.sbs"
    text = sector.read_text(encoding="utf-8")
    objects = (
        "".join(_grid_xml(g) for g in grids)
        + "".join(_asteroid_xml(a) for a in asteroids)
        + "".join(zone_xml(z) for z in zones)
    )
    text = _insert(text, "SectorObjects", objects)
    sector.write_text(text, encoding="utf-8")
    for a in asteroids:
        shutil.copy(VOXEL_MAPS / a.file, world / f"{a.name}.vx2")

    for file in ("Sandbox.sbc", "Sandbox_config.sbc"):
        path = world / file
        text = path.read_text(encoding="utf-8")
        for key, value in SETTINGS.items():
            text = _set(text, key, value)
        # The server takes the mods from Sandbox_config.sbc, the clients from Sandbox.sbc
        if mod:
            text = _insert(text, "Mods", _mods_xml())
        if file == "Sandbox.sbc":
            text = _insert(
                text,
                "Identities",
                "<MyObjectBuilder_Identity>"
                f"<IdentityId>{PLAYER}</IdentityId><DisplayName>{name}</DisplayName>"
                "<CharacterEntityId>0</CharacterEntityId>"
                "<BlockLimitModifier>0</BlockLimitModifier>"
                "</MyObjectBuilder_Identity>",
            )
            text, count = re.subn(
                r"<AllPlayersData>(\s*)<dictionary>",
                lambda m: "<AllPlayersData><dictionary>"
                '<item><Key xsi:type="PlayerId">'
                f"<ClientId>{steam_id}</ClientId><SerialId>0</SerialId></Key>"
                '<Value xsi:type="MyObjectBuilder_Player">'
                f"<DisplayName>{name}</DisplayName><IdentityId>{PLAYER}</IdentityId>"
                "<Connected>false</Connected></Value></item>",
                text,
                count=1,
            )
            assert count == 1, "AllPlayersData"
        path.write_text(text, encoding="utf-8")
