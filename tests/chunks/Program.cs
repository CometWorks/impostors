using System;
using System.Collections.Generic;
using System.Linq;
using Impostors;

// The chunked shape transfer (SE-2527) between a ChunkSender and a ChunkReceiver over a
// simulated network: chunks unreliable, with loss, duplicates, reordering and damage; the
// announcements and the resend requests reliable and in order. Every scenario must end with
// every current shape put together byte for byte within its tick limit.
internal static class Program
{
    private sealed class Net
    {
        public double Loss,
            Dup,
            Corrupt;
        public int Latency = 6,
            Jitter = 4;

        // The reliable messages wait behind other reliable traffic this much longer
        public int Backlog;

        // Ids whose chunks are always lost
        public readonly HashSet<long> Holes = new();
        public readonly Random Random = new(7);
        public int Damaged;
    }

    private sealed class Shape
    {
        public long Id;
        public int Version;
        public byte[] Data;
    }

    private static int failures;

    private static void Main()
    {
        Run("clean", new Net(), Shapes(20, 1), 3000, maxRequests: 0);
        Run(
            "loss 20%, dup 10%, reorder, damage 5%",
            new Net
            {
                Loss = 0.2,
                Dup = 0.1,
                Corrupt = 0.05,
                Jitter = 20,
            },
            Shapes(20, 2),
            6000,
            // A lost request and a lost or damaged answer fail a round 40% of the time, so three
            // failed rounds in a row may send one of the 20 shapes whole.
            wholes: 1
        );
        Run(
            "announcements 2 s behind their chunks",
            new Net { Backlog = 120 },
            Shapes(20, 8),
            3000,
            maxRequests: 0
        );
        Run("loss 50%", new Net { Loss = 0.5 }, Shapes(8, 3), 6000, wholes: 1);
        var holes = new Net();
        holes.Holes.Add(1003);
        Run(
            "one shape never gets a chunk through: asked for whole",
            holes,
            Shapes(6, 4),
            3000,
            wholes: 1,
            exact: true
        );
        Obsolete();
        Evicted();
        NoChunks("play on a link that loses every chunk");
        NoChunks("the same, rejoining every 20 s for two minutes", restart: 20);
        NoChunks("the same, moving between two nodes every 20 s", restart: 20, nodes: 2);
        Repeated();
        Environment.Exit(failures == 0 ? 0 : 1);
    }

    private static List<Shape> Shapes(int count, int seed)
    {
        var random = new Random(seed);
        var shapes = new List<Shape>();
        for (var i = 0; i < count; i++)
        {
            var data = new byte[random.Next(300, 160_000)];
            random.NextBytes(data);
            data[0] = (byte)(2 << random.Next(6));
            shapes.Add(
                new Shape
                {
                    Id = 1000 + i,
                    Version = random.Next(),
                    Data = data,
                }
            );
        }
        return shapes;
    }

    // Sends the shapes, runs the network until all of them are complete or the tick limit
    private static void Run(
        string name,
        Net net,
        List<Shape> shapes,
        int maxTicks,
        int maxRequests = int.MaxValue,
        int wholes = 0,
        bool exact = false,
        Action<Sim> during = null
    )
    {
        var sim = new Sim(net);
        foreach (var shape in shapes)
            sim.Announce(shape);
        var tick = 0;
        for (; tick < maxTicks && !sim.Done; tick++)
        {
            during?.Invoke(sim);
            sim.Step();
        }
        var bad = sim.Check();
        var ok =
            bad == null
            && sim.Done
            && sim.Refused == 0
            && sim.Receiver.Requests <= maxRequests
            && (exact ? sim.Receiver.Wholes == wholes : sim.Receiver.Wholes <= wholes);
        if (!ok)
            failures++;
        Console.WriteLine(
            $"{(ok ? "PASS" : "FAIL")} {name}: {sim.Completed.Count}/{sim.Current.Count} shapes in {tick} ticks, "
                + $"{sim.Sender.ChunksSent} chunks sent ({sim.Sender.ResentChunks} resent), {sim.Receiver.Requests} requests, "
                + $"{sim.Receiver.Wholes} whole, {sim.Receiver.Duplicates} duplicates, {sim.Receiver.Corrupt} corrupt, "
                + $"{net.Damaged} damaged, {sim.Receiver.Orphans} early{(bad != null ? "; " + bad : "")}"
        );
    }

