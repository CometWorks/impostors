using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using HarmonyLib;
using Impostors;
using Sandbox.Definitions;
using Sandbox.Engine.Utils;
using Sandbox.Engine.Voxels;
using Sandbox.Game;
using Sandbox.Game.Entities;
using Sandbox.Game.World;
using Sandbox.Game.World.Generator;
using Shared.Config;
using Shared.Logging;
using VRage.Game;
using VRage.Library.Utils;
using VRage.Voxels;
using VRageMath;

namespace Shared.Impostors;

// Procedural asteroids nobody edited (SE-2173). Each client generates those within its view
// distance itself, so VoxelSource leaves them out, but farther away they exist on no machine:
// a world without saved asteroids showed none beyond the view distance. This source finds the
// procedural generator's seeds around the viewers and builds their impostors from the seed,
// the way the game makes the asteroid, without creating the entity.
//
// The seeds come from a copy of the game's asteroid generator on a background thread, a cell
// at a time, nearest first, and stay in memory while a viewer is near. Per viewer only the
// MaxImpostorsPerPlayer largest on screen become entries, the pick takes no more anyway. The
// entity id is the one the game gives the asteroid, so the client hides the impostor once it
// generated the real one, as with a replicated asteroid. An asteroid somebody edited is saved
// and VoxelSource's; a deleted one is in the generator's existing seeds and gets none.
public sealed class ProceduralSource : ImpostorSource, IDisposable
{
    // One procedural asteroid, as the game would place it
    public sealed class Seed
    {
        public long Id;
        public string Name;
        public int ObjectSeed;
        public int GeneratorSeed;
        public int Index;

        // The random seed the game generates the asteroid under (GetObjectIdSeed)
        public int IdSeed;
        public float Size;

        // Storage size (a power of two) and the world box of the storage
        public int StorageSize;
        public BoundingBoxD Box;

        // Half diagonal of the box, what the pick measures on screen
        public double Radius;
    }

    // Cells kept this many passes after no viewer needed them
    private const int KeepPasses = 30;

    // How far the asteroids of a cluster reach out of their cell, meters: the generator places
    // them up to ObjectMaxDistanceInClusterMax (1500 m) plus their sizes from the cluster's seed
    private const double ClusterSpill = 4000;

    // The finest level costs about 90% of a build's time and bytes (84 of 89 ms CPU, 5000 to
    // 8000 of 6000 to 9000 quads for a 1024 m asteroid). Far asteroids never show it, so it is
    // built only for one wanted at more than this many cells across: 40 pixels, a 1024 m
    // asteroid within about 34 km, or zoomed. Otherwise it waits until a pick wants it.
    internal const double FineCells = 16;
    private const double CellsPerPixel = 1 / 2.5;

    // A pass stops generating cells after this long and hands over what it found, the next
    // pass goes on, so the first impostors come while the viewer's cells are generated
    private static readonly long PassBudget = Stopwatch.Frequency / 5;

    private static readonly AccessTools.FieldRef<
        MyProceduralWorldGenerator,
        MyProceduralAsteroidCellGenerator
    > AsteroidsModule = AccessTools.FieldRefAccess<
        MyProceduralWorldGenerator,
        MyProceduralAsteroidCellGenerator
    >("m_asteroidsModule");

    private static readonly AccessTools.FieldRef<
        MyProceduralWorldGenerator,
        HashSet<MyObjectSeedParams>
    > ExistingSeeds = AccessTools.FieldRefAccess<
        MyProceduralWorldGenerator,
        HashSet<MyObjectSeedParams>
    >("m_existingObjectsSeeds");

    private static readonly AccessTools.FieldRef<MyProceduralWorldModule, int> ModuleSeed =
        AccessTools.FieldRefAccess<MyProceduralWorldModule, int>("m_seed");

    private static readonly AccessTools.FieldRef<MyProceduralWorldModule, double> ModuleDensity =
        AccessTools.FieldRefAccess<MyProceduralWorldModule, double>("m_objectDensity");

    private static readonly AccessTools.FieldRef<
        MyProceduralWorldModule,
        List<IMyAsteroidFieldDensityFunction>
    > Filled = AccessTools.FieldRefAccess<
        MyProceduralWorldModule,
        List<IMyAsteroidFieldDensityFunction>
    >("m_densityFunctionsFilled");

    private static readonly AccessTools.FieldRef<
        MyProceduralWorldModule,
        List<IMyAsteroidFieldDensityFunction>
    > Removed = AccessTools.FieldRefAccess<
        MyProceduralWorldModule,
        List<IMyAsteroidFieldDensityFunction>
    >("m_densityFunctionsRemoved");

