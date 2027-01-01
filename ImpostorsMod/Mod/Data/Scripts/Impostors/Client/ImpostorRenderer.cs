using System;
using System.Collections.Generic;
using Sandbox.Definitions;
using Sandbox.Game;
using Sandbox.Game.Entities;
using Sandbox.ModAPI;
using VRage.Game;
using VRage.Game.Components;
using VRage.Library.Utils;
using VRage.Utils;
using VRageMath;
using VRageRender;

namespace Impostors
{
    // Draws the impostors a server running the Impostors plugin sends: grids and asteroids
    // beyond the sync distance, as flat shaded quads. The mod runs on multiplayer clients only.
    //
    // The client plugin compiles this file too, so Pulsar players get impostors on servers
    // whose world doesn't list the mod. That copy stands down when the mod is loaded. In an
    // offline game or on a lobby host the plugin loads the mod even when the world doesn't list
    // it, and the mod's copy draws for the local player, from the plugin's service in the same
    // process through mod messages (ToLocalServerMessage, FromLocalServerMessage). Without the
    // mod there the plugin's copy does, with the service's delegates (ToLocalServer,
    // FromLocalServer).
    [MySessionComponentDescriptor(MyUpdateOrder.BeforeSimulation)]
    public class ImpostorRenderer : MySessionComponentBase
    {
        // Most quads drawn per frame, the server's MaxQuadsPerFrame once it welcomed us
        private int maxQuads = 16384;

        // The light of a quad: the ambient light plus Diffuse times the sun's, which falls
        // off from the sun's side to the terminator and Wrap past it: (cos + Wrap) /
        // (1 + Wrap), where cos is between the quad's normal and the sun. The game's eye
        // adaptation and tone mapping make sunlit sides brighter than plain Lambert shading
        // would; faces facing the sun go above 1 and saturate. Fitted to real asteroids and
        // grids with the sun at 0 to 180 degrees from the line of sight under the game's and
        // Seed 2's environments (tests/asteroid_calibration.py fit, SE-1685). Grids carry
        // more light than rock: their armor's metal and gloss reflect the sun and the sky.
        //
        // The ambient light (see AmbientPerSkybox) is scaled by Ambient: grids reflect about
        // twice as much of the sky.
        //
        // The client plugin draws the quads before tone mapping (see BillboardPriority), so
        // their light goes through the game's eye adaptation and tone curve like the real
        // asteroids' instead of reaching the screen as it is. Those quads take the Hdr terms,
        // fitted the same way with the plugin on (IMP_PLUGIN=1 fitgrid, SE-1798): grids came
        // out as close with their own terms. The asteroids' are fitted under a fixed exposure
        // instead (see ReferenceSunIntensity).
        private struct LightTerms
        {
            public readonly float Diffuse;
            public readonly float Wrap;
            public readonly float Ambient;

            public LightTerms(float diffuse, float wrap, float ambient)
            {
                Diffuse = diffuse;
                Wrap = wrap;
                Ambient = ambient;
            }
        }

        private static readonly LightTerms VoxelLight = new LightTerms(1.4f, 0.1f, 0.85f);
        private static readonly LightTerms GridLight = new LightTerms(2.6f, 0.35f, 2.1f);
        private static readonly LightTerms HdrVoxelLight = new LightTerms(2.6f, 0.1f, 0.85f);
        private static readonly LightTerms HdrGridLight = GridLight;

        // Against space the eye adaptation exposes the sunlit sides nearly white, so a fit
        // under it can't see their strength: the Hdr voxel terms above are fitted under a
        // fixed exposure that keeps them gray (asteroid_calibration.py IMP_EXPOSURE=3,
        // SE-2108), where Octahedron - Seed 2's environment (SunIntensity 150) wants them
        // stronger and the game's own (50) weaker. The real asteroids take about 1.4 times
        // the light for 3 times the SunIntensity, so the sun term follows its cube root,
        // relative to Seed 2's.
        private const float ReferenceSunIntensity = 150f;
        private float sunScale = 1f;

        // Sides away from the sun and everything in a planet's shadow get only the ambient
        // light. The game lights voxels there with its environment map, the skybox scaled by
        // the world's EnvSkyboxBrightness and AmbientDiffuseFactor, and on screen they come
        // out about as bright as the square of EnvSkyboxBrightness. The renderer takes both
        // from the environment definition, times AmbientPerSkybox, fitted to screenshots of
        // a real asteroid in shadow and on its dark side: 0.06 under the game's own
        // environment (EnvSkyboxBrightness 2, nearly black), 0.375 under the one of
        // Octahedron - Seed 2 (5). The skybox texture's own brightness and tint stay out.
        private const float AmbientPerSkybox = 0.015f;
        private float ambient = 0.06f;

        // The tint and direction of that light: the asteroid pack's ambient cube (see
        // AsteroidPack.AmbientCube), six colors relative to the gray level above, blended
        // per quad by its normal. Null without one: gray from every side.
        private Vector3[] ambientCube;

        // Planets shade the impostors behind them, faked from a sphere per planet: the
        // sunlight fades out while the ray from the impostor to the sun passes from Top down
        // to sea level (AverageRadius), and is gone below. Top is the highest cloud layer of
        // the game's planets, about as far above the hills as they rise above sea level
        // (MyRenderComponentPlanet, the cloud layers aren't whitelisted for mods), plus a
        // quarter more. Without an atmosphere it's the hilltops. Ambient light stays.
        private const float CloudTop = 2f;
        private const float AboveClouds = 1.25f;
        private const int PlanetTicks = 600;
        private readonly List<PlanetShade> planets = new List<PlanetShade>();
        private readonly HashSet<VRage.ModAPI.IMyEntity> planetEntities =
            new HashSet<VRage.ModAPI.IMyEntity>();

        private struct PlanetShade
        {
            public Vector3D Center;
            public double Ground;
            public double Top;
        }

        // Small asteroids: under about 27 pixels in radius on a 1080p screen the real ones look
        // darker than lit impostors, down to 0.82 times as bright under 13 pixels. Fitted to
        // screenshots of real asteroids from 8 directions; near ones already match.
        private const float SmallBrightness = 0.82f;
        private const float SmallFromPixels = 13f;
        private const float SmallToPixels = 27f;

        // Small grids go the other way: under the same sizes the real ones carry more light
        // than their impostors (0.68 to 0.82 of it at level 16, measured against dark
        // backgrounds), the coarser levels under 16 even less
        private const float SmallGridBrightness = 1.35f;

        // Safe zones, fitted to comparison sheets of real ones: nearly clear seen face on, a
        // thin pale rim where the line of sight grazes the surface. The share of light behind
        // the surface it covers face on, the share added at the rim and how fast it falls off,
        // and how much the rim pales towards white.
        private const float ZoneAlpha = 0.02f;
        private const float ZoneRimAlpha = 0.8f;
        private const int ZoneRimPower = 6;
        private const float ZoneRimWhite = 0.4f;

        // The same for a zone drawn as a single quad: what both sides of the coarsest sphere
        // cover and pale on average over its disk
        private const float ZoneDotAlpha = 0.087f;
        private const float ZoneDotWhite = 0.085f;

        // An impostor inside a safe zone is seen through the zone's surface: its colors are
        // blended ZoneTint towards the surface's color, the zone's color ZoneTintPale of the
        // way to white. Fitted to the colors of a ship in a zone, real against impostor, in
        // comparison sheets (least squares): the real ship is lighter and keeps its hue,
        // blended towards the zone's own color it came out blue.
        private const float ZoneTint = 0.35f;
        private const float ZoneTintPale = 0.6f;

        // A real entity draws itself this long after it got into the scene with its render
        // objects, ticks: the game fades new grids and safe zones in over up to a second
        // (MaxTransitionInSeconds). Checked every ReadyCheckTicks.
        private const int ReadyTicks = 60;
        private const int ReadyCheckTicks = 10;

        // An asteroid draws nothing until its clipmap's first meshing pass is done, then fades
        // in. The client plugin sends the asteroid's id here when that pass is done; without
        // it the impostor stays this long, ticks.
        public const long VoxelLoadedMessage = 4721300002;
        private const int VoxelReadyTicks = 300;
        private readonly Dictionary<long, uint> loadedVoxels = new Dictionary<long, uint>();

        // Re-sort a shape's quads when the view direction turned by about 3 degrees
        private const float ResortCosine = 0.9986f;

        // A copy of the game's Square material under a name of our own (Data/
        // TransparentMaterials.sbc), so the client plugin can tell impostor quads from other
        // billboards when a frame has more of them than the game draws
        public const string MaterialName = "ImpostorSquare";
        private static readonly MyStringId Material = MyStringId.GetOrCompute(MaterialName);

        // The client plugin sends an int here every tick through the mod messages: how many
        // quads the next frame has room for after every other billboard of the last one
        public const long BudgetMessage = 4721300001;
        private const int BudgetTicks = 10;
        private int frameBudget;
        private int frameBudgetTick = -BudgetTicks - 1;

        // The client plugin sends true here every tick while it draws the impostor quads
        // before tone mapping (see BillboardPriority), where they take the Hdr light terms
        public const long HdrMessage = 4721300006;
        private int hdrTick = -BudgetTicks - 1;
        private bool Hdr => tick - hdrTick <= BudgetTicks;

        // The client plugin sends a Vector2 here every tick: how much of the sky (X) and of
        // something a kilometer or more away (Y) the weather's fog covers, 0 to 1. Mods can't
        // read it. The game fogs the scene before the impostors are drawn, so they fade out by
        // it and the fogged scene behind them shows through (SE-3089).
        public const long FogMessage = 4721300007;
        private int fogTick = -BudgetTicks - 1;
        private Vector2 fog;

        // Less than this left of an impostor can't be seen, it isn't drawn
        private const float MinClear = 0.004f;

        // Other mods get the voxel materials of the asteroids drawn as impostors from the world's
        // asteroid pack (see AsteroidMaterials): this delegate goes out on this channel once the
        // renderer starts, and again to anyone sending a string on it.
        public const long MaterialsApiMessage = 4721300005;
        private Func<Vector3D, Vector3D, Dictionary<string, int>, long> materialsApi;

        private readonly Dictionary<long, ClientImpostor> impostors =
            new Dictionary<long, ClientImpostor>();
        private readonly List<ClientImpostor> visible = new List<ClientImpostor>();
        private readonly List<long> dropped = new List<long>();

        // Every shape the server sent, it switches to one of them or shows a removed impostor
        // again with a state only
        private readonly ShapeStore<ClientShape> store = new ShapeStore<ClientShape>();

        // Shapes coming in chunks (SE-2527): in the store already, empty until all of it came
        private readonly ChunkReceiver chunks = new ChunkReceiver();

        // For stats.txt: the tick the last shape arrived, inline or in chunks
        private int lastShapeTick = -1;

        // The shapes of earlier sessions on disk; for the local player one in memory for the
        // asteroids the pack doesn't have, otherwise null. Caching what it gets once the Inventory
        // went out.
        private ShapeCache cache;
        private bool caching;

        // The world's asteroid pack, announced with the disk cache in the Inventory (see
        // AsteroidPack); null without one. The client plugin turns it off with UsePack, and
        // names the mod with PackMod (0 for any of the world's mods).
        private AsteroidPack pack;

        // The pin told to the server in the Hello (SE-1826): the id of the pack read at the
        // start, 0 for none, -1 for one this mod can't read, and the grid pack's. A server whose
        // pin differs, or a pack we can't read, makes a mismatch: the asteroids are dropped,
        // the early ones and the pack too, and the player is asked to restart the game once.
        private long packId;
        private long gridPackId;
        private string mismatch;
        private bool mismatchShown;

        // The world's grid pack, its id told to the server with the Inventory; null without one.
        // The client plugin turns it off with UseGridPack.
        private GridPack gridPack;
        public static bool UseGridPack = true;
        public static bool UsePack = true;
        public static ulong PackMod;

