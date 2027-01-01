using System;
using System.Collections;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Threading;
using HarmonyLib;
using Impostors;
using Sandbox.Game.Entities.Planet;
using Sandbox.Game.World;
using Sandbox.ModAPI;
using Shared.Logging;
using VRage.FileSystem;
using VRage.Utils;
using VRageMath;
using VRageRender;

namespace ClientPlugin;

// The game draws at most 32768 billboards per frame. MyBillboardRenderer.PrepareList groups
// them by blend type (Standard, AdditiveBottom, AdditiveTop, LDR, PostPP) and cuts off the
// rest, so the PostPP ones and the LDR ones added after the impostors are the first to go.
// When a frame is over the limit, this takes the impostor quads out of the LDR bucket instead,
// as many as the frame is over, farthest first, which moves every other billboard into the
// drawn range.
//
// It also tells the renderer how many quads the next frame has room for after every other
// billboard of the last one, so the impostors usually fit and only a sudden burst of effects
// needs the cut.
//
// And it draws the impostor quads earlier. LDR billboards are drawn after tone mapping, on
// top of everything the transparent pass drew before: thruster flames, glass, the screens
// of transparent LCDs, none of which write depth. So the impostor quads go to the front of
// the LDR bucket and are drawn from there with the LDR pass's own code right before the
// transparent pass, onto the lit scene. The LDR pass then draws only the rest of its bucket.
// The quads still count as LDR billboards for the limit above.
//
// Quads seen through a planet's air go even earlier. The game draws the atmosphere and the
// cloud layers right before the billboards: the atmosphere adds the light its air scatters
// onto the lit scene, as far as the depth buffer says the view reaches, and the clouds are
// blended over it. Drawn after them, an impostor's quad covers the bright sky with the
// asteroid's own color, a dark speck in daylight, and no cloud hides it. So the atmosphere
// and the clouds wait until the billboards are batched, the quads whose line of sight
// crosses an atmosphere and has only sky behind them are drawn first, and the atmosphere
// and clouds are drawn over them like over the stars. The air added is then the air in
// front of them, plus the thin air past them up to the atmosphere's edge. A quad with the
// ground behind it would get the haze up to the ground, so the others keep the old order.
public static class BillboardPriority
{
    private const int Limit = Protocol.BillboardLimit;
    private const int LdrBucket = (int)MyBillboard.BlendTypeEnum.LDR;

    // Room left for effects that come and go between two frames
    public const int Margin = 2048;

    private static readonly MyStringId Material = MyStringId.GetOrCompute(
        ImpostorRenderer.MaterialName
    );
    private static readonly MyStringId Detail = MyStringId.GetOrCompute(
        ImpostorRenderer.DetailMaterialName
    );
    private static readonly MyStringId DetailLdr = MyStringId.GetOrCompute(
        ImpostorRenderer.DetailLdrMaterialName
    );
    private static readonly MyStringId Square = MyStringId.GetOrCompute("Square");

    private static IPluginLogger log;
    private static bool patched;
    private static bool materialAdded;
    private static int tick;

    // Drawing the impostor quads before the transparent pass: the renderer's privates
    private static bool early;
    private static MethodInfo renderLdr;
    private static Array bucketBatches;
    private static IList batches;
    private static FieldInfo bucketStart;
    private static FieldInfo bucketCount;
    private static FieldInfo batchOffset;
    private static FieldInfo batchNum;
    private static FieldInfo gbufferMain;
    private static PropertyInfo lbuffer;
    private static volatile bool earlyFailed;

    // Drawing them before the atmosphere and the clouds
    private static bool beforeAtmosphere;
    private static MethodInfo renderAtmosphere;
    private static MethodInfo renderClouds;
    private static PropertyInfo resolvedDepth;
    private static PropertyInfo srvDepth;
    private static volatile Air air;
    private static volatile bool atmosphereFailed;

    // Written and read on the render thread
    private static bool atmosphereWaits;
    private static bool cloudsWait;
    private static bool replaying;

    // For comparison shots: with this file in the plugin's storage the impostors stay in the
    // LDR pass
    private static readonly string OnTopFile = Path.Combine(
        MyFileSystem.UserDataPath,
        "Storage",
        "Impostors.ontop"
    );
    private static volatile bool onTop;

