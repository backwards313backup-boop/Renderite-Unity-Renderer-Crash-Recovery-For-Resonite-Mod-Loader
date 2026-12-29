using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using FrooxEngine;
using HarmonyLib;
using Renderite.Shared;

namespace RenderiteRecovery;

internal static class Compatibility
{
    internal const string TestedEngineVersion = "2026.12.24.1224";
    internal const string TestedSharedVersion = "1.5.0.0";

    internal static int MissingAtStartup { get; private set; }

    internal sealed record Result(IReadOnlyList<string> MissingRequired, IReadOnlyList<string> MissingOptional, IReadOnlyList<string> MissingHelpers)
    {
        internal bool CanRun => MissingRequired.Count == 0;
        internal bool ExitButtonAvailable => MissingOptional.Count == 0;
    }

    internal static Result Check()
    {
        var required = new List<string>();
        var optional = new List<string>();
        var helpers = new List<string>();

        Method(required, typeof(RenderiteMessagingHost), "SendCommand");
        Method(required, typeof(RenderSystem), "WaitForFrameBegin");
        Method(required, typeof(RenderSystem), "SubmitFrame");
        Method(required, typeof(RenderSystem), "HandleFailure");
        Method(required, typeof(RenderSystem), "HandleCommand");
        Method(required, typeof(RenderManager), "ComputeRenderUpdate");

        Field(required, typeof(RenderSystem), "_messagingHost");
        Field(required, typeof(RenderSystem), "_sharedMemory");
        Field(required, typeof(RenderSystem), "_actualHeadOutputDevice");
        Field(required, typeof(RenderSystem), "_frameStartEvent");
        Method(required, typeof(RenderSystem), "AllocateBlock");
        Setter(required, typeof(RenderSystem), nameof(RenderSystem.RendererProcess));
        Setter(required, typeof(RenderSystem), nameof(RenderSystem.State));
        Field(required, typeof(RenderiteMessagingHost), "_primary");
        Field(required, typeof(RenderiteMessagingHost), "_background");
        if (AccessTools.Field(typeof(SharedMemoryManager), "_managers")?.FieldType != typeof(List<SharedMemoryBlockManager>))
            required.Add("SharedMemoryManager._managers");

        Field(required, typeof(RenderManager), "_stagedRenderSpaceUpdate");
        Field(required, typeof(RenderTransformManager), "_renderableSlots");
        Field(required, typeof(RenderTransformManager), "_renderableSlotsToAddOrRemove");
        Setter(required, typeof(RenderTransformManager), "EstimatedAdditionCount");
        Setter(required, typeof(Slot), "RenderTransformIndex");
        Setter(required, typeof(RenderableComponent), "RenderableIndex");
        Field(required, typeof(RenderableComponentManager<,>), "renderables");
        Method(required, typeof(RenderableComponentManager<,>), "RenderableCleared");
        Method(required, typeof(RenderableComponentManager<,>), "RenderableAddedOrRemoved");
        Method(required, typeof(ReflectionProbe), "MarkChangesRender");
        Field(required, typeof(ReflectionProbeSH2Manager), "_scheduledTasks");
        Method(required, typeof(ReflectionProbeSH2Manager), "HandleResults");

        Method(required, typeof(MaterialUpdateManager), "ProcessUpdate");
        Field(required, typeof(RenderMaterialManager), "Materials");
        Field(required, typeof(RenderMaterialManager), "PropertyBlocks");
        Field(required, typeof(RenderAssetManager<>), "_assetsById");
        Field(required, typeof(RenderAssetManager<>), "_lock");
        Method(required, typeof(MaterialProviderBase<>), "AssetCreated");
        Method(required, typeof(MaterialProviderBase<>), "UpdateAsset");
        Property(required, typeof(MaterialProviderBase<>), "Asset");
        Property(required, typeof(Asset), "Owner");

        Method(optional, typeof(ExitScreen), "OnStart");
        Property(optional, typeof(RadiantDashScreen), "ScreenCanvas");

        Method(helpers, typeof(Mesh), "FreeMeshBuffer");
        Field(helpers, typeof(Mesh), "meshBuffer");
        Field(helpers, typeof(SharedMemoryBlockManager), "blocks");
        Property(helpers, typeof(SharedMemoryManager), "Lock");
        Field(helpers, typeof(MessagingManager), "_lock");
        Field(helpers, typeof(MessagingManager), "receiverThread");
        Collect(helpers, "texture readbacks", OrphanedReadbacks.MissingMembers);
        Collect(helpers, "reflection probe bakes", OrphanedProbeRenders.MissingMembers);
        Collect(helpers, "frame results", StaleFrameResults.MissingMembers);
        Collect(helpers, "the mod's own references", () => UnresolvedReferences(typeof(Compatibility).Assembly));
        MissingAtStartup = helpers.Count;
        return new Result(required, optional, helpers);
    }

