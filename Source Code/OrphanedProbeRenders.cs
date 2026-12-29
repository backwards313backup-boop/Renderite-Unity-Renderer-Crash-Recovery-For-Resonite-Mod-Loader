using System.Collections;
using System.Reflection;
using Elements.Assets;
using FrooxEngine;
using HarmonyLib;
using Renderite.Shared;

namespace RenderiteRecovery;

internal static class OrphanedProbeRenders
{
    private static readonly FieldInfo? TasksField = AccessTools.DeclaredField(typeof(ReflectionProbeRenderTaskManager), "_tasks");
    private static readonly FieldInfo? UnsentField = AccessTools.DeclaredField(typeof(ReflectionProbesManager), "_renderTasksToSubmit");

    internal static IEnumerable<string> MissingMembers()
    {
        if (TasksField is null)
            yield return "ReflectionProbeRenderTaskManager._tasks";

        if (UnsentField is null)
            yield return "ReflectionProbesManager._renderTasksToSubmit";
    }

    internal static void Fail(RenderSystem system, Action<RendererCommand> forward)
    {
        if (UnsentField is null || system.ReflectionProbeRenderManager is not { } manager
            || TasksField?.GetValue(manager) is not Dictionary<int, ReflectionProbeRenderHandler> tasks)
            return;

        var unsent = new HashSet<ReflectionProbeRenderHandler>(ReferenceEqualityComparer.Instance);
        foreach (World world in system.Engine.WorldManager.Worlds)
        {
            if (world.Render?.ReflectionProbes is { } probes && UnsentField.GetValue(probes) is IEnumerable waiting)
                unsent.UnionWith(waiting.Cast<ReflectionProbeRenderHandler>());
        }
        List<int> lost;
        lock (tasks)
        {
            lost = tasks.Where(pair => !unsent.Contains(pair.Value) && pair.Value.completionSource is TaskCompletionSource<BitmapCube> { Task.IsCompleted: false })
                .Select(pair => pair.Key).ToList();
        }
        int failed = 0;
        foreach (int taskId in lost)
        {
            try
            {
                forward(new ReflectionProbeRenderResult { renderTaskId = taskId, success = false });
                failed++;
            }
            catch (Exception ex)
            {
                RenderiteRecoveryMod.Warn($"Could not answer reflection probe bake {taskId}: {ex.Message}");
            }
        }
        if (failed > 0)
            RenderiteRecoveryMod.Msg($"Answered {failed} reflection probe bakes the old renderer never finished as failed, so they do not wait forever.");
    }
}