    // The impostor quads of the frame in the buffer, written and read on the render thread
    private static int earlyStart;
    private static int earlyCount;

    // How many of them, at the front, are seen through an atmosphere
    private static int behindAir;
    private static MyBillboard[] scratch = new MyBillboard[1024];

    // The last frame, written on the render thread
    private static int lastTotal;
    private static int lastImpostors;

    // Since the last summary, written on the render thread
    private static int frames;
    private static int overFrames;
    private static int peakTotal;
    private static int peakOthers;
    private static int peakImpostors;
    private static long droppedQuads;
    private static int peakDropped;
    private static long ticks;
    private static long peakTicks;

    public static void Patch(Harmony harmony, IPluginLogger logger)
    {
        log = logger;
        try
        {
            var renderer = AccessTools.TypeByName("VRageRender.MyBillboardRenderer");
            var prepareList = AccessTools.DeclaredMethod(renderer, "PrepareList");
            harmony.Patch(
                prepareList,
                postfix: new HarmonyMethod(typeof(BillboardPriority), nameof(Postfix))
            );
            patched = true;
        }
        catch (Exception e)
        {
            log.Error(e, "Impostor billboards won't go first when a frame is over the limit");
            return;
        }

        try
        {
            var renderer = AccessTools.TypeByName("VRageRender.MyBillboardRenderer");
            var batch = AccessTools.TypeByName("VRageRender.MyBillboardRendererBatch");
            var bucket = AccessTools.Inner(renderer, "MyBucketBatches");
            var gbuffer = AccessTools.TypeByName("VRage.Render11.Resources.MyGBuffer");
            renderLdr = Required(AccessTools.DeclaredMethod(renderer, "RenderLDR"));
            bucketBatches = (Array)
                Required(AccessTools.Field(renderer, "m_bucketBatches")).GetValue(null);
            batches = (IList)Required(AccessTools.Field(renderer, "m_batches")).GetValue(null);
            bucketStart = Required(AccessTools.Field(bucket, "StartIndex"));
            bucketCount = Required(AccessTools.Field(bucket, "Count"));
            batchOffset = Required(AccessTools.Field(batch, "Offset"));
            batchNum = Required(AccessTools.Field(batch, "Num"));
            gbufferMain = Required(AccessTools.Field(gbuffer, "Main"));
            lbuffer = Required(AccessTools.Property(gbuffer, "LBuffer"));
            harmony.Patch(
                Required(AccessTools.DeclaredMethod(renderer, "RenderAdditiveBottom")),
                postfix: new HarmonyMethod(typeof(BillboardPriority), nameof(DrawEarly))
            );
            early = true;
        }
        catch (Exception e)
        {
            log.Error(e, "Impostors will draw over thruster flames and transparent LCDs");
            return;
        }

        try
        {
            var atmosphere = AccessTools.TypeByName("VRageRender.MyAtmosphereRenderer");
            var clouds = AccessTools.TypeByName("VRageRender.MyCloudRenderer");
            var billboards = AccessTools.TypeByName("VRageRender.MyBillboardRenderer");
            var transparent = AccessTools.TypeByName("VRageRender.MyTransparentRendering");
            var gbuffer = AccessTools.TypeByName("VRage.Render11.Resources.MyGBuffer");
            var depthStencil = AccessTools.TypeByName("VRage.Render11.Resources.IDepthStencil");
            renderAtmosphere = Required(AccessTools.DeclaredMethod(atmosphere, "RenderGBuffer"));
            renderClouds = Required(AccessTools.DeclaredMethod(clouds, "Render"));
            resolvedDepth = Required(AccessTools.Property(gbuffer, "ResolvedDepthStencil"));
            srvDepth = Required(AccessTools.Property(depthStencil, "SrvDepth"));
            var gather = Required(AccessTools.DeclaredMethod(billboards, "Gather"));
            var render = Required(
                Array.Find(
                    transparent.GetMethods(BindingFlags.NonPublic | BindingFlags.Static),
                    m => m.Name == "Render" && m.GetParameters().Length == 4
                )
            );
            harmony.Patch(
                renderAtmosphere,
                prefix: new HarmonyMethod(typeof(BillboardPriority), nameof(AtmosphereWaits))
            );
            harmony.Patch(
                renderClouds,
                prefix: new HarmonyMethod(typeof(BillboardPriority), nameof(CloudsWait))
            );
            harmony.Patch(
                gather,
                postfix: new HarmonyMethod(typeof(BillboardPriority), nameof(DrawBeforeAtmosphere))
            );
            // Safety net, in case the billboards weren't gathered
            harmony.Patch(
                render,
                postfix: new HarmonyMethod(typeof(BillboardPriority), nameof(DrawAtmosphere))
            );
            beforeAtmosphere = true;
        }
        catch (Exception e)
        {
            log.Error(e, "Impostors will draw over the sky and the clouds of an atmosphere");
        }
    }

