using System;
using System.Collections.Generic;

// Compiled into the mod, the server plugin and the client plugin, so it is C# 6 and uses only
// what the mod whitelist allows. No game API here, tests/chunks runs it on its own.
namespace Impostors
{
    // Larger shapes go over unreliable mod messages in chunks (SE-2527). A reliable message
    // holds up the reliable game traffic queued behind it, like block placement, and the finest
    // level of an asteroid is about 150 KB. The ShapeData entry announces a chunked shape
    // (reliable and in order, so the shape stores stay in step), the chunks follow paced by
    // the server, and the client asks again for what didn't arrive or didn't hash right.
    public static class Chunks
    {
        // A whole chunk message. The game takes at most 1024 bytes in an unreliable mod
        // message, and the transports add their headers to it: on a cluster the node link sends
        // an unreliable frame over its MTU (1024 until it found a larger one) as a reliable one,
        // and the Gateway drops an unreliable frame over a Direct Transport client's MTU.
        public const int MessageBytes = 900;

        // Type, hash of the rest of the message, id, version, level and index
        public const int HeaderBytes = 1 + 4 + 8 + 4 + 1 + 2;

        public const int PayloadBytes = MessageBytes - HeaderBytes;

        // Shapes up to this size go inline in the ShapeData message: announcing them costs
        // about as much. Asteroids far away take levels 2 and 4 of a few dozen bytes.
        public const int InlineBytes = 256;

        // Marks a ShapeData entry whose shape follows in chunks: then the byte level, int length
        // and int hash of the shape. Not a level, those are 0 to 64.
        public const byte Marker = 255;

        // Resend flag: send the whole shape in a reliable ShapeData message instead
        public const byte Whole = 1;

        public static int Count(int length)
        {
            return (length + PayloadBytes - 1) / PayloadBytes;
        }

        // FNV-1a of the whole shape, checked before the client draws or caches it
        public static int Hash(byte[] data)
        {
            return Hash(data, 0, data.Length);
        }

        public static int Hash(byte[] data, int start, int end)
        {
            var hash = 2166136261u;
            for (var i = start; i < end; i++)
                hash = (hash ^ data[i]) * 16777619u;
            return (int)hash;
        }

        // A chunk message. Its own hash lets the client drop a damaged chunk like a lost one,
        // instead of finding out from the whole shape's hash and asking for all of it again.
        public static byte[] Chunk(ByteWriter w, long id, int version, byte[] shape, int index)
        {
            w.Clear();
            w.Byte(Protocol.ShapeChunk);
            w.Int(0);
            w.Long(id);
            w.Int(version);
            w.Byte(shape[0]);
            w.UShort((ushort)index);
            var start = index * PayloadBytes;
            w.Bytes(shape, start, Math.Min(PayloadBytes, shape.Length - start));
            var message = w.ToArray();
            var hash = Hash(message, 5, message.Length);
            for (var i = 0; i < 4; i++)
                message[1 + i] = (byte)(hash >> (8 * i));
            return message;
        }
    }

    // One player's chunks on the server, sent in the order the shapes were announced, resends
    // first. Paced by Pump, so a burst of shapes goes out as a steady stream.
    public class ChunkSender
    {
        private class Transfer
        {
            public long Id;
            public int Version;
            public byte[] Shape;
            public bool[] Pending;
            public int Left;
        }

        private readonly List<Transfer> queue = new List<Transfer>();
        private int budget;

        // Counted for the log line and the tests
        public long ChunksSent;
        public long BytesSent;
        public long ResentChunks;
        public int Requests;

        public int Queued
        {
            get { return queue.Count; }
        }

        public void Add(long id, int version, byte[] shape)
        {
            Drop(id, shape[0]);
            var count = Chunks.Count(shape.Length);
            var pending = new bool[count];
            for (var i = 0; i < count; i++)
                pending[i] = true;
            queue.Add(
                new Transfer
                {
                    Id = id,
                    Version = version,
                    Shape = shape,
                    Pending = pending,
                    Left = count,
                }
            );
        }

