using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Impostors;
using Sandbox.Game.Entities;
using Shared.Config;
using Shared.Logging;
using VRage.Voxels;
using VRageMath;

namespace Shared.Impostors;

// Finds the grids that are mostly underground or inside an asteroid (SE-3298): players don't
// see them from outside, and their impostors would give hidden bases away. Works on the built
// shapes, so it covers the grids of other nodes and unloaded ones too, and a long tower or
// shaft counts by its size, not by its blocks.
//
// A base stands in a cavity dug for it, so the voxels at its blocks are empty. Whether a point
// is buried is told by what it can see: rays in all directions, over a planet only the ones
// that don't point down, and buried is where nearly all of them hit voxels. A shaft open at
// the top leaves one ray free, an open crater or the mouth of a hangar more.
public sealed class BuriedGrids
{
    private const int Points = 48;

    // Rays that must get out for a point to be in the open, of the 17 over a planet and of all 26
    private const int OpenOverPlanet = 3;
    private const int OpenInAsteroid = 5;

    // Distances sampled along a ray, each 1.5 times the last. The voxels are read at a level of
    // detail about as coarse as the gap to the next sample, so a wall between two shows.
    private static readonly float[] Steps = Enumerable
        .Range(0, 13)
        .Select(i => 4 * (float)Math.Pow(1.5, i))
        .ToArray();
    private static readonly int[] Lods = Steps
        .Select(s => Math.Min(6, (int)Math.Log(s / 2, 2)))
        .ToArray();

    // Straight up first: a point in the open is mostly decided by its first rays
    private static readonly Vector3[] Rays = (
        from x in new[] { -1, 0, 1 }
        from y in new[] { -1, 0, 1 }
        from z in new[] { -1, 0, 1 }
        where x != 0 || y != 0 || z != 0
        orderby -y, Math.Abs(x) + Math.Abs(z)
        select Vector3.Normalize(new Vector3(x, y, z))
    ).ToArray();

    // Near voxels a grid is checked again this often, seconds: someone may have dug it out.
    // Elsewhere ten times as rarely.
    private const double RecheckSeconds = 60;
    private const double MovedSeconds = 5;

    // Against flicker at the limit (a ship hovering over a hole): a visible grid is hidden after
    // it was buried in every check for this long, seconds, and a hidden one shows again when it
    // is below this part of the limit
    private const double HideSeconds = 30;
    private const double ShowAgain = 0.8;

    // Most grids looked at in one second
    private const int Batch = 500;

    private readonly IPluginConfig config;
    private readonly IPluginLogger log;
    private readonly Stopwatch clock = Stopwatch.StartNew();
    private readonly List<MyVoxelBase> maps = new();
    private Task running = Task.CompletedTask;
    private int limit = -1;

    // Since the last TakeStats
    private int checks;
    private long checkTicks;
    private long gameTicks;

    private sealed class Check
    {
        public ImpostorEntry Entry;
        public byte[] Shape;
        public MatrixD Matrix;
        public MyVoxelBase[] Maps;
        public double Share;
    }

    private List<Check> batch = new();

    public BuriedGrids(IPluginConfig config, IPluginLogger log)
    {
        this.config = config;
        this.log = log;
    }

