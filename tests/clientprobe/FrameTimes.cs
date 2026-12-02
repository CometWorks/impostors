using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using VRage.FileSystem;

namespace ImpostorsClientProbe;

// Frame times for performance tests (SE-2173). While frames.txt holds a label, the probe
// records the time between two game updates and between two rendered frames, and every half
// second rewrites frames-<label>.txt with their percentiles: one line per thread,
// "update n=3600 p50=16.67 p95=16.80 p99=17.10 max=21.30 over33=0 over50=0 over100=0".
// A new label starts over; without the file nothing is recorded.
public static class FrameTimes
{
    private static readonly object Sync = new();
    private static string label;
    private static long lastUpdate;
    private static long lastRender;
    private static readonly List<float> Updates = new();
    private static readonly List<float> Renders = new();

    private static double Ms(long ticks) => ticks * 1000.0 / Stopwatch.Frequency;

    // Game thread, every update
    public static void Update(int tick)
    {
        var now = Stopwatch.GetTimestamp();
        lock (Sync)
        {
            if (label != null && lastUpdate != 0)
                Updates.Add((float)Ms(now - lastUpdate));
            lastUpdate = now;
        }
        if (tick % 30 == 0)
            Poll();
    }

    // Render thread, before every frame (MyRenderThread.RenderFrame)
    public static void RenderPrefix()
    {
        var now = Stopwatch.GetTimestamp();
        lock (Sync)
        {
            if (label != null && lastRender != 0)
                Renders.Add((float)Ms(now - lastRender));
            lastRender = now;
        }
    }

    private static void Poll()
    {
        var file = Path.Combine(MyFileSystem.UserDataPath, "frames.txt");
        var wanted = File.Exists(file) ? File.ReadAllText(file).Trim() : null;
        if (wanted == "")
            wanted = null;
        string current;
        float[] updates,
            renders;
        lock (Sync)
        {
            if (wanted != label)
            {
                label = wanted;
                Updates.Clear();
                Renders.Clear();
                lastUpdate = lastRender = 0;
            }
            current = label;
            updates = Updates.ToArray();
            renders = Renders.ToArray();
        }
        if (current == null)
            return;
        File.WriteAllText(
            Path.Combine(MyFileSystem.UserDataPath, $"frames-{current}.txt"),
            Line("update", updates) + "\n" + Line("render", renders) + "\n"
        );
    }

    private static string Line(string name, float[] times)
    {
        if (times.Length == 0)
            return $"{name} n=0";
        Array.Sort(times);
        string P(double q) =>
            times[Math.Min(times.Length - 1, (int)(q * times.Length))]
                .ToString("0.00", CultureInfo.InvariantCulture);
        return $"{name} n={times.Length} p50={P(0.5)} p95={P(0.95)} p99={P(0.99)} max={times[times.Length - 1].ToString("0.00", CultureInfo.InvariantCulture)} "
            + $"over33={times.Count(t => t > 33.4f)} over50={times.Count(t => t > 50)} over100={times.Count(t => t > 100)}";
    }
}
