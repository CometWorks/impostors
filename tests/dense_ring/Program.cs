using System.Reflection;
using Impostors;
using Sandbox.ModAPI;
using VRage.Game.ModAPI;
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
        picker.Update(camera, tick++, 500000, 3, 0, budget, frameLimit, (eye, point) => false);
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

// SE-3381: from Gamma Station most of the ring came out as boxes. Behind the planet are 300
// asteroids, and the server's impostors in view were charged for far more than they draw.
var renderer = new ImpostorRenderer();
const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
object Get(string name) => typeof(ImpostorRenderer).GetField(name, Private).GetValue(renderer);
void Set(string name, object value) =>
    typeof(ImpostorRenderer).GetField(name, Private).SetValue(renderer, value);
object Call(string name, params object[] a) =>
    typeof(ImpostorRenderer).GetMethod(name, Private).Invoke(renderer, a);
void Check(bool ok, string what)
{
    Console.WriteLine($"{(ok ? "PASS" : "FAIL")} {what}");
    if (!ok)
        Environment.ExitCode = 1;
}

var session = DispatchProxy.Create<IMySession, Session>();
((Session)(object)session).Camera = camera;
MyAPIGateway.Session = session;
var planets = Get("planets");
var shade = planets.GetType().GetGenericArguments()[0];
var earth = Activator.CreateInstance(shade);
shade.GetField("Center").SetValue(earth, Vector3D.Zero);
shade.GetField("Ground").SetValue(earth, 60000.0);
planets.GetType().GetMethod("Add").Invoke(planets, new[] { earth });

control.Reverse = false;
control.Position = new Vector3D(-111304.26, 601.76, 83702.68);
control.Size = new Vector2(3840, 2032);
var views = new[]
{
    (
        name: "right",
        forward: new Vector3D(.97606902, .1948772, -.09649944),
        up: new Vector3D(-.21543773, .92695585, -.30714724)
    ),
    (
        name: "left",
        forward: new Vector3D(.27666133, -.24393896, -.92949034),
        up: new Vector3D(-.21068785, .92831343, -.3063410)
    ),
};