    // Game thread, once a second. A cluster node without players ticks at a few Hz, so the times
    // here are real ones: game time would stretch the 30 s to minutes.
    public void Update(IEnumerable<ImpostorEntry> entries)
    {
        var now = clock.Elapsed.TotalSeconds;
        if (!running.IsCompleted)
            return;
        var start = Stopwatch.GetTimestamp();
        foreach (var check in batch)
            Decide(check.Entry, check.Share, now);
        batch = new List<Check>();

        // A new limit decides everything again
        var changed = limit != config.HideBuriedPercent;
        limit = config.HideBuriedPercent;
        var looked = 0;
        foreach (var entry in entries)
        {
            if (entry.Kind != ImpostorKind.Grid)
                continue;
            if (limit >= 100)
            {
                entry.Hidden = false;
                continue;
            }
            if (entry.Shapes?[0] == null || !changed && !Due(entry, now) || ++looked > Batch)
            {
                if (changed)
                    entry.CheckedAt = double.NegativeInfinity;
                continue;
            }

            entry.CheckedAt = now;
            entry.CheckedVersion = entry.Version;
            entry.CheckedPosition = entry.WorldMatrix.Translation;
            var near = Near(entry);
            entry.NearVoxels = near.Length > 0;
            if (near.Length == 0)
            {
                Decide(entry, 0, now);
                continue;
            }
            batch.Add(
                new Check
                {
                    Entry = entry,
                    Shape = entry.Shapes[entry.ShapeIndex(32)],
                    Matrix = entry.WorldMatrix,
                    Maps = near,
                }
            );
        }
        gameTicks += Stopwatch.GetTimestamp() - start;
        if (batch.Count > 0)
        {
            var work = batch;
            running = Task.Run(() => Run(work));
        }
    }

    public string TakeStats()
    {
        if (checks == 0)
            return null;
        var ms = 1000.0 / Stopwatch.Frequency;
        var cpu = Interlocked.Exchange(ref checkTicks, 0) * ms;
        var stats =
            $"Buried grids in the last minute: {checks} checks near voxels, {cpu:0.0} ms in the background, "
            + $"{cpu / checks:0.00} ms each; {gameTicks * ms:0.0} ms on the game thread";
        checks = 0;
        gameTicks = 0;
        return stats;
    }

    private static bool Due(ImpostorEntry entry, double now)
    {
        var age = now - entry.CheckedAt;
        if (entry.Hidden == null || entry.CheckedVersion != entry.Version)
            return true;
        if (entry.BuriedSince != null && age >= MovedSeconds)
            return true;
        if (age >= (entry.NearVoxels ? 1 : 10) * RecheckSeconds)
            return true;
        var moved = Math.Max(10, entry.Radius / 4);
        return age >= MovedSeconds
            && Vector3D.DistanceSquared(entry.CheckedPosition, entry.WorldMatrix.Translation)
                > moved * moved;
    }

    private void Decide(ImpostorEntry entry, double share, double now)
    {
        var hidden = share * 100 > (entry.Hidden == true ? limit * ShowAgain : limit);
        if (hidden && entry.Hidden == false)
        {
            entry.BuriedSince ??= now;
            hidden = now - entry.BuriedSince >= HideSeconds;
        }
        else
        {
            entry.BuriedSince = null;
        }
        if (hidden)
            entry.BuriedSince = null;
        if (hidden != (entry.Hidden ?? false))
            log.Info(
                $"Impostor {(hidden ? "hidden" : "shown again")}: id={entry.Id}, {share * 100:0}% underground or inside an asteroid"
            );
        entry.Hidden = hidden;
    }

    // The planets and asteroids the grid may be inside of
    private MyVoxelBase[] Near(ImpostorEntry entry)
    {
        maps.Clear();
        var box = entry.WorldAabb;
        MyGamePruningStructure.GetAllVoxelMapsInBox(ref box, maps);
        var center = box.Center;
        var radius = box.HalfExtents.Length();
        return maps.Where(m =>
                m.RootVoxel == m
                && !m.Closed
                && m.Storage != null
                && (
                    m is not MyPlanet planet
                    || Vector3D.Distance(center, planet.PositionComp.GetPosition()) - radius
                        < planet.MaximumRadius
                )
            )
            .Distinct()
            .ToArray();
    }

    private void Run(List<Check> work)
    {
        var start = Stopwatch.GetTimestamp();
        var done = 0;
        foreach (var check in work)
        {
            try
            {
                check.Share = Share(check);
                done++;
            }
            catch (Exception e)
            {
                log.Error(e, $"Failed to check whether impostor {check.Entry.Id} is buried");
            }
        }
        Interlocked.Add(ref checkTicks, Stopwatch.GetTimestamp() - start);
        Interlocked.Add(ref checks, done);
    }

