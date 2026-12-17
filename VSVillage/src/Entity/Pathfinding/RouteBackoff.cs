using System;
using Vintagestory.API.MathTools;

namespace VsVillage;

// Growing wait after a failed route: 2, 4, 8, then 15 seconds. A block change nearby ends it early.
public class RouteBackoff
{
    public const int DefaultCapMs = 15_000;
    public const int UrgentCapMs = 2_500;

    private const int FirstDelayMs = 2_000;
    private const int MaxEarlyReleaseMs = 8_000;
    private const long ForgetAfterMs = 60_000L;

    private int failures;
    private int earlyReleases;
    private long failedAtMs;
    private bool waiting;

    public long FailedAtMs => failedAtMs;

    private int Delay(int capMs) => Math.Min(FirstDelayMs << Math.Clamp(failures - 1, 0, 3), capMs);

    public void Fail(long nowMs, int capMs = DefaultCapMs)
    {
        // Several failures inside one wait are the same failure seen twice.
        if (waiting && nowMs - failedAtMs < Delay(capMs)) return;
        if (failures > 0 && nowMs - failedAtMs > ForgetAfterMs) Reset();
        failures++;
        failedAtMs = nowMs;
        waiting = true;
    }

    public void Reset()
    {
        failures = 0;
        earlyReleases = 0;
        waiting = false;
    }

    public bool Waiting(long nowMs, BlockPos near, BlockPos alsoNear = null, int capMs = DefaultCapMs)
    {
        if (!waiting) return false;
        if (nowMs - failedAtMs >= Delay(capMs)) return false;

        // Each early release that fails again raises the next one, so a player building in the
        // village all day cannot keep a hopeless search running every two seconds.
        if (nowMs - failedAtMs < Math.Min(FirstDelayMs << Math.Min(earlyReleases, 2), MaxEarlyReleaseMs)) return true;
        if (!RouteMemory.ChangedSince(failedAtMs, near, alsoNear)) return true;

        earlyReleases++;
        waiting = false;
        return false;
    }
}