        // Asteroids of the pack and the disk cache shown before the server sends them, out to
        // the server's asteroid range (the view distance until its Welcome says) and down to
        // its MinPixels; null without a pack or a cache, or with "noearly" in the storage
        private EarlyAsteroids early;
        private double asteroidRange = -1;
        private double minPixels = 3;

        // In the camera's view in the last frame, before the budget (stats)
        private int inView;
        private readonly List<DrawPart> parts = new List<DrawPart>();
        private readonly ByteWriter writer = new ByteWriter(16);
        private readonly List<long> readyIds = new List<long>();
        private readonly List<long> unreadyIds = new List<long>();
        private readonly Vector3[] lefts = new Vector3[6];
        private readonly Vector3[] ups = new Vector3[6];
        private readonly bool[] facing = new bool[6];
        private long serverInstance;

        // The view last reported to the server, while it is zoomed or a spectator camera
        private bool viewZoomed;
        private bool viewReported;
        private bool sentSpectator;
        private Vector3D sentPosition;
        private double sentZoom;
        private Vector3 sentForward;
        private int sentViewTick;
        private int zoomTick;
        private bool active;
        private bool debug;

        // The local player's copy in an offline game or on a lobby host: messages go to and
        // come from the client plugin's service in this process, and every entity is real here
        private bool local;

        // The mod's copy talks to the service through mod messages, as it can't see the plugin.
        // Without the plugin nobody answers its Hello and it draws nothing.
        public const long ToLocalServerMessage = 4721300003;
        public const long FromLocalServerMessage = 4721300004;

        // The plugin's copy calls the service, and draws only when the mod's copy doesn't: the
        // plugin sets ModDrawsLocally while it loads a session with the mod
        public static Action<byte[]> ToLocalServer;
        public static bool ModDrawsLocally;
        public static bool WorldHasMod;
        private static ImpostorRenderer localInstance;

        // Debug: draws the impostors in place of the real entities, which it hides
        private bool compare;

        // Debug: draws no impostors, only what the game itself has
        private bool realOnly;

        // Debug: draws the impostors in sunlight, as if no planet shaded them; the time
        // spent in Sunlight and its calls since the last stats
        private bool unshaded;

        // Surface detail (study): asteroid quads map the ImpostorDetail texture by their
        // position on the asteroid, one tile per detailTile meters, offset per asteroid by a
        // hash of its id. The game samples billboards clamped, so a quad crossing a tile's
        // edge is cut there.
        public const string DetailMaterialName = "ImpostorDetail";
        private static readonly MyStringId DetailMaterial = MyStringId.GetOrCompute(
            DetailMaterialName
        );

        // Without the plugin's early draw the texture lands after tone mapping, at its full
        // contrast: a weaker one for that
        public const string DetailLdrMaterialName = "ImpostorDetailLdr";
        private static readonly MyStringId DetailLdrMaterial = MyStringId.GetOrCompute(
            DetailLdrMaterialName
        );

        // The texture's mean: the quads' color is divided by it
        private const float DetailMean = 0.75f;

        // Meters per tile by default, the storage file "detail" overrides it, 0 turns it off
        private const float DetailTile = 256f;
        private float detailTile = DetailTile;

        // Own billboards, they carry a UV size per quad; three frames of them, the render
        // thread may still read the last ones
        private readonly List<MyBillboard>[] detailPool =
        {
            new List<MyBillboard>(),
            new List<MyBillboard>(),
            new List<MyBillboard>(),
        };
        private int detailFrame;
        private int detailUsed;

        // Stats: asteroid quads drawn with the pattern last frame, and the billboards they took
        private int detailQuads;
        private int detailPieces;

        // Stats: impostors picked for the frame whose drawing stopped at the budget (SE-2465)
        private int cut;
        private int lastDetailQuads;
        private int lastDetailPieces;

        // Debug: lighting terms instead of the fitted ones, for calibration rigs (SE-1685):
        // the sun's term and how far it wraps past the terminator (NaN keeps the fitted
        // ones), and a scale on the fitted ambient light.
        private float diffuseOverride = float.NaN;
        private float wrapOverride = float.NaN;
        private float ambientScale = 1f;

        // Debug: the ambient cube of the storage file "ambient-cube" (the AsteroidAmbientCube
        // setting's format) instead of the pack's, "none" for the gray light
        private Vector3[] ambientCubeOverride;
        private bool ambientCubeOverridden;
        private long shadeTicks;
        private int shadeCount;

        // Impostors behind a planet this frame, and the time of the occlusion tests and their
        // count since the last stats (SE-738)
        private int occluded;
        private long occlusionTicks;
        private int occlusionCount;

        // Debug: draws the impostors moved by this much, next to the real entities (voxel
        // maps can't be hidden on the client)
        private Vector3D shift;
        private readonly HashSet<long> hidden = new HashSet<long>();
        private int tick;
        private int drawnQuads;

        // With --no-render the game has no billboard pool. Only AddQuad and
        // AddBillboardOriented use it. DrawDetail supplies its own billboards,
        // so even a full frame of asteroid detail tells us nothing about the pool.
        private bool pooledQuadDrawn;
        private bool noRenderer;
        private int budget;

        // Impostors drawn while their real entity exists but doesn't draw yet, last frame
        private int standIns;

        // Debug: time spent in SendReady since the last stats, and Ready ids sent so far
        private readonly MyGameTimer timer = new MyGameTimer();
        private long readyTicks;
        private int readySent;

        // Debug: the last impostors that turned ready, as id:drawable tick:ready tick:whether
        // the client plugin reported the asteroid's meshes
        private readonly List<string> readyLog = new List<string>();

        // For stats.txt: removals and shapes taken from the store since the start, impostors
        // outside the view and those over the budget in the last frame
        private int removedCount;
        private int restoredCount;

        // Shapes received and their bytes, and the shapes taken from the disk cache
        private int shapeCount;
        private long shapeBytes;
        private int cachedCount;
        private int packedCount;
        private int culled;
        private int overBudget;
        private int coarser;

        // Bytes of the server's messages, and the last tick the view turned or jumped (see
        // NoteMoves)
        private long receivedBytes;
        private int turnTick = -1;
        private int jumpTick = -1;
        private Vector3 lastForward;
        private Vector3 restForward;
        private int restTick;
        private Vector3D lastEye;

        public override void LoadData()
        {
            if (MyAPIGateway.Utilities.IsDedicated)
                return;

            // On a server only the client plugin's service sends impostors, to the local player
            if (MyAPIGateway.Multiplayer.IsServer)
            {
                if (ModContext == null && (ToLocalServer == null || ModDrawsLocally))
                    return;
                local = true;
                if (ModContext != null)
                    MyAPIGateway.Utilities.RegisterMessageHandler(
                        FromLocalServerMessage,
                        OnLocalMessage
                    );
                else
                    localInstance = this;
                MyLog.Default.WriteLineAndConsole(
                    ModContext != null
                        ? "Impostors: the mod draws for the local player"
                        : "Impostors: the client plugin draws for the local player"
                );
            }
            else if (ModContext == null && WorldHasMod)
            {
                MyLog.Default.WriteLineAndConsole(
                    "Impostors: the world's mod draws; the client plugin's renderer stands down"
                );
                return;
            }

            if (!local)
            {
                MyAPIGateway.Multiplayer.RegisterSecureMessageHandler(Protocol.Channel, OnMessage);

                // While the game loads, so the Inventory can go out with the first Welcome
                if (ShapeCache.MaxBytes > 0)
                {
                    cache = new ShapeCache(ModContext != null);
                    cache.Load(MyAPIGateway.Session.Name);
                }
            }
            if (UsePack)
                OpenPack();
            if (pack != null && cache != null)
            {
                var dropped = cache.DropPacked(pack);
                if (dropped > 0)
                    MyLog.Default.WriteLineAndConsole(
                        "Impostors: dropped "
                            + dropped
                            + " shapes from the shape cache, the asteroid pack has them"
                    );
            }
            if (UseGridPack)
                OpenGridPack();
            MyAPIGateway.Utilities.RegisterMessageHandler(BudgetMessage, OnBudget);
            MyAPIGateway.Utilities.RegisterMessageHandler(HdrMessage, OnHdr);
            MyAPIGateway.Utilities.RegisterMessageHandler(FogMessage, OnFog);
            MyAPIGateway.Utilities.RegisterMessageHandler(VoxelLoadedMessage, OnVoxelLoaded);
            active = true;
            if (pack != null)
            {
                materialsApi = AsteroidMaterials;
                MyAPIGateway.Utilities.RegisterMessageHandler(
                    MaterialsApiMessage,
                    OnMaterialsRequest
                );
                MyAPIGateway.Utilities.SendModMessage(MaterialsApiMessage, materialsApi);
            }

            // Tests put this file into the storage (see StorageExists) to get stats.txt every
            // second and to switch between the real entities and their impostors (see ReadMode)
            debug = StorageExists("debug");

            // Tests turn the early asteroids off with "noearly", for a baseline
            if (
                (cache != null || pack != null || local)
                && mismatch == null
                && !(debug && StorageExists("noearly"))
            )
            {
                // Locally the asteroids are ours to pick too (SE-740), with or without a pack
                // (SE-2173). A cache in memory only, never loaded or saved, keeps the levels of
                // those the pack doesn't have: changed or procedural ones.
                if (local)
                    cache = new ShapeCache(ModContext != null);
                early = new EarlyAsteroids(impostors, cache, pack);
                ReadRange();
            }
        }

        private void OpenGridPack()
        {
            try
            {
                gridPack = GridPack.Open();
            }
            catch (Exception e)
            {
                MyLog.Default.WriteLineAndConsole(
                    "Impostors: failed to read the grid pack: " + e.Message
                );
                return;
            }
            if (gridPack != null)
                gridPackId = gridPack.Id;
            if (gridPack != null)
                MyLog.Default.WriteLineAndConsole(
                    "Impostors: grid pack of mod "
                        + gridPack.ModName
                        + " for \""
                        + gridPack.World
                        + "\": "
                        + gridPack.Count
                        + " shapes, "
                        + gridPack.Bytes / 1024
                        + " KB"
                );
        }

        private void OpenPack()
        {
            var start = timer.ElapsedTicks;
            try
            {
                pack = AsteroidPack.Open(PackMod);
            }
            catch (Exception e)
            {
                MyLog.Default.WriteLineAndConsole(
                    "Impostors: failed to read the asteroid pack: " + e.Message
                );
                packId = -1;
                Mismatch("an asteroid pack this mod can't read (" + e.Message + ")");
                return;
            }
            if (pack == null)
                return;
            packId = pack.Id;
            ambientCube = pack.AmbientCube;
            MyLog.Default.WriteLineAndConsole(
                "Impostors: asteroid pack of mod "
                    + pack.ModName
                    + " for \""
                    + pack.World
                    + "\": "
                    + pack.Count
                    + " asteroids, "
                    + pack.Bytes / 1024
                    + " KB, "
                    + (ambientCube != null ? "ambient cube" : "gray ambient")
                    + ", id "
                    + packId.ToString("x16")
                    + ", index read in "
                    + ((timer.ElapsedTicks - start) * 1000 / MyGameTimer.Frequency)
                    + " ms"
            );
        }

        // The asteroid range and MinPixels of the last Welcome in this world, so the next
        // session shows the early asteroids before the Welcome comes: a line per world, by a
        // hash of its name, in RangeFile, in meters and thousandths of a pixel (no decimal
        // separator, whatever the locale)
        private const string RangeFile = "asteroid-range.txt";
        private const int RangeWorlds = 64;

        private string WorldKey
        {
            get { return ShapeCache.Fnv(MyAPIGateway.Session.Name).ToString("x16"); }
        }

        private List<string> RangeLines()
        {
            var lines = new List<string>();
            if (!StorageExists(RangeFile))
                return lines;
            using (var file = ReadStorage(RangeFile))
            {
                string line;
                while ((line = file.ReadLine()) != null)
                    lines.Add(line);
            }
            return lines;
        }