    private static T Required<T>(T member)
        where T : class
    {
        return member ?? throw new MissingMemberException("Not in this game version");
    }

    public static void Update()
    {
        if (!patched || MyAPIGateway.Session == null)
            return;

        AddMaterial();

        // The renderer runs on the update thread, so it gets the budget as a mod message
        var others = Volatile.Read(ref lastTotal) - Volatile.Read(ref lastImpostors);
        MyAPIGateway.Utilities.SendModMessage(
            ImpostorRenderer.BudgetMessage,
            Math.Max(0, Limit - others - Margin)
        );

        if (tick % 60 == 0)
            onTop = File.Exists(OnTopFile);
        air = beforeAtmosphere && !atmosphereFailed ? Air.Take() : null;

        // The mod lights the quads for where they are drawn
        if (early && !onTop && !earlyFailed)
            MyAPIGateway.Utilities.SendModMessage(ImpostorRenderer.HdrMessage, true);
        MyAPIGateway.Utilities.SendModMessage(ImpostorRenderer.FogMessage, WeatherFog());
        if (++tick % 3600 == 0)
            LogSummary();
    }

    // How much the game's fog covers of the sky and of geometry at the distance where it stops
    // getting denser (Lighting/LightDir.hlsl and Fog.hlsli)
    private static Vector2 WeatherFog()
    {
        const float farthest = 1000f;
        var fog = MySector.FogProperties;
        return new Vector2(
            fog.FogSkybox,
            fog.FogMultiplier * (1f - (float)Math.Exp(-farthest * fog.FogDensity))
        );
    }

    // The camera and the atmospheres of the planets, for the render thread
    private sealed class Air
    {
        private Vector3D camera;
        private Vector3D[] centers;
        private double[] radii;
        private double[] grounds;

        public static Air Take()
        {
            var camera = MyAPIGateway.Session.Camera;
            var planets = MyPlanets.GetPlanets();
            if (camera == null || planets == null)
                return null;
            var count = 0;
            foreach (var planet in planets)
                if (planet.HasAtmosphere)
                    count++;
            if (count == 0)
                return null;
            var result = new Air
            {
                camera = camera.Position,
                centers = new Vector3D[count],
                radii = new double[count],
                grounds = new double[count],
            };
            var i = 0;
            foreach (var planet in planets)
            {
                if (!planet.HasAtmosphere)
                    continue;
                // The renderer's sphere (MyAtmosphereRenderer.RenderOne)
                result.centers[i] = planet.PositionComp.GetPosition();
                result.radii[i] = planet.AtmosphereRadius;
                result.grounds[i++] = planet.MinimumRadius;
            }
            return result;
        }

        // The line of sight crosses an atmosphere, and past the point it meets neither the
        // ground of a planet nor another atmosphere: only sky is behind
        public bool Behind(Vector3D point)
        {
            var ray = point - camera;
            var length = ray.LengthSquared();
            if (length <= 0)
                return false;
            var crosses = false;
            for (var i = 0; i < centers.Length; i++)
            {
                var center = centers[i];
                var r2 = radii[i] * radii[i];
                if (Beyond(point, ray, length, center) <= grounds[i] * grounds[i])
                    return false;
                var inside = (point - center).LengthSquared() <= r2;
                if (!inside && Beyond(point, ray, length, center) <= r2)
                    return false;
                if (inside || Between(ray, length, center) <= r2)
                    crosses = true;
            }
            return crosses;
        }

        // Squared distance from the center to the line of sight up to the point
        private double Between(Vector3D ray, double length, Vector3D center)
        {
            var t = MathHelper.Clamp(ray.Dot(center - camera) / length, 0, 1);
            return (camera + ray * t - center).LengthSquared();
        }