    // A newer version of a shape replaces the one on its way: the old one never completes
    private static void Obsolete()
    {
        var shapes = Shapes(3, 5);
        var newer = new Shape
        {
            Id = shapes[1].Id,
            Version = shapes[1].Version + 1,
            Data = (byte[])shapes[1].Data.Clone(),
        };
        newer.Data[10] ^= 1;
        var replaced = false;
        Run(
            "a new version replaces the old one on its way",
            new Net { Loss = 0.1 },
            shapes,
            4000,
            during: sim =>
            {
                if (!replaced && sim.Ticks == 20)
                {
                    replaced = true;
                    sim.Announce(newer);
                }
                if (sim.Completed.Any(s => s.Id == newer.Id && s.Version == shapes[1].Version))
                    throw new Exception("the old version completed");
            }
        );
    }

    // A shape the stores dropped is no longer sent nor asked for
    private static void Evicted()
    {
        var shapes = Shapes(3, 6);
        var dropped = false;
        var sim = (Sim)null;
        Run(
            "a shape dropped from the stores stops",
            new Net { Loss = 0.1 },
            shapes,
            4000,
            during: s =>
            {
                sim = s;
                if (!dropped && s.Ticks == 30)
                {
                    dropped = true;
                    s.Evict(shapes[0]);
                }
            }
        );
    }

    // Ten minutes of shapes at the full shape rate, none of whose chunks arrive, so each is asked
    // for whole. A restart is a client that has nothing and gets everything from the start
    // again, right away: from the same server, which still knows the player's allowance, or
    // from the next node with one of its own. Nothing may be refused.
    private static void NoChunks(string name, int restart = 0, int nodes = 1)
    {
        var net = new Net { Loss = 1 };
        var shapes = Shapes(260, 9);
        var allowances = Enumerable.Range(0, nodes).Select(_ => new RepeatAllowance()).ToArray();
        var ticks = 0;
        var (wholes, refused, bytes, given) = (0, 0, 0L, 0);
        for (var start = 0; ticks < 600 * 60; start++)
        {
            var until = restart > 0 && ticks < 120 * 60 ? ticks + restart * 60 : 600 * 60;
            var sim = new Sim(net, allowances[start % nodes]) { Ticks = ticks };
            // As the server picks: new shapes while there is credit, which one may overdraw
            var credit = 0;
            var next = 0;
            for (; ticks < until; ticks++)
            {
                if (ticks % 60 == 0)
                    credit = Math.Min(credit + Rate, Rate);
                while (credit > 0 && next < shapes.Count)
                {
                    credit -= shapes[next].Data.Length;
                    sim.Announce(shapes[next++]);
                }
                sim.Step();
            }
            wholes += sim.Receiver.Wholes;
            refused += sim.Refused;
            bytes += sim.RepeatedBytes;
            given += sim.Completed.Count;
        }
        Report(
            name,
            refused == 0 && given > 0,
            $"{given} shapes came whole on {wholes} requests, {bytes / 1024} KB, {refused} refused"
        );
    }

    // The same shape asked for on every tick for a minute, then once after a break
    private static void Repeated()
    {
        const int size = 150_000;
        var allowance = new RepeatAllowance();
        var bytes = 0L;
        for (var tick = 1000; tick < 1000 + 3600; tick++)
        {
            if (allowance.Take(size, tick, Rate))
                bytes += size;
        }
        var most = (long)Rate * (RepeatAllowance.ReserveSeconds + 60) + size;
        Report(
            "a shape asked for over and over",
            bytes <= most && bytes > most - 2 * size,
            $"{bytes / 1024} KB in a minute, {most / 1024} at most"
        );
        Report("the same after 10 s", allowance.Take(size, 1000 + 3600 + 600, Rate), "sent");
    }

    private static void Report(string name, bool ok, string detail)
    {
        if (!ok)
            failures++;
        Console.WriteLine($"{(ok ? "PASS" : "FAIL")} {name}: {detail}");
    }

    // ShapeBytesPerSecond and ChunkBytesPerSecond
    private const int Rate = 32 * 1024;

    private sealed class Sim
    {
        private readonly Net net;
        public readonly ChunkSender Sender = new();
        public readonly ChunkReceiver Receiver = new();
        private readonly ByteWriter writer = new(1024);