        private void ReadRange()
        {
            try
            {
                foreach (var line in RangeLines())
                {
                    var words = line.Split(' ');
                    if (words.Length == 3 && words[0] == WorldKey)
                    {
                        asteroidRange = long.Parse(words[1]);
                        minPixels = long.Parse(words[2]) / 1000.0;
                    }
                }
            }
            catch (Exception e)
            {
                MyLog.Default.WriteLineAndConsole(
                    "Impostors: failed to read " + RangeFile + ": " + e.Message
                );
            }
        }

        private void WriteRange()
        {
            if (early == null)
                return;
            try
            {
                var key = WorldKey;
                var lines = RangeLines().FindAll(l => !l.StartsWith(key + " "));
                if (lines.Count >= RangeWorlds)
                    lines.RemoveRange(0, lines.Count - RangeWorlds + 1);
                lines.Add(key + " " + (long)asteroidRange + " " + (long)(minPixels * 1000));
                using (var file = WriteStorage(RangeFile))
                {
                    foreach (var line in lines)
                        file.WriteLine(line);
                }
            }
            catch (Exception e)
            {
                MyLog.Default.WriteLineAndConsole(
                    "Impostors: failed to write " + RangeFile + ": " + e.Message
                );
            }
        }

        // The mod's files are in its local storage. Pulsar compiles the client plugin under a
        // random assembly name, so its copy uses the global storage with an "Impostors." prefix.
        private bool StorageExists(string file)
        {
            if (ModContext != null)
                return MyAPIGateway.Utilities.FileExistsInLocalStorage(
                    file,
                    typeof(ImpostorRenderer)
                );
            return MyAPIGateway.Utilities.FileExistsInGlobalStorage("Impostors." + file);
        }

        private System.IO.TextReader ReadStorage(string file)
        {
            if (ModContext != null)
                return MyAPIGateway.Utilities.ReadFileInLocalStorage(
                    file,
                    typeof(ImpostorRenderer)
                );
            return MyAPIGateway.Utilities.ReadFileInGlobalStorage("Impostors." + file);
        }

        private System.IO.TextWriter WriteStorage(string file)
        {
            if (ModContext != null)
                return MyAPIGateway.Utilities.WriteFileInLocalStorage(
                    file,
                    typeof(ImpostorRenderer)
                );
            return MyAPIGateway.Utilities.WriteFileInGlobalStorage("Impostors." + file);
        }

        protected override void UnloadData()
        {
            if (!active)
                return;

            if (local && ModContext != null)
                MyAPIGateway.Utilities.UnregisterMessageHandler(
                    FromLocalServerMessage,
                    OnLocalMessage
                );
            else if (local)
                localInstance = null;
            else
                MyAPIGateway.Multiplayer.UnregisterSecureMessageHandler(
                    Protocol.Channel,
                    OnMessage
                );
            MyAPIGateway.Utilities.UnregisterMessageHandler(BudgetMessage, OnBudget);
            MyAPIGateway.Utilities.UnregisterMessageHandler(HdrMessage, OnHdr);
            MyAPIGateway.Utilities.UnregisterMessageHandler(FogMessage, OnFog);
            MyAPIGateway.Utilities.UnregisterMessageHandler(VoxelLoadedMessage, OnVoxelLoaded);
            if (materialsApi != null)
            {
                MyAPIGateway.Utilities.UnregisterMessageHandler(
                    MaterialsApiMessage,
                    OnMaterialsRequest
                );
                materialsApi = null;
            }
            active = false;
            impostors.Clear();
            store.Clear();
            chunks.Clear();
            pack = null;
            gridPack = null;
            early = null;
            if (cache != null)
            {
                cache.Save();
                cache.Clear();
                cache = null;
                caching = false;
            }
        }

        private void OnMaterialsRequest(object message)
        {
            if (message is string)
                MyAPIGateway.Utilities.SendModMessage(MaterialsApiMessage, materialsApi);
        }

        // The nearest asteroid impostor on the segment from-to, by its bounding sphere: fills in
        // its voxel counts by material name, as Radio Spectrometry reads them from a loaded
        // asteroid, and returns its entity id. 0 when there is none, or the pack has no
        // materials for it, as for an asteroid mined since the pack was made. Game thread only.
        private long AsteroidMaterials(Vector3D from, Vector3D to, Dictionary<string, int> counts)
        {
            var length = Vector3D.Distance(from, to);
            if (pack == null || length <= 0)
                return 0;
            var ray = new RayD(from, (to - from) / length);
            ImpostorState? nearest = null;
            foreach (var impostor in impostors.Values)
            {
                var state = impostor.State;
                if (state.Kind != ImpostorKind.Voxel)
                    continue;
                var hit = ray.Intersects(new BoundingSphereD(state.Position, state.Radius));
                if (hit.HasValue && hit.Value < length)
                {
                    length = hit.Value;
                    nearest = state;
                }
            }
            return
                nearest.HasValue && pack.Materials(nearest.Value.Id, nearest.Value.Version, counts)
                ? nearest.Value.Id
                : 0;
        }

        public override void UpdateBeforeSimulation()
        {
            if (active && (!local || ModContext != null))
                Update();
        }

        // The client plugin updates its local copy itself: the game keeps the session components
        // to update in a set ordered by priority and type name, where the plugin's copy and the
        // mod's are the same, so with the mod loaded the game updates only the mod's copy
        public static void UpdateLocal()
        {
            if (localInstance != null)
                localInstance.Update();
        }

        private void Update()
        {
            if (tick++ % (Protocol.HelloInterval * 60) == 60)
            {
                writer.Clear();
                writer.Byte(Protocol.Hello);
                writer.Byte(Protocol.Version);
                writer.Byte((byte)(serverInstance == 0 ? 1 : 0));
                writer.Byte((byte)(cache != null ? 1 : 0));
                writer.Byte((byte)(PicksAsteroids ? 1 : 0));
                WritePin();
                writer.Byte(1);
                SendToServer();
            }

            // Not over the loading screen: 10 s into the session
            if (mismatch != null && !mismatchShown && tick > 600)
            {
                mismatchShown = true;
                MyLog.Default.WriteLineAndConsole("Impostors: restart popup shown");
                MyAPIGateway.Utilities.ShowMissionScreen(
                    "Impostors",
                    "",
                    "Restart the game",
                    Protocol.RestartText + "\n\n(" + mismatch + ")",
                    null,
                    "OK"
                );
            }

            if (cache != null)
                cache.Update();

            if (early != null)
                UpdateEarly();

            // A few View messages per second at most
            if (tick % 10 == 0)
                SendView();

            if (tick % 5 == 0)
                chunks.Update(tick, RequestChunks, Kept);

            if (tick % ReadyCheckTicks == 5)
            {
                var start = debug ? timer.ElapsedTicks : 0;
                SendReady();
                if (debug)
                    readyTicks += timer.ElapsedTicks - start;
            }

            if (tick % PlanetTicks == 1)
            {
                FindPlanets();
                ambient = Ambient();
                sunScale = (float)
                    Math.Pow(
                        MyDefinitionManager.Static.EnvironmentDefinition.SunProperties.SunIntensity
                            / ReferenceSunIntensity,
                        1 / 3.0
                    );
            }

            if (debug && tick % 60 == 0)
            {
                ReadMode();
                WriteStats();
            }
        }

        // The early asteroids out to the server's range, the view distance until it says, and
        // with the room the server's impostors in view leave in the quad budget. Locally not
        // those the game draws itself, within the far plane.
        private void UpdateEarly()
        {
            var camera = MyAPIGateway.Session.Camera;
            if (camera == null)
                return;
            var used = tick % 10 == 0 ? ServerQuads(camera) : 0;
            early.Update(
                camera,
                tick,
                asteroidRange >= 0
                    ? asteroidRange
                    : MyAPIGateway.Session.SessionSettings.ViewDistance,
                minPixels,
                local ? camera.FarPlaneDistance : 0,
                Math.Max(0, maxQuads - used),
                maxQuads,
                BehindPlanet
            );
        }

        // Quads the server's impostors in view draw, by the same rules as Draw: none for one
        // whose real entity draws or that a planet hides, and a safe zone's mesh for its size.
        // Charged for all of those, a few dozen safe zones and near grids left the asteroids
        // next to nothing, and they came out as boxes (SE-3381).
        private int ServerQuads(VRage.ModAPI.IMyCamera camera)
        {
            var eye = camera.Position;
            var view = MatrixD.Transpose(camera.WorldMatrix);
            var margin = EarlyAsteroids.ViewMargin(camera);
            var used = 0;
            foreach (var impostor in impostors.Values)
            {
                if (impostor.Early || impostor.Shape == null || RealDraws(impostor))
                    continue;
                var center = impostor.State.Position + shift;
                if (
                    InView(camera, view, center, impostor.State.Radius, margin)
                    && !BehindPlanet(eye, center)
                )
                    used += Cost(impostor, impostor.Shape, eye, false);
            }
            return used;
        }

        // The real entity draws itself. Locally every entity is real, the service sends only
        // those the game doesn't draw.
        private bool RealDraws(ClientImpostor impostor)
        {
            return impostor.Ready && !local && !compare && shift == Vector3D.Zero;
        }

        // Tells the server about a zoomed view or a spectator camera (see Protocol.View): when
        // it starts, changes its zoom by 5%, turns by an eighth of its field of view or moves
        // by ViewMoveMeters, and when it ends
        private void SendView()
        {
            var camera = MyAPIGateway.Session.Camera;
            if (camera == null || serverInstance == 0)
                return;

            var fov = camera.FovWithZoom;
            var size = camera.ViewportSize;
            var zoom = Protocol.Zoom(fov, size.Y);
            var forward = (Vector3)camera.WorldMatrix.Forward;
            var zoomed = zoom >= Protocol.MinZoom;
            var spectator = MyAPIGateway.Session.IsCameraUserControlledSpectator;
            var position = camera.Position;
            var reported = zoomed || spectator;
            if (!reported && !viewReported)
                return;
            if (
                reported
                && viewReported
                && zoomed == viewZoomed
                && spectator == sentSpectator
                && (!zoomed || Math.Abs(zoom / sentZoom - 1) < 0.05)
                && Vector3.Dot(forward, sentForward) > Math.Cos(fov / 8)
                && (
                    !spectator
                    || Vector3D.DistanceSquared(position, sentPosition)
                        < Protocol.ViewMoveMeters * Protocol.ViewMoveMeters
                )
            )
                return;

            writer.Clear();
            writer.Byte(Protocol.View);
            writer.Float(fov);
            writer.UShort((ushort)MathHelper.Clamp(size.X, 1, ushort.MaxValue));
            writer.UShort((ushort)MathHelper.Clamp(size.Y, 1, ushort.MaxValue));
            writer.Float(forward.X);
            writer.Float(forward.Y);
            writer.Float(forward.Z);
            writer.Byte((byte)(spectator ? 1 : 0));
            writer.Double(position.X);
            writer.Double(position.Y);
            writer.Double(position.Z);
            SendToServer();
            if (zoomed && !viewZoomed)
                zoomTick = tick;
            viewZoomed = zoomed;
            viewReported = reported;
            sentSpectator = spectator;
            sentPosition = position;
            sentZoom = zoom;
            sentForward = forward;
            sentViewTick = tick;
        }

        private void SendToServer()
        {
            if (local && ModContext != null)
                MyAPIGateway.Utilities.SendModMessage(ToLocalServerMessage, writer.ToArray());
            else if (local)
                ToLocalServer(writer.ToArray());
            else
                MyAPIGateway.Multiplayer.SendMessageToServer(Protocol.Channel, writer.ToArray());
        }

        // A message of the client plugin's service for the local player
        public static void FromLocalServer(byte[] message)
        {
            if (localInstance != null)
                localInstance.OnMessage(Protocol.Channel, message, 0, true);
        }

        // The same for the mod's copy, as a mod message
        private void OnLocalMessage(object message)
        {
            var bytes = message as byte[];
            if (bytes != null)
                OnMessage(Protocol.Channel, bytes, 0, true);
        }