        // And past the point
        private static double Beyond(Vector3D point, Vector3D ray, double length, Vector3D center)
        {
            var t = Math.Max(0, ray.Dot(center - point) / length);
            return (point + ray * t - center).LengthSquared();
        }
    }

    // The mod defines the material, a world without it doesn't
    private static void AddMaterial()
    {
        if (materialAdded || !MyTransparentMaterials.TryGetMaterial(Square, out var m))
            return;
        if (!MyTransparentMaterials.ContainsMaterial(Material))
        {
            MyTransparentMaterials.AddMaterial(
                new MyTransparentMaterial(
                    Material,
                    m.TextureType,
                    m.Texture,
                    m.GlossTexture,
                    m.SoftParticleDistanceScale,
                    m.CanBeAffectedByOtherLights,
                    m.AlphaMistingEnable,
                    m.Color,
                    m.ColorAdd,
                    m.ShadowMultiplier,
                    m.LightMultiplier,
                    m.IsFlareOccluder,
                    m.TriangleFaceCulling,
                    m.UseAtlas,
                    m.AlphaMistingStart,
                    m.AlphaMistingEnd,
                    m.AlphaSaturation,
                    m.Reflectivity,
                    m.AlphaCutout,
                    m.TargetSize,
                    m.Fresnel,
                    m.ReflectionShadow,
                    m.Gloss,
                    m.GlossTextureAdd,
                    m.SpecularColorFactor
                )
                {
                    UVOffset = m.UVOffset,
                    UVSize = m.UVSize,
                }
            );
        }
        AddDetail(m, Detail, "ImpostorDetail.dds");
        AddDetail(m, DetailLdr, "ImpostorDetailLdr.dds");
        materialAdded = true;
    }

    private static bool IsImpostor(MyStringId material) =>
        material == Material || material == Detail || material == DetailLdr;

    // The surface detail materials, from the mod's folder when the world has no mod
    private static void AddDetail(MyTransparentMaterial m, MyStringId id, string file)
    {
        if (MyTransparentMaterials.ContainsMaterial(id) || LocalMod.Folder == null)
            return;
        MyTransparentMaterials.AddMaterial(
            new MyTransparentMaterial(
                id,
                m.TextureType,
                Path.Combine(LocalMod.Folder, "Textures", file),
                m.GlossTexture,
                m.SoftParticleDistanceScale,
                m.CanBeAffectedByOtherLights,
                m.AlphaMistingEnable,
                m.Color,
                m.ColorAdd,
                m.ShadowMultiplier,
                m.LightMultiplier,
                m.IsFlareOccluder,
                m.TriangleFaceCulling,
                false,
                m.AlphaMistingStart,
                m.AlphaMistingEnd,
                m.AlphaSaturation,
                m.Reflectivity,
                m.AlphaCutout,
                m.TargetSize,
                m.Fresnel,
                m.ReflectionShadow,
                m.Gloss,
                m.GlossTextureAdd,
                m.SpecularColorFactor
            )
            {
                UVOffset = Vector2.Zero,
                UVSize = Vector2.One,
            }
        );
    }

    // Billboard totals of the last minute, to see how much room the effects of a fight leave
    private static void LogSummary()
    {
        var count = Interlocked.Exchange(ref frames, 0);
        if (count > 0 && peakImpostors > 0)
        {
            log.Info(
                $"Billboards in the last minute: peak {peakTotal}, others {peakOthers}, "
                    + $"impostors {peakImpostors}; over {Limit} in {overFrames} of {count} "
                    + $"frames, {droppedQuads} impostor quads dropped, {peakDropped} at most "
                    + $"in one; patch {TicksToMs(ticks) * 1000 / count:0.0} us per frame, "
                    + $"{TicksToMs(peakTicks):0.000} ms at most"
            );
        }
        overFrames = peakTotal = peakOthers = peakImpostors = peakDropped = 0;
        droppedQuads = ticks = peakTicks = 0;
    }

    private static double TicksToMs(long t) => t * 1000.0 / Stopwatch.Frequency;

