using System.IO;
using Sandbox.Game.Entities;
using Sandbox.Game.EntityComponents.Renders;
using VRage.FileSystem;
using VRageRender.Voxels;

namespace ImpostorsClientProbe;

// Recreate a voxel's render objects under the same entity id during its first mesh load.
internal static class VoxelReload
{
    private static MyRenderComponentVoxelMap render;
    private static int tick;
    private static int restoreTick;

    public static void Update(int currentTick)
    {
        tick = currentTick;
        if (restoreTick != 0 && tick >= restoreTick)
        {
            restoreTick = 0;
            render.AddRenderObjects();
            render = null;
            File.WriteAllText(Path.Combine(MyFileSystem.UserDataPath, "voxel-reloaded"), "");
            return;
        }

        if (render != null)
            return;

        var request = Path.Combine(MyFileSystem.UserDataPath, "reload-voxel-render");
        if (
            !File.Exists(request)
            || !long.TryParse(File.ReadAllText(request), out var entityId)
            || MyEntities.GetEntityById(entityId)?.Render
                is not MyRenderComponentVoxelMap { Clipmap: { } clipmap } voxelRender
            || voxelRender.ClipmapId == uint.MaxValue
        )
            return;

        File.Delete(request);
        render = voxelRender;
        clipmap.Loaded += Reload;
    }

    private static void Reload(IMyLodController clipmap)
    {
        clipmap.Loaded -= Reload;
        render.RemoveRenderObjects();
        // Let at least one renderer readiness check see that this clipmap went away.
        restoreTick = tick + 20;
    }
}