    private static void Collect(List<string> missing, string what, Func<IEnumerable<string>> check)
    {
        try { missing.AddRange(check()); }
        catch (Exception ex) { missing.Add($"{what} ({ex.GetBaseException().Message})"); }
    }

    internal static unsafe List<string> UnresolvedReferences(Assembly assembly)
    {
        var missing = new SortedSet<string>(StringComparer.Ordinal);
        if (!assembly.TryGetRawMetadata(out byte* blob, out int length))
            return [];

        var reader = new MetadataReader(blob, length);
        Module module = assembly.ManifestModule;
        foreach (TypeReferenceHandle handle in reader.TypeReferences)
        {
            if (IsGone(() => module.ResolveType(MetadataTokens.GetToken(handle))))
                missing.Add(TypeName(reader, handle));
        }
        foreach (MemberReferenceHandle handle in reader.MemberReferences)
        {
            MemberReference member = reader.GetMemberReference(handle);
            string owner = member.Parent.Kind == HandleKind.TypeReference ? TypeName(reader, (TypeReferenceHandle)member.Parent) : "";
            if (!missing.Contains(owner) && IsGone(() => module.ResolveMember(MetadataTokens.GetToken(handle))))
                missing.Add(owner.Length > 0 ? $"{owner}.{reader.GetString(member.Name)}" : reader.GetString(member.Name));
        }
        return missing.ToList();
    }

    private static string TypeName(MetadataReader reader, TypeReferenceHandle handle)
    {
        TypeReference type = reader.GetTypeReference(handle);
        string space = reader.GetString(type.Namespace);
        string name = reader.GetString(type.Name);
        return space.Length > 0 ? $"{space}.{name}" : name;
    }

    private static bool IsGone(Action resolve)
    {
        try
        {
            resolve();
            return false;
        }
        catch (Exception ex) { return ex is TypeLoadException or MissingMemberException or FileNotFoundException; }
    }

    internal static void LogVersions()
    {
        string engine = typeof(Engine).Assembly.GetName().Version?.ToString() ?? "unknown";
        string shared = typeof(RendererCommand).Assembly.GetName().Version?.ToString() ?? "unknown";
        if (engine != TestedEngineVersion || shared != TestedSharedVersion)
            RenderiteRecoveryMod.Warn($"Running on FrooxEngine {engine} / Renderite.Shared {shared}, but this version was tested with {TestedEngineVersion} / {TestedSharedVersion}. The required members are present, but renderer behavior may have changed.");
    }

    private static void Method(List<string> missing, Type type, string name)
    {
        if (AccessTools.Method(type, name) is null)
            missing.Add($"{type.Name}.{name}()");
    }

    private static void Field(List<string> missing, Type type, string name)
    {
        if (AccessTools.Field(type, name) is null)
            missing.Add($"{type.Name}.{name}");
    }

    private static void Property(List<string> missing, Type type, string name)
    {
        if (AccessTools.Property(type, name) is null)
            missing.Add($"{type.Name}.{name}");
    }

    private static void Setter(List<string> missing, Type type, string name)
    {
        if (AccessTools.Property(type, name)?.GetSetMethod(true) is null)
            missing.Add($"{type.Name}.{name} (setter)");
    }
}
