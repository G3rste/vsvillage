using System;
using System.Collections.Generic;
using Vintagestory.API.MathTools;

namespace VsVillage;

// What a block-by-block search found, kept until a player changes blocks nearby or ten minutes
// pass. Users still check each spot before using it.
public class ScanCache
{
    private const long MaxAgeMs = 600_000L;
    // The first scan may run while the area is still loading.
    private const long FirstAgeMs = 60_000L;
    private const int ChangeRange = 96;

    private BlockPos centre;
    private long scannedAtMs;
    private int scans;

    public List<BlockPos> Spots { get; private set; } = new List<BlockPos>();

    public bool Fresh(long nowMs, BlockPos around, int tolerance = 0)
    {
        return centre != null && centre.dimension == around.dimension
            && Math.Abs(centre.X - around.X) <= tolerance && Math.Abs(centre.Z - around.Z) <= tolerance
            && Math.Abs(centre.Y - around.Y) <= Math.Min(tolerance, 1)
            && nowMs - scannedAtMs < (scans > 1 ? MaxAgeMs : FirstAgeMs)
            && !RouteMemory.ChangedNear(scannedAtMs, centre, ChangeRange);
    }

    public List<BlockPos> Restart(long nowMs, BlockPos around)
    {
        centre = around.Copy();
        scannedAtMs = nowMs;
        scans++;
        return Spots = new List<BlockPos>();
    }
}
