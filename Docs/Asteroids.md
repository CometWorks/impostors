# Asteroid impostors

Saved and edited asteroids beyond the range the game replicates them to. That range is
`ViewDistance/√3` per axis around the player (8.7 km at the default 15 km view distance), so
past it players see no rock where a mined or saved asteroid is.

The two sheets below compare real asteroids with their impostors, ambient occlusion off.
Each row is a distance, from close up to where the default `MinPixels` drops the impostor.
Each column pair is a view from one of the 8 cube corners, with the angle to the sun on top:
the real asteroid on the left, its impostor on the right. The impostor is shot three radii
to the side of the real one, since the game can't hide a real asteroid. Every impostor cell
names its level of detail. Where the real cell is empty, the game no longer draws that
asteroid. Rendered at 2560x1440 with `tests/compare.py`.

**512 m asteroid** (`Asteroid512-008`), 800 m to 227 km. The game stops drawing it past
about 50 km.

![512 m asteroid, real and impostor from 8 directions, 800 m to 227 km](images/asteroid-512.jpg)

**256 m asteroid** (`Asteroid256-011`), 400 m to 113 km. The game stops drawing it past about
30 km.

![256 m asteroid, real and impostor from 8 directions, 400 m to 113 km](images/asteroid-256.jpg)

## What gets one

- Asteroids the clients don't have by themselves: saved ones and the ones somebody edited.
  Planets get none; the game draws them from afar.
- Procedural asteroids nobody touched, beyond the view distance (`ProceduralAsteroids`, on
  by default). Every client generates those within its view distance itself and draws them,
  but farther away they exist nowhere, so a world without saved asteroids showed none
  there. The server finds them from the world's procedural seed and builds their impostors
  in the background, the largest on screen first; no asteroid pack is needed for them.
  Within the view distance the client's own asteroid takes over, as a replicated one does.
- The client picks each asteroid's level by its own view. The server sends it the levels an
  asteroid's on-screen size may use, the coarsest of every asteroid first, so a field shows
  at once and sharpens over `ShapeBytesPerSecond`; level 64 only once one is near. The
  client's disk cache keeps them for the next join.
- Like grids, only those within `MaxDistance` and at least `MinPixels` across on screen. See
  [Configuration](Configuration.md).

## What it looks like

The server reads the voxel storage at a coarse voxel level of detail and fills one cell per
voxel above the iso level. The color comes from the material's mined ore (stone, iron, ice and
the rest).

- Quads are shaded with a smoothed surface normal, which follows the voxels' surface: each
  face takes the slope of the rock at its center (`AsteroidSmoothNormals`, on by default).
  Shaded by their faces alone, the voxel stairs would turn an asteroid seen along an axis into
  one flat color. With the option off, the normals follow the impostor's own cells, as before
  SE-710: the coarse levels then look like lit blocks, which shows in an asteroid ring, where
  the quad budget gives most asteroids a coarse level.
- Small impostors are dimmed by the mod, down to 0.82 times as bright under 13 pixels in
  radius on a 1080p screen: real asteroids look darker than their lit impostors at that size.
- `AsteroidOcclusion` (on by default) bakes ambient occlusion into the colors, which darkens
  pits and crevices. Against the real asteroids it helped at some distances and hurt at
  others, and it doubles the build time.

The same asteroids with three columns per direction: the real asteroid, the impostor without
ambient occlusion and the impostor with it.

**512 m asteroid**, 800 m to 227 km:

![512 m asteroid: real, impostor without and with ambient occlusion](images/asteroid-512-occlusion.jpg)

**256 m asteroid**, 400 m to 113 km:

![256 m asteroid: real, impostor without and with ambient occlusion](images/asteroid-256-occlusion.jpg)

## Levels of detail

| Level | Quads, 512 m | Quads, 256 m | Built from |
|---|---|---|---|
| 64 | 14858 | 14555 | voxels |
| 32 | 3635 | 3416 | voxels |
| 16 | 513 | 796 | voxels two levels finer, pooled |
| 8 | 192 | 170 | voxels two levels finer, pooled |
| 4 | 38 | 38 | level 8 |
| 2 | 6 | 6 | level 8 |

Counts with ambient occlusion off; with it on they are about 3% higher. Each quad is 10
bytes, so level 64 is about 150 KB. The server sends one level per impostor
and player, about one cell per 2.5 pixels of the impostor's size on a 1080p screen. When a
player's impostors would be over `MaxQuadsPerFrame` together, as above an asteroid ring, all
of them get coarser levels. A client with the world's asteroid pack picks the asteroids'
levels itself: only those in its view count, and the budget goes one level at a time to
those whose cells look largest for the quads (see
[Design](Design.md#client-picked-levels-se-971)).

A zoomed view, like the rifle's iron sight or a camera or telescope mod, shows impostors
larger than that estimate. The mod tells the server, which sends finer levels for the
impostors inside the view within a fraction of a second and lets them stay for 30 seconds
after the zoom. See [Zoomed views](Zoom.md).

- Levels 8 and 16 pool voxels two levels finer: a cell is filled when at least 30% of its
  voxels are. The game's own coarse voxels are point samples of the rock that miss its thin
  parts: read directly, level 8 looked half as large as level 16, and level 16 covered 0.71
  of the real asteroid's area (median over 101 asteroids of the Seed 2 ring, SE-722). A
  threshold of half left them at 0.81 and 0.93: the cells along the silhouette hold the
  thin rim of the rock. Pooled at 30%, levels 8, 16, 32 and 64 cover 1.00, 1.01, 0.99 and
  1.00 of it (`tests/asteroid_levels.py`). Their light per covered pixel was the real
  one's all along, the darker look of level 16 was the missing area. A rock that is small
  for its voxel storage gets at least 6 cells across level 8.
- Levels 4 and 2 are downsampled from 8, a cell filled when half of its 8 children are, or
  any of them if the rock would vanish. They are for the far ones that cover a few pixels:
  an asteroid ring shows hundreds at once, and level 16 costs 15 times the quads of level 8.

## Build time

One build of each asteroid on sirius (AMD Ryzen 7 9800X3D), from the `Impostor build:` log
lines (`tests/build_times.py`). Milliseconds of wall clock and CPU time on the background
thread that builds it; they are the same, a build doesn't wait on anything.

| Level | 512 m | 512 m, occlusion | 256 m | 256 m, occlusion |
|---|---:|---:|---:|---:|
| 64 | 35.1 | 70.4 | 35.0 | 71.5 |
| 32 | 3.7 | 9.2 | 3.0 | 7.3 |
| 16 | 0.5 | 0.9 | 0.9 | 1.2 |
| 8 | 5.8 | 3.1 | 5.2 | 1.9 |
| 4 | 0.3 | 0.2 | 0.3 | 0.3 |
| 2 | 0.0 | 0.0 | 0.0 | 0.0 |
| All | 45.8 | 84.2 | 44.9 | 82.5 |

Level 64 reads the storage voxel by voxel and makes most of the quads, so it takes most of
the time; ambient occlusion doubles it. Levels 8 and 16 read voxels two levels finer and
pool them; the table is from before SE-722, when level 16 read its own voxels: pooling them
made the builds of `tests/asteroid_normals.py`'s rock about 15% slower. The snapshot on the game thread (the material colors) took 1.2 to 1.5 ms.

## Rebuilds

Mining, a blast or any other storage edit rebuilds the impostor, at most every
`RebuildSeconds` (60). Asteroids don't move, so they need no state updates.

More detail: [Design](Design.md#asteroids-se-383).
