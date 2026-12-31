using System;
using System.Collections.Generic;
using VRage.Library.Utils;
using VRage.ModAPI;
using VRage.Utils;
using VRageMath;

namespace Impostors
{
    // Asteroids the client shows before the server sends them (SE-712). The world's asteroid
    // pack and the disk cache know where the asteroids are and have their shapes, so the
    // client draws them as soon as the world is loaded, or the player arrives somewhere, at the
    // levels the server would pick, instead of waiting for the server to pick, announce and
    // send each one. Asteroids rarely change. When the server's state for one comes, the
    // impostor is the server's from then on: its shape stays while the version matches, a
    // changed asteroid keeps the old shape until the server's arrives.
    //
    // The impostors are the renderer's, one per id, marked Early until the server sends a
    // state. Ids the server sent a state for or removed are left to it until the next server
    // instance. An early impostor stands in like one of the server's: it hides once the real
    // voxel map draws (see ImpostorRenderer.SendReady), but the server isn't told about it.
    public class EarlyAsteroids
    {
        // As the server picks: about one cell per 2.5 pixels on a 1080p screen at 70 degrees
        private const double CellsPerPixel = 1 / 2.5;

        // Zoomed views beyond this are sized as this much, as the server does
        private const double MaxZoom = 32;

        // Looked up again when the view moved this far or turned by an eighth of its field of
        // view, at most every 10 ticks, and every second anyway
        private const double MoveMeters = 1000;
        private const int PickTicks = 60;

        // Shapes read per tick, milliseconds of the game thread
        private const double LoadMilliseconds = 2;

        // A still view keeps the levels it shows (SE-1097): a new pick replaces them only when
        // its on-screen error is this much smaller, and the budget is the lowest of the last
        // 30 to 60 seconds. The budget is what the server's impostors in view leave, which
        // moves with every ship that comes and goes. Picked anew each second, as before, the
        // greedy fill swapped levels between asteroids back and forth even at a fixed budget,
        // since the levels shown count in it.
        private const double KeepError = 1.125;
        private const int HoldTicks = 1800;

        private class Known
        {
            public ImpostorState State;
            public byte[] Lods;
            public int[] Lengths;

            // A changed asteroid the server announced, its levels still arriving
            public bool Noticed;
        }

        private struct Candidate
        {
            public Known Known;

            // Pixels on the server's 1080p, 70 degree screen, times the view's zoom for those
            // in view
            public double Pixels;
            public bool InView;

            // How much its look counts in the fill, by how far off the view's center it is
            public double Weight;
            public int Index;
            public byte Lod;

            // The level it shows now, -1 for none of its levels
            public int Kept;

            // A finer level of it didn't fit the budget, it gets none
            public bool Full;
        }

        // One level finer for a candidate in view, and how much on-screen error it takes off
        // per quad it adds
        private struct Step
        {
            public int Candidate;
            public int From;
            public int To;
            public double Gain;
        }

        private readonly Dictionary<long, ClientImpostor> impostors;
        private readonly ShapeCache cache;
        private readonly AsteroidPack pack;
        private readonly Dictionary<long, Known> known = new Dictionary<long, Known>();
        private readonly HashSet<long> served = new HashSet<long>();
        private readonly List<Candidate> candidates = new List<Candidate>();
        private readonly List<Step> steps = new List<Step>();
        private readonly HashSet<long> wanted = new HashSet<long>();
        private readonly List<long> dropped = new List<long>();
        private readonly MyGameTimer timer = new MyGameTimer();
        private int next;
        private bool due = true;
        private int pickTick;
        private Vector3D pickEye;
        private Vector3 pickForward;
        private float pickFov;
        private bool failed;

        // Where the view was when the levels it keeps were picked, whether it is still there,
        // and the budget's lowest in the hold's last and current window
        private bool anchored;
        private bool still;
        private Vector3D stillEye;
        private Vector3 stillForward;
        private float stillFov;
        private int lastLow;
        private int low;
        private int lowTick;