        // The client misses the chunks set in the mask (see ChunkReceiver.WriteMissing) of a
        // shape that is still the current one of its id and level. Queued ahead of the rest.
        public void Resend(long id, int version, byte[] shape, ByteReader mask)
        {
            Requests++;
            var count = Chunks.Count(shape.Length);
            Transfer transfer = null;
            foreach (var queued in queue)
            {
                if (queued.Id == id && queued.Shape[0] == shape[0] && queued.Version == version)
                    transfer = queued;
            }
            if (transfer == null)
                transfer = new Transfer
                {
                    Id = id,
                    Version = version,
                    Shape = shape,
                    Pending = new bool[count],
                };
            else
                queue.Remove(transfer);
            queue.Insert(0, transfer);
            for (var i = 0; i < count && mask.Remaining > 0; i += 8)
            {
                var bits = mask.Byte();
                for (var b = 0; b < 8 && i + b < count; b++)
                {
                    if ((bits & (1 << b)) != 0 && !transfer.Pending[i + b])
                    {
                        transfer.Pending[i + b] = true;
                        transfer.Left++;
                        ResentChunks++;
                    }
                }
            }
            if (transfer.Left == 0)
                queue.Remove(transfer);
        }

        // Drops a queued shape: a new version of the same level replaces it
        public void Drop(long id, byte lod)
        {
            queue.RemoveAll(t => t.Id == id && t.Shape[0] == lod);
        }

        public void Clear()
        {
            queue.Clear();
            budget = 0;
        }

        // Sends up to bytes worth of chunks of the shapes the client still keeps: stored says
        // whether its shape store has that id, level and version. Unused budget is not saved
        // up, so an idle second doesn't make a burst.
        public void Pump(
            int bytes,
            ByteWriter writer,
            Action<byte[]> send,
            Func<long, byte, int, bool> stored
        )
        {
            budget += bytes;
            while (budget > 0 && queue.Count > 0)
            {
                var transfer = queue[0];
                if (!stored(transfer.Id, transfer.Shape[0], transfer.Version))
                {
                    queue.RemoveAt(0);
                    continue;
                }
                var index = 0;
                while (!transfer.Pending[index])
                    index++;
                transfer.Pending[index] = false;
                if (--transfer.Left == 0)
                    queue.RemoveAt(0);
                var message = Chunks.Chunk(
                    writer,
                    transfer.Id,
                    transfer.Version,
                    transfer.Shape,
                    index
                );
                send(message);
                budget -= message.Length;
                ChunksSent++;
                BytesSent += message.Length;
            }
            if (queue.Count == 0)
                budget = Math.Min(budget, 0);
        }
    }

    // The client's side: puts the chunks of announced shapes together, checks the hash and asks
    // for what is missing. Duplicates and chunks in any order are fine.
    public class ChunkReceiver
    {
        public class Transfer
        {
            public long Id;
            public int Version;
            public byte Lod;
            public int Hash;
            public byte[] Data;
            public bool[] Got;
            public int Missing;

            // Order of the announcements. The server sends the shapes in this order, so once a
            // later one's chunks come, what is missing of this one was lost.
            public int Seq;

            // The tick of the announcement, the last chunk or the last request
            public int Heard;

            // Requests in a row that brought no chunk, and all of them
            public int Attempts;
            public int Rounds;
            public int MissingAsked;

            // Out of attempts: waits for a state that names the shape again
            public bool Dead;
        }

        // Ticks without a chunk of a shape before asking for its missing ones, once chunks of a
        // later shape came, or once no chunk came at all for QuietTicks
        public const int PassedTicks = 15;
        public const int QuietTicks = 30;

        // Ticks to wait for the answer to a request
        public const int AnswerTicks = 60;

        // Requests in a row that brought nothing, or requests at all, before asking for the
        // whole shape reliably once, then giving up until a state names the shape again
        public const int MaxAttempts = 3;
        public const int MaxRounds = 16;

        // Chunks that came before their announcement, which is reliable and may wait behind
        // other reliable traffic: kept this long and up to this many bytes
        public const int OrphanTicks = 600;
        public const int OrphanBytes = 1024 * 1024;

        private class Orphan
        {
            public int Version;
            public byte Lod;
            public int Tick;
            public readonly Dictionary<int, byte[]> Parts = new Dictionary<int, byte[]>();
        }

        private readonly Dictionary<long, List<Orphan>> orphans =
            new Dictionary<long, List<Orphan>>();
        private readonly List<long> expired = new List<long>();
        private int orphanBytes;

        private readonly Dictionary<long, List<Transfer>> transfers =
            new Dictionary<long, List<Transfer>>();
        private readonly List<Transfer> due = new List<Transfer>();
        private int seq;
        private int lastSeq = -1;
        private int lastChunk;

        // Counted for stats.txt
        public long ChunkCount;
        public long ChunkBytes;
        public int Duplicates;
        public int Stale;
        public int Corrupt;
        public int Requests;
        public int Wholes;
        public int Completed;
        public int Abandoned;

        public int Orphans;

        public int Pending { get; private set; }

