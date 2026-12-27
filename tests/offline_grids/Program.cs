using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using ServerPlugin.Cluster;

// OfflineGridList against canned gateway answers of both cluster generations (SE-2989). The
// shapes are those of CometWorks/cluster: partitions from 0.3.87 (OfflineTable and
// OfflinePartition in ClusterRegistry/OfflinePartitions.cs), units from the units-only release
// (OfflineUnitGridsAnswer in ClusterRegistry/UnitOfflineGrids.cs, the stub in DirectGateway.cs).
internal static class Program
{
    // 0.3.87: two offline partitions, three grids
    private const string Partitions =
        """{"Revision":41,"Unchanged":false,"Partitions":[{"Partition":7,"Save":{"Partition":7,"Generation":3,"Sequence":12},"X":1000.5,"Y":-20,"Z":3,"Radius":55.2,"MemberSpheres":[[1000,-20,3,30],[1010,-25,3,12]],"Members":[101,102],"EstimatedSnapshotBytes":20480,"Antennas":null,"RespawnPoints":null,"OfflineBy":"node-1","OfflineAt":"2026-12-20T17:06:00+00:00","OfflineGameFrame":120000,"ProfileSummary":null,"LoadRequestedNode":null,"LoadRequestedAt":null,"LoadReason":null,"LoadClaims":0,"Npc":[]},{"Partition":9,"Save":{"Partition":9,"Generation":1,"Sequence":4},"X":0,"Y":0,"Z":0,"Radius":10,"MemberSpheres":[[0,0,0,10]],"Members":[103],"EstimatedSnapshotBytes":4096,"OfflineBy":"node-2","OfflineAt":"2026-12-20T17:07:00+00:00","LoadClaims":1,"Npc":[]}],"FastClients":[76561190000000001]}""";

    private const string NoPartitions =
        """{"Revision":3,"Unchanged":false,"Partitions":[],"FastClients":[]}""";

    // Units-only: the route nodes before SE-2946 poll, kept as a stub
    private const string PartitionStub = """{"Revision":0,"Unchanged":true}""";

    // Units-only: two offline units, three grids; the second unit's rows were read from its save
    private const string Units =
        """{"unknown":0,"grids":[{"unit":72057648144475514,"offlineAt":"2026-12-22T08:30:00+00:00","grid":{"id":72057648144475514,"n":"Medbay Ship","l":true,"s":false,"b":27,"x":40000.5,"y":-12,"z":7,"o":[144115188075855873],"m":51234.5,"g":72057648144475514,"f":true,"p":true,"t":false,"u":[],"mg":72057648144475514,"sz":[]}},{"unit":72057648144475514,"offlineAt":"2026-12-22T08:30:00+00:00","grid":{"id":72057648144475600,"n":"Rotor Part","l":false,"s":false,"b":3,"x":40002,"y":-12,"z":7,"o":[144115188075855873],"mg":72057648144475514}},{"unit":201,"offlineAt":null,"grid":{"id":202,"n":"Station","l":true,"s":true,"b":900,"x":0,"y":0,"z":0,"o":[]}}]}""";

    private const string NoUnits = """{"unknown":0,"grids":[]}""";
    private const string UnitsUnknown =
        """{"unknown":2,"grids":[{"unit":201,"offlineAt":null,"grid":{"id":202,"n":"Station","l":true,"s":true,"b":900,"x":0,"y":0,"z":0,"o":[]}}]}""";

    // The same after the rotor part was deleted and the unit parked again
    private const string UnitsAfterDelete =
        """{"unknown":0,"grids":[{"unit":72057648144475514,"offlineAt":"2026-12-22T08:40:00+00:00","grid":{"id":72057648144475514,"n":"Medbay Ship","l":true,"s":false,"b":27,"x":40000.5,"y":-12,"z":7,"o":[144115188075855873]}},{"unit":201,"offlineAt":null,"grid":{"id":202,"n":"Station","l":true,"s":true,"b":900,"x":0,"y":0,"z":0,"o":[]}}]}""";

    private const string NoRoute = """{"error":"no such route"}""";