    private static readonly AccessTools.FieldRef<
        MyProceduralAsteroidCellGenerator,
        MyAsteroidGeneratorDefinition
    > Data = AccessTools.FieldRefAccess<
        MyProceduralAsteroidCellGenerator,
        MyAsteroidGeneratorDefinition
    >("m_data");

    private delegate MyProceduralCell GenerateCell(
        MyProceduralAsteroidCellGenerator module,
        ref Vector3I cellId
    );

    private static readonly GenerateCell Generate = AccessTools.MethodDelegate<GenerateCell>(
        AccessTools.Method(typeof(MyProceduralAsteroidCellGenerator), "GenerateProceduralCell")
    );

    private static readonly Func<MyProceduralWorldModule, MyObjectSeed, int> ObjectIdSeed =
        AccessTools.MethodDelegate<Func<MyProceduralWorldModule, MyObjectSeed, int>>(
            AccessTools.Method(typeof(MyProceduralWorldModule), "GetObjectIdSeed")
        );

    // MyCompositeShapeProvider.CreateAsteroidShape, the class is internal
    private static readonly Func<int, float, int, int?, IMyStorageDataProvider> AsteroidShape =
        (Func<int, float, int, int?, IMyStorageDataProvider>)
            Delegate.CreateDelegate(
                typeof(Func<int, float, int, int?, IMyStorageDataProvider>),
                AccessTools.Method(
                    "Sandbox.Game.World.Generator.MyCompositeShapeProvider:CreateAsteroidShape"
                )
            );

    private readonly IPluginConfig config;
    private readonly IPluginLogger log;
    private readonly VoxelSource voxels;

    // The game's generator, null when the world has no procedural asteroids
    private readonly MyProceduralAsteroidCellGenerator game;

    // Our copy of it, used by one pass at a time on a background thread
    private readonly MyProceduralAsteroidCellGenerator module;
    private readonly bool useGeneratorSeed;
    private readonly double cellSize;

    // Radius of the largest asteroid the generator makes, meters
    private readonly double maxRadius;

    // Seeds by cell, and the pass that last needed the cell. Only the pass thread uses them.
    private readonly Dictionary<Vector3I, (Seed[] seeds, int pass)> cells = new();
    private int pass;

    // The density functions the cells were generated with, they change when a planet is added
    private IMyAsteroidFieldDensityFunction[] filledNow = [];
    private IMyAsteroidFieldDensityFunction[] removedNow = [];

    // Deleted asteroids: seed, index and generator seed, as the game compares them
    private HashSet<(int, int, int)> existing = new();
    private int existingCount = -1;

    // The last pass's picks, those within a viewer's view distance, and the pass running now
    private volatile Seed[] picked = [];
    private volatile Seed[] pickedNear = [];
    private Task running;
    private volatile bool disposed;

    // Cell offsets within offsetsRadius cells, nearest first
    private int offsetsRadius = -1;
    private Vector3I[] offsets = [];

    // Where the viewers look from, set by the service before each scan
    public readonly List<Vector3D> Eyes = new();

    // Picks checked against the real asteroid the game generated near a player: same place
    // and size, or not
    private readonly HashSet<long> compared = new();
    private int matched;
    private int differed;

    // Counted for the log line once a minute
    private int passes;
    private int generatedCells;
    private long generateTicks;
    private long passTicks;

    public override ImpostorKind Kind => ImpostorKind.Voxel;

    public override bool Procedural => true;

    public ProceduralSource(IPluginConfig config, IPluginLogger log, VoxelSource voxels)
    {
        this.config = config;
        this.log = log;
        this.voxels = voxels;

        var generator = MyProceduralWorldGenerator.Static;
        var found = generator != null && generator.Enabled ? AsteroidsModule(generator) : null;
        if (found == null || !MyFakes.ENABLE_ASTEROIDS)
            return;

        var data = Data(found);
        if (data.RotateAsteroids)
        {
            // No generator of the game does, and the rotation isn't worth copying blind
            log.Info("Procedural asteroids: the world's generator rotates them, none shown");
            return;
        }
        game = found;
        useGeneratorSeed = data.UseGeneratorSeed;
        cellSize = game.CELL_SIZE;
        var largest = Math.Max(data.ObjectSizeMax, data.ObjectSizeMaxCluster);
        maxRadius = StorageSize(largest) * Math.Sqrt(3) / 2;

        // The constructor draws the infinite density function from the random generator, so
        // the copy gets the same one under the same seed. Its density functions are replaced
        // by the game's before each pass anyway.
        var seed = ModuleSeed(game);
        using (MyRandom.Instance.PushSeed(seed))
            module = new MyProceduralAsteroidCellGenerator(seed, ModuleDensity(game));
        log.Info(
            $"Procedural asteroids: seed {seed}, density {ModuleDensity(game):0.000}, cells of {cellSize / 1000:0.0} km, largest {largest} m"
        );
    }