// 32 safe zones, half of them behind the planet. Of the others 12 draw their coarsest mesh, 32
// quads each, and 4 are so far that they draw a single quad. And a near grid the game draws
// itself.
var others = (Dictionary<long, ClientImpostor>)Get("impostors");
ClientShape Shape(bool isZone, ZoneShape zone, int count)
{
    var shape = new ClientShape();
    typeof(ClientShape).GetField("Zone").SetValue(shape, zone);
    typeof(ClientShape).GetField("IsZone").SetValue(shape, isZone);
    typeof(ClientShape).GetField("Count").SetValue(shape, count);
    return shape;
}
foreach (var view in views)
{
    control.Forward = view.forward;
    control.Up = view.up;
    others.Clear();
    for (int i = 0; i < 32; i++)
    {
        var hidden = i % 2 == 1;
        var far = i % 8 == 0 ? 6 : 1;
        var center = hidden
            ? -control.Position * (1 + i * 0.001)
            : control.Position + (view.forward * 100000 + view.up * (50000 + 100 * i)) * far;
        others[i + 1] = new ClientImpostor
        {
            State = new ImpostorState
            {
                Id = i + 1,
                Kind = ImpostorKind.SafeZone,
                Position = center,
                Orientation = Quaternion.Identity,
                Radius = 433,
            },
            Shape = Shape(
                true,
                new ZoneShape { HalfExtents = new Vector3(250) },
                ZoneMesh.MaxQuads
            ),
        };
    }
    others[1000] = new ClientImpostor
    {
        State = new ImpostorState
        {
            Id = 1000,
            Position = control.Position + view.forward * 1000,
            Orientation = Quaternion.Identity,
            Radius = 200,
        },
        Shape = Shape(false, default, 10000),
        Ready = true,
    };
    var used = (int)Call("ServerQuads", camera);
    Check(
        used == 12 * 32 + 4,
        $"{view.name}: the server's impostors take what they draw, {used} quads"
    );

    Set("tick", 100);
    Set("frameBudgetTick", 100);
    Set("frameBudget", 30000);
    var limit = (int)Call("QuadLimit");
    Check(limit == 24576, $"{view.name}: with the client plugin the frame may take {limit}");
    Set("frameBudget", 9000);
    Check((int)Call("QuadLimit") == 9000, $"{view.name}: less when other billboards need it");
    Check((int)Call("PickLimit") == 16384, $"{view.name}: which doesn't coarsen the levels");
    Set("frameBudgetTick", -100);
    Check((int)Call("QuadLimit") == 16384, $"{view.name}: without the plugin the server's limit");

    var hides =
        (Func<Vector3D, Vector3D, bool>)
            typeof(ImpostorRenderer)
                .GetMethod("BehindPlanet", Private)
                .CreateDelegate(typeof(Func<Vector3D, Vector3D, bool>), renderer);
    foreach (var frame in new[] { frameLimit, limit })
    {
        // Away and back: a still view holds the lowest budget of the last minute
        control.Reverse = true;
        picker.Update(
            camera,
            tick = (tick / 10 + 1) * 10,
            400000,
            3,
            0,
            frame - used,
            frame,
            hides
        );
        control.Reverse = false;
        tick += 10;
        for (int i = 0; i < 60; i++)
            picker.Update(camera, tick++, 400000, 3, 0, frame - used, frame, hides);
        var matrix = MatrixD.Transpose(camera.WorldMatrix);
        var perRadian = control.Size.Y / 2 / Math.Tan(MathHelper.ToRadians(35f));
        var drawn = shown
            .Values.Where(x =>
                ImpostorRenderer.InView(camera, matrix, x.State.Position, x.State.Radius)
                && !hides(control.Position, x.State.Position)
            )
            .Select(x =>
                (
                    pixels: 2
                        * x.State.Radius
                        / Vector3D.Distance(x.State.Position, control.Position)
                        * perRadian,
                    lod: x.Shape.Lod,
                    quads: x.Shape.Count / 2
                )
            )
            .ToArray();
        foreach (var (low, high) in new[] { (20, 40), (40, 80), (80, 9999) })
            Console.WriteLine(
                $"  {view.name}, {frame} quads, {low} pixels and up: "
                    + string.Join(
                        ", ",
                        drawn
                            .Where(x => x.pixels >= low && x.pixels < high)
                            .GroupBy(x => x.lod)
                            .OrderBy(g => g.Key)
                            .Select(g => $"{g.Count()} at level {g.Key}")
                    )
            );
        Check(
            drawn.All(x => x.pixels < 40 || x.lod > 2)
                && drawn.All(x => x.pixels < 80 || x.lod >= 8),
            $"{view.name}, {frame} quads: no box from 40 pixels, level 8 from 80"
        );
        Check(drawn.Sum(x => x.quads) <= frame - used, $"{view.name}, {frame} quads: they fit");
    }
}

public class Session : DispatchProxy
{
    public IMyCamera Camera;

    protected override object Invoke(MethodInfo method, object[] args) =>
        method.Name == "get_Camera" ? Camera : throw new NotSupportedException(method.Name);
}

public class Camera : DispatchProxy
{
    public bool Reverse;
    public Vector3D Position = new(133437.73, -11600.16, -69858.35);
    public Vector3D Forward = new(-.78737225, .54127675, .29506637);
    public Vector3D Up = new(.28067487, .74089991, -.61015488);
    public Vector2 Size = new(2880, 1508);

    protected override object Invoke(MethodInfo method, object[] args) =>
        method.Name switch
        {
            "get_Position" => Position,
            "get_WorldMatrix" => MatrixD.CreateWorld(
                Vector3D.Zero,
                Forward * (Reverse ? -1 : 1),
                Up
            ),
            "get_FovWithZoom" => MathHelper.ToRadians(70f),
            "get_ViewportSize" => Size,
            _ => throw new NotSupportedException(method.Name),
        };
}
