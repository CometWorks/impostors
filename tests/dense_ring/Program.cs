using System.Reflection;
using Impostors;
using VRage.ModAPI;
using VRageMath;

// Replay the Octahedron view with the Workshop pack loaded into the in-memory cache.
var camera = DispatchProxy.Create<IMyCamera, Camera>();
var shown = new Dictionary<long, ClientImpostor>();
var cache = new ShapeCache(false);
using var file = new BinaryReader(File.OpenRead(args[0]));
if (file.ReadInt32() != 0x50414D49 || file.ReadByte() != 5)
    throw new InvalidDataException();
file.ReadString();
file.ReadInt64();
file.ReadBytes(file.ReadByte() * 12);
int count = file.ReadInt32();
var shapes = new List<(long id, int version, byte lod, int length)>();
for (int i = 0; i < count; i++)
{
    long id = file.ReadInt64();
    file.ReadInt64();
    int version = file.ReadInt32();
    file.ReadByte();
    float radius = file.ReadSingle();
    var pos = new Vector3D(file.ReadDouble(), file.ReadDouble(), file.ReadDouble());
    var rotation = new Quaternion(
        file.ReadSingle(),
        file.ReadSingle(),
        file.ReadSingle(),
        file.ReadSingle()
    );
    cache.AddState(
        new ImpostorState
        {
            Orientation = rotation,
            Id = id,
            Version = version,
            Position = pos,
            Radius = radius,
            Kind = ImpostorKind.Voxel,
        }
    );
    for (int j = file.ReadByte(); j > 0; j--)
    {
        file.ReadString();
        file.ReadInt32();
    }
    for (int j = file.ReadByte(); j > 0; j--)
    {
        byte lod = file.ReadByte();
        int length = file.ReadInt32();
        shapes.Add((id, version, lod, length));
    }
}
foreach (var shape in shapes)
    cache.Add(shape.id, shape.version, shape.lod, file.ReadBytes(shape.length));
var picker = new EarlyAsteroids(shown, cache, null);
var control = (Camera)(object)camera;
const int frameLimit = 16384;
int tick = 0;
void Look(bool reverse, int budget)
{
    control.Reverse = reverse;
    for (int i = 0; i < 60; i++)
        picker.Update(camera, tick++, 500000, 3, 0, budget, frameLimit);
}

foreach (var budget in new[] { frameLimit, frameLimit - 7000, 0 })
{
    Look(true, budget);
    byte[] previous = null;
    for (int pass = 0; pass < 4; pass++)
    {
        Look(false, budget);
        var view = MatrixD.Transpose(camera.WorldMatrix);
        var levels = shown
            .Values.Where(x =>
                ImpostorRenderer.InView(camera, view, x.State.Position, x.State.Radius)
            )
            .OrderByDescending(x =>
                x.State.Radius / Vector3D.Distance(x.State.Position, camera.Position)
            )
            .Select(x => x.Shape.Lod)
            .ToArray();
        var top = levels.Take(10).ToArray();
        if (pass == 0)
        {
            Console.WriteLine(
                $"{budget} left, {levels.Length} on screen, ten largest {string.Join(",", top)}"
            );
        }
        if (top.Length != 10 || top.Min() < 8)
        {
            Console.Error.WriteLine("Large asteroid below level 8");
            Environment.ExitCode = 1;
        }
        if (previous != null && !levels.SequenceEqual(previous))
        {
            Console.Error.WriteLine("Levels changed in a still view");
            Environment.ExitCode = 1;
        }
        previous = levels;
    }
}

public class Camera : DispatchProxy
{
    public bool Reverse;

    protected override object Invoke(MethodInfo method, object[] args) =>
        method.Name switch
        {
            "get_Position" => new Vector3D(133437.73, -11600.16, -69858.35),
            "get_WorldMatrix" => MatrixD.CreateWorld(
                Vector3D.Zero,
                new Vector3D(-.78737225, .54127675, .29506637) * (Reverse ? -1 : 1),
                new Vector3D(.28067487, .74089991, -.61015488)
            ),
            "get_FovWithZoom" => MathHelper.ToRadians(70f),
            "get_ViewportSize" => new Vector2(2880, 1508),
            _ => throw new NotSupportedException(method.Name),
        };
}
