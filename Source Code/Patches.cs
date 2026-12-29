using System.Reflection;
using FrooxEngine;
using HarmonyLib;
using Renderite.Shared;

namespace RenderiteRecovery;

[HarmonyPatch]
internal static class MeshBufferFreePatch
{
    private static readonly MethodInfo? FreeMeshBuffer = AccessTools.Method(typeof(Mesh), "FreeMeshBuffer");
    private static readonly FieldInfo? MeshBufferField = AccessTools.Field(typeof(Mesh), "meshBuffer");
    private static readonly Lazy<(MethodInfo Method, FieldInfo Owner)?> Found = new(Find);
    private static int _failures;

    internal static bool Active { get; set; }

    internal static MeshBuffer? BufferOf(Mesh mesh) => MeshBufferField?.GetValue(mesh) as MeshBuffer;

    private static (MethodInfo Method, FieldInfo Owner)? Find()
    {
        if (FreeMeshBuffer is null || MeshBufferField is null)
            return null;

        var callers = new List<MethodInfo>();
        foreach (Type nested in typeof(Mesh).GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic))
        {
            foreach (MethodInfo method in nested.GetMethods(BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public
                | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
            {
                try
                {
                    if (PatchProcessor.ReadMethodBody(method).Any(pair => Equals(pair.Value, FreeMeshBuffer)))
                        callers.Add(method);
                }
                catch (Exception) { }
            }
        }
        if (callers.Count != 1 || callers[0].IsStatic)
            return null;

        FieldInfo? owner = callers[0].DeclaringType!.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
            .SingleOrDefault(field => field.FieldType == typeof(Mesh));
        return owner is null ? null : (callers[0], owner);
    }

    private static bool Prepare()
    {
        if (Found.Value is not null)
            return true;

        RenderiteRecoveryMod.Warn("Could not find where the engine frees a loaded mesh's shared memory, so mesh data is copied into the journal when it is sent.");
        return false;
    }

    private static MethodBase TargetMethod() => Found.Value!.Value.Method;

    private static void Prefix(object __instance)
    {
        try
        {
            if (Found.Value?.Owner.GetValue(__instance) is Mesh mesh)
                RecoveryCoordinator.MeshBufferFreeing(mesh);
        }
        catch (Exception ex)
        {
            if (Interlocked.Increment(ref _failures) <= 5)
                RenderiteRecoveryMod.Warn($"Could not save a mesh before the engine freed it: {ex.Message}");
        }
    }
}

[HarmonyPatch(typeof(RenderiteMessagingHost), nameof(RenderiteMessagingHost.SendCommand))]
internal static class SendCommandPatch
{
    private static bool Prefix(RendererCommand command, bool isBackground)
    {
        JournalTelemetry.Probe probe = JournalTelemetry.Begin();
        try { return Send(command, isBackground); }
        finally { JournalTelemetry.End(probe, command); }
    }

    private static Exception? Finalizer(Exception? __exception, RendererCommand command) =>
        __exception is not null && RecoveryCoordinator.AbsorbsSendFailure(command, __exception) ? null : __exception;

    private static bool Send(RendererCommand command, bool isBackground)
    {
        using var measure = ResourceMetrics.MeasureCommand(ResourceMetrics.Area.Recording);
        bool counted = RecoveryCoordinator.EnterEngineSend();
        try { return Decide(command, isBackground); }
        finally
        {
            if (counted)
                RecoveryCoordinator.ExitEngineSend();
        }
    }

