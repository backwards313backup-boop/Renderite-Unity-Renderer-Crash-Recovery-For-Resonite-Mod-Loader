using System.Collections;
using System.Reflection;
using FrooxEngine;
using HarmonyLib;
using Renderite.Shared;

namespace RenderiteRecovery;

internal static class OrphanedReadbacks
{
    private static readonly PropertyInfo? ManagerProperty = AccessTools.Property(typeof(RenderSystem), "TextureReadbackManager");
    private static readonly FieldInfo? PendingField = ManagerField("_pendingTasks");
    private static readonly FieldInfo? UnsentField = ManagerField("_readbackTasks");
    private static readonly FieldInfo? LockField = ManagerField("_lock");

    internal static IEnumerable<string> MissingMembers()
    {
        if (ManagerProperty is null)
            yield return "RenderSystem.TextureReadbackManager";
        else if (PendingField is null || UnsentField is null || LockField is null)
            yield return "TextureReadbackManager._pendingTasks, _readbackTasks or _lock";
    }

    internal static void Fail(RenderSystem system, Action<RendererCommand> forward)
    {
        if (ManagerProperty?.GetValue(system) is not { } manager || UnsentField is null
            || PendingField?.GetValue(manager) is not IDictionary pending || LockField?.GetValue(manager) is not { } gate)
            return;

        List<int> lost;
        lock (gate)
        {
            var unsent = new HashSet<int>();
            foreach (TextureReadbackTask task in (IEnumerable)UnsentField.GetValue(manager)!)
                unsent.Add(task.readbackTaskId);

            lost = pending.Keys.Cast<int>().Where(taskId => !unsent.Contains(taskId)).ToList();
        }
        int failed = 0;
        foreach (int taskId in lost)
        {
            try
            {
                forward(new TextureReadbackResult { readbackTaskId = taskId, success = false });
                failed++;
            }
            catch (Exception ex)
            {
                RenderiteRecoveryMod.Warn($"Could not answer texture readback {taskId}: {ex.Message}");
            }
        }
        if (failed > 0)
            RenderiteRecoveryMod.Msg($"Answered {failed} texture readbacks the old renderer never finished as failed, so cameras, video recording and color samplers can ask again.");
    }

    private static FieldInfo? ManagerField(string name) =>
        ManagerProperty is null ? null : AccessTools.DeclaredField(ManagerProperty.PropertyType, name);
}
