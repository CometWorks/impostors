using System.Collections.Generic;
using Impostors;
using Sandbox.Game.Entities;
using Sandbox.Game.EntityComponents.Renders;
using Sandbox.Game.World;
using Sandbox.ModAPI;
using VRage.Game.Entity;
using VRage.Voxels.Clipmap;
using VRageRender.Voxels;

namespace ClientPlugin;

// The clipmap's Loaded event fires on the update thread after the first meshing pass.
// With a subscriber the game shows that pass's cells at once instead of fading them in.
public static class VoxelReadiness
{
    private static readonly Dictionary<IMyLodController, (long EntityId, uint RenderId)> tracked =
        new();
    private static readonly List<IMyLodController> gone = new();
    private static MySession session;
    private static int tick;

    public static void Update()
    {
        if (MySession.Static != session)
        {
            foreach (var clipmap in tracked.Keys)
                clipmap.Loaded -= OnLoaded;
            tracked.Clear();
            session = MySession.Static;
        }
        if (session == null || MyAPIGateway.Session == null || ++tick % 10 != 0)
            return;

        // A voxel can get a new clipmap without losing its entity id.
        foreach (var entry in tracked)
        {
            if (IsCurrent(entry.Key, entry.Value))
                continue;
            entry.Key.Loaded -= OnLoaded;
            gone.Add(entry.Key);
        }
        foreach (var clipmap in gone)
            tracked.Remove(clipmap);
        gone.Clear();

        foreach (var voxel in session.VoxelMaps.Instances)
        {
            var render = DrawableVoxel(voxel);
            if (render == null || tracked.ContainsKey(render.Clipmap))
                continue;
            tracked.Add(render.Clipmap, (voxel.EntityId, render.ClipmapId));
            render.Clipmap.Loaded += OnLoaded;
        }
    }

    private static MyRenderComponentVoxelMap DrawableVoxel(MyEntity entity)
    {
        if (
            entity is MyVoxelMap { Closed: false, InScene: true }
            && entity.Render is MyRenderComponentVoxelMap { Clipmap: { } clipmap } render
            && render.ClipmapId != uint.MaxValue
            && !(clipmap is MyVoxelClipmap { IsUnloaded: true })
        )
            return render;
        return null;
    }

    private static bool IsCurrent(IMyLodController clipmap, (long EntityId, uint RenderId) voxel)
    {
        var current = DrawableVoxel(MyEntities.GetEntityById(voxel.EntityId));
        return current != null && current.Clipmap == clipmap && current.ClipmapId == voxel.RenderId;
    }

    private static void OnLoaded(IMyLodController clipmap)
    {
        clipmap.Loaded -= OnLoaded;
        if (!tracked.TryGetValue(clipmap, out var voxel))
            return;
        // An unloading clipmap can also fire Loaded.
        if (IsCurrent(clipmap, voxel))
            MyAPIGateway.Utilities.SendModMessage(
                ImpostorRenderer.VoxelLoadedMessage,
                voxel.EntityId
            );
        else
            tracked.Remove(clipmap);
    }
}
