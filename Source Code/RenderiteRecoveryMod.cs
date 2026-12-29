using HarmonyLib;
using ResoniteModLoader;

namespace RenderiteRecovery;

public sealed class RenderiteRecoveryMod : ResoniteMod
{
    internal const string ModVersion = "3.0.0";

    public override string Name => "Renderite Recovery";
    public override string Author => "backwards";
    public override string Version => ModVersion;
    public override string Link => "https://github.com/backwards313backup-boop/Renderite-Unity-Renderer-Crash-Recovery-For-Resonite-Mod-Loader";

    internal static readonly Harmony Harmony = new("local.renderite-recovery");

    private static readonly HashSet<Type> OptionalPatches = [typeof(ExitScreenButton), typeof(MeshBufferFreePatch), typeof(FrameFinalizedPatch), typeof(ReplyFailurePatch), typeof(BlockFreePatch)];

    internal static string Seconds(long value) => value == 1 ? "1 second" : $"{value} seconds";

    internal static void Msg(string message)
    {
        WriteRecoveryLog(message);
        ResoniteMod.Msg(message);
    }

    internal static void Warn(string message)
    {
        WriteRecoveryLog("WARN: " + message);
        ResoniteMod.Warn(message);
    }

    internal static void Error(string message)
    {
        WriteRecoveryLog("ERROR: " + message);
        ResoniteMod.Error(message);
    }

    private static void WriteRecoveryLog(string message) => RecoveryLog.Write(message);

    public override void DefineConfiguration(ModConfigurationDefinitionBuilder builder)
    {
        builder.Version(new Version(1, 0, 0));
        foreach (ModConfigurationKey key in Settings.Keys)
            builder.Key(key);
    }

    public override void OnEngineInit()
    {
        GarbageCollection.Start();
        ThreadCpu.Start();
        Settings.Initialize(GetConfiguration(), this);
        Compatibility.Result compatibility = Compatibility.Check();
        if (!compatibility.CanRun)
        {
            Error("Disabled: this Resonite build is missing engine members the mod depends on. Missing: " + string.Join(", ", compatibility.MissingRequired));
            return;
        }
        Compatibility.LogVersions();
        if (compatibility.MissingHelpers.Count > 0)
            Error("This Resonite build changed parts of the engine the mod uses. Recovery still runs, but the steps that need them are left out. Look for a newer version of the mod. Missing: " + string.Join(", ", compatibility.MissingHelpers));

        foreach (Type type in typeof(RenderiteRecoveryMod).Assembly.GetTypes())
        {
            if (type.GetCustomAttributes(typeof(HarmonyPatch), false).Length == 0)
                continue;

            if (type == typeof(ExitScreenButton) && !compatibility.ExitButtonAvailable)
            {
                Warn("The Force Exit button is unavailable on this build (missing: " + string.Join(", ", compatibility.MissingOptional) + "). Recovery still works.");
                continue;
            }
            try
            {
                bool patched = Harmony.CreateClassProcessor(type).Patch() is { Count: > 0 };
                if (type == typeof(MeshBufferFreePatch))
                    MeshBufferFreePatch.Active = patched;
                else if (type == typeof(BlockFreePatch))
                {
                    LiveTextures.Active = patched && LiveTextures.SeesFrees();
                    if (!LiveTextures.Active)
                        Warn("The engine's memory cannot be watched on this build, so animated textures are copied on every upload. Recovery still works.");
                }
            }
            catch (Exception ex) when (OptionalPatches.Contains(type))
            {
                Warn($"{type.Name} does not fit this Resonite build, so it is left out. Recovery still works: {ex.GetBaseException().Message}");
            }
            catch (Exception ex)
            {
                Harmony.UnpatchAll(Harmony.Id);
                Error($"Disabled: {type.Name} does not fit this Resonite build: {ex}");
                return;
            }
        }
        RecoveryCoordinator.Start();
        Msg($"Loaded. Renderer recovery journal and process monitor are active. Press {TestCrashHotkey.Description} in the renderer window to test recovery.");
    }
}
