# Impostors: design

Far view for Space Engineers 1 multiplayer. Players see nothing beyond the sync distance
(3 km by default): the server doesn't replicate grids that far, and edited asteroids only to
about `ViewDistance/√3`. Impostors fill that gap with coarse models of far grids and asteroids,
out to the view distance.

For what they look like, with screenshots, see [Grids](Grids.md) and
[Asteroids](Asteroids.md). This page is about how it works inside.

Tickets: SE-381 (shared design), SE-382 (grids), SE-383 (asteroids) in Vikunja. This document
replaces the 2026-10-15 draft (`plans/se1-0199-far-view/PLAN.md`, attached to SE-381) where
the two disagree.

## Decisions (Viktor, 2026-10-23)

- One repository, `viktor-ferenczi/impostors`: server plugin (Magnetar), client plugin
  (Pulsar), shared code, and the Impostors mod.
- The mod draws the impostors on vanilla clients connected to a server running the plugin.
  Players need no plugin.
- The client plugin is the server part (for lobby hosts and offline games) plus the mod's
  renderer.
- Cluster compatible.

## What the client can draw

A mod can't show a texture made at runtime: `MyRenderProxy` isn't on the mod whitelist and
transparent materials come from `.sbc` files. What it can do is add billboards every frame
(`MyTransparentGeometry.AddBillboardOriented`, the whole `VRage.Game` namespace is
whitelisted). So an impostor is not a sprite but a small model made of flat colored quads.

Billboard facts this design depends on (decompiled game 1.210):

- No distance culling, and the projection has no far plane: billboards at 50 km draw fine,
  vertices are made camera relative in double precision.