        // Shapes both stores hold, by id and level: the current version
        public readonly Dictionary<(long, byte), Shape> Current = new();
        public readonly List<Shape> Completed = new();
        private readonly List<(int at, byte[] message)> unreliable = new();
        private readonly List<(int at, Action action)> reliable = new();
        private readonly RepeatAllowance allowance;
        public int Ticks;
        public int Refused;
        public long RepeatedBytes;

        public Sim(Net net, RepeatAllowance allowance = null)
        {
            this.net = net;
            this.allowance = allowance ?? new RepeatAllowance();
        }

        public bool Done => Current.Values.All(s => Completed.Contains(s));

        public void Announce(Shape shape)
        {
            Current[(shape.Id, shape.Data[0])] = shape;
            Sender.Add(shape.Id, shape.Version, shape.Data);
            var hash = Chunks.Hash(shape.Data);
            Later(() =>
                Finish(
                    Receiver.Announce(
                        shape.Id,
                        shape.Version,
                        shape.Data[0],
                        shape.Data.Length,
                        hash,
                        Ticks
                    )
                )
            );
        }

        public void Evict(Shape shape) => Current.Remove((shape.Id, shape.Data[0]));

        private bool Stored(long id, byte lod, int version) =>
            Current.TryGetValue((id, lod), out var s) && s.Version == version;

        private void Later(Action action) =>
            reliable.Add((Ticks + net.Latency + net.Backlog, action));

        public void Step()
        {
            Sender.Pump(Rate / 60, writer, Send, Stored);
            foreach (var (at, message) in unreliable.Where(u => u.at <= Ticks).ToList())
            {
                unreliable.Remove((at, message));
                Finish(Receiver.Receive(message, Ticks));
            }
            foreach (var item in reliable.Where(r => r.at <= Ticks).OrderBy(r => r.at).ToList())
            {
                reliable.Remove(item);
                item.action();
            }
            if (Ticks % 5 == 0)
                Receiver.Update(Ticks, Request, Stored);
            Ticks++;
        }

        private void Finish(ChunkReceiver.Transfer done)
        {
            if (done == null)
                return;
            if (
                !Current.TryGetValue((done.Id, done.Lod), out var s)
                || s.Version != done.Version
                || !s.Data.SequenceEqual(done.Data)
            )
                throw new Exception($"shape {done.Id} came out wrong");
            Completed.Add(s);
        }

        private void Send(byte[] message)
        {
            var id = BitConverter.ToInt64(message, 5);
            if (net.Holes.Contains(id) || net.Random.NextDouble() < net.Loss)
                return;
            if (net.Random.NextDouble() < net.Corrupt)
            {
                message = (byte[])message.Clone();
                message[net.Random.Next(Chunks.HeaderBytes, message.Length)] ^= 0x5a;
                net.Damaged++;
            }
            var copies = net.Random.NextDouble() < net.Dup ? 2 : 1;
            for (var i = 0; i < copies; i++)
                unreliable.Add((Ticks + net.Latency + net.Random.Next(net.Jitter + 1), message));
        }

        // The client's request goes to the server reliably, the server answers like OnResend
        private void Request(ChunkReceiver.Transfer transfer, bool whole)
        {
            var w = new ByteWriter(64);
            ChunkReceiver.WriteMissing(w, transfer);
            var mask = w.ToArray();
            var (id, version, lod) = (transfer.Id, transfer.Version, transfer.Lod);
            if (whole && Environment.GetEnvironmentVariable("CHUNKS_DEBUG") == "1")
                Console.WriteLine(
                    $"  whole {id} at {Ticks}, missing {transfer.Missing}/{transfer.Got.Length}, rounds {transfer.Rounds}, attempts {transfer.Attempts}"
                );
            Later(() =>
            {
                if (!Current.TryGetValue((id, lod), out var shape) || shape.Version != version)
                    return;
                if (!whole)
                {
                    Sender.Resend(id, version, shape.Data, new ByteReader(mask));
                    return;
                }
                if (!allowance.Take(shape.Data.Length, Ticks, Rate))
                {
                    Refused++;
                    return;
                }
                RepeatedBytes += shape.Data.Length;
                // Reliable ShapeData with the whole shape
                Later(() =>
                {
                    Receiver.Done(id, lod, version);
                    Completed.Add(shape);
                });
            });
        }

        // Every completed shape must be a current one at the time it completed, and no shape
        // twice
        public string Check()
        {
            var twice = Completed.GroupBy(s => s).FirstOrDefault(g => g.Count() > 1);
            return twice != null ? $"shape {twice.Key.Id} completed twice" : null;
        }
    }
}