    public void Dispose() => disposed = true;

    // Storage size the game gives an asteroid of this size
    private static int StorageSize(double size) =>
        MathHelper.GetNearestBiggerPowerOfTwo(Math.Max(64, (int)Math.Ceiling(size)));

    // Game thread: starts a pass for the current viewers if none runs, and makes entries of the
    // last pass's picks
    public override void Scan(ImpostorRegistry registry)
    {
        if (game == null)
            return;

        if (running == null || running.IsCompleted)
            running = Task.Run(Snapshot(Eyes.Where(e => e != Vector3D.Zero).ToArray()));

        foreach (var seed in pickedNear)
            Compare(seed);
        foreach (var seed in picked)
        {
            // Edited, so saved: the real asteroid's impostor is VoxelSource's
            if (registry.Has(seed.Id, voxels))
                continue;
            var entry = registry.Touch(seed.Id, this);
            if (entry.Tag != null)
                continue;
            entry.Tag = seed;
            entry.WorldMatrix = MatrixD.CreateTranslation(seed.Box.Center);
            entry.WorldAabb = seed.Box;
            entry.Velocity = Vector3.Zero;
        }
    }

    // Game thread: once the game generated the asteroid near a player, its box must be ours
    private void Compare(Seed seed)
    {
        if (
            compared.Contains(seed.Id)
            || !MyEntities.TryGetEntityById(seed.Id, out var entity)
            || entity is not MyVoxelMap map
            || map.StorageName != seed.Name
        )
            return;
        compared.Add(seed.Id);
        var box = map.PositionComp.WorldAABB;
        if (
            Vector3D.Distance(box.Min, seed.Box.Min) < 0.5
            && Vector3D.Distance(box.Max, seed.Box.Max) < 0.5
        )
        {
            matched++;
            return;
        }
        differed++;
        if (differed <= 5)
            log.Warning(
                $"Procedural asteroid {seed.Name} is at {box.Min}..{box.Max} in the game, {seed.Box.Min}..{seed.Box.Max} here"
            );
    }

    // Game thread: what the pass needs from the game; the pass itself runs on a background thread
    private Action Snapshot(Vector3D[] eyes)
    {
        var filled = Filled(game).ToArray();
        IMyAsteroidFieldDensityFunction[] removed;
        var removedList = Removed(game);
        lock (removedList)
            removed = removedList.ToArray();

        var gameExisting = ExistingSeeds(MyProceduralWorldGenerator.Static);
        if (gameExisting != null && gameExisting.Count != existingCount)
        {
            existingCount = gameExisting.Count;
            existing = new HashSet<(int, int, int)>(
                gameExisting.Select(p => (p.Seed, p.Index, p.GeneratorSeed))
            );
        }
        var deleted = existing;

        var settings = MySession.Static.Settings;
        var range = config.MaxDistance > 0 ? config.MaxDistance : settings.ViewDistance;
        var inner = (double)settings.ViewDistance;
        var limit = config.MaxImpostorsPerPlayer;
        var minPixels = Math.Max(0.1, config.MinPixels);

        return () =>
        {
            if (disposed)
                return;
            var start = Stopwatch.GetTimestamp();
            try
            {
                Pass(eyes, filled, removed, deleted, range, inner, limit, minPixels, start);
            }
            catch (Exception e)
            {
                log.Error(e, "Procedural asteroids: a pass failed");
            }
            Interlocked.Add(ref passTicks, Stopwatch.GetTimestamp() - start);
        };
    }

