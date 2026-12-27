#if NETCOREAPP
using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading.Tasks;

namespace ServerPlugin.Cluster;

// The grids the cluster has unloaded, which exist on no node, from the gateway's registry
// routes; the PluginSdk has no view of them. The plugin's release is not tied to the
// cluster's, so it reads both generations of the gateway API (SE-2989):
//
// - Units (cluster SE-2945): GET /registry/units/offline/grids answers
//   {unknown, grids: [{unit, offlineAt, grid: {id, x, y, z, ...}}]}, with the position of the
//   grid itself, not of its box. unknown counts the offline units
//   whose grids the registry doesn't know yet, so the list is not whole while it is above 0.
//   A gateway before units answers 404.
// - Partitions: GET /registry/partitions/offline answers
//   {Revision, Unchanged, Partitions: [{Partition, Members: [grid ids], ...}]}. A units-only
//   gateway keeps the route as a stub without Partitions, {Revision: 0, Unchanged: true}.
//
// The unit route is asked first, every time, and the partition route only when the gateway
// has no unit route (404): the stub answers with success, so asking it first would hide a
// missing list. Nothing is remembered about the gateway, so a cluster upgrade, a rollback
// and a gateway restart all work without a probe.
//
// A list that can't be read is unknown, never empty: the reconcile skips the round.
internal static class OfflineGridList
{
    public const string UnitRoute = "/registry/units/offline/grids";
    public const string PartitionRoute = "/registry/partitions/offline";

    // The grids with their positions, null from the partition route, which has none.
    // get answers a GET of a route with the HTTP status and the body. The grids are null with
    // the problem when the whole list can't be known: a route failed, neither route has the
    // list, or the registry is still reading the grids of some offline units.
    public static async Task<(
        Dictionary<long, (double x, double y, double z)?> grids,
        string problem
    )> Read(Func<string, Task<(int status, string body)>> get)
    {
        var grids = new Dictionary<long, (double x, double y, double z)?>();

        var (status, body) = await get(UnitRoute).ConfigureAwait(false);
        if (status == 200)
        {
            using var document = JsonDocument.Parse(body);
            var unknown = document.RootElement.GetProperty("unknown").GetInt32();
            if (unknown > 0)
                return (null, $"the grids of {unknown} offline units are not listed yet");
            foreach (var row in document.RootElement.GetProperty("grids").EnumerateArray())
            {
                var grid = row.GetProperty("grid");
                grids[grid.GetProperty("id").GetInt64()] = (
                    grid.GetProperty("x").GetDouble(),
                    grid.GetProperty("y").GetDouble(),
                    grid.GetProperty("z").GetDouble()
                );
            }
            return (grids, null);
        }
        if (status != 404)
            return (null, $"{UnitRoute} answered {status}");

        (status, body) = await get(PartitionRoute).ConfigureAwait(false);
        if (status != 200)
            return (null, $"no {UnitRoute}, {PartitionRoute} answered {status}");
        using var table = JsonDocument.Parse(body);
        if (!table.RootElement.TryGetProperty("Partitions", out var partitions))
            return (null, $"no {UnitRoute}, {PartitionRoute} answered without Partitions");
        foreach (var row in partitions.EnumerateArray())
        foreach (var member in row.GetProperty("Members").EnumerateArray())
            grids[member.GetInt64()] = null;
        return (grids, null);
    }
}
#endif
