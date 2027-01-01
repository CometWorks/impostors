using System;
using System.Collections.Generic;
using Impostors;

// Which client messages the server reads (ClientMessage): every message a mod sends, and none
// that ends before what its counts and lengths announce. Each accepted message is read through
// to the end its layout gives, so a check that lets too little through the door fails here.
internal static class Program
{
    private static int failures;

    private static int Main()
    {
        foreach (var (name, message, needed) in Messages())
        {
            Check($"{name}: whole", ClientMessage.IsComplete(message) && Reads(message));
            var wrong = new List<int>();
            for (var length = 0; length < message.Length; length++)
            {
                var cut = message.AsSpan(0, length).ToArray();
                if (ClientMessage.IsComplete(cut) != needed(length) || !Reads(cut))
                    wrong.Add(length);
            }
            Check($"{name}: cut off", wrong.Count == 0, string.Join(", ", wrong));
        }

        // The type byte stays valid, so the random bytes reach every check
        var random = new Random(1);
        var unread = 0;
        for (var i = 0; i < 1_000_000; i++)
        {
            var message = new byte[random.Next(0, 64)];
            random.NextBytes(message);
            if (message.Length > 0)
                message[0] = (byte)random.Next(0, 13);
            if (message.Length > 1 && random.Next(2) == 0)
                message[1] = (byte)random.Next(0, 8);
            if (message.Length > 2 && random.Next(2) == 0)
                message[2] = 0;
            if (!Reads(message))
                unread++;
        }
        Check("random bytes", unread == 0, $"{unread} failed");
        Check("no message", !ClientMessage.IsComplete(null));
        Check(
            "a server's message",
            !ClientMessage.IsComplete(new byte[] { Protocol.States, 0, 0 })
        );
        Check(
            "a Hello of another protocol version",
            ClientMessage.IsComplete(new byte[] { Protocol.Hello, Protocol.Version + 1 })
        );
        Console.WriteLine(failures == 0 ? "PASSED" : $"FAILED: {failures}");
        return failures;
    }

    // The messages as the mod writes them, and the lengths at which a cut one is still whole
    private static IEnumerable<(string, byte[], Func<int, bool>)> Messages()
    {
        var w = new ByteWriter();
        w.Byte(Protocol.Hello);
        w.Byte(Protocol.Version);
        w.Byte(1);
        w.Byte(1);
        w.Byte(1);
        var pin = 5 + 1 + Protocol.Release.Length;
        w.Ascii(Protocol.Release);
        w.Long(1);
        w.Long(2);
        w.Byte(1);
        // Older mods end before the pin or after it
        yield return ("Hello", w.ToArray(), n => n >= 2 && n <= 6 || n >= pin);

        w.Clear();
        w.Byte(Protocol.View);
        w.Float(1);
        w.UShort(1920);
        w.UShort(1080);
        for (var i = 0; i < 3; i++)
            w.Float(1);
        w.Byte(1);
        for (var i = 0; i < 3; i++)
            w.Double(1);
        yield return ("View", w.ToArray(), _ => false);

        w.Clear();
        w.Byte(Protocol.Ready);
        w.UShort(3);
        for (var i = 0; i < 3; i++)
            w.Long(i);
        w.UShort(2);
        for (var i = 0; i < 2; i++)
            w.Long(i);
        yield return ("Ready", w.ToArray(), _ => false);

        w.Clear();
        w.Byte(Protocol.Inventory);
        w.Byte(0);
        w.UShort(3);
        for (var i = 0; i < 3; i++)
        {
            w.Long(i);
            w.Int(i);
            w.Byte(1);
        }
        yield return ("Inventory", w.ToArray(), _ => false);

        w.Clear();
        w.Byte(Protocol.GridPack);
        w.Long(1);
        yield return ("GridPack", w.ToArray(), _ => false);

        // The mask of missing chunks may be any length
        w.Clear();
        w.Byte(Protocol.Resend);
        w.Long(1);
        w.Int(1);
        w.Byte(1);
        w.Byte(0);
        w.Byte(255);
        yield return ("Resend", w.ToArray(), n => n >= 15);
    }

    // Reads an accepted message's fields in the order of Protocol.cs
    private static bool Reads(byte[] message)
    {
        if (!ClientMessage.IsComplete(message))
            return true;
        try
        {
            var r = new ByteReader(message, 1);
            switch (message[0])
            {
                case Protocol.Hello when message[1] == Protocol.Version && message.Length > 6:
                    new ByteReader(message, 5).Ascii();
                    break;
                case Protocol.View:
                    r.Bytes(4 + 2 + 2 + 12 + 1 + 24);
                    break;
                case Protocol.Ready:
                    for (var i = r.UShort(); i > 0; i--)
                        r.Long();
                    for (var i = r.UShort(); i > 0; i--)
                        r.Long();
                    break;
                case Protocol.Inventory:
                    r.Byte();
                    r.Bytes(r.UShort() * 13);
                    break;
                case Protocol.GridPack:
                    r.Long();
                    break;
                case Protocol.Resend:
                    r.Bytes(14);
                    break;
            }
            return true;
        }
        catch (Exception e) when (e is IndexOutOfRangeException or ArgumentException)
        {
            return false;
        }
    }

    private static void Check(string name, bool ok, string detail = "")
    {
        if (!ok)
            failures++;
        Console.WriteLine($"{(ok ? "PASS" : "FAIL")} {name}{(ok ? "" : ": " + detail)}");
    }
}