    // Background thread: the seeds each eye may see
    private void Pass(
        Vector3D[] eyes,
        IMyAsteroidFieldDensityFunction[] filled,
        IMyAsteroidFieldDensityFunction[] removed,
        HashSet<(int, int, int)> deleted,
        double range,
        double inner,
        int limit,
        double minPixels,
        long start
    )
    {
        pass++;
        Interlocked.Increment(ref passes);
        if (!filled.SequenceEqual(filledNow) || !removed.SequenceEqual(removedNow))
        {
            // A planet came or went: it clears the asteroids around it
            filledNow = filled;
            removedNow = removed;
            var list = Filled(module);
            list.Clear();
            list.AddRange(filled);
            list = Removed(module);
            lock (list)
            {
                list.Clear();
                list.AddRange(removed);
            }
            cells.Clear();
        }

        // Farthest an asteroid may be seen: where the largest one is MinPixels across
        var reach = Math.Min(range, 2 * maxRadius * Protocol.PixelsPerRadian / minPixels);
        var picks = new Dictionary<long, Seed>();
        var near = new Dictionary<long, Seed>();
        foreach (var eye in eyes)
            Pick(eye, reach, inner, limit, minPixels, deleted, start, picks, near);

        // Cells no viewer needed for a while go
        if (pass % 10 == 0)
            foreach (
                var id in cells
                    .Where(c => pass - c.Value.pass > KeepPasses)
                    .Select(c => c.Key)
                    .ToList()
            )
                cells.Remove(id);

        pickedNear = near.Values.ToArray();
        picked = picks.Values.Concat(pickedNear.Where(s => !picks.ContainsKey(s.Id))).ToArray();
    }

    // The seeds one eye may see, into picks: all within the inner range, where the client has
    // the real ones (also into near), so they stay until the client draws them; beyond it the
    // limit largest on screen
    private void Pick(
        Vector3D eye,
        double reach,
        double inner,
        int limit,
        double minPixels,
        HashSet<(int, int, int)> deleted,
        long start,
        Dictionary<long, Seed> picks,
        Dictionary<long, Seed> near
    )
    {
        // The limit largest on screen so far, the smallest first
        var best = new SortedSet<(double pixels, long id)>();
        var chosen = new Dictionary<long, Seed>();
        var eyeCell = Vector3I.Floor(eye / cellSize);
        var cellRadius = (int)Math.Ceiling((reach + maxRadius + ClusterSpill) / cellSize) + 2;
        foreach (var offset in Offsets(cellRadius))
        {
            // Cells come nearest first: once a cell's nearest asteroid is too far for the
            // largest one to beat the smallest pick, no farther cell has a better one
            var closest =
                Math.Max(0, Math.Sqrt(LengthSquared(offset)) - 2) * cellSize - ClusterSpill;
            if (closest > reach + maxRadius)
                break;
            if (
                best.Count >= limit
                && closest > maxRadius
                && maxRadius / closest * Protocol.PixelsPerRadian <= best.Min.pixels
            )
                break;

            var seeds = Cell(eyeCell + offset, start);
            if (seeds == null)
                break;
            foreach (var seed in seeds)
            {
                if (deleted.Contains((seed.ObjectSeed, seed.Index, seed.GeneratorSeed)))
                    continue;
                var distance = Vector3D.Distance(eye, seed.Box.Center);
                if (distance - seed.Radius <= inner)
                {
                    near[seed.Id] = seed;
                    continue;
                }
                if (distance - seed.Radius > reach)
                    continue;
                var pixels = seed.Radius / Math.Max(distance, 1) * Protocol.PixelsPerRadian;
                if (2 * pixels < minPixels)
                    continue;
                if (best.Count >= limit)
                {
                    if (pixels <= best.Min.pixels)
                        continue;
                    chosen.Remove(best.Min.id);
                    best.Remove(best.Min);
                }
                best.Add((pixels, seed.Id));
                chosen[seed.Id] = seed;
            }
        }
        foreach (var seed in chosen.Values)
            picks[seed.Id] = seed;
    }

    // The seeds of a cell, generated if new, or null when this pass is out of time
    private Seed[] Cell(Vector3I cellId, long start)
    {
        if (cells.TryGetValue(cellId, out var cell))
        {
            cells[cellId] = (cell.seeds, pass);
            return cell.seeds;
        }
        if (Stopwatch.GetTimestamp() - start > PassBudget)
            return null;

        var t = Stopwatch.GetTimestamp();
        var seeds = new List<Seed>();
        var generated = Generate(module, ref cellId);
        if (generated != null)
        {
            var objects = new List<MyObjectSeed>();
            generated.GetAll(objects);
            foreach (var o in objects)
                if (o.Params.Type == MyObjectSeedType.Asteroid)
                    seeds.Add(MakeSeed(o));
        }
        var array = seeds.ToArray();
        cells[cellId] = (array, pass);
        generatedCells++;
        Interlocked.Add(ref generateTicks, Stopwatch.GetTimestamp() - t);
        return array;
    }