    // Runs on the render thread. The buffer holds the frame's billboards bucket by bucket,
    // the indices say where each bucket starts, the result is how many of them are drawn.
    private static void Postfix(
        ref int __result,
        MyBillboard[] ___m_tempBuffer,
        int[] ___m_bucketCounts,
        int[] ___m_bucketIndices
    )
    {
        earlyCount = 0;

        // An empty frame leaves the whole budget
        if (__result == 0)
        {
            Volatile.Write(ref lastTotal, 0);
            Volatile.Write(ref lastImpostors, 0);
            return;
        }

        var start = Stopwatch.GetTimestamp();
        var buffer = ___m_tempBuffer;
        var counts = ___m_bucketCounts;
        var indices = ___m_bucketIndices;

        var total = 0;
        foreach (var count in counts)
            total += count;
        var ldrStart = indices[LdrBucket];
        var ldrEnd = ldrStart + counts[LdrBucket];

        var impostors = 0;
        for (var i = ldrStart; i < ldrEnd; i++)
        {
            if (IsImpostor(buffer[i].Material))
                impostors++;
        }

        // The renderer submits them far to near and the game keeps LDR billboards in
        // submission order, so the first ones are the farthest
        var drop = Math.Min(total - Limit, impostors);
        if (drop > 0)
        {
            var write = ldrStart;
            var skipped = 0;
            for (var read = ldrStart; read < total; read++)
            {
                var billboard = buffer[read];
                if (read < ldrEnd && skipped < drop && IsImpostor(billboard.Material))
                {
                    skipped++;
                    continue;
                }
                buffer[write++] = billboard;
            }
            Array.Clear(buffer, write, total - write);

            counts[LdrBucket] -= drop;
            for (var b = LdrBucket + 1; b < indices.Length; b++)
                indices[b] -= drop;
            __result = Math.Min(Limit, total - drop);
            ldrEnd -= drop;
        }
        var kept = impostors - Math.Max(drop, 0);

        if (early && !onTop && !earlyFailed && kept > 0 && ldrStart + kept <= __result)
        {
            ToFront(buffer, ldrStart, ldrEnd, kept);
            earlyStart = ldrStart;
            earlyCount = kept;
            var a = air;
            behindAir = a == null ? 0 : BehindAirToFront(buffer, ldrStart, kept, a);
        }

        Volatile.Write(ref lastTotal, total);
        Volatile.Write(ref lastImpostors, impostors);

        var elapsed = Stopwatch.GetTimestamp() - start;
        frames++;
        ticks += elapsed;
        peakTicks = Math.Max(peakTicks, elapsed);
        peakTotal = Math.Max(peakTotal, total);
        peakOthers = Math.Max(peakOthers, total - impostors);
        peakImpostors = Math.Max(peakImpostors, impostors);
        if (total > Limit)
            overFrames++;
        if (drop > 0)
        {
            droppedQuads += drop;
            peakDropped = Math.Max(peakDropped, drop);
        }
    }

    // Moves the impostor quads of the LDR bucket to its front, both they and the rest keep
    // their order. Mods draw in the order they were registered, so they usually are there.
    private static void ToFront(MyBillboard[] buffer, int start, int end, int impostors)
    {
        var front = start;
        while (front < end && IsImpostor(buffer[front].Material))
            front++;
        if (front - start == impostors)
            return;

        if (scratch.Length < end - front)
            scratch = new MyBillboard[Math.Max(end - front, scratch.Length * 2)];
        var write = front;
        var others = 0;
        for (var read = front; read < end; read++)
        {
            var billboard = buffer[read];
            if (IsImpostor(billboard.Material))
                buffer[write++] = billboard;
            else
                scratch[others++] = billboard;
        }
        Array.Copy(scratch, 0, buffer, write, others);
        Array.Clear(scratch, 0, others);
    }

    // Moves the quads seen through an atmosphere to the front of the impostor quads, both
    // groups keep their order. Those are farther than the rest on any line of sight, so
    // drawing them first keeps far to near.
    private static int BehindAirToFront(MyBillboard[] buffer, int start, int count, Air a)
    {
        if (scratch.Length < count)
            scratch = new MyBillboard[Math.Max(count, scratch.Length * 2)];
        var write = start;
        var others = 0;
        for (var read = start; read < start + count; read++)
        {
            var billboard = buffer[read];
            if (a.Behind((billboard.Position0 + billboard.Position2) * 0.5))
                buffer[write++] = billboard;
            else
                scratch[others++] = billboard;
        }
        Array.Copy(scratch, 0, buffer, write, others);
        Array.Clear(scratch, 0, others);
        return write - start;
    }