        // Stats: impostors shown early, shapes read and their time, the server's states that
        // kept the early shape and those that changed it, the last of those as id:early
        // version:server version:tick
        public int Count { get; private set; }
        public int Loaded { get; private set; }
        public long LoadTicks { get; private set; }
        public int Kept { get; private set; }
        public int Swapped { get; private set; }

        // Changed asteroids the server announced, and the levels of them it sent
        public int Notices { get; private set; }
        public int NoticeLevels { get; private set; }
        public readonly List<string> SwapLog = new List<string>();

        public int KnownCount
        {
            get { return known.Count; }
        }

        public EarlyAsteroids(
            Dictionary<long, ClientImpostor> impostors,
            ShapeCache cache,
            AsteroidPack pack
        )
        {
            this.impostors = impostors;
            this.cache = cache;
            this.pack = pack;
            Reset();
        }

        // A new server instance, or the session started over: everything is early again, with
        // the asteroids the cache has learned since. The renderer dropped its impostors.
        public void Reset()
        {
            served.Clear();
            candidates.Clear();
            Count = 0;
            next = 0;
            due = true;
            anchored = false;
            known.Clear();
            if (pack != null)
                pack.ForEachFrame(Add);

            // The cache's state is the one the server sent last, it wins over the pack's. Of the
            // pack's version the cache usually has a few levels only, those received before
            // the client picked the levels itself (SE-744): they add to the pack's.
            if (cache != null)
                cache.ForEachAsteroid(Add);
        }

        private void Add(ImpostorState state, byte[] lods, int[] lengths)
        {
            Known k;
            if (known.TryGetValue(state.Id, out k) && k.State.Version == state.Version)
            {
                foreach (var lod in lods)
                {
                    if (Array.IndexOf(k.Lods, lod) < 0)
                        AddLevel(k, lod, lengths[Array.IndexOf(lods, lod)]);
                }
                return;
            }
            known[state.Id] = new Known
            {
                State = state,
                Lods = lods,
                Lengths = lengths,
            };
        }

        // The server announced a changed asteroid when the client picks the asteroids itself
        // (SE-739): all of its levels follow, the cache keeps them, and the client shows that
        // version from then on, the old one until the levels it picks arrive
        public void Notice(ImpostorState state)
        {
            // A version we have: its levels stay while the server's add to them. Dropped, the
            // asteroid blinked out until the server's arrived, every one of them when a server
            // that lost track of us sent them all (SE-1097).
            Notices++;
            Known k;
            if (known.TryGetValue(state.Id, out k) && k.State.Version == state.Version)
            {
                k.Noticed = true;
                return;
            }
            known[state.Id] = new Known
            {
                State = state,
                Lods = new byte[0],
                Lengths = new int[0],
                Noticed = true,
            };
            due = true;
        }

        public bool Noticed(long id, int version)
        {
            Known k;
            return known.TryGetValue(id, out k) && k.Noticed && k.State.Version == version;
        }

        public void AddLevel(long id, byte lod, int length)
        {
            var k = known[id];
            if (Array.IndexOf(k.Lods, lod) >= 0)
                return;
            AddLevel(k, lod, length);
            NoticeLevels++;
            due = true;
        }

        private static void AddLevel(Known k, byte lod, int length)
        {
            var lods = new byte[k.Lods.Length + 1];
            var lengths = new int[lods.Length];
            Array.Copy(k.Lods, lods, k.Lods.Length);
            Array.Copy(k.Lengths, lengths, k.Lengths.Length);
            lods[k.Lods.Length] = lod;
            lengths[k.Lods.Length] = length;
            k.Lods = lods;
            k.Lengths = lengths;
        }

