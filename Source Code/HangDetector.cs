using System.Runtime.InteropServices;
using FrooxEngine;

namespace RenderiteRecovery;

internal static class HangDetector
{
    internal const int MinimumLimitSeconds = 15;
    private const int EngineWaitMs = 5_000;
    private const int NoticeMs = 10_000;
    private const int LongestStepMs = 1_000;

    internal static Func<nint, bool> WindowIsHung = IsHungAppWindow;

    private static long _waitingSince;
    private static long _lastCheck;
    private static long _hungMs;
    private static bool _noticed;

    internal static void FrameWaitStarted() => Volatile.Write(ref _waitingSince, Environment.TickCount64);

    internal static void FrameWaitEnded() => Volatile.Write(ref _waitingSince, 0);

    internal static bool ReachedLimit(RenderSystem system, int limitSeconds)
    {
        long now = Environment.TickCount64;
        long step = Math.Clamp(now - _lastCheck, 0, LongestStepMs);
        _lastCheck = now;
        if (limitSeconds <= 0 || !OperatingSystem.IsWindows() || !EngineIsStuck(now) || !WindowIsHung(system.RendererWindowHandle))
        {
            if (_noticed)
                RenderiteRecoveryMod.Msg($"The renderer responds again after {RenderiteRecoveryMod.Seconds(_hungMs / 1000)}.");

            Reset();
            return false;
        }
        _hungMs += step;
        if (_hungMs >= limitSeconds * 1000L)
        {
            Reset();
            return true;
        }
        if (!_noticed && _hungMs >= NoticeMs)
        {
            _noticed = true;
            RenderiteRecoveryMod.Warn($"The renderer is not responding. If this lasts {RenderiteRecoveryMod.Seconds(limitSeconds)} (renderer_hang_seconds), it is stopped and recovered.");
        }
        return false;
    }

    private static bool EngineIsStuck(long now) =>
        Volatile.Read(ref _waitingSince) is long since and not 0 && now - since >= EngineWaitMs;

    private static void Reset()
    {
        _hungMs = 0;
        _noticed = false;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsHungAppWindow(nint window);
}