    // Runs on the render thread right before the transparent pass, after the billboards
    // were put into batches: runs of one texture within a bucket. Draws the batches of the
    // impostor quads with the LDR pass's code onto the lit scene and leaves the LDR pass the
    // batches after them. A batch that goes on past the impostors is cut in two.
    private static void DrawEarly(object rc, object depthRead)
    {
        if (earlyCount == 0)
            return;
        var end = earlyStart + earlyCount;
        earlyCount = 0;
        DrawUpTo(rc, depthRead, end);
    }

    // Draws the batches at the front of the LDR bucket up to that billboard
    private static void DrawUpTo(object rc, object depthRead, int end)
    {
        try
        {
            var bucket = bucketBatches.GetValue(LdrBucket);
            var first = (int)bucketStart.GetValue(bucket);
            var count = (int)bucketCount.GetValue(bucket);

            var mine = 0;
            object cut = null;
            var rest = 0;
            for (var i = first; i < first + count; i++)
            {
                var batch = batches[i];
                var offset = (int)batchOffset.GetValue(batch);
                if (offset >= end)
                    break;
                mine++;
                var num = (int)batchNum.GetValue(batch);
                if (offset + num > end)
                {
                    cut = batch;
                    rest = offset + num - end;
                    batchNum.SetValue(batch, end - offset);
                    batches[i] = batch;
                }
            }
            if (mine == 0)
                return;

            SetBucket(bucket, first, mine);
            try
            {
                var target = lbuffer.GetValue(gbufferMain.GetValue(null));
                renderLdr.Invoke(null, new[] { rc, depthRead, target });
            }
            finally
            {
                if (cut == null)
                {
                    SetBucket(bucket, first + mine, count - mine);
                }
                else
                {
                    batchOffset.SetValue(cut, end);
                    batchNum.SetValue(cut, rest);
                    batches[first + mine - 1] = cut;
                    SetBucket(bucket, first + mine - 1, count - mine + 1);
                }
            }
        }
        catch (Exception e)
        {
            earlyFailed = true;
            log.Error(e, "Impostors will draw over thruster flames and transparent LCDs");
        }
    }

    // Runs on the render thread at the start of the transparent pass. With planets that have
    // an atmosphere it keeps the atmosphere for later, with the clouds that go with it.
    private static bool AtmosphereWaits()
    {
        atmosphereWaits = false;
        cloudsWait = false;
        if (replaying || air == null || onTop || earlyFailed)
            return true;
        atmosphereWaits = true;
        return false;
    }

    // The cloud layers of an atmosphere are drawn with it, the rest right after it
    private static bool CloudsWait(uint atmosphereID)
    {
        if (replaying || !atmosphereWaits || atmosphereID != uint.MaxValue)
            return true;
        cloudsWait = true;
        return false;
    }

    // Runs on the render thread once the billboards are in batches: the impostor quads seen
    // through an atmosphere, then the atmosphere and the clouds over them
    private static void DrawBeforeAtmosphere(object rc)
    {
        if (!atmosphereWaits)
            return;
        try
        {
            if (earlyCount > 0 && behindAir > 0)
            {
                var depth = resolvedDepth.GetValue(gbufferMain.GetValue(null));
                DrawUpTo(rc, srvDepth.GetValue(depth), earlyStart + behindAir);
            }
        }
        finally
        {
            DrawAtmosphere(rc);
        }
    }

    private static void DrawAtmosphere(object rc)
    {
        if (!atmosphereWaits)
            return;
        var clouds = cloudsWait;
        atmosphereWaits = false;
        cloudsWait = false;
        replaying = true;
        try
        {
            renderAtmosphere.Invoke(null, new[] { rc });
            if (clouds)
                renderClouds.Invoke(null, new[] { rc, (object)uint.MaxValue });
        }
        catch (Exception e)
        {
            atmosphereFailed = true;
            log.Error(e, "Impostors will draw over the sky and the clouds of an atmosphere");
        }
        finally
        {
            replaying = false;
        }
    }

    private static void SetBucket(object bucket, int start, int count)
    {
        bucketStart.SetValue(bucket, start);
        bucketCount.SetValue(bucket, count);
        bucketBatches.SetValue(bucket, LdrBucket);
    }
}