    private static bool Decide(RendererCommand command, bool isBackground)
    {
        if (RecoveryCoordinator.BlockQuarantined(command))
            return false;

        if (command is MaterialPropertyIdRequest request)
            PropertyIdMap.RequestSent(request);
        else if (command is FreeSharedMemoryView freed)
            PayloadArchiver.ForgetManager(freed.bufferId);

        if (RecoveryCoordinator.HoldMaterialBatch(command))
            return false;

        if (RecoveryCoordinator.TryDefer(command, isBackground))
            return false;

        RecoveryCoordinator.Record(command, isBackground);
        if (!RecoveryCoordinator.AllowOutbound)
        {
            InFlightRequests.Sent(command);
            return false;
        }
        RecoveryCoordinator.PrepareOutbound(command);
        return true;
    }
}

[HarmonyPatch(typeof(RenderSystem), nameof(RenderSystem.WaitForFrameBegin))]
internal static class WaitForFramePatch
{
    private static bool Prefix(RenderSystem __instance, ref FrameStartData? __result)
    {
        using (ResourceMetrics.Measure(ResourceMetrics.Area.EngineHooks))
        {
            ResourceMetrics.CountFrame();
            ResourceMetrics.Tick();
            RecoveryCoordinator.Observe(__instance);
            RecoveryCoordinator.ResumeOnEngineThread(__instance);
            RecoveryCoordinator.DeliverQuarantineReplies(__instance);
            RecoveryCoordinator.CompleteHeldMaterialBatches(__instance);
            TestCrashHotkey.Poll(__instance);
        }
        DashPanel.Poll();
        JournalTelemetry.Poll();
        if (!RecoveryCoordinator.RenderingSuspended)
        {
            HangDetector.FrameWaitStarted();
            return true;
        }
        __result = null;
        Thread.Sleep(16);
        return false;
    }

    private static void Finalizer() => HangDetector.FrameWaitEnded();
}

[HarmonyPatch(typeof(FrameFinalizeHandler), nameof(FrameFinalizeHandler.FrameFinalized))]
internal static class FrameFinalizedPatch
{
    private static void Prefix(FrameFinalizeHandler __instance) => StaleFrameResults.FinishAfterFailure(__instance);
}

[HarmonyPatch(typeof(ReflectionProbeSH2Manager), "HandleResults")]
internal static class SH2HandleResultsPatch
{
    private static void Prefix(ReflectionProbeSH2Manager __instance) =>
        StaleFrameResults.PostponeUnansweredSH2(__instance, __instance.RenderSystem);
}

[HarmonyPatch(typeof(MaterialUpdateManager), nameof(MaterialUpdateManager.ProcessUpdate))]
internal static class MaterialProcessUpdatePatch
{
    private static void Prefix(MaterialUpdateManager __instance) => MaterialRefresh.EnterProcessUpdate(__instance.World);

    private static Exception? Finalizer(Exception? __exception)
    {
        MaterialRefresh.ExitProcessUpdate();
        return __exception;
    }
}

[HarmonyPatch(typeof(RenderSystem), nameof(RenderSystem.SubmitFrame))]
internal static class SubmitFramePatch
{
    private static bool Prefix(RenderSystem __instance)
    {
        RecoveryCoordinator.Observe(__instance);
        return !RecoveryCoordinator.RenderingSuspended;
    }
}

[HarmonyPatch(typeof(RenderManager), "ComputeRenderUpdate")]
internal static class ComputeRenderUpdatePatch
{
    private static bool Prefix(RenderManager __instance)
    {
        if (RecoveryCoordinator.RenderingSuspended)
            return false;

        using var measure = ResourceMetrics.Measure(ResourceMetrics.Area.EngineHooks);
        RenderStateResync.EnsureCurrent(__instance);
        return true;
    }
}

[HarmonyPatch(typeof(RenderSystem), "HandleFailure")]
internal static class HandleFailurePatch
{
    private static bool Prefix(RenderSystem __instance, Exception exception)
    {
        if (RecoveryCoordinator.Request(__instance, exception.Message))
            return false;

        return !RecoveryCoordinator.CloseAfterUnrecoveredFailure(__instance, exception);
    }
}

[HarmonyPatch(typeof(RenderSystem), "HandleCommand")]
internal static class ShutdownRequestPatch
{
    private static bool Prefix(RenderSystem __instance, RendererCommand command) =>
        command is not RendererShutdownRequest || WindowCloseRequests.Handle(__instance);
}

[HarmonyPatch(typeof(RenderSystem), "HandleCommand")]
internal static class PropertyIdPatch
{
    private static void Prefix(RendererCommand command)
    {
        using var measure = ResourceMetrics.MeasureCommand(ResourceMetrics.Area.EngineHooks);
        if (command is MaterialPropertyIdResult result)
            PropertyIdMap.EngineReceived(result);

        InFlightRequests.Answered(command);
    }
}

[HarmonyPatch(typeof(RenderSystem), "HandleCommand")]
internal static class ReplyFailurePatch
{
    private static Exception? Finalizer(Exception? __exception, RendererCommand command) =>
        __exception is not null && RecoveryCoordinator.AbsorbsReplyFailure(command, __exception) ? null : __exception;
}