        // Tells the server which impostors' real entities started or stopped drawing. Inside
        // the replication cube it keeps an impostor until then (see Protocol.Ready).
        private void SendReady()
        {
            // The local player's game has every entity, the service never holds one for it
            if (local)
                return;
            readyIds.Clear();
            unreadyIds.Clear();
            foreach (var impostor in impostors.Values)
            {
                var id = impostor.State.Id;
                if (id == 0)
                    continue;
                var renderId = DrawableRenderId(id);
                var isVoxel = impostor.State.Kind == ImpostorKind.Voxel;
                if (renderId == uint.MaxValue)
                {
                    impostor.DrawableTick = -1;
                    loadedVoxels.Remove(id);
                }
                else if (
                    impostor.DrawableTick < 0
                    || (isVoxel && impostor.VoxelRenderId != renderId)
                )
                    impostor.DrawableTick = tick;
                if (isVoxel)
                    impostor.VoxelRenderId = renderId;

                uint loadedId;
                var meshesLoaded =
                    isVoxel && loadedVoxels.TryGetValue(id, out loadedId) && loadedId == renderId;
                var wait =
                    !isVoxel ? ReadyTicks
                    : meshesLoaded ? ReadyCheckTicks
                    : VoxelReadyTicks;
                var ready = impostor.DrawableTick >= 0 && tick - impostor.DrawableTick >= wait;

                // Early asteroids hide too, but the server doesn't know them
                if (ready != impostor.Ready && debug && ready)
                {
                    if (readyLog.Count == 8)
                        readyLog.RemoveAt(0);
                    readyLog.Add(
                        id + ":" + impostor.DrawableTick + ":" + tick + ":" + (meshesLoaded ? 1 : 0)
                    );
                }
                impostor.Ready = ready;
                if (impostor.Early || serverInstance == 0 || ready == impostor.Reported)
                    continue;
                impostor.Reported = ready;
                (ready ? readyIds : unreadyIds).Add(id);
            }
            readySent += readyIds.Count;

            // 1000 ids of each kind per message stay well under MaxMessageSize
            const int perMessage = 1000;
            for (
                var start = 0;
                start < Math.Max(readyIds.Count, unreadyIds.Count);
                start += perMessage
            )
            {
                writer.Clear();
                writer.Byte(Protocol.Ready);
                WriteIds(readyIds, start, perMessage);
                WriteIds(unreadyIds, start, perMessage);
                SendToServer();
            }
        }

        private void WriteIds(List<long> ids, int start, int count)
        {
            count = Math.Max(0, Math.Min(count, ids.Count - start));
            writer.UShort((ushort)count);
            for (var i = start; i < start + count; i++)
                writer.Long(ids[i]);
        }

        // The real entity is in the scene and has render objects: a streamed grid once its
        // render cells are built, a safe zone once its model is, an asteroid its clipmap. An
        // entity that only exists may still be loading on the creation thread.
        private static uint DrawableRenderId(long id)
        {
            var entity = MyAPIGateway.Entities.GetEntityById(id);
            if (entity == null || entity.Closed || !entity.InScene || entity.Render == null)
                return uint.MaxValue;
            var ids = entity.Render.RenderObjectIDs;
            return ids != null && ids.Length > 0 ? ids[0] : uint.MaxValue;
        }

        // "impostor" in the mode file draws the impostors instead of the real entities,
        // "shift x y z" draws them moved by that vector next to the real ones, "real" draws
        // none of them. " unshaded" after any of them lights the impostors as if no planet
        // shaded them.
        private void ReadMode()
        {
            var mode = "";
            if (StorageExists("mode"))
            {
                using (var file = ReadStorage("mode"))
                    mode = file.ReadToEnd().Trim();
            }
            unshaded = mode.EndsWith(" unshaded");
            if (unshaded)
                mode = mode.Substring(0, mode.Length - " unshaded".Length);
            // "... light D W A" sets the lighting terms
            diffuseOverride = float.NaN;
            wrapOverride = float.NaN;
            ambientScale = 1f;
            var light = mode.IndexOf("light ");
            if (light >= 0)
            {
                var terms = mode.Substring(light + "light ".Length).Split(' ');
                if (terms.Length == 3)
                {
                    diffuseOverride = float.Parse(terms[0]);
                    wrapOverride = float.Parse(terms[1]);
                    ambientScale = float.Parse(terms[2]);
                }
                mode = mode.Substring(0, light).Trim();
            }
            detailTile = DetailTile;
            if (StorageExists("detail"))
            {
                using (var file = ReadStorage("detail"))
                    float.TryParse(file.ReadToEnd().Trim(), out detailTile);
            }
            ambientCubeOverridden = StorageExists("ambient-cube");
            ambientCubeOverride = null;
            if (ambientCubeOverridden)
            {
                using (var file = ReadStorage("ambient-cube"))
                {
                    var text = file.ReadToEnd().Trim();
                    if (text != "none")
                        ambientCubeOverride = AsteroidPack.ParseAmbientCube(text);
                }
            }
            var words = mode.Split(' ');
            shift = Vector3D.Zero;
            if (words.Length == 4 && words[0] == "shift")
            {
                shift = new Vector3D(
                    double.Parse(words[1]),
                    double.Parse(words[2]),
                    double.Parse(words[3])
                );
                mode = "";
            }
            compare = mode == "impostor";
            realOnly = mode == "real";

            foreach (var id in impostors.Keys)
            {
                var entity = MyAPIGateway.Entities.GetEntityById(id);
                if (entity == null)
                    continue;
                if (compare && entity.Visible)
                {
                    entity.Visible = false;
                    hidden.Add(id);
                }
                else if (!compare && hidden.Remove(id))
                {
                    entity.Visible = true;
                }
            }
        }

        private static string Vec(Vector3 v)
        {
            return v.X.ToString("0.000")
                + ","
                + v.Y.ToString("0.000")
                + ","
                + v.Z.ToString("0.000");
        }

        // The quads a safe zone draws at the current camera
        private string ZoneStats(ClientImpostor impostor)
        {
            var camera = MyAPIGateway.Session.Camera;
            if (impostor.Shape == null || !impostor.Shape.IsZone || camera == null)
                return "";
            return " zonequads=" + ZoneQuads(impostor, camera.Position).Length;
        }

        // Where an impostor is on screen, in pixels, and its radius there
        private string ScreenPosition(ImpostorState state)
        {
            var camera = MyAPIGateway.Session.Camera;
            if (camera == null)
                return "";
            var entity = MyAPIGateway.Entities.GetEntityById(state.Id);
            var center = (entity != null ? entity.WorldAABB.Center : state.Position) + shift;
            var radius = entity != null ? entity.WorldAABB.HalfExtents.Length() : state.Radius;
            var local = Vector3D.TransformNormal(
                center - camera.Position,
                MatrixD.Transpose(camera.WorldMatrix)
            );
            if (local.Z >= 0)
                return " screen=behind";
            var t = Math.Tan(camera.FovWithZoom / 2);
            var size = camera.ViewportSize;
            var x = (local.X / (-local.Z * t * size.X / size.Y) + 1) / 2 * size.X;
            var y = (1 - local.Y / (-local.Z * t)) / 2 * size.Y;
            var pixels = radius / -local.Z / t * size.Y / 2;
            return " screen="
                + x.ToString("0")
                + ","
                + y.ToString("0")
                + " radius="
                + pixels.ToString("0.0")
                + " viewport="
                + size.X.ToString("0")
                + "x"
                + size.Y.ToString("0")
                + " distance="
                + (-local.Z).ToString("0");
        }

        private void WriteStats()
        {
            var camera = MyAPIGateway.Session.Camera;
            var text = new System.Text.StringBuilder();
            text.AppendLine(
                "impostors="
                    + impostors.Count
                    + " inview="
                    + inView
                    + " drawn="
                    + visible.Count
                    + " quads="
                    + drawnQuads
                    + " maxquads="
                    + maxQuads
                    + " budget="
                    + budget
                    + " standins="
                    + standIns
                    + " mismatch="
                    + (mismatch != null ? 1 : 0)
                    + " readysent="
                    + readySent
                    + " readylog="
                    + string.Join(",", readyLog)
                    + " readyus="
                    + (readyTicks * 1000000 / MyGameTimer.Frequency)
                    + " culled="
                    + culled
                    + " overbudget="
                    + overBudget
                    + " coarser="
                    + coarser
                    + " cut="
                    + cut
                    + " noshape="
                    + NoShape()
                    + " waiting="
                    + Waiting()
                    + " removed="
                    + removedCount
                    + " restored="
                    + restoredCount
                    + " shapes="
                    + shapeCount
                    + " shapekb="
                    + shapeBytes / 1024
                    + " cached="
                    + cachedCount
                    + " packed="
                    + packedCount
                    + " cachekb="
                    + (cache != null ? cache.Bytes / 1024 : 0)
                    + " cachesaves="
                    + (cache != null ? cache.Saves : 0)
                    + " stored="
                    + store.Count
                    + " storedkb="
                    + store.Bytes / 1024
                    + " sun="
                    + Vec(MyVisualScriptLogicProvider.GetSunDirection())
                    + " planets="
                    + Planets()
                    + " ambient="
                    + ambient.ToString("0.000")
                    + " sunscale="
                    + sunScale.ToString("0.000")
                    + " hdr="
                    + (Hdr ? 1 : 0)
                    + " detailquads="
                    + lastDetailQuads
                    + " detailpieces="
                    + lastDetailPieces
                    + " cube="
                    + ((ambientCubeOverridden ? ambientCubeOverride : ambientCube) != null ? 1 : 0)
                    + " shadeus="
                    + (shadeTicks * 1000000 / MyGameTimer.Frequency)
                    + " shades="
                    + shadeCount
                    + " occluded="
                    + occluded
                    + " occlusionus="
                    + (occlusionTicks * 1000000 / MyGameTimer.Frequency)
                    + " occlusions="
                    + occlusionCount
                    + " tick="
                    + tick
                    + " fov="
                    + (camera != null ? MathHelper.ToDegrees(camera.FovWithZoom) : 0).ToString(
                        "0.0"
                    )
                    + " zoomed="
                    + (viewZoomed ? 1 : 0)
                    + " spectator="
                    + (sentSpectator && viewReported ? 1 : 0)
                    + " camera="
                    + (
                        camera != null
                            ? camera.Position.X.ToString("0.0")
                                + ","
                                + camera.Position.Y.ToString("0.0")
                                + ","
                                + camera.Position.Z.ToString("0.0")
                            : ""
                    )
                    + " forward="
                    + (camera != null ? Vec((Vector3)camera.WorldMatrix.Forward) : "")
                    + " viewtick="
                    + sentViewTick
                    + " zoomtick="
                    + zoomTick
                    + " recvkb="
                    + receivedBytes / 1024
                    + " lastshapetick="
                    + lastShapeTick
                    + " chunks="
                    + chunks.ChunkCount
                    + " chunkkb="
                    + chunks.ChunkBytes / 1024
                    + " chunkdups="
                    + chunks.Duplicates
                    + " chunkstale="
                    + chunks.Stale
                    + " chunkcorrupt="
                    + chunks.Corrupt
                    + " chunkrequests="
                    + chunks.Requests
                    + " chunkwholes="
                    + chunks.Wholes
                    + " chunkdone="
                    + chunks.Completed
                    + " chunkabandoned="
                    + chunks.Abandoned
                    + " chunkpending="
                    + chunks.Pending
                    + " turntick="
                    + turnTick
                    + " jumptick="
                    + jumpTick
                    + " range="
                    + asteroidRange.ToString("0")
                    + (
                        early != null
                            ? " early="
                                + early.Count
                                + " earlyknown="
                                + early.KnownCount
                                + " earlyloads="
                                + early.Loaded
                                + " earlyms="
                                + (early.LoadTicks * 1000 / MyGameTimer.Frequency)
                                + " kept="
                                + early.Kept
                                + " swapped="
                                + early.Swapped
                                + " swaplog="
                                + string.Join(",", early.SwapLog)
                                + " picks="
                                + (PicksAsteroids ? 1 : 0)
                                + " notices="
                                + early.Notices
                                + " noticelevels="
                                + early.NoticeLevels
                            : " early=off"
                    )
            );
            foreach (var impostor in impostors.Values)
            {
                var state = impostor.State;
                var shape = impostor.Shape;
                text.AppendLine(
                    "id="
                        + state.Id
                        + " kind="
                        + state.Kind
                        + " version="
                        + state.Version
                        + " lod="
                        + state.Lod
                        + " shape="
                        + (
                            shape == null
                                ? "none"
                                : shape.Version + "/" + shape.Lod + "/" + shape.Count
                        )
                        + " shapetick="
                        + impostor.ShapeTick
                        + " real="
                        + (MyAPIGateway.Entities.EntityExists(state.Id) ? 1 : 0)
                        + " ready="
                        + (impostor.Ready ? 1 : 0)
                        + " drawn="
                        + (visible.Contains(impostor) ? 1 : 0)
                        + " occluded="
                        + (impostor.Occluded ? 1 : 0)
                        + " cut="
                        + (impostor.Cut ? 1 : 0)
                        + " detail="
                        + (impostor.Detail ? 1 : 0)
                        + " early="
                        + (impostor.Early ? 1 : 0)
                        + " firstshape="
                        + impostor.FirstShapeTick
                        + " firstdrawn="
                        + impostor.FirstDrawnTick
                        + " r="
                        + state.Radius.ToString("0.0")
                        + " pos="
                        + state.Position.X.ToString("0.0")
                        + ","
                        + state.Position.Y.ToString("0.0")
                        + ","
                        + state.Position.Z.ToString("0.0")
                        + (
                            state.Tint.A != 0
                                ? " tint=" + state.Tint.PackedValue.ToString("x8")
                                : ""
                        )
                        + " sunlight="
                        + impostor.Sunlight.ToString("0.000")
                        + ZoneStats(impostor)
                        + ScreenPosition(state)
                );
            }
            readyTicks = 0;
            shadeTicks = 0;
            shadeCount = 0;
            occlusionTicks = 0;
            occlusionCount = 0;
            using (var file = WriteStorage("stats.txt"))
                file.Write(text.ToString());
        }