- 32768 billboards per frame for everything, vanilla effects included. The overflow is
  dropped silently, the last blend types first (see [Billboard limit](#billboard-limit-se-664)).
  The renderer caps itself at `MaxQuadsPerFrame` quads (16384 by default), which the server
  sends with its Welcome. It counts only the impostors in the camera's frustum, the largest
  on screen first (towards the screen's edge they count less), and skips one that doesn't
  fit while smaller ones still may.
- Billboards are depth tested against the scene but never write depth. The `Standard` blend
  is weighted blended OIT, so overlapping opaque quads mix and look see-through. The `LDR`
  blend draws in submission order with premultiplied alpha after tone mapping. Impostors use
  `LDR`, cull back faces and draw their quads back to front. That puts them over thruster
  flames and transparent LCDs, which the client plugin fixes (see
  [Flames and transparent LCDs in front](#flames-and-transparent-lcds-in-front-se-1541)).
- Billboards are unlit, so the renderer shades each face from the sun direction
  (`MyVisualScriptLogicProvider.GetSunDirection`, which points towards the sun).
- `Draw` of a mod's session component runs once per update (60 Hz) and its billboards live
  for that one frame.

## Impostor shapes

The server rasterizes the content into a cell grid in the impostor's own frame: each cell is
filled or empty and has an average color. The surface faces of the filled cells are merged
greedily into rectangles of one color, so a flat painted side is a single quad.

- Levels of detail: 2, 4, 8, 16, 32 and 64 cells along the longest axis, fewer for grids
  where that would split blocks. A level stops being built once its cells are as small as
  the content's own resolution (a block for grids). Levels 2 and 4 are for the many far
  ones that cover a few pixels, where only the color is left to see: an asteroid ring
  shows hundreds at once.
- A grid's levels under 16 are downsampled from 16, a cell filled when 2 of its 8
  children are, with their average color: built from the blocks again, level 8 lost most
  of the detail (a 18k block ship: 104 quads against 246 at 16).
- Faces of sloped armor (Slope, Corner and Round blocks) are shaded with the smoothed
  surface normal, like asteroids: as cube faces their stair steps alternate between lit
  and dark, and the whole grid came out brighter or darker than the real one depending on
  the angle.
- A grid's cells are a whole number of its main grid's blocks and sit on that grid's block
  lattice, so its finest level is block for block, and the cells sticking out are shared by
  both sides. A block fills the cells whose centers it contains, or the one holding its own
  center (smaller blocks of subgrids). Cells of other sizes cut blocks into uneven parts,
  which showed as stripes and a shape shifted and grown by up to a cell.
- The server sends one level per impostor and player, picked from the on-screen size on a
  1080p screen with a 70° field of view: about one cell per 2.5 pixels. Grids keep level
  16 down to half that size, as their coarser levels lose the shape fast. A zoomed view
  gets finer levels inside it, see "Zoomed views" below.
- The levels of a player's impostors together stay within `MaxQuadsPerFrame`, counting half
  of each shape's quads as facing the camera. While the player zooms only those in the
  zoomed view count; otherwise the server doesn't know the view direction and counts all. When the picks are over it, the server picks
  them all again as if the screen were smaller, so the near ones lose detail instead of the
  client dropping the far ones. Above the Octahedron asteroid ring (SE-666) the few
  asteroids just outside the replication range took level 32, about 3600 quads each, and
  the client drew 4 of 137 impostors.
- Encoding (`Protocol.cs`): a 19 byte header (level, cell size, origin) and 10 bytes per quad
  (face, min cell, width, height, RGB565 color, normal).
- Each quad carries the normal it is shaded with, octahedral with 6 bits per coordinate
  (within 4°). Grids use the face's own normal. Curved surfaces can use a smoothed one, the
  gradient of the occupancy blurred by a Gaussian (σ = 1.5 cells): seen along an axis, a
  stair-stepped surface shows only faces of one direction and would shade as one flat color.
  Quads merge only when color and normal both match.
- Only faces towards empty space reachable from outside are emitted (a flood fill from the
  volume's border): enclosed pockets, like caves or the rooms of a hollow grid, are never
  seen, and drawn they would cost quads and break the back to front order. Smoothed surfaces
  merge into quads of at most 4 cells for the same reason: a large quad deep in a crater
  could sort in front of the rock before it.
- Shapes can bake ambient occlusion into their colors: 32 rays over the hemisphere around each
  surface cell's smoothed normal, reaching a fifth of the shape's size, darken the cell by the
  cosine weighted share they find blocked. It stands in for the shadows and baked occlusion that
  darken pits and crevices in the game's own rendering, view independently. On a 128 cell
  cratered sphere it darkens the craters by about 12% against the open surface and doubles the
  meshing time (230 ms instead of 115 ms, background thread).
- Normal precision trades speckle against quads. On a bumpy voxel sphere, 16° steps (the
  first version, 4 bits and a coarser estimate) left 19% of neighboring quads with a visible
  shade jump; 6 bits leave 0.3% at 50% more quads than that version, 8 bits none at 80% more.
- The version of a shape is a hash of the encoded shapes, so a rebuild that changes nothing
  sends nothing.

Colors: every block takes its paint color (`ColorMaskHSV` the way the color picker converts
it), since block models are painted over most of their surface. Windows are dark. For
asteroids, see the SE-383 section.

## Server

`ImpostorService` (in `Shared`) runs where the world is simulated: on the dedicated server,
or with the client plugin on a lobby host and in an offline game. The mod can't run it.

Every entity is real where the world is simulated, but the game draws only those within
its camera's far plane, which `MySector.LoadData` sets to the view distance (50 km at most)
offline and to the sync distance on a lobby host. The voxel clipmaps stop there too
(`MyRenderVoxelActor`). So the client plugin's service serves the local player as well
(SE-668): offline the far grids and asteroids (an asteroid ring 135 to 231 km away showed
nothing at all before), and on a lobby host everything beyond the sync distance, as the
players who joined get it.

- The local player is a viewer of its own. Its renderer and the service exchange the same
  messages, Hello and View included, as byte arrays in the same process, in the order they
  are sent, so the picking, the levels, the zoom and the shape store work the same without
  mod networking.
- The renderer is the mod's, as on a server (SE-670). The plugin loads the mod from its
  `ImpostorsMod` asset (`ImpostorsMod/Mod` of its sources, see `ImpostorsClient.xml`) when
  the world doesn't list it, the way Pulsar loads client mods: its scripts after those of
  the world's mods (`MyScriptManager.LoadData`) and its definitions with theirs
  (`MyDefinitionManager.LoadData`). It never goes into the world's mod list, so a save
  doesn't get it. The mod's renderer can't see the plugin, so the two talk through mod
  messages (`ImpostorRenderer.ToLocalServerMessage` and `FromLocalServerMessage`).
- The plugin's own copy of the renderer draws for the local player only when the mod's
  can't: Pulsar gave the plugin no asset folder, the mod's scripts didn't compile, or the
  world lists an older Impostors mod without those messages (told by the text of its
  `ImpostorRenderer.cs`). It talks to the service through delegates
  (`ImpostorService.LocalClient`, `ImpostorRenderer.ToLocalServer`).
- Its eye is the camera, not the controlled entity, and it gets no impostor for an entry
  whose AABB reaches into the far plane's sphere, where the game draws the real one. Its
  renderer shows every impostor it gets, as every entity exists locally.
- Its shapes don't wait for the shape credit, there is no network to protect.
- A player with only the mod gets nothing on a server, without the plugin nothing runs the
  service there and nothing answers the mod's Hello.

Every second it:

1. Scans the sources. Each source adds, updates and removes its entries (an id, a world
   matrix, a velocity, a world AABB and a cheap content signature).
2. For each player whose client said hello, picks the candidates: not within the
   replication cube (half side `SyncDistance - ReplicationMargin` around where the game
   replicates to the player, see "Moving views") unless held there (see "Streaming in"),
   within the view distance, at least
   `MinPixels` across on screen (3 by default, so nothing under 3x3 pixels; the size is
   that of the AABB's bounding sphere). The largest `MaxImpostorsPerPlayer` win.
3. Sends what changed for that player: removals, a state and a shape for new impostors or
   ones with a new version or level, and a state for moved ones. A level whose shape the
   client has already, from earlier in the session, costs a state only (see "Shape store").
   One in the client's disk cache costs 14 bytes of ShapeData and no credit (see "Disk
   cache").
   Shapes average `ShapeBytesPerSecond` per player: one goes out while the player has credit
   left, even if it is larger than that (an asteroid's finest level is about 150 KB), and the
   next ones wait until the following seconds have paid off the debt. New impostors don't
   wait, but while the player is in debt they get a level the client has or one of at most
   2 KB first. The states go first, then the shapes, small ones sharing a message up to 16 KB.
4. Lists the wanted entries that have no shapes yet, or whose content changed, and starts
   their background builds, a quarter of the cores at a time (2 to 4). Each finished build logs an `Impostor build:` line with
   the snapshot time on the game thread and the wall clock time, thread CPU time and quads
   of each level; `tests/build_times.py` turns server logs into a table.

Rebuilds: an entry whose signature changed is rebuilt at most every `RebuildSeconds` (60).
Changes the signature misses, like paint, are caught by rebuilding entries in view every
`RefreshSeconds` (600). Only entries some player is looking at are ever built.

Shape cache (SE-648): a build first hashes what it builds from, after the snapshot and before
the rasterizing: every cube's position (to a sixteenth of a block, summed over the cubes, as
the blocks come in no fixed order), size, color and slope flag for a grid; the voxel content
and materials of every level read, the material colors and the occlusion setting for an
asteroid; the shape itself for a safe zone. The hash also covers `DiskShapeCache.Algorithm`,
a number to bump whenever a change to the building gives other shapes for the same content.

- Content with the same hash as the entry's last build keeps its shapes: a refresh of an
  unpainted grid costs the snapshot only.
- Otherwise the build looks in the disk cache, one file per entity id with its newest build,
  in a subfolder named after the first 2 hex digits of the id (`01/012baf749a4ba168.shapes`),
  in `Storage/Impostors/Cache` of the server's data folder (the game's user data folder for
  the client plugin). Versions before SE-700 used `ImpostorsCache`, which the first start moves
  there, or leaves with a log hint to delete it when the new folder already exists. Files of the
  older flat layout move into their subfolders on start. The same hash gives the cached shapes; a restart builds only what changed. The
  version is the hash of the shapes as before, so an unchanged impostor keeps its version
  across a restart, and the clients' disk caches (see "Disk cache") keep working.
- Every new build replaces the file of its entity. An entity gone from the scan for a minute
  that no longer exists in the world loses its file (not at once: grids leave the scan while
  a world unloads, before they are closed).
- Retention (SE-711) runs on a background thread of lowest priority, about 2 minutes after
  the cache opened and then every `CacheSweepMinutes` (60), give or take a quarter. Files
  unused for `CacheDays` (30) or built more than `CacheBuildDays` (90) ago go, then the least
  recently used ones while the folder is over `CacheMegabytes` (1024). A sweep deletes at most
  200 files, 5 ms apart, each under the cache's lock on its own; with more to do the next
  one comes after a minute. A build that puts the cache over its cap brings the sweep
  forward instead of deleting files on the build thread. A file's write time is its build
  time; a read only notes the time in memory, and `uses.bin` keeps those times across
  restarts (saved after each sweep and every 10 minutes while they change). Without an
  entry there, a file counts as unused since its build. Measured offline with
  `tests/cache_retention.py` on 50000 files: an idle sweep takes about 1 ms of CPU, one that
  deletes 200 files about 7 ms of CPU (and a second of pauses) with no file reads, saving
  `uses.bin` about 10 ms and 0.8 MB of writes. Opening the cache scans the files as before,
  about 100 ms for 50000 files with a warm file system cache.
- Build slots (SE-678): the list of entries due for a build is made after the picks, once a
  second and after the picks of a zoomed view. Every tick applies the finished builds and
  starts the next listed ones in the slots they freed, so a cache hit or an asteroid build of
  a few ms doesn't wait for the next pick. A tick stops starting builds once its snapshots
  took 2 ms (a grid's can take 5 ms, an asteroid's 0.01 ms). The shapes are hashed for their
  version on the build thread. On "Octahedron - Seed 2" with a client joining above the asteroid ring
  (`tests/build_throughput.py`, 16 threads, so 4 slots) the server built 1419 asteroids in
  17 s, 89 a second at the busiest, where two builds every 10 ticks took 139 s for 1666 at
  12 a second. Starting them cost the game thread 0.03 ms per build, against 0.21 ms.
- Once a minute the log counts the shapes built, taken from the cache and found unchanged,
  and the game thread time of starting the builds (`Impostor shapes in the last minute:
  ...`). Only real builds write `Impostor build:` lines.

The replication margin makes the hand-off seamless: the client has the impostor while the
real grid is still replicated (and hides it), so there is no gap when the grid leaves the
replication range.

Streaming in (SE-672): arriving fast, a grid crosses the 500 m margin in a fraction of a
second (0.05 s at 10 km/s), long before the server has streamed it to the client and the
client has built its render cells. So an impostor the client already has is held inside the
replication cube instead of removed:

- The player is close now, so the server gives it the level its distance calls for, never
  coarser than the one the client has, and sends that shape whatever the player's shape
  debt (SE-709). At 10 km/s the approach takes a second or two and the player is often in
  debt by then, so the level from afar is a small one: level 16 or coarser for a station.
  When the levels are over `MaxQuadsPerFrame`, the other impostors get coarser ones and the
  held ones keep theirs.
  Held impostors sort right after the safe zones, so they get the shape credit before the
  others and `MaxImpostorsPerPlayer` doesn't drop them.
- The client tells the server with a `Ready` message when the real entity draws itself: in
  the scene with render objects (`IMyEntity.Render.RenderObjectIDs`; a grid has them once its
  render cells are built, a safe zone once its model is) for a second, the longest the game
  fades new entities in. It checks every 10 ticks, and reports an entity that stops drawing
  too. The client hides the impostor from then on.
- An asteroid has its render object (the clipmap) at once, but draws nothing until the
  clipmap's first meshing pass is done, then fades its cells in over a second. The mod can't
  see that pass, so it keeps an asteroid's impostor for 5 seconds. The client plugin
  subscribes to the clipmap's `Loaded` event and sends the asteroid's id to the renderer as
  a mod message when the pass is done. The renderer ties that message to the current
  render object. A replacement clipmap with the same asteroid ID has to finish its own
  meshing pass. The impostor hides on the next readiness check after the message when
  the render object has been drawable for at least 10 ticks. With a subscriber the game
  shows that pass's cells at once instead of fading them in, as on its load screen.
- The server removes a held impostor once the client reported it ready, or after 60 s.

A grid group's impostor waits for the group's largest grid only; its subgrids stream on
their own and may show a moment later.

Zoomed views (SE-659): a rifle's iron sight, a spectator or camera zoom or a telescope mod
narrows the field of view, and the impostors in view show larger than the default estimate.
The mod reads the camera's `FovWithZoom` and viewport size. While the view shows things at
least 1.5 times larger than a 1080p screen at 70° does, it sends a `View` message: when the
zoom starts, when it changes by 5%, when the view turns by an eighth of its field of view,
and once more when the zoom ends. It checks every 10 ticks, so that is six messages per
second at most. For that player the server then:

- multiplies the on-screen size of the impostors inside the view (the angle off its
  direction, less the impostor's angular radius, within the half diagonal) by the zoom,
  32 times at most. They sort first, so they get the shape credit first and their finer
  shapes go out ahead of the rest.
- picks the player's impostors again within 10 ticks instead of at the next full second,
  six times per second at most. The credit is paid by the time since the last pick, so the
  extra picks don't raise the bandwidth.
- takes a zoomed level only while its shape has at most `MaxQuadsPerFrame` quads, about
  half of them facing the camera, so one zoomed impostor can't take the client's whole
  budget; with the others they fit the budget together (see "Billboard limit").
- puts the normal level back when the zoom ends. The client keeps the zoomed one in its
  shape store, so looking through the zoom again costs a state only.

## Moving views (SE-671)

Turning a zoomed view over an asteroid ring, or flying a spectator camera fast, left gaps:
impostors that should be on screen and weren't drawn. `tests/view_gaps.py` measures them.
What the server and the client do about it:

- Shape store: the client keeps every shape the server sent, by impostor id, level and
  version, up to 8 MB of encoded shapes (`ShapeStore`, about 40 MB once decoded). The server
  keeps the same store for each player, without the shapes: both add the shapes in the order
  of the ShapeData messages and drop the earliest ones first when over the limit, so they
  agree on what the client has without telling each other. A level the client has costs a
  state only: an impostor removed when it left a zoomed view and shown again, or the finer
  level of a zoom when the view zooms in again. That replaced keeping a zoomed level for 30 s
  after the zoom, which over a ring left the near rocks with so many quads that a wide view
  after a zoom dropped most of the others.
- Debt: a turning zoom brings dozens of new impostors at once. Sent at their finest levels,
  that was megabytes of debt and no finer level for any other impostor for minutes; now new
  ones start small while the player is in debt, and the finer level follows like any other.
- Waiting: when a finer level waits for credit, the server sends a state naming it once. The
  client keeps drawing the shape it has; `stats.txt` counts these (`waiting`).
- Quad budget: the levels fit `MaxQuadsPerFrame` together (SE-666, see "Billboard limit").
  Over a ring two or three asteroids at zoomed level 64 took the whole budget before. On the
  client an impostor that doesn't fit is drawn at the finest coarser level it has in its
  shape store that fits, or left out without stopping the ones behind it.
- The zoomed cone the server uses is a quarter of the field of view wider than the view,
  which covers the eighth of a turn before the client reports the view again, plus what a
  turning view turns in half a second (up to a field of view), estimated from the last two
  `View` messages.
- Eye: the server picks from where the game replicates to the player (`MyClientState`): the
  controlled entity, or the spectator camera of a player with creative rights. A spectator
  camera also goes into the `View` message, with its position, every 100 m it moves, and
  the server sizes the impostors from there when the player may spectate (`EnableSpectator`
  or spectator rights). The replication cube stays where the game replicates.

## Disk cache (SE-647)

The client keeps the shapes it got on disk, so rejoining a server, or meeting the same far
grids again after the shape store let them go, costs no shapes for unchanged impostors.
Versions are content hashes of all levels, so (id, version, level) names a shape for good.

- Storage: one file per world, by a hash of the world's name, in the mod's local storage
  (`cache-<hash>.bin`), or in the global storage with the `Impostors.` prefix for the client
  plugin's copy. `cache-index.txt` lists the files with their size and the day they were
  used last. The local player's renderer copy has no cache on disk, its shapes never cross a
  network. With the asteroid pack it keeps the changed asteroids' levels in memory (see
  "Client-picked asteroids").
- The client loads the world's file while the game loads, and after every Welcome of a new
  server instance sends an `Inventory`: id, version and a mask of the levels it has, about
  13 bytes per impostor, in messages up to 16 KB. Its Hello says that one will follow, and a
  server that starts over with the player holds its impostors back until the last part
  arrived, 10 s at most; otherwise the first second's shapes would go out before the server
  knew the client has them. The server keeps the inventory per player and adds every shape
  it sends from then on, as the client caches all of them.
- The cache is for what only the server has (SE-1223). A level of the world's asteroid pack
  stays in the pack, whether it came inline or the client read it from the pack for a
  changed asteroid's notice; a request for it from the cache falls back to the pack. Loading
  the file drops the pack's levels that older clients cached again.
- A shape the client's store lacks but its disk cache has goes into ShapeData as the id, the
  version, a 1 and the level, instead of the shape. The client decodes it from the cache and
  adds it to the shape store with the shape's real size, so both copies of the store stay
  in step.
- The server counts on what the client announced, so nothing leaves the world's file during
  a session. Its retention runs when the file is loaded and when it is saved at the end of
  the session: an impostor keeps only the version it used last, entries unused for 30 days
  or received more than 90 days ago go, and the file keeps under 512 MB with the least
  recently used entries dropped first. A background sweep (SE-711), about 2 minutes after
  the load and then every hour, deletes the files of other worlds unused for 30 days, then
  those used least recently while all of them are over 512 MB together, at most 4 per sweep.
  The client plugin takes these limits from its config (see
  [Configuration](Configuration.md)), the mod keeps the defaults. A session that grew the
  cache over twice the cap prunes it and starts over with the server, as does a client
  asked for a shape its cache doesn't have.
- Saving: on a background thread 30 s after the last new shape, every 10 minutes while they
  keep coming, and at the end of the session. A game that quits without unloading the
  session, or crashes, loses only the last seconds. The file has a checksum; a damaged one
  is dropped. Format 2 (SE-711) adds the day an entry was received; a format 1 file loads
  with the day it was used last in its place.
- Compatibility: a server without the cache ignores the Inventory, an older client never
  sends one, so the cache needs no new protocol version.

`tests/cache.py` checks it in game: join, leave, add entries retention must drop, join
again. The rejoin must get no shapes for the unchanged impostors. Both sessions also check
what the sweep deletes of the other worlds' files.

A third person or cockpit camera is close enough to the controlled entity for impostors
kilometers away.

Motion: a state is resent when the impostor moved more than about a pixel compared to where
the client extrapolates it, turned by more than about 1.6° or changed its velocity. The
client extrapolates with the velocity for up to 10 seconds.

## Cache gains and consistency (SE-662)

Measured on 2026-10-25 on Linux, after the client cache (SE-647) and the server cache (SE-648)
were merged. SE-661's runs never happened, so the baseline is a cold start: both caches
empty, which is what a server without the caches does on every start.

Single server, `tests/cache_gains.py` on factory@ai (AMD Ryzen AI MAX+ 395): the scenario
world (six grids of 240 to 7544 blocks, two safe zones, a 512 m asteroid with occlusion), one
client with only the mod, three joins per state, medians. CPU is the build thread's CPU time;
the snapshot runs on the game thread before it.

| State | Server work | CPU ms | Game thread ms | Client got | First sight |
|---|---|---:|---:|---|---:|
| Cold (no caches) | 9 built | 112 | 8.6 | 9 shapes, 36 KB | 2.2 s |
| Server cache warm | 9 from the cache | 18 | 9.2 | 9 shapes, 36 KB | 2.2 s |
| Both caches warm | 9 from the cache | 17 | 9.7 | 9 from its cache, 0 KB | 2.2 s |
| Client cache warm | 9 built | 107 | 8.9 | 9 from its cache, 0 KB | 2.2 s |

Per kind, cold build against cache hit: the six grids 18.8 against 2.9 ms, the asteroid 92 against
13.7 ms, the two zones 1.3 against 1.7 ms. A hit still hashes its input, which for an asteroid
means reading every voxel level it is built from, about 15 % of the build. Most of the
asteroid's build is its finest level (L64, 15454 quads, 79 ms). Cache hits don't touch the
game thread's snapshot.

- First sight is the time from the session being ready until every far impostor has a shape.
  It is the same in all states: the hello every 30 s, the Welcome and the first view pick
  dominate it, a build of this world takes 0.1 s. The first join of every run took 66 s,
  also when its shapes all came from the cache: it is the client's first session after the
  rig started, not the builds. The table leaves it out of the cold medians.
- The client cache saves all the shape bytes of the impostors it saw before, whatever the
  server's cache. Builds are deterministic, so a server that lost its cache still builds the
  versions the clients have.
- The caches pay most on servers with many or large grids and asteroids: a server restart with
  a warm cache skips every unchanged build, about 85 % of the CPU here.

Cluster, `tests/cluster_scenario.py` on factory@polaris (AMD Ryzen 9 5950X, cluster 0.1.21):
WA, two nodes, two stations of 3760 blocks and a 512 m asteroid. One run with
`IMP_CACHE_MB=0`, three with the caches.

| Event | Caches off | Caches on |
|---|---|---|
| A station's partition loads on a node (node change) | built, 4.2 ms CPU, 0.13 s wall | from the WA, 1.4 ms CPU, 1.5 s wall |
| WA restart, its own asteroid | built, 120 ms CPU | from its cache, 23 ms CPU |
| WA restart, offline stations | shown from the saved index | the same |
| First sight for a joining client | 0.2 s | 0.2 s |

Then a cache hit on a node saved CPU but not time: `cache-get` asked for one level per round
trip, six in a row through the WA's game thread, about 0.25 s each.

Before SE-662 the WA opened its store only once its world was ready, so its own asteroid build
a few seconds earlier was never stored, and after a restart it built it again. It opens the
store on first use now.

A shape level over the SDK's 64 KiB payload couldn't cross the cluster until SE-704: the 512 m
asteroid's finest level is 155 KB, so every node built it, and a grid of another node with a
finest level that large got no shape at all. Since then an entry's levels cross in 60 KiB
chunks and a fetch asks for all of them at once. The same run (polaris, cluster 0.1.21) with
the stations painted in a checkerboard, 9224 blocks with a 97 KB finest level each:

| Event | Before SE-704 | SE-704 |
|---|---|---|
| The other node's station on the player's node | missing | shown |
| The stations' shapes in the WA's cache | missing | 98 KB each |
| Each node's asteroid | built, 127 ms CPU | from the WA, 19 to 22 ms CPU |
| A station's partition loads on a node after the WA restart | built | from the WA, 2 round trips, 0.36 to 0.39 s wall |

Consistency, `tests/cache_consistency.py` on factory@ai, two runs of four rounds: every change
reached both clients within its limit, in 2 to 11 s for block changes (limit RebuildSeconds
plus 20 s) and 9 to 31 s for repaints, which show at the next refresh (RefreshSeconds 30 in
the rig). A layer built and ground off again gave the station its first input and version
back. After a client was killed while saving its cache and after the server was killed
during rebuilds, the clients, the server's entries and the cache files agreed on every
version. A start with the cache wiped built the same inputs and versions the cache had
served. No duplicated impostors, no leftover temporary files, no cache errors in the logs.
One race was found and fixed: the client's save at the end of a session could write the cache
file while the background save was still writing it; both now take the same lock.

## Asteroid pack (SE-701)

A world's asteroids rarely change, yet every server builds them and sends them to every new
player: above the Octahedron asteroid ring that is hundreds of shapes per player. An asteroid
pack is a mod with the impostors of all of a world's asteroids, at every level, built once
(see [Asteroid pack](AsteroidPack.md) for making one).

- The pack is one file, `ImpostorsAsteroidPack.dat` (`AsteroidPack` in the mod's `Common`):
  per asteroid its entity id, the hash of the content it was built from (the shape cache's
  input hash), the version and the shapes. The index is read at load; shapes are read from
  the file when needed. Since format 2 (SE-710) the header also has the asteroid settings it
  was built with (`VoxelSource.Settings`), and the service warns at the start when they
  differ from its own, as then no asteroid of the pack matches.
- Server: `AsteroidPackCache` sits in front of the shape cache. A build whose content hashes
  the same as the pack's entry takes the pack's shapes. A mined asteroid hashes differently
  and is built and cached as before; reset to its original voxels, it hits the pack again.
  Nothing from the pack goes into the disk cache.
- Known hashes: reading the voxels for the hash is about 40% of a build, so `VoxelSource`
  keeps the content hash of every asteroid nobody edited since it was hashed and builds those
  from the hash alone, from the pack or the shape cache. Any storage change (mining, a voxel
  hand, a voxel reset, the game's voxel revert) drops the asteroid's hash: its next build
  reads and hashes the voxels again. After a reset they hash as they did before anybody
  mined, which is the pack entry's hash, so the pack's shapes come back. A finished build
  records the hash of what it read, unless the asteroid was edited during the build.
- So each asteroid is read once, at its first build, and again only after it changed. The
  game's own `ContentChanged` can't stand in for that: an asteroid saved mined comes back
  with it false after a restart.
- The known hashes are saved with the world, as `Storage/Impostors.asteroids` in the save's
  folder (a save deletes the other files at the top of that folder). They are written while
  the world saves, so they describe the voxels saved with them, and not for the checkpoint a
  joining client gets. They are used only with that save (the game time of its
  `Sandbox.sbc`): an older backup of the world, or a world that crashed before its next
  save, may hold other voxels. They also carry a hash of what the shapes depend on besides
  the voxels (`VoxelSource.Settings`: the occlusion and normals settings and the material
  colors); with other settings they are not used, and every asteroid is read again.
- Client: the mod adds the pack's asteroids (id, version, level mask) to its Inventory (see
  "Disk cache"), so the server sends the 14 byte reference instead of a shape, and the client
  reads the shape from the pack. A client without the pack gets the shapes as before. A
  server without the pack still saves the bytes as long as it builds the same shapes, as the
  version is a hash of the shapes.
- No protocol change: a pack's asteroid looks to the server like a shape in the client's disk
  cache.
- A pack written with `AsteroidPackMaxLevel` below 64 has entries without their finest levels.
  Clients use what is there, the server builds those asteroids itself.

## Grid pack (SE-774)

The same idea for grids, keyed by content instead of id since encounters spawn with new ids: see
[Grid pack](GridPack.md). `GridPack` in the mod's `Common` reads `ImpostorsGridPack.dat`,
`GridPackCache` sits in front of the other caches on the server. A shape's version finds it on the
client, so a viewer that announced the same pack id counts every version in the pack as cached.
Two different shapes with the same 32 bit version can't both be in a pack; the writer keeps the first.

## Early asteroids (SE-712)

Over an asteroid ring the client used to wait for the server for every asteroid: the server
picks a player's impostors once a second, starts two builds or pack hits every 10 ticks, and
sends a state and a shape (or a reference into the cache or the pack) for each. Above the
Octahedron ring that took a minute or more for all of them. Yet the asteroid pack and the
client's disk cache already have the shapes, and asteroids rarely change. So the client
shows those before the server sends them (`EarlyAsteroids` in the mod's `Client`); the client
cache saves the delay, the server cache saves rebuilding the levels.

- Where they are: since format 3 every pack entry has its frame (radius, position,
  orientation), and the disk cache keeps the last state the server sent for each asteroid,
  as an entry of level 255 next to the shapes of its version. Retention treats it like a
  shape; the Inventory leaves it out. Where both have an asteroid, the cache's state wins:
  it is what the server sent last. An older pack still works as before, it just shows
  nothing early.
- When: at load, every second, and within 10 ticks when the view jumped a kilometer or
  turned by an eighth of its field of view. The client takes the asteroids within the
  server's asteroid range and at least its `MinPixels` across, picks their levels the way
  the server does (the same level for the on-screen size, fitted into `MaxQuadsPerFrame`
  less half the quads of the server's impostors), and reads their shapes for 2 ms per
  tick, those in view and the large ones first. The range and `MinPixels` come with the
  Welcome. The client keeps the last ones per world (`asteroid-range.txt` in its storage),
  so the next join shows the asteroids before the Welcome; the first join of a world uses
  the session's view distance and 3 pixels until then.
- Handing over: an early impostor is a normal one of the renderer, by its id, so the
  server's state for it never adds a second one. From that state on it is the server's:
  with the same version it keeps the shape it has until the server's level arrives, usually
  a 14 byte reference into the pack or the cache. With another version (the asteroid was
  mined since the pack was made or the cache got it) the old shape shows until the server's
  comes, and the cache keeps the new shape and state for the next join. A pack built with
  other asteroid settings than the server's (see "Asteroid pack") has other versions for every
  asteroid: they all show early and swap, once per join until the cache has the server's.
  Ids the server sent a state for or removed are left to it until a new server instance.
- Streaming in: an early impostor hides when the real voxel map draws, by the same rules as
  the server's impostors (see "Streaming in"), but the client doesn't report it ready, the
  server doesn't know it.
- Offline and on a lobby host the local player's renderer has no disk cache, so only the
  pack's asteroids show early, and not those within the camera's far plane, where the game
  draws the real ones. It picks them from then on too (see "Client-picked asteroids").
- A new server instance (a restart or another cluster node) drops every impostor as before;
  the early ones are back within a second, the server's follow.
- The server sends what it sent before: the client still needs the states to know the
  versions. The bytes the pack and the cache save are the shapes, see the numbers below.
- `stats.txt` counts them (`early`, `earlyloads`, `earlyms`, `kept`, `swapped`, `swaplog`),
  and has per impostor the tick it first had a shape and was first drawn. A `noearly` file
  in the mod's storage turns them off, for the rigs' baselines.

`tests/early_asteroids.py` measures them, see [Asteroid pack](AsteroidPack.md#early-asteroids).

## Client-picked asteroids (SE-739)

With the early asteroids the client already picks levels the way the server does, yet the
server still picked every asteroid for every player and streamed its states and levels, so the
right level came late. A client with the world's asteroid pack and a disk cache now picks the
asteroids' levels itself, every time it would pick early ones, and keeps doing so after the
server's Welcome. Its Hello says so (a fifth byte).

- The server sends such a client nothing for an asteroid whose current version its Inventory
  (pack and cache) has at every level it may show (see "Levels" under "Procedural asteroids"). It still builds or takes from the pack the
  asteroids within the range and `MinPixels`, to learn their versions.
- An asteroid whose version the client lacks at some level (cut, mined, built with other
  settings than the pack) gets the levels it lacks and a state, while the player has shape
  credit: the coarsest missing level of every such asteroid first, the nearest first, then
  the next level of every one (SE-2173). Sent depth first, all levels of the nearest ones
  before any of the rest, 4022 of 4050 procedural asteroids still had no level after two
  minutes at the default 32 KB/s; level 2 of all of them is about 300 KB. The client caches
  them with the state and shows that version from then on, the old one until
  the levels it picks have arrived. The next join takes it from the cache, and the server sends
  nothing for it.
- An asteroid deleted from the world gets a Remove, as the client's pack still has it.
- Grids, safe zones, and clients without the cache keep the server-picked path. Since
  SE-2173 a client without the pack picks its asteroids too: the server sends it every
  asteroid's levels once, coarsest first, into its cache. Picked by the server, the
  procedural asteroids beyond the view distance all counted against the quad budget, also
  those behind the player, and 4000 of them came out as boxes of level 2.
- Offline and on a lobby host the local renderer picks its asteroids the same way (SE-740),
  with or without the pack (SE-2173). It has no disk cache, so it keeps the states and levels
  the pack doesn't have in a cache in memory only, which is never loaded or saved, and its
  Inventory lists the pack.
  Neither side picks the asteroids within the camera's far plane, where the game draws the
  real ones. Before, the local service picked their levels once a second, so the right level
  came up to a second after a move.
- The quad budget: the client fits its asteroids into `MaxQuadsPerFrame` less the quads the
  server's impostors in view draw, as for the early ones; the server's own fit no longer
  counts them. See "Client-picked levels" below.
- `stats.txt` adds `picks`, `notices` and `noticelevels`. The server's per-player minute line
  counts the asteroids the client picks, how many of them lack levels it may show, and how
  many have none yet.

### A server that forgot the client (SE-1097)

On the Octahedron cluster a player's asteroids came late and at odd levels, with lag, after a
respawn. A node drops the player's impostors once the player is no longer on it, and the
player was back within the client's 30 second Hello interval. Its next Hello wasn't fresh,
since the client still had that node's instance id, so the node started over with it and
waited 10 seconds for an Inventory that never came: the Welcome had the same id, and the client
sends the Inventory only for a new one. Without it the node took the client for one without
the pack and sent it every asteroid's state and level, 2409 shapes in the first minute with 844
waiting. Each state made the client drop the pack's levels of that asteroid, though it had
that version, so the asteroid blinked out until the server's level came.

- The Welcome ends with a byte that says the server started over with the client. With the
  same instance id the client then sends its Inventory again and drops the server's impostors
  and its copy of their shapes, which that server no longer knows. The asteroids it shows from
  the pack stay. Older clients and servers ignore the byte or don't send it.
- A state of an asteroid whose version the client has keeps its levels, and the ones that
  arrive add to them.
- A changed asteroid keeps the old shape it shows until a level of its new version arrived
  (SE-1040). Its state and levels come in the same server pick, but when a client pick ran
  between them, or only a large level was still on its way, the client dropped the asteroid
  in between and it blinked out.

`tests/still_levels.py` with `IMP_MODE=server` has the probe make the server forget the player
(`!iprobe forget`) and checks that the client sends its Inventory again and keeps its asteroids.
Before the fix the client sent no Inventory, the server announced 1471 asteroids, and the
drawn ones fell from 355 to 150 within the minute; after it, none of that.

## Client-picked levels (SE-971)

Over the Octahedron ring the client drew most asteroids as level 2 cubes, with half of the
quad budget unused. Its fit came from the server's: every asteroid in range counted, also the
two thirds outside the view, and when they didn't fit all levels were picked for one smaller
screen. A level has 4 to 5 times the quads of the one below, so that scale ended near 0.2 and
dropped nearly everything to level 2. The size ignored the zoom too, and since SE-739 the
server's zoom handling no longer reached these asteroids.

Now, each time the client looks its asteroids up:

- Only those in the view, widened by the eighth of the field of view that makes it look them
  up again, take from the budget, and so do only the server's impostors in it. The others
  get their coarsest level, and so do those behind a planet.
- Those in view are sized for the zoomed view: the camera's `FovWithZoom` and screen height
  against the server's 1080p, 70° estimate, 32 times at most. That covers the rifle's sight,
  camera blocks and turrets. A change of the field of view by 5% looks them up again.
- When the levels their size wants fit the budget, half of each shape's quads facing the
  camera, they get those, with the hysteresis as before. Otherwise all start at their
  coarsest level and get one level finer at a time, the step that takes the most off the
  on-screen error per quad it adds first, while it fits. The error of a level is its cell
  size on screen times the asteroid's area, wanted³/level for the cells its size wants, so a
  step from level 2 to 4 of a small far asteroid, 22 quads, usually comes before the 2900
  quads from 16 to 32 of a near one. A still view keeps the levels it shows, see below.
- The error counts less the farther off the view's center the asteroid is: fully in the
  center, three quarters at the screen's edge and half at the margin's outer edge, by the
  asteroid's point nearest to the center. The margin took 1000 to 6000 quads of the budget
  before; with the weight more of them go to what is on screen.

From the same spots over the Seed 2 ring, in first person with the HUD hidden, at 1920x1080
(`tests/ring_levels.py`):

| Spot | Zoom | In view | Quads drawn | Level 2 | Level 2 that want 8 or finer |
|---|---|---:|---:|---:|---:|
| along | 1x | 483 | 5980 → 15268 | 408 → 227 | 152 → 20 |
| along | 2x | 318 | 4374 → 14928 | 252 → 79 | 214 → 51 |
| along | 8x | 50 | 920 → 13872 | 36 → 0 | 36 → 0 |
| along-back | 1x | 494 | 5816 → 15724 | 427 → 261 | 134 → 16 |
| along-back | 2x | 321 | 4253 → 15356 | 262 → 121 | 220 → 83 |
| along-back | 8x | 46 | 557 → 14597 | 30 → 0 | 30 → 0 |
| above-30 | 1x | 355 | 5593 → 14945 | 276 → 132 | 138 → 26 |
| above-30 | 2x | 82 | 2434 → 14481 | 42 → 1 | 42 → 1 |
| above-30 | 8x | 5 | 337 → 9543 | 1 → 0 | 1 → 0 |
| inside | 1x | 108 | 2716 → 13251 | 40 → 1 | 40 → 1 |
| inside | 2x | 58 | 1846 → 15555 | 15 → 0 | 15 → 0 |
| inside | 8x | 15 | 694 → 13694 | 1 → 0 | 1 → 0 |
| outside | 1x | 1059 | 13720 → 14209 | 786 → 664 | 51 → 50 |
| outside | 2x | 466 | 6840 → 11313 | 332 → 200 | 185 → 58 |
| outside | 8x | 55 | 1770 → 12856 | 21 → 0 | 21 → 0 |

`along` and `along-back` look along the ring 2 km above it, `above-30` from 10 km above it
30° down, `inside` from 20 km inside it outwards, `outside` from 60 km outside it inwards.
Looking straight down from 10 km the game draws the near rocks itself. The quads are those
drawn, the budget 16000 before and 16384 after. They stay below it because the margin's asteroids take some of it
and the pick counts half of each shape's quads, while the draw counts the faces that turn to
the camera.

`tests/ring_budget.py` replays the pick from the pack's index alone, in half a second.

In a dense view the coarsest shapes alone can cost more than the server's impostors leave.
The picker then gave even the largest asteroids level 2. It now allows at least one eighth
of `MaxQuadsPerFrame` for upgrades above that coarse estimate. This affects which shapes
the client loads. At draw time the renderer still ranks all impostors together and skips
smaller ones when their camera-facing quads would exceed the frame limit.

`tests/dense_ring` replays a 2880 × 1508 view over Octahedron with 1,121 asteroids on
screen. It turns away and back with three different amounts of room left by other impostors,
then checks the ten largest asteroids reach at least level 8 and the view stays stable.
Run from the repository root on Linux with the Octahedron asteroid pack installed.

```sh
dotnet build ImpostorsMod -p:RunPostBuildEvent=Never
dotnet run --project tests/dense_ring -- \
    ~/.steam/steam/steamapps/workshop/content/244850/3828049259/ImpostorsAsteroidPack.dat
```

### Quads charged for hidden impostors (SE-3381)

From Gamma Station of the live Octahedron world most of the ring still came out as boxes, some
of them over 40 pixels wide. The levels matched a pick that had nothing but that last eighth
to spend. The budget was there, but the pick believed the server's impostors used it up:

- A spherical safe zone cost 256 quads at any distance. A far one draws 32, and since this
  change a single one up to 2.5 pixels across.
- An impostor whose real entity the client draws was charged too. On a cluster the grids of
  another node keep their impostors on the client, so near a station that is a standing cost.
- An impostor behind a planet was charged, and the 300 ring asteroids behind the planet got
  about 2000 quads.

The pick now charges what `Draw` would draw: nothing for the impostors `Draw` skips, and the
camera-facing quads or the zone's actual mesh for the others. An asteroid behind a planet gets
its coarsest level and takes nothing from the budget.

`tests/dense_ring` replays both views from Gamma Station with stand-in safe zones and a near
grid. It checks that no asteroid of 40 pixels or more is a box and that those of 80 or more
have at least level 8. `tests/gamma_view.py` takes both views in the game with safe zones
hidden behind the planet, and saves screenshots, levels and frame times.

### Still views keep their levels (SE-1097)

Some ring asteroids switched levels every few seconds while the camera stood still. The pick
runs once a second, and the step back to the level an asteroid showed counted twice, so a
small turn wouldn't swap levels. That level came from the pick before, so the fill fed on its
own result, and some asteroids took
turns at the last of the budget, one level up and the other down, then back. In multiplayer
the budget also moves: it is what the server's impostors in view leave, and every ship that
comes or goes changes it.

While the view stays within the distance, turn and zoom that would make the client look its
asteroids up again, measured from where the levels were picked:

- The levels shown stay. When they don't fit the budget, the steps to them that take the
  least off the on-screen error per quad are given back first, until they fit.
- A new pick replaces them only when its on-screen error is 1/8 smaller.
- The budget is the lowest of the last 30 to 60 seconds, so a ship that flies through the view
  takes its quads once, not each time it comes back.

Once the view moved past that, the levels are picked anew, without the old view's levels
counting twice, and the view there is the new reference.

This is hysteresis in two places. The margin on the error keeps a level from switching back
and forth around the point where two picks are about as good; the hold keeps the budget, and
with it the levels, from following each ship. A minimum time per level wouldn't do: after
it the swaps would come back at that pace. Measured from where the levels were picked, and
not from the last pick, a slow turn or drift still gets a fresh pick once it adds up, and a
moving view gets one at every look-up as before, so levels follow the view, and the budget
always holds.

`tests/ring_still.py` replays a still view's picks from the pack's index: 120 picks at each of
`ring_budget.py`'s 18 views, with a fixed budget and with the server's impostors taking a
random 0 to 3000 quads each second.

| Budget | Level changes before | After |
|---|---:|---:|
| fixed | 4797 | 0 |
| 0 to 3000 quads less, each second | 24431 | 404, 60 of them after the first 10 seconds |

With the moving budget, each asteroid changed its level once at most: the levels come down as
the budget's low settles, and stay.

In the game, the camera still for 149 seconds after a 20 second warm-up, each drawn
asteroid's level read once a second (`tests/still_levels.py`), offline with the client plugin
and the pack, and on a Magnetar server (`IMP_MODE=server`) that a client with the plugin and
the pack joins:

| View | Drawn | Offline before | After | Magnetar before | After |
|---|---:|---:|---:|---:|---:|
| along-back 1x | 490 | 1617, 11 asteroids | 0 | 1029, 7 asteroids | 0 |
| outside 1x | 1056 | 0 | 0 | 0 | 0 |
| along 2x | 323 to 355 | 1176, 8 asteroids | 0 | 292, 2 asteroids | 0 |

Before, those asteroids changed their level at every pick, once a second.

The level quality stays: `tests/ring_levels.py`'s 18 views drew the same quads within a few
percent, with 309 level 2 cubes that want level 8 or finer against 297 before (51 to 58 in
the worst view, along 2x), and every view settled within 2 to 8 seconds, against up to 10
before.

## Protocol

Mod networking on channel 47213, reliable messages up to 16 KB, and the unreliable shape chunks
(see [Chunked shapes](#chunked-shapes-se-2527)):

| Message | Direction | Content |
|---|---|---|
| Hello | client to server | protocol version, whether the client has nothing from the server yet, whether an Inventory follows, whether it picks the asteroids' levels itself, its pin (see "Version pin"), whether it takes shapes in chunks; at load and every 30 s |
| Welcome | server to client | protocol version, server instance id, `MaxQuadsPerFrame`, the asteroid range and `MinPixels` (see "Early asteroids"), whether it started over with the client, its pin |
| States | server to client | impostor states: id, kind (grid, voxel or safe zone), version, level, radius, position, orientation, velocity, safe zone tint (74 bytes each); a level from the shape store switches the impostor to it |
| Remove | server to client | impostor ids |
| ShapeData | server to client | count, then id, version and shape per impostor; or a 1 and the level for a shape in the client's disk cache; or 255, the level, length and hash of a shape that follows in chunks |
| ShapeChunk | server to client, unreliable | hash of the message, id, version, level, index and up to 880 bytes of the shape |
| Resend | client to server | id, version and level of a chunked shape, and the mask of its missing chunks, or a flag asking for all of it in a ShapeData message |
| View | client to server | field of view with zoom, viewport width and height, view direction, spectator camera and its position; while zoomed or spectating |
| Ready | client to server | ids of impostors whose real entity started drawing, then those whose entity stopped |
| GridPack | client to server | the id of the world's grid pack the client has, right before the Inventory; see [Grid pack](GridPack.md) |
| Inventory | client to server | whether more follow, count, then id, version and level mask per impostor in the client's disk cache or the world's asteroid pack; after each Welcome of a new server instance |

The repeated hello means the server needs no state about clients across restarts, and a
cluster node a player was moved to learns about the client within 30 s. A different server
instance id makes the client drop everything it has, shape store included. A hello from a
client without a Welcome yet makes the server start over with that player, so a quick rejoin
can't leave the server's copy of the store out of step.

### Chunked shapes (SE-2527)

A reliable message holds up the reliable game traffic sent after it, block placement included,
until all of it got through, and the finest level of an asteroid is about 150 KB. So a shape over
256 bytes goes to a client that takes them in unreliable chunks, paced at `ChunkBytesPerSecond`
per player (32 KB/s, the reliable shape credit), and only its announcement takes the reliable path:

- The ShapeData entry announces the shape: its level, length and FNV-1a hash. It goes in the
  ShapeData messages' usual order, and both shape stores add the shape there, the client's
  empty until all of it came. So the stores stay in step without telling each other, and a
  state that names the shape before it arrived leaves the client drawing the shape it has.
- A chunk message is at most 900 bytes: the game takes at most 1024 bytes in an unreliable mod
  message, and the transports add their headers. On a cluster the node link sends an unreliable
  frame over its MTU (1024 bytes until it found a larger one) as a reliable one, and gateway-rs
  drops an unreliable frame over a Direct Transport client's MTU. Each chunk carries a hash of
  itself, so a damaged one counts as lost; the shape's hash checks the whole before the client
  draws or caches it.
- Chunks may come in any order, twice, or before their announcement, which may wait behind
  other reliable traffic: the client keeps those for 10 s (1 MB at most).
- The server sends the shapes in the order it announced them. Once chunks of a later shape
  come, or nothing came for half a second, the client asks for the missing chunks of a shape
  with a Resend message. Those go out ahead of the rest. After three requests in a row that
  brought nothing, or 16 in all, it asks for the whole shape once, in a reliable ShapeData
  message, and then gives up until a state names the shape again.
- A newer version of the same level replaces one still on its way, and the server drops a
  request for a version that is no longer the impostor's. A shape the stores dropped stops
  being sent and asked for.
- The client says in its Hello that it takes chunks. A server without them ignores that byte
  and sends every shape inline, and an older client gets every shape inline from a newer
  server. `ChunkBytesPerSecond` 0 sends every shape inline too.

`tests/chunks` runs the two sides over a simulated link with loss, duplicates, reordering and
damage in a second. `tests/cluster_chunks.py` sends them through a Gateway to a client with
only the mod, with chunks damaged on purpose by the server (`IMPOSTORS_CHUNK_FAULTS`) or a link
shaped with netem, and times block placement while the shapes arrive.

### Version pin (SE-1826)

The mod and the packs come from the Workshop, the plugins from the hubs, and Steam doesn't
update a mod in a game that is running. A player whose game kept running over an update joins
with the old mod or pack. Before the pin that went wrong without a word:

- a mod older than the pack can't read it: no early asteroids, no pack, the server streams
  every asteroid, and its coarsest levels show as cubes (`tests/version_mismatch.py`: levels
  stuck at 2 for 5 minutes),
- an old pack claims other versions in the Inventory, and the server sends every changed
  asteroid at every level, all the time the player is there.

So the client and the server tell each other their pin: the release (`Protocol.Release`, the
same as `Version.Build.props`; `tests/builds.py` checks), the asteroid pack's id and the grid
pack's id. A pack's id is a hash of its index, `AsteroidPack.Id` (`tools/pack_id.py` computes
it from a file); a grid pack has one already. The server logs its pin at the start
(`Impostors pin: release ..., asteroid pack ..., grid pack ...`).

Any difference, or a pack the mod can't read, is a mismatch:

- The server sends that player no asteroids and logs it once.
- The mod drops its asteroid impostors, its early asteroids and the pack, and shows a popup
  once asking the player to restart the game. A mod newer than the server's, with the same
  packs, skips the popup: the server's update is on its way.
- A mod older than the pin sends a Hello without one; the server tells that player to restart
  in chat, which any mod version shows, and a protocol older than the server's gets the same
  line.

The Octahedron deploy checks that every node logs the pin of the mod and packs it published.

## Client

`ImpostorRenderer` is a session component of the mod. It runs on multiplayer clients only.
Each frame it:

- skips impostors whose real entity draws on the client (see "Streaming in" above): within
  the replication range the real grid draws itself, but while it streams in the impostor
  stands in for it,
- skips impostors whose center is behind a planet's sea level sphere (`AverageRadius`) seen
  from the camera (SE-738): the billboards are depth tested and would not show anyway, but
  they would take the quad budget. Terrain above sea level doesn't count, so only fully hidden
  ones go. About 0.08 µs per impostor (`tests/planet_occlusion.py`),
- keeps the largest impostors on screen within the quad budget, their size weighted by how
  far off the view's center they are (SE-971), counting the quads each one really
  draws: those on the faces towards the camera, all of a safe zone's,
- draws them far to near, each with its back faces culled and its quads sorted back to front
  for the current view direction (re-sorted when the view turns by about 3°),
- shades each quad with its normal: `ambient × A + D × max(0, (n·sun + W) / (1 + W))`, so
  only the sun's direction against the surface counts, not the view. Asteroids take D 1.4,
  W 0.1, A 0.85, grids D 2.6, W 0.35, A 2.1: the armor's metal and gloss carry more of the sun
  and the sky than rock. W wraps the light a little past the terminator, where the real
  surfaces' bumps still catch the sun. Fitted to real asteroids (stone, ice, iron) and grids
  (armor, mixed blocks, painted) with the sun at 0 to 180° from the line of sight, under the
  game's environment and Seed 2's (`tests/asteroid_calibration.py`, SE-1685). The ambient light stands in for
  the environment map the game lights voxels with on their dark side and in a planet's
  shadow: `0.015 × AmbientDiffuseFactor × EnvSkyboxBrightness²`, read from the world's
  environment definition (SE-745). That is 0.06 under the game's own environment, where dark
  sides are nearly black, and 0.375 under the brighter one of Octahedron - Seed 2
  (EnvSkyboxBrightness 5). The skybox texture isn't readable by mods. With an asteroid pack
  that has an ambient cube (SE-1743, [Asteroid pack](AsteroidPack.md#skybox-tint)) the
  ambient light gets the sky's tint and direction: six colors, one per world axis, blended by
  the quad's normal turned into world space, each weighted by the square of the normal's
  component along its axis. Under 27 pixels in radius on a
  1080p screen it brightens grids (up to 1.35 times under 13 pixels) and dims asteroids (down
  to 0.82), where the real ones carry more or less light than their impostors.
- dims the sunlit part behind planets (SE-713), faked from the planet's size, the sun
  direction and the impostor's position, once per impostor per frame: a ray from the
  impostor towards the sun, and how close it passes to each planet's center. Below sea level
  (`AverageRadius`) the impostor gets ambient light only; from there up to the top of the
  band the sunlight fades in (smoothstep). With an atmosphere the band reaches 2.5 times the
  hill height above sea level: the game's highest cloud layers sit about twice as high as the
  hills (`MyRenderComponentPlanet`), plus a quarter. The mod can't read the cloud layers,
  `MyCloudLayerSettings` isn't whitelisted. Without one it ends at the hilltops
  (`MaximumRadius`). On the day side the ray heads away from the planet, and the distance
  grows by how far it does, so near the ground the light fades in as the sun rises instead of
  switching on at the terminator. The planets are looked up every 10 seconds.

The client plugin compiles the same files. That copy has no mod context; on a multiplayer
client it stands down when a session mod contains the renderer, so it only draws on servers
whose world lacks the mod. In an offline game or on a lobby host the mod's copy draws for
the local player, and the plugin's only when the mod's can't (see "Server"). The plugin
updates its copy itself: the game keeps the session components to update in a set ordered
by priority and type name (`MySession.ComponentComparer`), where the plugin's copy and the
mod's compare equal, so with the mod loaded the game updates only the mod's copy, which it
registers first. The mod the plugin loads keeps its files in the local storage folder
`local_Impostors_Impostors`. The plugin copy's debug files are `Impostors.debug`,
`Impostors.stats.txt` and `Impostors.mode` in the global storage (`<appdata>/Storage`), since
Pulsar compiles the plugin under a random assembly name, which the local storage folder
would take.

## Billboard limit (SE-664)

The impostors share the 32768 billboards of a frame with the game's effects and every other
mod. When there are more, impostor quads should be the ones to go: players notice a missing
thruster flame, tracer or HUD marker far more than a coarser far view.

How the game cuts (`MyBillboardRenderer.PrepareList`, decompiled 1.210): it groups the frame's
billboards by blend type in the order `Standard`, `AdditiveBottom`, `AdditiveTop`, `LDR`,
`PostPP` and draws only the first 32768. `LDR` and `PostPP` keep the order they were added in.
So effects of the first three blend types always win over the impostors, which are `LDR`, but
`PostPP` billboards (the game's hints, some mods' HUD markers) and the `LDR` billboards a mod
adds after the Impostors mod's `Draw` are cut first. Mods draw in the order their session
components were registered, not by their `Priority`.

What each client gets:

- The mod and the client plugin draw at most the budget, `MaxQuadsPerFrame` from the server.
  They count the quads that really face the camera and keep the largest impostors on screen
  that fit, while still drawing far to near. A vanilla client with the mod only relies on
  this: other billboards are safe up to `32768 - MaxQuadsPerFrame` of them. The mod can't
  see how many the frame has (`MyRenderProxy` isn't whitelisted), so it can't do more.
- The client plugin patches `PrepareList`. When a frame is over the limit, it takes as many
  impostor quads out of the `LDR` bucket as the frame is over, the first ones (the farthest,
  as they are drawn far to near), so every other billboard moves into the drawn range. It
  knows impostor quads by their material, `ImpostorSquare`: a copy of the game's `Square`
  that the mod defines in `Data/TransparentMaterials.sbc` and the plugin adds itself when the
  world has no mod.
- The client plugin also lowers the budget to the room the last frame left:
  `32768 - other billboards - 2048`, never above `MaxQuadsPerFrame`. It sends that to the
  renderer as a mod message every tick, which reaches the mod's copy too. In a steady frame
  the impostors then fit, and the patch only has to step in when effects come in a burst.
  The renderer goes back to `MaxQuadsPerFrame` when the messages stop.
- Once a minute the client plugin logs the frames' billboard totals while impostors are drawn:
  the peak count, the peak of other billboards, impostor quads dropped and the time its patch
  took (`Billboards in the last minute: ...`).

## Flames and transparent LCDs in front (SE-1541)

The game draws a frame's transparent things in this order (`MyTransparentRendering.Render`
and `MyRender11.DrawGameScene`, decompiled 1.210):

0. The atmosphere, its scattered light added onto the lit scene, and the cloud layers
   blended over it.
1. `AdditiveBottom` billboards, added onto the lit scene.
2. The order independent pass: `Standard` billboards (thruster flames among them), GPU
   particles, glass and other transparent models, such as the screen of a transparent LCD.
3. `AdditiveTop` billboards.
4. Bloom, tone mapping.
5. `LDR` billboards, then FXAA, then `PostPP` billboards.

Nothing in steps 1 to 3 writes depth. So the impostors, `LDR` billboards, are drawn over every
flame and every transparent screen between the camera and them, whatever order they are added
in: the order of billboards only counts within one blend type. No other blend type fits. The
`Standard` one averages overlapping quads by weight, and `AdditiveBottom` is the only one
drawn before step 2, but it adds to the background instead of covering it.

A mod can't change that. The client plugin does: it patches `PrepareList` to move the impostor
quads to the front of the `LDR` bucket, and `RenderAdditiveBottom` to draw them right after
step 1 with the game's own `RenderLDR`, onto the lit scene instead of the tone mapped one.
Step 5 then draws only the rest of the bucket. Flames and screens are blended over the
impostors like over anything else behind them. The quads stay `LDR` billboards for the limit
above, so the budget and the cut work as before. With the mod only, impostors still cover
flames and transparent LCDs.

Drawn there, the quads go through the game's eye adaptation and tone curve like the real
asteroids. The tone mapping pass (`Postprocess/Tonemapping/Main.hlsl`) multiplies each pixel
of the lit scene by the exposure `MyEyeAdaptation` keeps on the GPU, adds bloom and applies a
Hable curve; nothing else in it depends on the pixel. So the plugin has no exposure to make up
for, the quads only need the right light. The mod gives them their own terms
(`HdrVoxelLight`), fitted under a fixed exposure (SE-2108). Against space the eye adaptation
exposes sunlit rock nearly white, and an impostor with 15% less sun than its asteroid looks the
same there. It shows once a sunlit planet behind them lowers the exposure, which is how the
terms fitted under the adapted exposure (SE-1798) came out too dim under Octahedron - Seed 2's
environment. Their sun term also follows the world's `SunIntensity`: the real asteroids came
out about 1.4 times as bright under Seed 2's 150 as under the game's 50, so the term goes
with its cube root, relative to 150.

`tests/transparent.py` shoots a transparent LCD and two thruster flames in front of asteroid
impostors both ways.

## Inside an atmosphere (SE-2139)

Step 0 above comes before every billboard. The atmosphere shader
(`Transparent/Atmosphere/AtmosphereGBuffer.hlsl`) only adds: the light the air scatters
towards the camera, with alpha 1, so whatever is behind it stays. For the real asteroids
behind the air that is right, they show through the bright sky faintly. The impostor quads,
drawn after it, cover the sky instead: from a planet's surface in daylight they are dark
specks on the blue, and no cloud hides them.

So the client plugin holds back `MyAtmosphereRenderer.RenderGBuffer` and the clouds without
an atmosphere until `MyBillboardRenderer.Gather` has batched the frame's billboards, while a
planet with an atmosphere is in the world. It then draws the impostor quads that are seen
through an atmosphere, as above, and after them the atmosphere and the clouds. The scattered
light is added onto these quads as onto the stars, and the clouds are blended over them. The
other quads follow before the transparent pass as before.

A quad is seen through an atmosphere when the line from the camera to its center crosses a
planet's atmosphere sphere (its `AtmosphereRadius`, the renderer's own sphere) and the line
past the quad meets neither the ground of a planet (its `MinimumRadius`) nor an atmosphere
the quad isn't in: only sky is behind it. The atmosphere reads the depth buffer to know how
far the air reaches along a pixel, and the quads don't write depth, so over such a quad it
adds the air of the whole line of sight: the air in front of the quad, and for a quad in
the air also the air past it up to the atmosphere's edge, thin for an asteroid. A quad with
the ground behind it would get the haze up to the ground: the impostor of an asteroid 3 km in
front of a sunlit planet came out 1.4 times as bright as the real one
(`tests/asteroid_lighting.py`, `day-planet`). Those keep the old order and no haze, as
before. On any line of sight they are nearer than the quads drawn first, since what is
behind a quad is behind every quad in front of it, so the draw stays far to near. With the
mod only, impostors still cover the sky.

`tests/atmosphere_views.py` looks at the asteroid ring of the Octahedron design world from
EarthLike's surface in daylight, with the impostors hidden and drawn, and counts the pixels
of the sky the impostors make darker. A file named `Impostors.ontop` in the client's `Storage` folder makes the
plugin leave the impostors in step 5, for comparison.

Weather fog (SE-3089) is applied even earlier, in the game's light pass: to geometry by
distance (`Fog.hlsli`, no denser past 1 km) and to the sky by a fixed share (`LightDir.hlsl`).
The impostor quads come later and got none, so they were sharp dark specks on a gray sky. The
client plugin sends both shares to the mod every tick, since mods can't read them, and the mod
fades each impostor out by one of them: the fogged scene behind it shows through. An impostor
over the same planet as the camera takes the share of distant geometry, any other the share of
the sky. One with less than 0.4% left isn't drawn. With the mod only, fog doesn't cover
impostors. `tests/weather_fog.py` counts the impostors' pixels in clear air, half fog and full
fog.

## Grids (SE-382)

`GridSource`: one impostor per physical grid group, so docked ships and subgrids show as one.

- The frame is the group's largest grid (ties to the lowest id), the impostor id is its
  entity id. Subgrids are frozen at the pose of the last build.
- Groups below `MinBlocks` blocks (8) are left out, so are projections and previews.
- Signature: the members' ids, block counts and min/max cells.
- A build snapshots every cube of every block on the game thread (position in the main
  grid's frame, size, color) and rasterizes the levels on a background thread.

Concealed grids (CometWorks Concealment) stay in the scene and replicated, so they get
impostors like any other grid; they don't change while concealed.

### Buried grids (SE-3298)

`BuriedGrids` decides which grids are hidden because they are mostly underground or inside an
asteroid. It works on the entries and their built shapes, not on the blocks, so other nodes'
grids and unloaded ones are covered as well.

- The mod alone doesn't hide them: it skips only impostors behind a planet's sea level sphere,
  and from space the terrain is drawn too coarsely to cover what is under a hill.
- 48 points, spread evenly over the faces of the shape at level 32. Blocks are never counted.
- The voxels at a base are empty, since it stands in a cavity. So a point is buried when it
  can't see out: rays in the 26 directions to a cube's neighbors, over a planet only the 17
  that don't point down. Fewer than 3 free rays over a planet or 5 in an asteroid is buried.
- A ray reads 13 voxels from 4 m to 519 m, each step 1.5 times the last, at a voxel level of
  detail about as coarse as the step.
- Checked when the shape changes, when the grid has moved by a quarter of its radius (every
  5 s at most), and once a minute near voxels, as they may have been dug away, or every 10
  minutes elsewhere. Grids away from any voxels cost only the pruning tree query. The rays run
  on a background thread.
- A grid waits for its first check before any player gets it, so a hidden base doesn't flash up
  when the server starts. Its shapes are built all the same, the check needs them.
- Against flicker at the limit a visible grid is hidden only after it was buried in every check
  for 30 s, and a hidden one shows again below 80% of the limit (40% by default).
- In a cluster every node leaves its hidden grids out of its report, and tells the WA that one
  that went underground is gone, not parked: the index would keep it where it was last visible.
  It tells so every 30 s about each buried grid it has, as the WA may know it from the node it
  came from, whose last report can be late, or from an index saved by an older version. The
  nodes also don't count hidden grids in the census, so the reconcile drops a record that is
  left.
- Only the node that simulates a grid reports it. After a node change the old node may keep a
  ghost of it, whose place could be out of date.
- The times above are real ones. A cluster node without players ticks at a few Hz, so there game
  time would stretch the 30 s to minutes.
- The shapes and their hashes didn't change, so the packs stay valid. The grid pack may have
  shapes of hidden grids. That is harmless: a client draws a grid only after the server sent
  its state.

## Asteroids (SE-383)

`VoxelSource`: one impostor per asteroid (`MyVoxelMap`), never planets, which the game draws
from afar anyway.

- Only the asteroids a client doesn't have by itself. Procedural asteroids nobody edited are
  generated by every client within its view distance, so they are skipped. The rule is the one
  of `MyVoxelReplicable.ShouldReplicate`: `Save || ContentChanged || BeforeContentChanged`.
- Saved and edited asteroids replicate farther than grids: `MyVoxelReplicable` inflates their
  AABB to `ViewDistance/√3` per axis around the player (8.66 km at the default 15 km). The
  server uses that range, minus the margin, instead of the sync distance for them.
- Shape: the storage is read at the coarsest voxel level of detail that still has the wanted
  number of voxels along the longest axis (`IMyStorage.ReadRange` with content and material),
  one cell per voxel above the iso level. Colors come from the material's mined ore through a
  small table (stone, iron, ice and the rest), on a background thread.
- Quads are shaded with smoothed normals: an asteroid seen along an axis would otherwise be
  one flat color. Each level pools the voxels' content into its cells as a fill, the share of
  the cell inside the rock, blurs it by a Gaussian of one cell, and every face takes the
  gradient at its center, halfway to the empty cell in front (`AsteroidSmoothNormals`,
  SE-710). Before that the normal was the gradient of the filled cells, blurred by 1.5 cells,
  one per cell: it followed the cells' blocks, and the coarse levels a ring gets under the
  quad budget looked like lit cubes. That is still what `AsteroidSmoothNormals` off gives,
  with the same content hashes, so caches and packs of it stay valid. A quad has one color,
  so a face can't shade across itself; turning the faces of a cell with the rock is what
  brings the coarse levels closer to it. `tests/asteroid_normals.py` measures both against a
  made-up rock, ray marched, at the size each level is drawn at.
- The two coarsest levels read, 8 and 16, are pooled from voxels two levels finer: a cell is
  filled when at least 30% of its voxels are (`PooledFill`). The game's coarse voxels are
  point samples: `MyCompositeShapeProvider` evaluates the rock's shape at the voxel's corner,
  and an edited storage's octree keeps the value of one of the 8 finer voxels
  (`MyOctreeNode.SignedDistanceFilter`), so thin parts fall between them. Read at its own
  voxel level, level 16 covered 0.71 of the asteroid's area and level 8 looked half as large
  as level 16; pooled at half, levels 8 and 16 still covered 0.81 and 0.93, as the cells
  along the silhouette hold only the rock's thin rim (SE-722, `tests/asteroid_levels.py`).
  Level 8 also gets at least 6 cells across a rock that is small for its voxel storage. A
  change to how the levels are read bumps `VoxelShapes.LevelsVersion`, which is in the
  content hash and the asteroid settings, so caches, packs and known hashes of the old
  shapes aren't used. Levels 4 and 2 are downsampled from 8, a cell filled when
  half of its 8 children are (or any, if the rock would vanish). Level 16 costs about 15
  times the quads of level 8 (513 instead of 34 for a 512 m one), so far rocks stay coarse.
- The mod dims asteroid impostors that are small on screen: from 27 pixels in radius on a
  1080p screen down to 0.82 times as bright under 13 pixels, where the real asteroids look
  darker than their lit impostors.
- With `AsteroidOcclusion` on, their colors get ambient occlusion baked in, so pits and
  crevices darken like the real ones. It's on by default. In 8-direction comparisons it made
  the impostors closer to the real asteroids at some distances and farther at others, for twice
  the build time.
- Signature: a counter of the storage's `RangeChanged` events, so mining or a blast rebuilds it
  (at most every `RebuildSeconds`).
- Frame: the voxel map's world matrix; asteroids don't move.

Quads of a 512 m asteroid without occlusion: 6, 38, 192, 513, 3635 and 14858 for levels 2
to 64, 10 bytes each, about 3% more with occlusion. Asteroids are much more detailed than box-like grids, so they take most of the quad
budget when large on screen.

## Procedural asteroids (SE-2173)

`VoxelSource` skips the procedural asteroids nobody edited: every client generates those within
its view distance (`MyProceduralWorldGenerator.TrackEntity` tracks the character with that
radius) and draws them. Beyond it they exist on no machine, not even the server, which
generates them only around its players too. On a world of procedural asteroids, the usual
one, nothing showed between the view distance and `MaxDistance`. `ProceduralSource` fills that
gap without creating entities:

- Seeds: a copy of the game's `MyProceduralAsteroidCellGenerator`, made under the world's seed
  so its density function is the game's, with the game module's density functions copied in
  before each pass (a planet adds one that clears the asteroids around it). Its
  `GenerateProceduralCell` gives a cell's seeds the way the game's does, on a background
  thread: the copy has its own scratch list, which the game's isn't safe to share. A seed
  becomes the asteroid's entity id (`GetAsteroidEntityId` of its storage name), its storage
  size and its box, all as `GenerateObjects` would place it. Seeds in the generator's
  existing seeds (asteroids deleted from the world) are left out, and so is an id that
  `VoxelSource` has: an edited asteroid is saved and real.
- A pass a second, one at a time: per viewer, the cells nearest first, out to where the
  largest asteroid the generator makes (1024 m) is `MinPixels` across, or `MaxDistance`. Every
  seed within the view distance goes in, so its impostor stays until the client draws the
  real one; beyond that the `MaxImpostorsPerPlayer` largest on screen. Once a cell's nearest
  point is too far for any asteroid in it to beat the smallest of those, the pass stops. In
  the Empty World (density 0.35, cells of 18.4 km) that was 4800 cells around a player,
  generated in 220 ms in all, where the 1024 m asteroids could be seen out to 450 km. A pass
  generates cells for at most 200 ms and hands over what it has; the next one goes on. Once
  the cells are there a pass takes about 4 ms. Cells stay in memory while a pass needs them,
  and 30 passes after.
- Picks: like replicated asteroids, the client already has the real one within its view
  distance of the replication center (less `ReplicationMargin`), so the server holds an
  impostor there only while the client's asteroid streams in. The client hides it once it
  draws, as it does for any asteroid.
- Levels: a client that picks its asteroids (see "Client-picked asteroids") fits them to its
  view from the levels it has. The server sends levels up to 32 of each, and level 64 only of
  one near enough to want more than 16 cells across (`Streamed`, 40 pixels: a 1024 m asteroid
  within about 34 km, or one zoomed in on). That holds for every client-picked asteroid, also
  a mined one whose new version goes to every client.
- Quad budget, for an older mod the server picks for: a field gives a player thousands of them, and squeezed evenly into
  `MaxQuadsPerFrame` (see "Levels" above) 4000 came out at about 4 quads each: boxes of
  level 2 a few dozen pixels wide on a 2880 pixel wide screen. So before the even squeeze
  takes anything below the level its on-screen size wants, the smallest procedural ones on
  screen are left out (`LeaveOutProcedural`): the near ones keep their detail, the far dots
  go. Allowed down to a quarter of the size (two levels coarser), 1848 of 4000 stayed, but
  their cells showed as blocks a dozen pixels wide. Saved asteroids and grids keep the even
  squeeze. The per-player minute line counts both, the most in one pick: those squeezed
  below their level and the procedural ones left out.
- Build: on a build thread, `MyCompositeShapeProvider.CreateAsteroidShape` under the seed the
  game generates it with (`GetObjectIdSeed`), in a `MyOctreeStorage` of its size. The storage
  is read like a real asteroid's (see "Asteroids"). The content hash is the seed's: the
  asteroid settings, the generator version, the seed, the size, the finest level and the
  game version, so a cache hit reads no voxels. The shape cache keeps them by entity id like
  the others.
- All levels at once: level 64 is about 90% of an asteroid's build (84 of 89 ms CPU for a
  1024 m one) and of its bytes, and far asteroids never show it. Built only for the near
  ones, the 4000 took 130 MB of the shape cache and 16 ms CPU each instead of 552 MB and
  41 ms, but each asteroid that came near was built a second time, and a client got its
  levels twice. Now each is built once with every level and cached; what saves the bytes is
  that a far one's level 64 isn't sent (see "Levels" above).
- Building order: missing shapes go by their largest diameter on any player's screen at the
  last picks (`ImpostorEntry.Pixels`), then by radius, so near ones come before far ones of
  the same size. That holds for grids and saved asteroids too.
- Never in the asteroid pack, never built for every entry on a cluster node (`BuildAll`), as
  every node can build them for its own players.
- Self-check: once the game generated a picked asteroid within a player's view distance, its
  box is compared to the seed's. The minute's log line counts both: `Procedural asteroids in
  the last minute: ... N placed as the game placed them, 0 not`. It caught the half voxel
  `MyVoxelBase.InitVoxelMap` moves every voxel map by (`OffsetVoxelMapByHalfVoxel`).
- A generator that rotates asteroids (`RotateAsteroids`, none of the game's) gets none.

## Safe zones (SE-660)

`SafeZoneSource`: one impostor per enabled safe zone, so players see from afar where the
protected areas are. Disabled zones protect nothing and the game draws them white with
another texture, so they are left out. The zone builder's `IsVisible` flag is ignored: the
game never reads it and draws those zones anyway.

- The shape is not a cell grid but the zone itself (`ZoneShape` in `Protocol.cs`, 17 bytes):
  a leading 0 where other shapes have their level, sphere or box, the half extents and the
  zone's color. The frame is the zone's world matrix.
- The mod draws it as a translucent shell of flat quads in the zone's color: one per side of
  a box; a single one facing the camera for a sphere up to 1.25 pixels in radius on screen,
  around a larger one 8 by 4 (32 quads) under 6 pixels, 16 by 8 (128) under 25 and 32 by 16
  (512) above, which keeps the outline within about half a pixel of a circle. Seen face on a
  quad covers 2% of the light behind it;
  where the line of sight grazes it, up to 82% and paler, so the zone shows as a thin rim
  like the game's shield (fitted to comparison sheets, see [Safe zones](SafeZones.md)). The
  far half is drawn before the impostors inside the zone, the near half after them. Both
  halves are drawn, so a zone counts with all its quads against `MaxQuadsPerFrame`, where
  grids and asteroids count with those on their faces towards the camera.
- Zones go first among a player's `MaxImpostorsPerPlayer`. They are always built, even when
  nobody is shown them, because the impostors inside them need them.

The game draws a zone's surface with a distorting shield effect, which blurs and tints what
is inside. Impostors are billboards drawn after tone mapping, so they show undistorted on top
of it. The state of a grid or asteroid impostor whose AABB center is inside an enabled zone
therefore carries the zone's color (`Tint`, 4 bytes, alpha 0 outside of zones). The mod
blends its quad colors 35% towards the zone's surface color, the zone's color 60% of the way
to white (`ZoneTint`, `ZoneTintPale` in the renderer), fitted to comparison sheets. With
`SafeZoneLowerLevel` (off by default, SE-709) it also gets one level of detail lower than it
would outside. The level picked before the drop is kept for the hysteresis, so the drop
doesn't repeat every second. A zone that also holds the player's camera counts for neither:
its surface isn't between the two, and the impostors seen from there stand in for grids
still streaming in, which should show at their best.

On a cluster, admin zones are on every node (the cluster plugin's `AdminSafeZones`), so each
node shows them itself, like asteroids. The zone of a safe zone block travels with the
block's grid, so nodes report it to the World Authority like a grid entry, located by the
partition of the block's grid. Other nodes show it through `RemoteSource` and use it for the
impostors inside it.

## Cluster

Grids of other nodes are not on the local node in any form. Partitions that have been quiet
and far from players for a while are hosted by no node at all, which is where most far grids
are. So far view needs their records from elsewhere. `ServerPlugin/Cluster` does it with the
Magnetar Plugin SDK (`PluginSdk.Clustering`); the client side is unchanged.

- Every 5 s each node reports its grid entries to the World Authority (topic `report`): records
  (id, version, frame, velocity, AABB) that changed noticeably since the WA acknowledged the
  last report, and the ids that are gone. Gone means released when the entry's partition left
  the node (handover or offline), deleted otherwise. Since SE-1090 a node notes how each grid
  closed: the cluster closes the grids it hands over, takes offline or drops inside its
  `ClusterCloseScope`, which the bridge reads by reflection, as the PluginSdk has no such call.
  Every other close is a delete. Before, a delete counted as a release when the grid's partition
  was gone by the next report: the cluster releases an emptied partition a frame or two after
  the delete, and a split or merge renumbers it. The WA then kept the grid's record, and every
  node its impostor. Without the scope (another cluster plugin) the partition decides as before.
  The shapes of new versions go first (`shape-chunk`, see below).
- The WA merges the reports into the index. A released record stays, without an owner, until
  some node reports the grid again: that is how grids of offline partitions stay visible. A
  gone report counts only from the node the WA last heard the grid from, with one exception
  since SE-1145: any node may delete a released record. A failed handover's target reports the
  grids while it holds the import and releases them with the discard, but the source keeps
  them, and before the change its deletes were ignored for good. Every 5 s the WA broadcasts the
  changes to the nodes (`index`) as consecutive revisions.
- A grid that parks between two reports of its node never reports where it stopped. So with
  every reconcile round the WA takes the positions of the parked grids from the gateway's list
  and sets their speed to 0 (SE-3271). A record its node has not released waits one more round
  and is corrected if the grid is still parked and the record didn't change: the node may be
  dormant or gone. If the grid was loaded in the meantime, the node's report is newer than the
  list and stays. The partition table has no positions.
- The WA reconciles every 15 s (SE-1145): it asks every node (`census`) which of its grid
  records they hold, up to 4000 at a time round the index, leaving out the grids the cluster
  has unloaded, which it reads from the gateway (`CLUSTER_GATEWAY_REGISTRY`, the PluginSdk has
  no view of them). `OfflineGridList` reads both generations of the gateway API (SE-2989): the
  offline partitions' table of clusters up to 0.3.87 (`/registry/partitions/offline`) and the
  offline units' grids of the units-only cluster (`/registry/units/offline/grids`), where each
  mechanical group of grids is a unit and the PluginSdk shows the units as partitions. It asks
  the unit route first every round and the partition route only when the gateway has no unit
  route (404), so the plugin works before and after the cluster's upgrade and after a
  rollback. Only ready nodes answer, so a round with no answer at all is skipped. A record
  that no node holds for a minute goes. A docked ship counts as not held, because it shows as
  part of what it is docked to and a record of its own is from before (SE-3162). It goes without its
  shapes, which the cache keeps by its own rules. That clears what no report ever removes:
  records of a crashed node's deleted grids, of a failed handover, and orphans of a saved index
  whose partition no longer exists. A round that can't ask every node or the gateway changes
  nothing, so a cluster without the gateway's list never drops a record this way. The same
  goes while the registry doesn't know the grids of every offline unit yet (`unknown` above 0,
  the nodes read them from the saves one unit at a time).
- A node that missed a revision, or started after the last one, loads the whole index in pages
  (`snapshot`).
- On each node, `RemoteSource` turns the other nodes' records into entries. They skip the
  replication cube test, another node's grid is never replicated to this node's players. Their
  shapes come from the WA's cache by id and version (`shape-get-chunk`).
- Nodes build every local grid entry, not only the ones their own players see, since players on
  other nodes may need them.
- The reply to a report carries the WA's instance id. A new one (a WA restart) makes the nodes
  report everything again.
- The WA saves its index (`Storage/Impostors/Cache/index.bin` in its data folder, at most once a minute
  after a change) and loads it when its world is loaded, if the file is of the same world.
  The loaded records are offline until a node reports them, which keeps the grids of offline
  partitions visible across a WA restart. Reports carry each record's partition. A node whose
  entries are all built and which knows the WA's instance adds the partitions it has owned for
  30 s to its report, and the WA drops the loaded records of those partitions it didn't
  report: grids deleted while the WA was down.
- Asteroids are not reported: saved voxel maps are replicas on every node already, each node
  builds them itself.
- The WA's shape cache is the cluster's only one (SE-648). It keeps the shapes on disk like a
  single server's cache, and a node's build asks it (`cache-get-chunk`, by id and content hash)
  before building. Grid shapes reach it with the reports, which carry the content hash now;
  nodes send the shapes of asteroids and admin safe zones they built too, so the next node to
  build one finds it. A deleted grid leaves the cache, a released one stays. After a WA
  restart, `shape-get-chunk` reads shapes the WA no longer has in memory from the disk.
- The WA keeps shapes in memory only for the ids of its index (SE-1412). Once a minute it
  drops the ones that had no record at the previous sweep too, deleted grids, asteroids and
  anything read back from disk, and pushes that got no chunk further; the disk keeps them.
  It logs `cluster shapes: N in memory` with each sweep. Nodes remember only the last
  version they pushed of each id.
- Shapes cross the cluster as one blob per entry, all its levels packed as in the disk cache's
  files, in chunks of 60 KiB (SE-704): the SDK's payload limit is 64 KiB, and the finest level
  of a 512 m asteroid is about 150 KB. A push sends all chunks at once, and the WA counts the
  new version only when every chunk is in. A fetch asks for all levels in one request: the
  first reply carries the blob's length, and the node asks for the remaining chunks all at once.
  Failed pushes and fetches log a warning.
- Safe zones of blocks are reported like grids, admin safe zones are not (see "Safe zones").

The same shape as the cluster's `AntennaGraphService`, which learned that full resends don't
scale: deltas, a periodic cadence and rare full loads. Records are about 100 bytes, 500 go in
one message under the SDK's 64 KiB payload limit.

## Budgets

| Where | Budget |
|---|---|
| Server game thread | one scan per second; a build's snapshot copies every cube of the group, 2 ms of snapshots per tick |
| Server background | a quarter of the cores at a time (2 to 4), half the cores while writing the asteroid pack |
| Server, procedural asteroids | a pass a second on a background thread, generating seed cells for at most 200 ms; their builds share the build slots |
| Server, new grid groups | `NewGridBuildsPerMinute` (30) first builds per minute of groups found after the world loaded, the largest first; the pieces of a ship shot apart don't all build at once (SE-1412) |
| Network per player | `ShapeBytesPerSecond` (32 KB/s) for shapes, about 74 bytes per moving impostor per second |
| Client | `MaxQuadsPerFrame` quads per frame (16384) |
| Client plugin, render thread | its `PrepareList` patch: 7 µs per frame, 25 µs while every 14th frame is over the limit by 1182 impostor quads, 0.7 ms at most (`tests/billboards.py`, about 33000 billboards, Ryzen 9800X3D) |

Typical shapes, measured on the test grids: see the test results in the ticket.

## Testing

`tests/local.py` checks the client plugin's service for the local player, offline and on a
lobby host with a joiner (`IMP_MODE=lobby`, over DirectTransport).

`tests/scenario.py` starts an isolated Magnetar server with the plugin and a probe plugin
(`tests/probe`), and a headless client without the Impostors plugin that gets the mod from
the world's mod list. Both take the mod from a local folder under a stand-in Workshop id. The
mod writes `stats.txt` into its local storage when a `debug` file is there, which is how the
script checks what the client has and draws. See the script's docstring for running it.