        // A shape announced in ShapeData. Returns it when the chunks that came before already
        // make all of it.
        public Transfer Announce(long id, int version, byte lod, int length, int hash, int tick)
        {
            Drop(id, lod);
            var count = Chunks.Count(length);
            var transfer = new Transfer
            {
                Id = id,
                Version = version,
                Lod = lod,
                Hash = hash,
                Data = new byte[length],
                Got = new bool[count],
                Missing = count,
                Seq = seq++,
                Heard = tick,
            };
            List<Transfer> list;
            if (!transfers.TryGetValue(id, out list))
                transfers[id] = list = new List<Transfer>();
            list.Add(transfer);
            Pending++;

            List<Orphan> waiting;
            if (!orphans.TryGetValue(id, out waiting))
                return null;
            Transfer done = null;
            for (var i = waiting.Count - 1; i >= 0; i--)
            {
                var orphan = waiting[i];
                if (orphan.Lod != lod)
                    continue;
                waiting.RemoveAt(i);
                foreach (var part in orphan.Parts)
                {
                    orphanBytes -= part.Value.Length;
                    if (orphan.Version == version)
                        done = Put(transfer, part.Key, part.Value, tick) ?? done;
                }
            }
            if (waiting.Count == 0)
                orphans.Remove(id);
            return done;
        }

        public Transfer Find(long id, byte lod, int version)
        {
            List<Transfer> list;
            if (!transfers.TryGetValue(id, out list))
                return null;
            foreach (var transfer in list)
            {
                if (transfer.Lod == lod && transfer.Version == version)
                    return transfer;
            }
            return null;
        }

        // A chunk message, all of it. Returns the transfer it completed, its hash checked, or
        // null.
        public Transfer Receive(byte[] message, int tick)
        {
            ChunkCount++;
            ChunkBytes += message.Length;
            lastChunk = tick;
            var r = new ByteReader(message, 1);
            if (
                message.Length < Chunks.HeaderBytes
                || r.Int() != Chunks.Hash(message, 5, message.Length)
            )
            {
                Corrupt++;
                return null;
            }
            var id = r.Long();
            var version = r.Int();
            var lod = r.Byte();
            var index = r.UShort();
            var part = r.Bytes(r.Remaining);
            var transfer = Find(id, lod, version);
            if (transfer == null)
            {
                KeepOrphan(id, version, lod, index, part, tick);
                return null;
            }
            if (transfer.Dead)
            {
                Stale++;
                return null;
            }
            return Put(transfer, index, part, tick);
        }

        private Transfer Put(Transfer transfer, int index, byte[] part, int tick)
        {
            transfer.Heard = tick;
            lastSeq = Math.Max(lastSeq, transfer.Seq);
            var start = index * Chunks.PayloadBytes;
            if (
                index >= transfer.Got.Length
                || part.Length != Math.Min(Chunks.PayloadBytes, transfer.Data.Length - start)
            )
            {
                Corrupt++;
                return null;
            }
            if (transfer.Got[index])
            {
                Duplicates++;
                return null;
            }
            transfer.Got[index] = true;
            transfer.Missing--;
            Buffer.BlockCopy(part, 0, transfer.Data, start, part.Length);
            if (transfer.Missing > 0)
                return null;

            if (Chunks.Hash(transfer.Data) != transfer.Hash)
            {
                // Put together wrong, though every chunk checked: all of it again, at once
                Corrupt++;
                for (var i = 0; i < transfer.Got.Length; i++)
                    transfer.Got[i] = false;
                transfer.Missing = transfer.Got.Length;
                transfer.Heard = tick - AnswerTicks;
                transfer.Seq = -1;
                return null;
            }
            Remove(transfer);
            Completed++;
            return transfer;
        }

        private void KeepOrphan(long id, int version, byte lod, int index, byte[] part, int tick)
        {
            if (orphanBytes + part.Length > OrphanBytes)
            {
                Stale++;
                return;
            }
            List<Orphan> list;
            if (!orphans.TryGetValue(id, out list))
                orphans[id] = list = new List<Orphan>();
            Orphan orphan = null;
            foreach (var item in list)
            {
                if (item.Lod == lod && item.Version == version)
                    orphan = item;
            }
            if (orphan == null)
            {
                orphan = new Orphan
                {
                    Version = version,
                    Lod = lod,
                    Tick = tick,
                };
                list.Add(orphan);
            }
            if (orphan.Parts.ContainsKey(index))
            {
                Duplicates++;
                return;
            }
            orphan.Parts[index] = part;
            orphanBytes += part.Length;
            Orphans++;
        }