    // Placed as MyProceduralAsteroidCellGenerator.GenerateObjects places it
    private Seed MakeSeed(MyObjectSeed o)
    {
        var name =
            $"Asteroid_{o.CellId.X}_{o.CellId.Y}_{o.CellId.Z}_{o.Params.Index}_{o.Params.Seed}";
        var storage = StorageSize(o.Size);
        var corner = o.BoundingVolume.Center - MathHelper.GetNearestBiggerPowerOfTwo(o.Size) / 2;
        // MyVoxelBase.InitVoxelMap moves the map by half a voxel
        if (MyPerGameSettings.OffsetVoxelMapByHalfVoxel)
            corner += 0.5;
        var box = new BoundingBoxD(corner, corner + storage);
        return new Seed
        {
            Id = MyProceduralAsteroidCellGenerator.GetAsteroidEntityId(name),
            Name = name,
            ObjectSeed = o.Params.Seed,
            GeneratorSeed = o.Params.GeneratorSeed,
            Index = o.Params.Index,
            IdSeed = ObjectIdSeed(module, o),
            Size = o.Size,
            StorageSize = storage,
            Box = box,
            Radius = box.HalfExtents.Length(),
        };
    }

    private static int LengthSquared(Vector3I v) => v.X * v.X + v.Y * v.Y + v.Z * v.Z;

    private Vector3I[] Offsets(int radius)
    {
        if (radius == offsetsRadius)
            return offsets;
        var list = new List<Vector3I>();
        var r2 = radius * radius;
        for (var x = -radius; x <= radius; x++)
        for (var y = -radius; y <= radius; y++)
        for (var z = -radius; z <= radius; z++)
            if (x * x + y * y + z * z <= r2)
                list.Add(new Vector3I(x, y, z));
        offsets = list.OrderBy(LengthSquared).ToArray();
        offsetsRadius = radius;
        return offsets;
    }

    // The log line once a minute, null without procedural asteroids
    public string TakeStats()
    {
        if (game == null)
            return null;
        var ms = 1000.0 / Stopwatch.Frequency;
        var line =
            $"Procedural asteroids in the last minute: {Interlocked.Exchange(ref passes, 0)} passes in {Interlocked.Exchange(ref passTicks, 0) * ms:0} ms, "
            + $"{Interlocked.Exchange(ref generatedCells, 0)} cells generated in {Interlocked.Exchange(ref generateTicks, 0) * ms:0} ms, "
            + $"{picked.Length} asteroids picked; {matched} placed as the game placed them, {differed} not";
        return line;
    }

    public override string Describe(ImpostorEntry entry) =>
        entry.Tag is Seed seed
            ? $"voxels={seed.StorageSize}x{seed.StorageSize}x{seed.StorageSize} procedural={seed.Name} occlusion={config.AsteroidOcclusion} smooth={config.AsteroidSmoothNormals}"
            : "";

    public override Func<ShapeBuild, byte[][]> PrepareBuild(ImpostorEntry entry)
    {
        if (entry.Tag is not Seed seed)
            return null;

        var colors = VoxelSource.MaterialColors();
        var occluded = config.AsteroidOcclusion;
        var smooth = config.AsteroidSmoothNormals;
        var generator = MySession.Static.Settings.VoxelGeneratorVersion;
        var generatorSeed = useGeneratorSeed ? seed.GeneratorSeed : 0;
        var maxLod = entry.Finer || entry.Pixels * CellsPerPixel > FineCells ? 64 : 32;
        entry.Capped = maxLod < 64;

        // The seed decides the voxels, so it stands for them: a cache hit reads none. The
        // game's version is in it, as an update may change the generator.
        var input = InputHash.Start((byte)ImpostorKind.Voxel);
        input.Add(voxels.Settings);
        input.Add(generator);
        input.Add(seed.ObjectSeed);
        input.Add(generatorSeed);
        input.Add(seed.Size);
        input.Add(seed.StorageSize);
        input.Add((int)MyFinalBuildConstants.APP_VERSION);
        input.Add(maxLod);

        return build =>
        {
            var reused = build.Reuse(input);
            if (reused != null)
                return reused;

            MyStorageBase storage;
            using (MyRandom.Instance.PushSeed(seed.IdSeed))
                storage = new MyOctreeStorage(
                    AsteroidShape(seed.ObjectSeed, seed.Size, generatorSeed, generator),
                    new Vector3I(Math.Max(64, (int)Math.Ceiling(seed.Size)))
                );
            var size = storage.Size;
            return VoxelSource.Build(
                build,
                storage,
                size,
                -(Vector3)size / 2,
                colors,
                occluded,
                smooth,
                reuse: false,
                maxLod
            );
        };
    }
}