    // The partition route must not be asked when the unit route answers
    private static readonly (int, string) NotAsked = (-1, null);

    private static int failures;

    private static void Main()
    {
        // The live cluster: no unit route (404), the partition table
        Grids(
            "partitions, 0.3.87",
            (404, "unknown gateway control route\n"),
            (200, Partitions),
            101,
            102,
            103
        );
        Grids("partitions, none offline", (404, ""), (200, NoPartitions));

        // The units-only cluster: the unit route; the partition route is not asked
        Grids("units", (200, Units), NotAsked, 72057648144475514, 72057648144475600, 202);
        Grids("units, none offline", (200, NoUnits), NotAsked);
        Grids(
            "units win over a partition table",
            (200, Units),
            (200, Partitions),
            72057648144475514,
            72057648144475600,
            202
        );

        // A grid that left the offline set is not listed any more, so the reconcile asks the
        // nodes about its record
        Grids(
            "units, a grid deleted while parked",
            (200, UnitsAfterDelete),
            NotAsked,
            72057648144475514,
            202
        );

        // The unit route has the positions, the partition route has none (SE-3271)
        var places = Read((200, Units), NotAsked).grids;
        Check(
            "units, positions",
            places[72057648144475514] == (40000.5, -12, 7) && places[202] == (0, 0, 0),
            $"{places[72057648144475514]}"
        );
        places = Read((404, ""), (200, Partitions)).grids;
        Check("partitions, no positions", places.Values.All(p => p == null), "");

        // No whole list: unknown, the reconcile skips the round
        Problem("units not all listed", (200, UnitsUnknown), NotAsked, "2 offline units");
        Problem(
            "stub only, as 1.1.6 saw it",
            (404, NoRoute),
            (200, PartitionStub),
            "without Partitions"
        );
        Problem("neither route", (404, NoRoute), (404, NoRoute), "answered 404");
        Problem("unit route fails", (503, ""), NotAsked, "answered 503");
        Problem("partition route fails", (404, ""), (500, ""), "answered 500");
        Problem("not authorized", (401, ""), NotAsked, "answered 401");

        Throws("unit answer is not JSON", (200, "<html>"), NotAsked);
        Throws("partition answer is not JSON", (404, ""), (200, ""));

        Console.WriteLine(failures == 0 ? "ALL PASS" : $"{failures} FAILED");
        Environment.Exit(failures == 0 ? 0 : 1);
    }

    private static (Dictionary<long, (double x, double y, double z)?> grids, string problem) Read(
        (int, string) units,
        (int, string) partitions
    ) =>
        OfflineGridList
            .Read(route =>
                Task.FromResult(
                    route == OfflineGridList.UnitRoute ? units
                    : route == OfflineGridList.PartitionRoute && partitions != NotAsked ? partitions
                    : throw new ArgumentException(route)
                )
            )
            .GetAwaiter()
            .GetResult();

    private static void Grids(
        string name,
        (int, string) units,
        (int, string) partitions,
        params long[] expected
    )
    {
        var (grids, problem) = Read(units, partitions);
        Check(
            name,
            grids != null && problem == null && new HashSet<long>(expected).SetEquals(grids.Keys),
            grids == null ? problem : string.Join(" ", grids.Keys.OrderBy(id => id))
        );
    }

    private static void Problem(
        string name,
        (int, string) units,
        (int, string) partitions,
        string expected
    )
    {
        var (grids, problem) = Read(units, partitions);
        Check(name, grids == null && problem != null && problem.Contains(expected), problem);
    }

    // The bridge catches it and skips the round
    private static void Throws(string name, (int, string) units, (int, string) partitions)
    {
        try
        {
            Read(units, partitions);
            Check(name, false, "no exception");
        }
        catch (Exception e)
        {
            Check(name, true, e.GetType().Name);
        }
    }

    private static void Check(string name, bool pass, string detail)
    {
        if (!pass)
            failures++;
        Console.WriteLine($"{(pass ? "PASS" : "FAIL")} {name}: {detail}");
    }
}