        // The server sent a state for this id, or removed it: the impostor is the server's
        public void Served(long id, ClientImpostor impostor, int version, int tick)
        {
            served.Add(id);
            if (impostor == null || !impostor.Early)
                return;
            impostor.Early = false;
            Count--;
            if (impostor.Shape != null && impostor.Shape.Version == version)
            {
                Kept++;
                return;
            }
            Swapped++;
            if (SwapLog.Count == 8)
                SwapLog.RemoveAt(0);
            SwapLog.Add(
                id
                    + ":"
                    + (impostor.Shape != null ? impostor.Shape.Version : 0)
                    + ":"
                    + version
                    + ":"
                    + tick
            );
        }

        // Every 10 ticks: looks the asteroids up again when the view moved, turned or a second
        // went by, then reads the shapes that are due within the time per tick
        public void Update(
            IMyCamera camera,
            int tick,
            double range,
            double minPixels,
            double drawnRange,
            int budget,
            int maxQuads,
            Func<Vector3D, Vector3D, bool> hidden
        )
        {
            if (failed || camera == null)
                return;
            try
            {
                if (tick % 10 == 0 && Due(camera, tick))
                    Pick(camera, tick, range, minPixels, drawnRange, budget, maxQuads, hidden);
                Load(tick);
            }
            catch (Exception e)
            {
                // A mod's exception would end the game; without early asteroids the server's
                // still come
                failed = true;
                MyLog.Default.WriteLineAndConsole("Impostors: early asteroids failed: " + e);
            }
        }

        private bool Due(IMyCamera camera, int tick)
        {
            return due
                || tick - pickTick >= PickTicks
                || Moved(camera, pickEye, pickForward, pickFov);
        }

        private static bool Moved(IMyCamera camera, Vector3D eye, Vector3 forward, float fov)
        {
            return Vector3D.DistanceSquared(camera.Position, eye) > MoveMeters * MoveMeters
                || Vector3.Dot((Vector3)camera.WorldMatrix.Forward, forward)
                    < Math.Cos(camera.FovWithZoom / 8)
                || Math.Abs(camera.FovWithZoom - fov) > fov * 0.05;
        }

        // The lowest budget of the hold's current window and the last one while the view stays,
        // the budget itself once it moved
        private int Hold(IMyCamera camera, int tick, int budget)
        {
            var moved = !anchored || Moved(camera, stillEye, stillForward, stillFov);
            if (moved)
            {
                anchored = true;
                stillEye = camera.Position;
                stillForward = (Vector3)camera.WorldMatrix.Forward;
                stillFov = camera.FovWithZoom;
            }
            if (moved || tick - lowTick >= HoldTicks)
            {
                lastLow = moved ? budget : low;
                low = budget;
                lowTick = tick;
            }
            else
            {
                low = Math.Min(low, budget);
            }
            still = !moved;
            return Math.Min(lastLow, low);
        }

        // The view is looked up again once it turned by an eighth of its field of view: the
        // asteroids that close in on the view by then are counted as in it
        public static double ViewMargin(IMyCamera camera)
        {
            return camera.FovWithZoom / 8;
        }