        // Orphans whose announcement never came: a shape the server sent to the previous
        // instance of this client, or whose announcement is very late
        private void ExpireOrphans(int tick)
        {
            expired.Clear();
            foreach (var pair in orphans)
            {
                var list = pair.Value;
                for (var i = list.Count - 1; i >= 0; i--)
                {
                    if (tick - list[i].Tick < OrphanTicks)
                        continue;
                    foreach (var part in list[i].Parts.Values)
                        orphanBytes -= part.Length;
                    Stale += list[i].Parts.Count;
                    list.RemoveAt(i);
                }
                if (list.Count == 0)
                    expired.Add(pair.Key);
            }
            foreach (var id in expired)
                orphans.Remove(id);
        }

        // The whole shape came reliably
        public void Done(long id, byte lod, int version)
        {
            var transfer = Find(id, lod, version);
            if (transfer != null)
                Remove(transfer);
        }

        // A state names a shape we gave up on: ask for it again
        public void Revive(long id, byte lod, int version, int tick)
        {
            var transfer = Find(id, lod, version);
            if (transfer == null || !transfer.Dead)
                return;
            transfer.Dead = false;
            transfer.Attempts = 0;
            transfer.Rounds = 0;
            transfer.Heard = tick - AnswerTicks;
            transfer.Seq = -1;
        }

        // Calls request for every shape whose missing chunks to ask for now, with whether to ask
        // for the whole shape reliably. kept says whether the client's shape store still has
        // the shape's entry; one it dropped is forgotten.
        public void Update(
            int tick,
            Action<Transfer, bool> request,
            Func<long, byte, int, bool> kept
        )
        {
            if (orphans.Count > 0 && tick % 60 == 0)
                ExpireOrphans(tick);
            if (Pending == 0)
                return;
            var quiet = tick - lastChunk >= QuietTicks;
            due.Clear();
            foreach (var list in transfers.Values)
            {
                foreach (var transfer in list)
                {
                    if (transfer.Dead)
                        continue;
                    var waited = tick - transfer.Heard;
                    var passed = lastSeq > transfer.Seq && waited >= PassedTicks;
                    if (
                        waited >= (transfer.Rounds > 0 ? AnswerTicks : 0)
                        && (passed || quiet && waited >= QuietTicks)
                    )
                        due.Add(transfer);
                }
            }
            foreach (var transfer in due)
            {
                if (!kept(transfer.Id, transfer.Lod, transfer.Version))
                {
                    Remove(transfer);
                    continue;
                }
                // Only a shape the server got to counts towards giving up: while it sends others,
                // or resends of others, nothing coming is no sign of loss
                transfer.Heard = tick;
                var started = transfer.Missing < transfer.Got.Length || lastSeq > transfer.Seq;
                if (started && (transfer.Rounds == 0 || transfer.Missing >= transfer.MissingAsked))
                    transfer.Attempts++;
                else if (started)
                    transfer.Attempts = 1;
                transfer.Rounds++;
                transfer.MissingAsked = transfer.Missing;
                if (transfer.Attempts > MaxAttempts + 1 || transfer.Rounds > MaxRounds + 1)
                {
                    transfer.Dead = true;
                    Abandoned++;
                    continue;
                }
                var whole = transfer.Attempts > MaxAttempts || transfer.Rounds > MaxRounds;
                if (whole)
                    Wholes++;
                else
                    Requests++;
                request(transfer, whole);
            }
        }

        // The missing chunks as a bit mask, bit b of byte i for chunk 8 i + b
        public static void WriteMissing(ByteWriter w, Transfer transfer)
        {
            for (var i = 0; i < transfer.Got.Length; i += 8)
            {
                var bits = 0;
                for (var b = 0; b < 8 && i + b < transfer.Got.Length; b++)
                {
                    if (!transfer.Got[i + b])
                        bits |= 1 << b;
                }
                w.Byte((byte)bits);
            }
        }

        public void Drop(long id, byte lod)
        {
            List<Transfer> list;
            if (!transfers.TryGetValue(id, out list))
                return;
            for (var i = list.Count - 1; i >= 0; i--)
            {
                if (list[i].Lod == lod)
                {
                    list.RemoveAt(i);
                    Pending--;
                }
            }
            if (list.Count == 0)
                transfers.Remove(id);
        }

        public void Clear()
        {
            transfers.Clear();
            orphans.Clear();
            orphanBytes = 0;
            Pending = 0;
            lastSeq = -1;
        }

        private void Remove(Transfer transfer)
        {
            List<Transfer> list;
            if (!transfers.TryGetValue(transfer.Id, out list) || !list.Remove(transfer))
                return;
            Pending--;
            if (list.Count == 0)
                transfers.Remove(transfer.Id);
        }
    }
}