        private void OnVoxelLoaded(object message)
        {
            if (!(message is long))
                return;
            var id = (long)message;
            var renderId = DrawableRenderId(id);
            if (renderId != uint.MaxValue)
                loadedVoxels[id] = renderId;
        }

        // Impostors the server sent no shape for yet
        private int NoShape()
        {
            var count = 0;
            foreach (var impostor in impostors.Values)
            {
                if (impostor.Shape == null)
                    count++;
            }
            return count;
        }

        // Impostors whose state names a level the server hasn't sent yet, for want of shape
        // credit
        private int Waiting()
        {
            var count = 0;
            foreach (var impostor in impostors.Values)
            {
                var shape = impostor.Shape;
                if (shape != null && !shape.IsZone && shape.Lod != impostor.State.Lod)
                    count++;
            }
            return count;
        }

        private void OnBudget(object message)
        {
            if (!(message is int))
                return;
            frameBudget = (int)message;
            frameBudgetTick = tick;
        }

        private void OnHdr(object message)
        {
            if (message is bool && (bool)message)
                hdrTick = tick;
        }

        private void OnFog(object message)
        {
            if (!(message is Vector2))
                return;
            fog = (Vector2)message;
            fogTick = tick;
        }

        // The share of an impostor the fog leaves. One over the same planet as the camera is
        // fogged like the real grid and the ground around it, one farther away like the sky.
        private float Clear(Vector3D eye, Vector3D point)
        {
            if (tick - fogTick > BudgetTicks)
                return 1f;
            var covered = fog.X;
            foreach (var planet in planets)
            {
                var top = planet.Top * planet.Top;
                if (
                    Vector3D.DistanceSquared(eye, planet.Center) < top
                    && Vector3D.DistanceSquared(point, planet.Center) < top
                )
                    covered = fog.Y;
            }
            return 1f - MathHelper.Clamp(covered, 0f, 1f);
        }

        // A premultiplied color at this opacity. The game makes the color linear before it
        // blends, so the share goes onto the linear one.
        private static Vector4 Faded(Vector4 color, float clear)
        {
            return clear >= 1f ? color : (color.ToLinearRGB() * clear).ToSRGB();
        }

        private void OnMessage(ushort channel, byte[] message, ulong sender, bool fromServer)
        {
            if (!fromServer || message.Length == 0)
                return;
            receivedBytes += message.Length;

            try
            {
                if (message[0] == Protocol.ShapeChunk)
                {
                    // After a Restart, what the server sent before it got the Hello
                    if (serverInstance != 0)
                        Complete(chunks.Receive(message, tick));
                }
                else
                    Receive(new ByteReader(message, 1), message[0]);
            }
            catch (Exception e)
            {
                MyLog.Default.WriteLineAndConsole(
                    "Impostors: bad message " + message[0] + ": " + e
                );
            }
        }

        private void Receive(ByteReader r, byte type)
        {
            // After a Restart, what the server sent before it got the Hello
            if (serverInstance == 0 && type != Protocol.Welcome)
                return;

            switch (type)
            {
                case Protocol.Welcome:
                {
                    if (r.Byte() != Protocol.Version)
                        return;
                    var instance = r.Long();
                    maxQuads = MathHelper.Clamp(r.Int(), 0, Protocol.BillboardLimit);
                    var started = false;
                    if (r.Remaining >= 8)
                    {
                        var range = Math.Max(0, r.Float());
                        var pixels = r.Float();
                        if (range != asteroidRange || pixels != minPixels)
                        {
                            asteroidRange = range;
                            minPixels = pixels;
                            WriteRange();
                        }
                        started = r.Remaining >= 1 && r.Byte() == 1;
                        CheckPin(r);
                    }
                    if (instance != serverInstance)
                    {
                        impostors.Clear();
                        store.Clear();
                        chunks.Clear();
                        if (early != null)
                            early.Reset();
                        serverInstance = instance;

                        // A new server knows nothing of the view yet
                        viewZoomed = false;
                        viewReported = false;
                        SendInventory();
                    }
                    else if (started && serverInstance != 0)
                    {
                        // The same server forgot us: it waits for the inventory, or it sends
                        // the asteroids we pick ourselves too, and its impostors start over.
                        // Those we show early stay.
                        ForgetServed();
                        store.Clear();
                        chunks.Clear();
                        viewZoomed = false;
                        viewReported = false;
                        SendInventory();
                    }
                    break;
                }

                case Protocol.States:
                {
                    var count = r.UShort();
                    for (var i = 0; i < count; i++)
                    {
                        var state = ImpostorState.Read(r);

                        // A changed asteroid, all of its levels follow: ours to pick from then on
                        if (PicksAsteroids && state.Kind == ImpostorKind.Voxel)
                        {
                            if (caching)
                                cache.AddState(state);
                            early.Notice(state);
                            continue;
                        }
                        var impostor = Get(state.Id);
                        if (early != null)
                            early.Served(state.Id, impostor, state.Version, tick);
                        if (caching && state.Kind == ImpostorKind.Voxel)
                            cache.AddState(state);
                        impostor.State = state;
                        impostor.ReceivedTick = tick;

                        // A level we have: the server sends no shape for it. One we don't
                        // have is on its way or waits for shape credit.
                        var shape = impostor.Shape;
                        ClientShape stored;
                        if (
                            (
                                shape == null
                                || shape.Lod != state.Lod
                                || shape.Version != state.Version
                            ) && store.TryGet(state.Id, state.Lod, state.Version, out stored)
                        )
                        {
                            if (stored == null)
                            {
                                // Still coming in chunks, or given up on: we keep drawing the
                                // shape we have
                                chunks.Revive(state.Id, state.Lod, state.Version, tick);
                                continue;
                            }
                            impostor.Shape = stored;
                            if (impostor.FirstShapeTick < 0)
                                impostor.FirstShapeTick = tick;
                            restoredCount++;
                        }
                    }
                    break;
                }

                case Protocol.Remove:
                {
                    var count = r.UShort();
                    for (var i = 0; i < count; i++)
                    {
                        var id = r.Long();
                        if (early != null)
                            early.Served(id, null, 0, tick);
                        if (impostors.Remove(id))
                            removedCount++;
                    }
                    break;
                }

                case Protocol.ShapeData:
                {
                    var count = r.UShort();
                    for (var i = 0; i < count; i++)
                    {
                        var id = r.Long();
                        var version = r.Int();
                        byte[] data;
                        ClientShape shape;
                        if (r.Peek() == Chunks.Marker)
                        {
                            // Follows in chunks; in the store from now on, as on the server
                            r.Byte();
                            var chunkedLod = r.Byte();
                            var length = r.Int();
                            var hash = r.Int();
                            if (!(PicksAsteroids && early.Noticed(id, version)))
                                store.Add(id, chunkedLod, version, length, null);
                            Complete(chunks.Announce(id, version, chunkedLod, length, hash, tick));
                            continue;
                        }
                        if (r.Peek() == Protocol.FromCache)
                        {
                            r.Byte();
                            var lod = r.Byte();
                            data = cache != null && caching ? cache.Get(id, version, lod) : null;
                            if (data == null && pack != null && caching)
                            {
                                data = pack.Get(id, version, lod);
                                if (data != null)
                                    packedCount++;
                            }
                            if (data == null && gridPack != null && caching)
                            {
                                data = gridPack.Get(version, lod);
                                if (data != null)
                                    packedCount++;
                            }
                            if (data == null)
                            {
                                // Not where the server counted on it: start over with it
                                MyLog.Default.WriteLineAndConsole(
                                    "Impostors: shape "
                                        + id
                                        + " level "
                                        + lod
                                        + " is not in the cache"
                                );
                                Restart();
                                return;
                            }
                            shape = ClientShape.Read(new ByteReader(data), version);
                            cachedCount++;
                        }
                        else
                        {
                            var start = r.Position;
                            shape = ClientShape.Read(r, version);
                            data = r.Since(start);
                            shapeCount++;
                            shapeBytes += data.Length;
                            if (caching && !local)
                                Cache(id, version, shape.Lod, data);
                        }

                        lastShapeTick = tick;
                        if (PicksAsteroids && early.Noticed(id, version))
                        {
                            // From the pack or inline: the cache keeps every level of the version
                            // the pack doesn't have
                            if (caching)
                                Cache(id, version, shape.Lod, data);
                            early.AddLevel(id, shape.Lod, data.Length);
                            chunks.Done(id, shape.Lod, version);
                            continue;
                        }

                        ClientShape placeholder;
                        if (
                            store.TryGet(id, shape.Lod, version, out placeholder)
                            && placeholder == null
                        )
                        {
                            // The whole shape, after its chunks didn't make it
                            chunks.Done(id, shape.Lod, version);
                            Arrived(id, version, shape);
                            continue;
                        }

                        var impostor = Get(id);
                        impostor.Shape = shape;
                        impostor.ShapeTick = tick;
                        if (impostor.FirstShapeTick < 0)
                            impostor.FirstShapeTick = tick;
                        store.Add(id, shape.Lod, version, data.Length, shape);
                    }

                    if (caching && cache.TooLarge)
                    {
                        MyLog.Default.WriteLineAndConsole(
                            "Impostors: the shape cache grew over "
                                + ShapeCache.SessionMaxBytes / 1048576
                                + " MB this session, pruning it"
                        );
                        Restart();
                    }
                    break;
                }
            }
        }

        // A shape put together from its chunks, its hash checked: handled like a shape inline in
        // ShapeData
        private void Complete(ChunkReceiver.Transfer transfer)
        {
            if (transfer == null)
                return;
            var id = transfer.Id;
            var version = transfer.Version;
            var data = transfer.Data;
            var shape = ClientShape.Read(new ByteReader(data), version);
            shapeCount++;
            shapeBytes += data.Length;
            lastShapeTick = tick;
            if (caching && !local)
                Cache(id, version, shape.Lod, data);
            if (PicksAsteroids && early.Noticed(id, version))
            {
                if (caching)
                    Cache(id, version, shape.Lod, data);
                early.AddLevel(id, shape.Lod, data.Length);
                return;
            }
            Arrived(id, version, shape);
        }