    // The share of the shape that is buried, 0 to 1
    private static double Share(Check check)
    {
        var points = Sample(check.Shape);
        if (points.Count == 0)
            return 0;
        var buried = new bool[points.Count];
        var voxel = new MyStorageData(MyStorageDataTypeFlags.Content);
        voxel.Resize(Vector3I.One);
        foreach (var map in check.Maps)
        {
            var storage = map.Storage;
            storage?.PinAndExecute(() =>
            {
                for (var i = 0; i < points.Count; i++)
                    if (!buried[i])
                        buried[i] = Buried(
                            map,
                            storage,
                            Vector3D.Transform((Vector3D)points[i], check.Matrix),
                            voxel
                        );
            });
        }
        return buried.Count(b => b) / (double)buried.Length;
    }

    // Points inside the surface cells of a shape, evenly over its faces
    private static List<Vector3> Sample(byte[] shape)
    {
        var points = new List<Vector3>(Points);
        var r = new ByteReader(shape);
        r.Byte();
        var cell = r.Float();
        var origin = new Vector3(r.Float(), r.Float(), r.Float());
        var quads = new (int face, Vector3 min, int width, int height)[r.UShort()];
        var total = 0;
        for (var i = 0; i < quads.Length; i++)
        {
            var face = r.Byte();
            var min = new Vector3(r.Byte(), r.Byte(), r.Byte());
            quads[i] = (face, min, r.Byte(), r.Byte());
            r.UShort();
            r.UShort();
            total += quads[i].width * quads[i].height;
        }

        var passed = 0;
        var next = 0;
        foreach (var (face, min, width, height) in quads)
        {
            Shape.Axes(face, out _, out var u, out var v);
            for (; next < Points; next++)
            {
                var k = (int)((next + 0.5) * total / Points) - passed;
                if (k >= width * height)
                    break;
                var p = min + 0.5f;
                p.SetDim(u, p.GetDim(u) + k % width);
                p.SetDim(v, p.GetDim(v) + k / width);
                points.Add(origin + p * cell);
            }
            passed += width * height;
        }
        return points;
    }

    private static bool Buried(
        MyVoxelBase map,
        VRage.ModAPI.IMyStorage storage,
        Vector3D world,
        MyStorageData voxel
    )
    {
        var local =
            (Vector3)Vector3D.Transform(world, map.PositionComp.WorldMatrixNormalizedInv)
            + map.SizeInMetresHalf;
        var turn = Matrix.Identity;
        var open = OpenInAsteroid;
        var planet = map as MyPlanet;
        if (planet != null)
        {
            var up = local - map.SizeInMetresHalf;
            if (up.Length() > planet.MaximumRadius)
                return false;
            up.Normalize();
            turn = Matrix.CreateFromDir(Vector3.CalculatePerpendicularVector(up), up);
            open = OpenOverPlanet;
        }

        foreach (var ray in Rays)
        {
            if (planet != null && ray.Y < -0.1f)
                break;
            if (!Blocked(storage, local, Vector3.TransformNormal(ray, turn), voxel) && --open == 0)
                return false;
        }
        return true;
    }

    private static bool Blocked(
        VRage.ModAPI.IMyStorage storage,
        Vector3 from,
        Vector3 ray,
        MyStorageData voxel
    )
    {
        for (var i = 0; i < Steps.Length; i++)
        {
            var at = Vector3I.Floor(from + ray * Steps[i]);
            if (!at.IsInsideInclusiveEnd(Vector3I.Zero, storage.Size - 1))
                return false;
            at >>= Lods[i];
            storage.ReadRange(voxel, MyStorageDataTypeFlags.Content, Lods[i], at, at);
            if (voxel.Content(0) > MyVoxelConstants.VOXEL_ISO_LEVEL)
                return true;
        }
        return false;
    }
}