        // The asteroids that would be shown from here and their levels, in view and large ones
        // first. Not those within drawnRange, where the game draws the real ones, nor those
        // whose real voxel map draws already. Those in view are sized for the zoomed view, the
        // rifle's sight or a camera block, and only they take from the budget (SE-971).
        private void Pick(
            IMyCamera camera,
            int tick,
            double range,
            double minPixels,
            double drawnRange,
            int budget,
            int maxQuads,
            Func<Vector3D, Vector3D, bool> hidden
        )
        {
            // Levels still loading aren't shown yet, kept they would stay the old view's
            var loaded = next >= candidates.Count;
            due = false;
            pickTick = tick;
            pickEye = camera.Position;
            pickForward = (Vector3)camera.WorldMatrix.Forward;
            pickFov = camera.FovWithZoom;
            var view = MatrixD.Transpose(camera.WorldMatrix);
            var zoom = MathHelper.Clamp(
                Protocol.Zoom(camera.FovWithZoom, camera.ViewportSize.Y),
                1,
                MaxZoom
            );
            var margin = ViewMargin(camera);
            var coarse = 0;

            candidates.Clear();
            wanted.Clear();
            foreach (var k in known.Values)
            {
                var id = k.State.Id;
                if (served.Contains(id))
                    continue;

                // A changed asteroid none of whose new levels arrived yet keeps the old shape
                // it shows (SE-1040): dropped, it blinked out until they came
                if (k.Lods.Length == 0)
                {
                    if (k.Noticed)
                        wanted.Add(id);
                    continue;
                }
                var radius = k.State.Radius;
                var distance = Vector3D.Distance(pickEye, k.State.Position);
                if (distance - radius > range || distance - radius <= drawnRange)
                    continue;
                var pixels = radius / Math.Max(distance, 1) * Protocol.PixelsPerRadian;
                if (2 * pixels < minPixels)
                    continue;
                wanted.Add(id);

                // The game draws the real one, the impostor hides (SE-744): its shape stays for
                // when it unloads, but it takes no quads from the others. Near ones would want
                // the finest levels and leave coarse ones to the rest.
                ClientImpostor shown;
                if (impostors.TryGetValue(id, out shown) && shown.Early && shown.Ready)
                    continue;
                // One behind a planet isn't drawn: it takes nothing from the budget (SE-3381)
                var inView =
                    ImpostorRenderer.InView(camera, view, k.State.Position, radius, margin)
                    && !hidden(pickEye, k.State.Position);
                if (inView)
                    coarse += Quads(k, Finer(k, -1));
                candidates.Add(
                    new Candidate
                    {
                        Known = k,
                        Pixels = inView ? pixels * zoom : pixels,
                        InView = inView,
                        Weight = inView
                            ? ImpostorRenderer.Weight(
                                camera,
                                view,
                                k.State.Position,
                                radius,
                                margin
                            )
                            : 0,
                    }
                );
            }

            budget = Hold(camera, tick, budget);
            // Grids and distant rocks can exhaust the estimate before the first upgrade.
            // Let large rocks compete for an eighth of the frame. Draw ranks all shapes together
            // and drops the smallest ones that do not fit the actual limit.
            budget = Math.Max(budget, coarse + maxQuads / 8);

            dropped.Clear();
            foreach (var impostor in impostors.Values)
            {
                if (impostor.Early && !wanted.Contains(impostor.State.Id))
                    dropped.Add(impostor.State.Id);
            }
            foreach (var id in dropped)
                impostors.Remove(id);
            Count -= dropped.Count;

            FitLevels(budget, still && loaded);
            candidates.Sort(
                (a, b) => a.InView != b.InView ? (a.InView ? -1 : 1) : b.Pixels.CompareTo(a.Pixels)
            );
            next = 0;
        }

        // The levels of those in view: the ones their size wants when those fit the budget
        // together, half of each shape's quads facing the camera. Otherwise all start at their
        // coarsest level and get one level finer at a time, the step that takes the most off
        // the on-screen error per quad it adds first, while the budget lasts. Picked for one
        // smaller screen instead, as before SE-971, most of a ring's asteroids ended at level 2
        // with half of the budget unused: each level has 4 to 5 times the quads of the one
        // below. The error counts less the farther off the view's center an asteroid is, half
        // in the margin around the screen. Those out of view take their coarsest level and
        // nothing from the budget. A still view keeps the levels it shows (see Keep).
        private void FitLevels(int budget, bool keep)
        {
            var quads = 0;
            for (var i = 0; i < candidates.Count; i++)
            {
                var c = candidates[i];
                c.Full = false;
                if (c.InView)
                {
                    c.Index = Level(c.Known, c.Pixels, Current(c.Known));
                    quads += Quads(c.Known, c.Index);
                }
                else
                {
                    c.Index = Finer(c.Known, -1);
                }
                candidates[i] = c;
            }
            if (quads > budget)
                Fill(budget);
            if (keep)
                Keep(budget);
            for (var i = 0; i < candidates.Count; i++)
            {
                var c = candidates[i];
                c.Lod = c.Known.Lods[c.Index];
                candidates[i] = c;
            }
        }