        // A shape that took a while: it fills its place in the store, and the impostor draws it
        // if its state still names it, or if it had none
        private void Arrived(long id, int version, ClientShape shape)
        {
            store.Set(id, shape.Lod, version, shape);
            ClientImpostor impostor;
            if (!impostors.TryGetValue(id, out impostor))
                return;
            if (
                impostor.Shape != null
                && (impostor.State.Version != version || impostor.State.Lod != shape.Lod)
            )
                return;
            impostor.Shape = shape;
            impostor.ShapeTick = tick;
            if (impostor.FirstShapeTick < 0)
                impostor.FirstShapeTick = tick;
        }

        // Asks the server for the missing chunks of a shape, or all of it reliably
        private void RequestChunks(ChunkReceiver.Transfer transfer, bool whole)
        {
            writer.Clear();
            writer.Byte(Protocol.Resend);
            writer.Long(transfer.Id);
            writer.Int(transfer.Version);
            writer.Byte(transfer.Lod);
            writer.Byte(whole ? Chunks.Whole : (byte)0);
            if (!whole)
                ChunkReceiver.WriteMissing(writer, transfer);
            SendToServer();
        }

        // Whether a shape on its way still has its place in the store; changed asteroids we pick
        // ourselves don't go into it
        private bool Kept(long id, byte lod, int version)
        {
            ClientShape stored;
            return store.TryGet(id, lod, version, out stored)
                || PicksAsteroids && early.Noticed(id, version);
        }

        // The cache is for what only the server has: a level of the asteroid pack stays in the
        // pack, which the Inventory claims anyway (SE-1223)
        private void Cache(long id, int version, byte lod, byte[] data)
        {
            if (pack == null || !pack.Has(id, version, lod))
                cache.Add(id, version, lod, data);
        }

        // Tells the server what the disk cache and the asteroid pack have, from then on the
        // cache keeps everything the server sends
        private void SendInventory()
        {
            if (cache == null)
                return;
            if (gridPack != null)
            {
                writer.Clear();
                writer.Byte(Protocol.GridPack);
                writer.Long(gridPack.Id);
                SendToServer();
            }
            var versions = cache.Inventory(writer, SendToServer, pack);
            caching = true;
            MyLog.Default.WriteLineAndConsole(
                "Impostors: "
                    + versions
                    + " impostor versions, "
                    + cache.Bytes / 1024
                    + " KB in the shape cache"
                    + (pack != null ? ", " + pack.Count + " asteroids in the pack" : "")
            );
        }

        // The server's impostors, not the early asteroids
        private void ForgetServed()
        {
            dropped.Clear();
            foreach (var impostor in impostors.Values)
            {
                if (!impostor.Early)
                    dropped.Add(impostor.State.Id);
            }
            foreach (var id in dropped)
                impostors.Remove(id);
        }

        // The server counts on shapes we don't have: forget its impostors and ask it to start
        // over, the next Welcome sends the inventory of the pruned cache
        private void Restart()
        {
            impostors.Clear();
            store.Clear();
            chunks.Clear();
            if (early != null)
                early.Reset();
            serverInstance = 0;
            caching = false;
            if (cache != null)
                cache.Prune();
            writer.Clear();
            writer.Byte(Protocol.Hello);
            writer.Byte(Protocol.Version);
            writer.Byte(1);
            writer.Byte(1);
            writer.Byte((byte)(PicksAsteroids ? 1 : 0));
            WritePin();
            writer.Byte(1);
            SendToServer();
        }

        private void WritePin()
        {
            writer.Ascii(Protocol.Release);
            writer.Long(packId);
            writer.Long(gridPackId);
        }

        // The mod, a pack or the server doesn't match (SE-1826): stops everything that draws
        // or asks for asteroids. The server sends none to a client whose Hello pin differs.
        private void Mismatch(string reason)
        {
            if (mismatch == null)
                MyLog.Default.WriteLineAndConsole(
                    "Impostors: mismatch, "
                        + reason
                        + ": no asteroid impostors, the player is asked to restart the game"
                );
            mismatch = reason;
            pack = null;
            early = null;
            dropped.Clear();
            foreach (var impostor in impostors.Values)
            {
                if (impostor.State.Kind == ImpostorKind.Voxel || impostor.Early)
                    dropped.Add(impostor.State.Id);
            }
            foreach (var id in dropped)
                impostors.Remove(id);
        }

        // The server's pin at the end of its Welcome, when it has one
        private void CheckPin(ByteReader r)
        {
            if (r.Remaining < 1)
                return;
            var release = r.Ascii();
            if (r.Remaining < 16)
                return;
            var serverPack = r.Long();
            var serverGridPack = r.Long();
            var reasons = new List<string>();
            if (release != Protocol.Release)
                reasons.Add("mod " + Protocol.Release + ", the server has " + release);
            if (serverPack != 0 && serverPack != packId)
                reasons.Add(
                    "asteroid pack "
                        + packId.ToString("x16")
                        + ", the server has "
                        + serverPack.ToString("x16")
                );
            if (serverGridPack != 0 && serverGridPack != gridPackId)
                reasons.Add(
                    "grid pack "
                        + gridPackId.ToString("x16")
                        + ", the server has "
                        + serverGridPack.ToString("x16")
                );
            if (reasons.Count == 0)
                return;
            Mismatch(string.Join("; ", reasons));

            // A newer mod with the server's packs: the server's update is on its way, nothing
            // for the player to do
            if (reasons.Count == 1 && Protocol.Older(release, Protocol.Release))
                mismatchShown = true;
        }

        // The client picks the asteroids' levels itself, from the pack and the cache, and the
        // server sends every level of those the two don't have (SE-739). The local player too,
        // with a cache in memory (SE-740). Without a pack (SE-2173) that is every asteroid, the
        // procedural ones beyond the view distance among them: picked by the server, they all
        // counted against the quad budget, also those behind the player, and came out as boxes.
        private bool PicksAsteroids
        {
            get { return early != null && cache != null; }
        }

        private ClientImpostor Get(long id)
        {
            ClientImpostor impostor;
            if (!impostors.TryGetValue(id, out impostor))
            {
                impostor = new ClientImpostor();
                impostors[id] = impostor;
            }
            return impostor;
        }

        public override void Draw()
        {
            visible.Clear();
            standIns = 0;
            inView = 0;
            var camera = MyAPIGateway.Session.Camera;
            if (debug && camera != null)
                NoteMoves(camera);
            if (!active || impostors.Count == 0 || realOnly || noRenderer || camera == null)
                return;
            var eye = camera.Position;
            var view = MatrixD.Transpose(camera.WorldMatrix);
            culled = 0;
            overBudget = 0;

            // Frustum culled: the ones outside the camera's view would take the budget for
            // nothing.
            foreach (var impostor in impostors.Values)
            {
                impostor.Occluded = false;
                if (impostor.Shape == null || impostor.State.Id == 0)
                    continue;

                var center = impostor.State.Position + shift;
                var radius = impostor.State.Radius;
                if (!InView(camera, view, center, radius))
                {
                    culled++;
                    continue;
                }

                // Never with the camera inside its bounding sphere
                if (Vector3D.DistanceSquared(eye, center) <= (double)radius * radius)
                    continue;

                // Until the real entity draws, while a grid or safe zone is still streaming in,
                // the impostor stands in for it
                if (RealDraws(impostor))
                    continue;
                if (
                    !local
                    && !compare
                    && shift == Vector3D.Zero
                    && MyAPIGateway.Entities.EntityExists(impostor.State.Id)
                )
                    standIns++;

                visible.Add(impostor);
            }

            // Behind a planet: its sea level sphere hides the impostor's center from the camera.
            // The billboards are depth tested, but culled here they don't take the budget.
            occluded = 0;
            if (planets.Count > 0)
            {
                var start = debug ? timer.ElapsedTicks : 0;
                var kept = 0;
                for (var i = 0; i < visible.Count; i++)
                {
                    var impostor = visible[i];
                    impostor.Occluded = BehindPlanet(eye, impostor.State.Position + shift);
                    if (impostor.Occluded)
                        occluded++;
                    else
                        visible[kept++] = impostor;
                }
                visible.RemoveRange(kept, visible.Count - kept);
                if (debug)
                {
                    occlusionTicks += timer.ElapsedTicks - start;
                    occlusionCount += kept + occluded;
                }
            }

            // The largest on screen first while counting the budget, so the small ones get
            // coarser or are dropped: the size times its weight, less towards the screen's edge
            // (SE-971). By distance a near pebble would go before a far moon-sized asteroid.
            inView = visible.Count;
            var margin = EarlyAsteroids.ViewMargin(camera);
            foreach (var impostor in visible)
            {
                var center = impostor.State.Position + shift;
                impostor.Rank =
                    impostor.State.Radius
                    / Math.Max(Vector3D.Distance(eye, center), 1)
                    * Weight(camera, view, center, impostor.State.Radius, margin);
            }
            visible.Sort((a, b) => b.Rank.CompareTo(a.Rank));

            // The client plugin's budget while it keeps sending it, the server's otherwise
            budget = maxQuads;
            if (tick - frameBudgetTick <= BudgetTicks)
                budget = MathHelper.Clamp(frameBudget, 0, maxQuads);

            // One over the budget is drawn at a coarser level we have, or left out, which leaves
            // room for smaller ones behind it. One quad each: the surface pattern comes after.
            var quads = 0;
            var count = 0;
            coarser = 0;
            for (var i = 0; i < visible.Count; i++)
            {
                var impostor = visible[i];
                impostor.Drawn = impostor.Shape;
                var cost = Cost(impostor, impostor.Shape, eye, false);
                if (quads + cost > budget)
                {
                    cost = Coarser(impostor, budget - quads, eye);
                    if (cost < 0)
                    {
                        overBudget++;
                        continue;
                    }
                    coarser++;
                }
                quads += cost;
                visible[count++] = impostor;
            }

            // The surface pattern for the largest on screen while its pieces fit into the room
            // left. The rest of the picked are drawn plain, none of them is dropped for a pattern.
            // Taken from the pick's room, the pattern left the nearest without a draw (SE-2465).
            for (var i = 0; i < count; i++)
            {
                var impostor = visible[i];
                impostor.Detail = false;
                if (detailTile <= 0 || impostor.State.Kind != ImpostorKind.Voxel)
                    continue;
                var extra =
                    Cost(impostor, impostor.Drawn, eye, true)
                    - Cost(impostor, impostor.Drawn, eye, false);
                if (quads + extra > budget)
                    continue;
                quads += extra;
                impostor.Detail = true;
            }

            var sun = MyVisualScriptLogicProvider.GetSunDirection();

            // Billboards of this blend mode are drawn in submission order: far to near. A safe
            // zone's far side goes before what is inside it, its near side after.
            parts.Clear();
            for (var i = 0; i < count; i++)
            {
                var impostor = visible[i];
                var distance = Vector3D.Distance(eye, impostor.State.Position + shift);
                if (impostor.Shape.IsZone)
                {
                    var radius = impostor.Shape.Zone.HalfExtents.Length();
                    parts.Add(new DrawPart(impostor, distance + radius, false));
                    parts.Add(new DrawPart(impostor, distance - radius, true));
                }
                else
                {
                    parts.Add(new DrawPart(impostor, distance, false));
                }
            }
            parts.Sort((a, b) => b.Distance.CompareTo(a.Distance));

            drawnQuads = 0;
            cut = 0;
            for (var i = 0; i < count; i++)
                visible[i].Cut = false;
            detailFrame = (detailFrame + 1) % detailPool.Length;
            detailUsed = 0;
            lastDetailQuads = detailQuads;
            lastDetailPieces = detailPieces;
            detailQuads = 0;
            detailPieces = 0;
            foreach (var part in parts)
            {
                if (part.Impostor.Shape.IsZone)
                    DrawZone(part.Impostor, eye, part.Near);
                else
                    DrawImpostor(part.Impostor, eye, sun);
                if (noRenderer)
                    return;
            }
            visible.RemoveRange(count, visible.Count - count);
            foreach (var impostor in visible)
            {
                if (impostor.FirstDrawnTick < 0)
                    impostor.FirstDrawnTick = tick;
            }
        }

