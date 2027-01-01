using System;

namespace Impostors;

// How much shape data one player may get again in reliable messages (see Chunks.Whole). A
// client asks for all of a shape again only after its chunks didn't arrive, so the normal
// shape rate pays for it even on a link that loses every chunk, and the reserve covers
// rejoins. No game API here, tests/chunks runs it on its own.
public sealed class RepeatAllowance
{
    public const int ReserveSeconds = 64;

    // In sixtieths of a byte, so that every tick adds a whole number; null before the first
    private long? left;
    private int last;

    // Whether to send the shape again now. One larger than what is left still goes out, the
    // next seconds pay it off.
    public bool Take(int bytes, int tick, int bytesPerSecond)
    {
        var full = 60L * ReserveSeconds * bytesPerSecond;
        left = Math.Min(full, left + (long)bytesPerSecond * (tick - last) ?? full);
        last = tick;
        if (left <= 0)
            return false;
        left -= 60L * bytes;
        return true;
    }
}