        private void Fill(int budget)
        {
            var quads = 0;
            steps.Clear();
            for (var i = 0; i < candidates.Count; i++)
            {
                var c = candidates[i];
                if (!c.InView)
                    continue;
                var target = c.Known.Lods[Level(c.Known, c.Pixels, 0)];
                c.Index = Finer(c.Known, -1);
                candidates[i] = c;
                quads += Quads(c.Known, c.Index);

                for (var from = c.Index; c.Known.Lods[from] < target; )
                {
                    var to = Finer(c.Known, from);
                    var gain = Gain(c, from, to);
                    steps.Add(
                        new Step
                        {
                            Candidate = i,
                            From = from,
                            To = to,
                            Gain = gain,
                        }
                    );
                    from = to;
                }
            }
            steps.Sort((a, b) => b.Gain.CompareTo(a.Gain));
            foreach (var step in steps)
            {
                var c = candidates[step.Candidate];
                if (c.Full || c.Index != step.From)
                    continue;
                var added = Quads(c.Known, step.To) - Quads(c.Known, step.From);
                if (quads + added > budget)
                    c.Full = true;
                else
                {
                    quads += added;
                    c.Index = step.To;
                }
                candidates[step.Candidate] = c;
            }
        }

        // The levels those in view show stay, the steps to them that take the least off the
        // on-screen error per quad given back first while they don't fit the budget, unless
        // the new pick's error is KeepError times smaller. Kept instead, a level would be
        // given back whenever the budget shrank and taken again when it grew.
        private void Keep(int budget)
        {
            var quads = 0;
            for (var i = 0; i < candidates.Count; i++)
            {
                var c = candidates[i];
                if (!c.InView)
                    continue;
                c.Kept = Array.IndexOf(c.Known.Lods, Current(c.Known));
                if (c.Kept < 0)
                    return;
                quads += Quads(c.Known, c.Kept);
                candidates[i] = c;
            }
            while (quads > budget)
            {
                var least = -1;
                var leastGain = 0.0;
                for (var i = 0; i < candidates.Count; i++)
                {
                    var c = candidates[i];
                    if (!c.InView)
                        continue;
                    var coarser = Coarser(c.Known, c.Kept);
                    if (coarser == c.Kept)
                        continue;
                    var gain = Gain(c, coarser, c.Kept);
                    if (least < 0 || gain < leastGain)
                    {
                        least = i;
                        leastGain = gain;
                    }
                }
                if (least < 0)
                    return;
                var l = candidates[least];
                var to = Coarser(l.Known, l.Kept);
                quads -= Quads(l.Known, l.Kept) - Quads(l.Known, to);
                l.Kept = to;
                candidates[least] = l;
            }
            double kept = 0,
                picked = 0;
            foreach (var c in candidates)
            {
                if (!c.InView)
                    continue;
                kept += Error(c, c.Kept);
                picked += Error(c, c.Index);
            }
            if (kept > picked * KeepError)
                return;
            for (var i = 0; i < candidates.Count; i++)
            {
                var c = candidates[i];
                if (!c.InView)
                    continue;
                c.Index = c.Kept;
                candidates[i] = c;
            }
        }

        // The on-screen error of a level: its cell size on screen times the asteroid's area,
        // wanted^3 / level, times its weight. A level finer than its size wants counts as that.
        private static double Error(Candidate c, int index)
        {
            var wanted = 2 * c.Pixels * CellsPerPixel;
            var target = c.Known.Lods[Level(c.Known, c.Pixels, 0)];
            return c.Weight * wanted * wanted * wanted / Math.Min(c.Known.Lods[index], target);
        }