        private void DisableDrawing()
        {
            noRenderer = true;
            drawnQuads = 0;
            MyLog.Default.WriteLineAndConsole(
                "Impostors: the game has no billboard pools (rendering is off), drawing nothing"
            );
        }

        // Stats: the tick the last turn of the view by over 20 degrees started, and the last
        // tick it jumped by over a kilometer from one frame to the next, the rigs time what
        // comes after. At rest the view moves less than half a degree per frame.
        private void NoteMoves(VRage.ModAPI.IMyCamera camera)
        {
            var forward = (Vector3)camera.WorldMatrix.Forward;
            if (lastForward == Vector3.Zero || Vector3.Dot(forward, lastForward) > 0.99996f)
            {
                restForward = forward;
                restTick = tick;
            }
            else if (Vector3.Dot(forward, restForward) < 0.94f)
            {
                turnTick = restTick;
            }
            if (
                lastEye != Vector3D.Zero
                && Vector3D.DistanceSquared(camera.Position, lastEye) > 1e6
            )
                jumpTick = tick;
            lastForward = forward;
            lastEye = camera.Position;
        }

        // A sphere inside the four side planes of the camera's view, each turned out by margin
        // radians. Not IMyCamera.IsInFrustum: that frustum ends at the far plane, 20 km away,
        // and impostors go much farther.
        public static bool InView(
            VRage.ModAPI.IMyCamera camera,
            MatrixD view,
            Vector3D center,
            double radius,
            double margin = 0
        )
        {
            var local = Vector3D.TransformNormal(center - camera.Position, view);
            var depth = -local.Z;
            var tanY = Math.Tan(camera.FovWithZoom / 2);
            var tanX = tanY * camera.ViewportSize.X / camera.ViewportSize.Y;
            if (margin > 0)
            {
                tanX = Math.Tan(Math.Atan(tanX) + margin);
                tanY = Math.Tan(Math.Atan(tanY) + margin);
            }
            return Math.Abs(local.X) - depth * tanX <= radius * Math.Sqrt(1 + tanX * tanX)
                && Math.Abs(local.Y) - depth * tanY <= radius * Math.Sqrt(1 + tanY * tanY);
        }

        // 1 in the view's center, 3/4 at the screen's edge and 1/2 at the margin's outer edge,
        // by the impostor's point nearest to the center (SE-971)
        public static double Weight(
            VRage.ModAPI.IMyCamera camera,
            MatrixD view,
            Vector3D center,
            double radius,
            double margin
        )
        {
            var local = Vector3D.TransformNormal(center - camera.Position, view);
            var size = Math.Asin(Math.Min(1, radius / Math.Max(local.Length(), radius)));
            var halfY = camera.FovWithZoom / 2;
            var halfX = Math.Atan(Math.Tan(halfY) * camera.ViewportSize.X / camera.ViewportSize.Y);
            var x = Math.Atan2(Math.Abs(local.X), -local.Z) - size;
            var y = Math.Atan2(Math.Abs(local.Y), -local.Z) - size;
            return 1 - Math.Max(Off(x, halfX, margin), Off(y, halfY, margin));
        }

        // 0 in the center, 1/4 at the screen's edge, 1/2 at the margin's outer edge
        private static double Off(double angle, double half, double margin)
        {
            if (angle <= half)
                return Math.Max(0, angle) / half / 4;
            return Math.Min(0.25 + (angle - half) / margin / 4, 0.5);
        }

        private struct DrawPart
        {
            public readonly ClientImpostor Impostor;
            public readonly double Distance;

            // The side of a safe zone facing the camera, the far side otherwise
            public readonly bool Near;

            public DrawPart(ClientImpostor impostor, double distance, bool near)
            {
                Impostor = impostor;
                Distance = distance;
                Near = near;
            }
        }

        // A safe zone's bubble, translucent in its color and denser towards its outline, where
        // the line of sight runs along the surface. One side of it: the quads facing the camera
        // or the ones facing away.
        private void DrawZone(ClientImpostor impostor, Vector3D eye, bool near)
        {
            var zone = impostor.Shape.Zone;
            var position = impostor.State.Position + shift;
            var quads = ZoneQuads(impostor, eye);
            var dot = quads == ZoneMesh.Dot;
            var rotation = dot
                ? MyAPIGateway.Session.Camera.WorldMatrix
                : MatrixD.CreateFromQuaternion(impostor.State.Orientation);
            var color = zone.Color.ToVector3();
            var quad = new MyQuadD();
            var clear = Clear(eye, position);
            if (clear < MinClear)
                return;

            foreach (var q in quads)
            {
                if (drawnQuads >= budget)
                {
                    cut++;
                    impostor.Cut = true;
                    return;
                }
                var center =
                    position + Vector3D.TransformNormal(q.Center * zone.HalfExtents, rotation);
                var normal = Vector3D.TransformNormal(q.Normal, rotation);
                var toEye = Vector3D.Normalize(eye - center);
                var cosine = Vector3D.Dot(normal, toEye);
                if ((cosine > 0) != near)
                    continue;

                var rim = 1 - Math.Abs(cosine);
                var edge = (float)Math.Pow(rim, ZoneRimPower);
                var alpha = dot ? ZoneDotAlpha : Math.Min(1, ZoneAlpha + ZoneRimAlpha * edge);
                var white = dot ? ZoneDotWhite : ZoneRimWhite * edge;
                var tint = Vector3.Lerp(color, Vector3.One, white);
                quad.Point0 =
                    position + Vector3D.TransformNormal(q.P0 * zone.HalfExtents, rotation);
                quad.Point1 =
                    position + Vector3D.TransformNormal(q.P1 * zone.HalfExtents, rotation);
                quad.Point2 =
                    position + Vector3D.TransformNormal(q.P2 * zone.HalfExtents, rotation);
                quad.Point3 =
                    position + Vector3D.TransformNormal(q.P3 * zone.HalfExtents, rotation);
                var zoneColor = Faded(new Vector4(tint * alpha, alpha), clear);
                try
                {
                    pooledQuadDrawn |= MyTransparentGeometry.AddQuad(
                        Material,
                        ref quad,
                        zoneColor,
                        ref center,
                        -1,
                        MyBillboard.BlendTypeEnum.LDR
                    );
                }
                catch (NullReferenceException) when (!pooledQuadDrawn)
                {
                    DisableDrawing();
                    return;
                }
                drawnQuads++;
            }
        }

        // A safe zone's mesh for its size on screen, the finest one when the camera is inside
        private ZoneQuad[] ZoneQuads(ClientImpostor impostor, Vector3D eye)
        {
            var zone = impostor.Shape.Zone;
            var distance = Vector3D.Distance(eye, impostor.State.Position + shift);
            var radius = zone.Box ? zone.HalfExtents.Length() : zone.HalfExtents.X;
            var camera = MyAPIGateway.Session.Camera;
            var pixels =
                distance <= radius
                    ? double.MaxValue
                    : radius
                        / distance
                        / Math.Tan(camera.FovWithZoom / 2)
                        * camera.ViewportSize.Y
                        / 2;
            return ZoneMesh.Quads(zone.Box, pixels);
        }

        // Quads an impostor draws: a shape the ones on the faces towards the camera, a safe
        // zone both of its halves
        // The finest coarser level of the impostor in the store that fits into room: it becomes
        // the one drawn this frame, and its cost is returned. -1 if none fits.
        private int Coarser(ClientImpostor impostor, int room, Vector3D eye)
        {
            var shape = impostor.Shape;
            if (shape.IsZone)
                return -1;
            for (var lod = shape.Lod / 2; lod >= 2; lod /= 2)
            {
                ClientShape stored;
                if (
                    !store.TryGet(impostor.State.Id, (byte)lod, shape.Version, out stored)
                    || stored == null
                )
                    continue;
                var cost = Cost(impostor, stored, eye, false);
                if (cost <= room)
                {
                    impostor.Drawn = stored;
                    return cost;
                }
            }
            return -1;
        }

        // Billboards of the shape's quads facing the eye, with the surface pattern's pieces or
        // one per quad
        private int Cost(ClientImpostor impostor, ClientShape shape, Vector3D eye, bool detail)
        {
            if (shape.IsZone)
                return ZoneQuads(impostor, eye).Length;

            Vector3D position;
            Matrix rotation;
            var view = LocalView(impostor, eye, out position, out rotation);
            var counts = detail ? PieceCounts(impostor, shape) : shape.FaceCounts;
            var cost = 0;
            for (var f = 0; f < 6; f++)
            {
                if (Vector3.Dot(ClientShape.Normals[f], view) < 0)
                    cost += counts[f];
            }
            return cost;
        }

        // The surface pattern's pieces per face, as DrawDetail draws them, cached on the shape
        private int[] PieceCounts(ClientImpostor impostor, ClientShape shape)
        {
            var id = impostor.State.Id;
            if (shape.PieceCounts == null || shape.PieceTile != detailTile || shape.PieceId != id)
            {
                var counts = new int[6];
                for (var i = 0; i < shape.Count; i++)
                {
                    float a0,
                        a1,
                        b0,
                        b1;
                    DetailSpan(
                        id,
                        shape.Centers[i],
                        shape.Faces[i],
                        shape.HalfSizes[i],
                        out a0,
                        out a1,
                        out b0,
                        out b1
                    );
                    counts[shape.Faces[i]] += Tiles(a0, a1) * Tiles(b0, b1);
                }
                shape.PieceCounts = counts;
                shape.PieceTile = detailTile;
                shape.PieceId = id;
            }
            return shape.PieceCounts;
        }

        // The tiles of the detail texture a quad's span along one axis crosses, as DrawDetail
        // walks them
        private int Tiles(float from, float to)
        {
            var n = 0;
            for (var t = (float)Math.Floor(from / detailTile); t * detailTile < to; t++)
                n++;
            return n;
        }

        // A quad's span along its face's U and V axes in the detail texture's frame, offset
        // per asteroid by a hash of its id
        private void DetailSpan(
            long id,
            Vector3 center,
            byte face,
            Vector2 half,
            out float a0,
            out float a1,
            out float b0,
            out float b1
        )
        {
            int n,
                u,
                v;
            Shape.Axes(face, out n, out u, out v);
            var oa = Hash01(id, u) * detailTile;
            var ob = Hash01(id, v) * detailTile;
            a0 = center.GetDim(u) + oa - half.X;
            a1 = center.GetDim(u) + oa + half.X;
            b0 = center.GetDim(v) + ob - half.Y;
            b1 = center.GetDim(v) + ob + half.Y;
        }

        // The direction from the camera to the impostor in its local frame, where it is and
        // how it is turned
        private Vector3 LocalView(
            ClientImpostor impostor,
            Vector3D eye,
            out Vector3D position,
            out Matrix rotation
        )
        {
            var state = impostor.State;

            // Extrapolate motion between state updates, a few seconds at most
            var age = Math.Min(tick - impostor.ReceivedTick, 600) / 60f;
            position = state.Position + state.Velocity * age + shift;

            rotation = Matrix.CreateFromQuaternion(state.Orientation);
            return Vector3.Normalize(
                Vector3.TransformNormal((Vector3)(position - eye), Matrix.Transpose(rotation))
            );
        }

        // The segment from the eye to the point passes through a planet's sea level sphere.
        // Terrain above sea level is left out: only full occlusion counts. An eye below sea
        // level occludes nothing.
        private bool BehindPlanet(Vector3D eye, Vector3D point)
        {
            var segment = point - eye;
            var squared = segment.LengthSquared();
            foreach (var planet in planets)
            {
                var toCenter = planet.Center - eye;
                var ground = planet.Ground * planet.Ground;
                if (toCenter.LengthSquared() <= ground)
                    continue;
                var t =
                    squared > 0
                        ? MathHelper.Clamp(Vector3D.Dot(toCenter, segment) / squared, 0, 1)
                        : 0;
                if (Vector3D.DistanceSquared(eye + segment * t, planet.Center) < ground)
                    return true;
            }
            return false;
        }

