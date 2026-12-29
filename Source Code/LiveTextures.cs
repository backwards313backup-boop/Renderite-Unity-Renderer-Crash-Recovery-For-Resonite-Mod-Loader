using System.Collections.Concurrent;
using FrooxEngine;
using HarmonyLib;
using Renderite.Shared;

namespace RenderiteRecovery;

internal static class LiveTextures
{
    private static readonly ConcurrentDictionary<(int BufferId, int Offset), (string Family, int AssetId)> Blocks = new();
    private static int _failures;

    internal static bool Active { get; set; }

    internal static bool SeesFrees()
    {
        var key = (-1, 0);
        var manager = new SharedMemoryBlockManager(new SharedMemoryManager($"RenderiteRecovery{Environment.ProcessId}", _ => { }), key.Item1, 4096);
        try
        {
            Blocks[key] = ("Test", 0);
            manager.TryClaimBlock<byte>(16)!.Dispose();
            return !Blocks.TryRemove(key, out _);
        }
        finally { manager.Dispose(); }
    }

    internal static bool Holds(PayloadArchiver.Buffer buffer, RendererCommand command) =>
        Blocks.TryGetValue((buffer.Id, buffer.Offset), out (string Family, int AssetId) holder) && holder == HolderOf(command);

    internal static bool Track(RendererCommand command, RenderSystem system, out SharedMemoryBufferDescriptor<byte> data)
    {
        data = default;
        if (!Active || HolderOf(command) is not (string, int) holder)
            return false;

        object? kept;
        switch (command)
        {
            case SetTexture2DData { startMipLevel: 0 } upload:
                data = upload.data;
                kept = system.Texture2Ds?.TryGet(upload.assetId)?.Data?.Buffer;
                break;
            case SetCubemapData { startMipLevel: 0 } upload:
                data = upload.data;
                kept = system.Cubemaps?.TryGet(upload.assetId)?.Data?.Buffer;
                break;
            case SetTexture3DData upload:
                data = upload.data;
                kept = system.Texture3Ds?.TryGet(upload.assetId)?.Data?.Buffer;
                break;
            default:
                return false;
        }
        if (data.length <= 0 || kept is not SharedMemoryBlockLease { Manager: { } manager } lease || manager.Id != data.bufferId
            || lease.BlockBytesStart != data.offset || lease.BlockBytesSize != data.length)
            return false;

        return Blocks.GetOrAdd((data.bufferId, data.offset), holder) == holder;
    }

    internal static void Freeing(SharedMemoryBlockManager manager, SharedMemoryBlockLease block)
    {
        var key = (manager.Id, block.BlockBytesStart);
        if (!Blocks.TryGetValue(key, out (string Family, int AssetId) holder))
            return;

        try
        {
            using var measure = ResourceMetrics.Measure(ResourceMetrics.Area.Recording);
            RecoveryCoordinator.TextureBufferFreeing(holder.Family, holder.AssetId, manager.Id, block);
        }
        catch (Exception ex)
        {
            if (Interlocked.Increment(ref _failures) <= 5)
                RenderiteRecoveryMod.Warn($"Could not save {holder.Family} {holder.AssetId} before the engine freed it: {ex.Message}");
        }
        Blocks.TryRemove(key, out _);
    }

    private static (string Family, int AssetId)? HolderOf(RendererCommand command) => command switch
    {
        SetTexture2DData value => ("Texture2D", value.assetId),
        SetCubemapData value => ("Cubemap", value.assetId),
        SetTexture3DData value => ("Texture3D", value.assetId),
        _ => null
    };
}

[HarmonyPatch(typeof(SharedMemoryBlockManager), "FreeBlock")]
internal static class BlockFreePatch
{
    private static void Prefix(SharedMemoryBlockManager __instance, SharedMemoryBlockLease __0) => LiveTextures.Freeing(__instance, __0);
}