        // What one level finer takes off the on-screen error per quad it adds
        private static double Gain(Candidate c, int from, int to)
        {
            var wanted = 2 * c.Pixels * CellsPerPixel;
            var added = Math.Max(1, Quads(c.Known, to) - Quads(c.Known, from));
            return c.Weight * wanted * wanted * wanted / c.Known.Lods[from] / added;
        }

        // The level its early impostor shows now, 0 for none
        private byte Current(Known k)
        {
            ClientImpostor impostor;
            return impostors.TryGetValue(k.State.Id, out impostor) && impostor.Shape != null
                ? impostor.Shape.Lod
                : (byte)0;
        }

        // Half of the level's quads, those facing the camera
        private static int Quads(Known k, int index)
        {
            return (k.Lengths[index] - Shape.HeaderSize) / Shape.QuadSize / 2;
        }

        // Index of the next finer level than the one at index, of the coarsest for -1; index
        // itself when it is the finest
        private static int Finer(Known k, int index)
        {
            var lod = index < 0 ? 0 : k.Lods[index];
            var next = index;
            for (var i = 0; i < k.Lods.Length; i++)
            {
                if (k.Lods[i] > lod && (next == index || k.Lods[i] < k.Lods[next]))
                    next = i;
            }
            return next;
        }

        // Index of the next coarser level than the one at index, index itself when it is the
        // coarsest
        private static int Coarser(Known k, int index)
        {
            var next = index;
            for (var i = 0; i < k.Lods.Length; i++)
            {
                if (k.Lods[i] < k.Lods[index] && (next == index || k.Lods[i] > k.Lods[next]))
                    next = i;
            }
            return next;
        }

        // Index of the coarsest level at or above the wanted one, or of the finest, with some
        // hysteresis around the current one
        private static int Level(Known k, double pixels, byte current)
        {
            var wanted = 2 * pixels * CellsPerPixel;
            var best = -1;
            var finest = 0;
            for (var i = 0; i < k.Lods.Length; i++)
            {
                if (k.Lods[i] > k.Lods[finest])
                    finest = i;
                if (k.Lods[i] >= wanted && (best < 0 || k.Lods[i] < k.Lods[best]))
                    best = i;
            }
            if (best < 0)
                best = finest;
            var kept = Array.IndexOf(k.Lods, current);
            if (kept >= 0 && k.Lods[best] < current && wanted > current * 0.4)
                return kept;
            return best;
        }

        // Reads the picked shapes the impostors don't have yet
        private void Load(int tick)
        {
            if (next >= candidates.Count)
                return;
            var start = timer.ElapsedTicks;
            var limit = (long)(LoadMilliseconds * MyGameTimer.Frequency / 1000);
            while (next < candidates.Count && timer.ElapsedTicks - start < limit)
            {
                var c = candidates[next++];
                var state = c.Known.State;
                if (served.Contains(state.Id))
                    continue;
                ClientImpostor impostor;
                if (impostors.TryGetValue(state.Id, out impostor) && !impostor.Early)
                    continue;
                if (
                    impostor != null
                    && impostor.Shape != null
                    && impostor.Shape.Lod == c.Lod
                    && impostor.Shape.Version == state.Version
                )
                    continue;

                // The pack has the levels of its version, the cache the others
                var data = pack != null ? pack.Get(state.Id, state.Version, c.Lod) : null;
                if (data == null && cache != null)
                    data = cache.Get(state.Id, state.Version, c.Lod);
                if (data == null)
                    continue;
                var shape = ClientShape.Read(new ByteReader(data), state.Version);
                if (impostor == null)
                {
                    impostor = new ClientImpostor { Early = true, ReceivedTick = tick };
                    impostors[state.Id] = impostor;
                    Count++;
                }
                impostor.State = state;
                impostor.State.Lod = c.Lod;
                impostor.Shape = shape;
                impostor.ShapeTick = tick;
                if (impostor.FirstShapeTick < 0)
                    impostor.FirstShapeTick = tick;
                Loaded++;
            }
            LoadTicks += timer.ElapsedTicks - start;
        }
    }
}