        // The ambient cube's light for a world space normal: its three faces the normal points
        // to, weighted by the squares of its components
        private static Vector3 AmbientOf(Vector3[] cube, Vector3 normal)
        {
            var square = normal * normal;
            var sum = square.X + square.Y + square.Z;
            if (sum <= 0)
                return Vector3.One;
            return (
                    square.X * cube[normal.X >= 0 ? 0 : 1]
                    + square.Y * cube[normal.Y >= 0 ? 2 : 3]
                    + square.Z * cube[normal.Z >= 0 ? 4 : 5]
                ) / sum;
        }

        // See AmbientPerSkybox
        private static float Ambient()
        {
            var light = MyDefinitionManager
                .Static
                .EnvironmentDefinition
                .SunProperties
                .EnvironmentLight;
            return AmbientPerSkybox
                * light.AmbientDiffuseFactor
                * light.EnvSkyboxBrightness
                * light.EnvSkyboxBrightness;
        }

        // The planets, every PlanetTicks: few, and they don't move
        private void FindPlanets()
        {
            planets.Clear();
            planetEntities.Clear();
            MyAPIGateway.Entities.GetEntities(planetEntities, e => e is MyPlanet);
            foreach (var entity in planetEntities)
            {
                var planet = (MyPlanet)entity;
                var ground = (double)planet.AverageRadius;
                var top = (double)planet.MaximumRadius;
                if (planet.HasAtmosphere)
                    top = ground + (top - ground) * CloudTop * AboveClouds;
                planets.Add(
                    new PlanetShade
                    {
                        Center = planet.PositionComp.WorldAABB.Center,
                        Ground = ground,
                        Top = Math.Max(top, ground + 1),
                    }
                );
            }
            planetEntities.Clear();
        }

        // The share of the sunlight that reaches a point past the planets. Against each planet
        // one ray towards the sun: how close it passes to the center. On the planet's day side
        // the ray heads away from it, and that distance grows by how far it is the other way,
        // so the light fades in near the ground as the sun rises instead of all at once.
        private float Sunlight(Vector3D point, Vector3 sun)
        {
            var light = 1.0;
            foreach (var planet in planets)
            {
                var toCenter = planet.Center - point;
                var along = Vector3D.Dot(toCenter, sun);
                var squared = toCenter.LengthSquared();
                var pass =
                    along > 0
                        ? Math.Sqrt(Math.Max(0, squared - along * along))
                        : Math.Sqrt(squared) - along;
                if (pass >= planet.Top)
                    continue;
                var t = (pass - planet.Ground) / (planet.Top - planet.Ground);
                if (t <= 0)
                    return 0;
                light *= t * t * (3 - 2 * t);
            }
            return (float)light;
        }

        private string Planets()
        {
            var text = new System.Text.StringBuilder();
            foreach (var planet in planets)
            {
                if (text.Length > 0)
                    text.Append(';');
                text.Append(planet.Ground.ToString("0"))
                    .Append(':')
                    .Append(planet.Top.ToString("0"));
            }
            return text.ToString();
        }

        private static float Brightness(ImpostorState state, double distance)
        {
            var small = state.Kind == ImpostorKind.Voxel ? SmallBrightness : SmallGridBrightness;

            var camera = MyAPIGateway.Session.Camera;
            var pixels =
                state.Radius / Math.Max(distance, 1) / Math.Tan(camera.FovWithZoom / 2) * 540;
            var t = (float)((pixels - SmallFromPixels) / (SmallToPixels - SmallFromPixels));
            return MathHelper.Lerp(small, 1f, MathHelper.Clamp(t, 0f, 1f));
        }

        private void DrawImpostor(ClientImpostor impostor, Vector3D eye, Vector3 sun)
        {
            var state = impostor.State;
            var shape = impostor.Drawn;

            Vector3D position;
            Matrix rotation;
            var view = LocalView(impostor, eye, out position, out rotation);
            var clear = Clear(eye, position);
            if (clear < MinClear)
                return;
            var sunLocal = Vector3.TransformNormal(sun, Matrix.Transpose(rotation));
            var brightness = Brightness(state, Vector3D.Distance(eye, position));
            var start = debug ? timer.ElapsedTicks : 0;
            var sunlight = unshaded ? 1f : Sunlight(position, sun);
            if (debug)
            {
                shadeTicks += timer.ElapsedTicks - start;
                shadeCount++;
            }
            impostor.Sunlight = sunlight;
            var voxel = state.Kind == ImpostorKind.Voxel;
            var terms = Hdr
                ? voxel
                    ? HdrVoxelLight
                    : HdrGridLight
                : voxel
                    ? VoxelLight
                    : GridLight;
            var diffuse =
                (float.IsNaN(diffuseOverride) ? terms.Diffuse : diffuseOverride)
                * (Hdr && voxel ? sunScale : 1f)
                * sunlight;
            var wrap = float.IsNaN(wrapOverride) ? terms.Wrap : wrapOverride;
            var ambientNow = ambient * terms.Ambient * ambientScale;
            var cube = ambientCubeOverridden ? ambientCubeOverride : ambientCube;
            var tinted = state.Tint.A != 0;
            var tint = Vector3.Lerp(state.Tint.ToVector3(), Vector3.One, ZoneTintPale);

            for (var f = 0; f < 6; f++)
            {
                facing[f] = Vector3.Dot(ClientShape.Normals[f], view) < 0;

                int n,
                    u,
                    v;
                Shape.Axes(f, out n, out u, out v);
                lefts[f] = Vector3.TransformNormal(ClientShape.Axis[u], rotation);
                ups[f] = Vector3.TransformNormal(ClientShape.Axis[v], rotation);
            }

            if (Vector3.Dot(shape.SortedFor, view) < ResortCosine)
                shape.Sort(view);

            foreach (var i in shape.Order)
            {
                var face = shape.Faces[i];
                if (!facing[face])
                    continue;
                if (drawnQuads >= budget)
                {
                    cut++;
                    impostor.Cut = true;
                    return;
                }

                var center = position + Vector3.TransformNormal(shape.Centers[i], rotation);
                var normal = shape.Shading[i];
                var sunTerm =
                    diffuse * Math.Max(0, (Vector3.Dot(normal, sunLocal) + wrap) / (1 + wrap));
                var light =
                    cube == null
                        ? new Vector3(ambientNow + sunTerm)
                        : ambientNow * AmbientOf(cube, Vector3.TransformNormal(normal, rotation))
                            + new Vector3(sunTerm);
                var lit = shape.Colors[i] * light * brightness;
                if (tinted)
                    lit = Vector3.Lerp(lit, tint, ZoneTint);
                var color = Faded(new Vector4(lit, 1f), clear);
                var half = shape.HalfSizes[i];
                if (impostor.Detail)
                {
                    // The pieces are billboards each: they count against the budget
                    var pieces = DrawDetail(
                        state.Id,
                        shape.Centers[i],
                        face,
                        half,
                        color,
                        position,
                        rotation
                    );
                    drawnQuads += pieces;
                    detailQuads++;
                    detailPieces += pieces;
                    continue;
                }
                var left = lefts[face];
                var up = ups[face];
                try
                {
                    MyTransparentGeometry.AddBillboardOriented(
                        Material,
                        color,
                        center,
                        left,
                        up,
                        half.X,
                        half.Y,
                        Vector2.Zero,
                        MyBillboard.BlendTypeEnum.LDR
                    );
                }
                catch (NullReferenceException) when (!pooledQuadDrawn)
                {
                    DisableDrawing();
                    return;
                }
                pooledQuadDrawn = true;
                drawnQuads++;
            }
        }

        // A quad as pieces of the detail texture's tiles, see detailTile
        private int DrawDetail(
            long id,
            Vector3 center,
            byte face,
            Vector2 half,
            Vector4 color,
            Vector3D position,
            Matrix rotation
        )
        {
            int n,
                u,
                v;
            Shape.Axes(face, out n, out u, out v);
            var tile = detailTile;
            // Offset per asteroid and axis, in tiles: a hash of the id
            var oa = Hash01(id, u) * tile;
            var ob = Hash01(id, v) * tile;
            float a0,
                a1,
                b0,
                b1;
            DetailSpan(id, center, face, half, out a0, out a1, out b0, out b1);
            var axisU = ClientShape.Axis[u];
            var axisV = ClientShape.Axis[v];
            var plane = center - axisU * center.GetDim(u) - axisV * center.GetDim(v);
            // The texture is linear (a UNORM DDS): the mean comes off the linear color
            var linear = color.ToLinearRGB() / DetailMean;
            linear.W = color.W;
            var camera = MyAPIGateway.Session.Camera.Position;
            var pool = detailPool[detailFrame];
            var pieces = 0;
            for (var ta = (float)Math.Floor(a0 / tile); ta * tile < a1; ta++)
            {
                var pa0 = Math.Max(a0, ta * tile);
                var pa1 = Math.Min(a1, (ta + 1) * tile);
                for (var tb = (float)Math.Floor(b0 / tile); tb * tile < b1; tb++)
                {
                    var pb0 = Math.Max(b0, tb * tile);
                    var pb1 = Math.Min(b1, (tb + 1) * tile);
                    MyBillboard b;
                    if (detailUsed < pool.Count)
                        b = pool[detailUsed];
                    else
                    {
                        b = new MyBillboard();
                        pool.Add(b);
                    }
                    detailUsed++;
                    // Corners as GetBillboardQuadOriented's with left U and up V: the UVs go
                    // against U and V
                    b.Position0 = Corner(
                        position,
                        rotation,
                        plane,
                        axisU,
                        axisV,
                        pa1 - oa,
                        pb1 - ob
                    );
                    b.Position1 = Corner(
                        position,
                        rotation,
                        plane,
                        axisU,
                        axisV,
                        pa0 - oa,
                        pb1 - ob
                    );
                    b.Position2 = Corner(
                        position,
                        rotation,
                        plane,
                        axisU,
                        axisV,
                        pa0 - oa,
                        pb0 - ob
                    );
                    b.Position3 = Corner(
                        position,
                        rotation,
                        plane,
                        axisU,
                        axisV,
                        pa1 - oa,
                        pb0 - ob
                    );
                    b.UVOffset = new Vector2(ta + 1 - pa1 / tile, tb + 1 - pb1 / tile);
                    b.UVSize = new Vector2((pa1 - pa0) / tile, (pb1 - pb0) / tile);
                    b.Material = Hdr ? DetailMaterial : DetailLdrMaterial;
                    b.BlendType = MyBillboard.BlendTypeEnum.LDR;
                    b.LocalType = MyBillboard.LocalTypeEnum.Custom;
                    b.Color = linear;
                    b.ColorIntensity = 1;
                    b.Reflectivity = 0;
                    b.CustomViewProjection = -1;
                    b.ParentID = uint.MaxValue;
                    b.SoftParticleDistanceScale = 1;
                    b.AlphaCutout = 0;
                    var mid = (b.Position0 + b.Position2) * 0.5;
                    b.DistanceSquared = (float)Vector3D.DistanceSquared(camera, mid);
                    MyTransparentGeometry.AddBillboard(b, false);
                    pieces++;
                }
            }
            return pieces;
        }

        private static Vector3D Corner(
            Vector3D position,
            Matrix rotation,
            Vector3 plane,
            Vector3 axisU,
            Vector3 axisV,
            float a,
            float b
        )
        {
            return position + Vector3.TransformNormal(plane + axisU * a + axisV * b, rotation);
        }

        private static float Hash01(long id, int axis)
        {
            unchecked
            {
                var h = (ulong)id * 0x9E3779B97F4A7C15UL + (ulong)(axis + 1) * 0xBF58476D1CE4E5B9UL;
                h ^= h >> 31;
                h *= 0x94D049BB133111EBUL;
                h ^= h >> 29;
                return (h >> 40) / (float)(1UL << 24);
            }
        }
    }
}
