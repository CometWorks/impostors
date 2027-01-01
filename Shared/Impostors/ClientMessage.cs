namespace Impostors;

// Checks a client's message before the server reads it. No game API here, tests/messages runs
// it on its own.
public static class ClientMessage
{
    // Type, then id, version, level and flags
    private const int ResendBytes = 1 + 8 + 4 + 1 + 1;

    // Type, then field of view, width, height, forward, spectator byte and camera
    private const int ViewBytes = 1 + 4 + 2 + 2 + 3 * 4 + 1 + 3 * 8;

    // Where a Hello's pin starts, older mods send none
    private const int PinStart = 5;

    // Whether everything the message's own counts and lengths announce is there, and the type
    // is one the server takes from a client
    public static bool IsComplete(byte[] message)
    {
        if (message == null || message.Length < 2)
            return false;
        switch (message[0])
        {
            case Protocol.Hello:
                // Another protocol version may lay out the rest differently, only its version
                // byte is read
                return message[1] != Protocol.Version
                    || message.Length <= PinStart + 1
                    || message.Length >= PinStart + 1 + message[PinStart];
            case Protocol.View:
                return message.Length >= ViewBytes;
            case Protocol.Ready:
                var removed = IdsEnd(message, 1);
                return removed > 0 && IdsEnd(message, removed) > 0;
            case Protocol.Inventory:
                return message.Length >= 4
                    && message.Length >= 4 + new ByteReader(message, 2).UShort() * 13;
            case Protocol.GridPack:
                return message.Length >= 1 + 8;
            case Protocol.Resend:
                return message.Length >= ResendBytes;
            default:
                return false;
        }
    }

    // Where a ushort count and that many long ids end, 0 when the message is shorter
    private static int IdsEnd(byte[] message, int start)
    {
        if (message.Length < start + 2)
            return 0;
        var end = start + 2 + new ByteReader(message, start).UShort() * 8;
        return message.Length >= end ? end : 0;
    }
}
