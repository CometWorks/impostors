using System;
using System.Collections.Generic;
using System.Globalization;
using Impostors;

namespace Shared.Impostors;

// Loses, repeats, reorders and damages shape chunks on purpose, for the tests of SE-2527:
// IMPOSTORS_CHUNK_FAULTS="loss=0.2,dup=0.1,reorder=0.2,corrupt=0.05,seed=1" on the server.
// Each is the share of the chunks it happens to. Damage flips a byte of the shape, past the
// header, so the hash has to catch it.
public sealed class ChunkFaults
{
    private readonly double loss,
        dup,
        reorder,
        corrupt;
    private readonly Random random;
    private byte[] held;

    public int Lost,
        Repeated,
        Reordered,
        Damaged;

    private ChunkFaults(Dictionary<string, double> values)
    {
        values.TryGetValue("loss", out loss);
        values.TryGetValue("dup", out dup);
        values.TryGetValue("reorder", out reorder);
        values.TryGetValue("corrupt", out corrupt);
        random = new Random(values.TryGetValue("seed", out var seed) ? (int)seed : 1);
    }

    public static ChunkFaults FromEnvironment()
    {
        var text = Environment.GetEnvironmentVariable("IMPOSTORS_CHUNK_FAULTS");
        if (string.IsNullOrWhiteSpace(text))
            return null;
        var values = new Dictionary<string, double>();
        foreach (var part in text.Split(','))
        {
            var pair = part.Split('=');
            if (pair.Length == 2)
                values[pair[0].Trim()] = double.Parse(pair[1], CultureInfo.InvariantCulture);
        }
        return new ChunkFaults(values);
    }

    public override string ToString() =>
        $"{Lost} lost, {Repeated} repeated, {Reordered} reordered, {Damaged} damaged";

    public void Send(byte[] message, Action<byte[]> send)
    {
        if (random.NextDouble() < loss)
        {
            Lost++;
            return;
        }
        if (random.NextDouble() < corrupt && message.Length > Chunks.HeaderBytes)
        {
            message = (byte[])message.Clone();
            message[random.Next(Chunks.HeaderBytes, message.Length)] ^= 0x5a;
            Damaged++;
        }
        if (held == null && random.NextDouble() < reorder)
        {
            // Goes out after the next one
            held = message;
            Reordered++;
            return;
        }
        send(message);
        if (random.NextDouble() < dup)
        {
            send(message);
            Repeated++;
        }
        if (held != null)
        {
            send(held);
            held = null;
        }
    }
}
