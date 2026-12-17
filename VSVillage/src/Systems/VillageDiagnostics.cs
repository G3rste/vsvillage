using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.MathTools;

namespace VsVillage;

// Rolling counters for the pathfinding and traffic systems. Plain fields, no locking: every writer
// runs on the server tick, since EntityBehavior.ThreadSafe is false and BehaviorTaskAI never overrides it.
public static class VillageDiagnostics
{
    public static long SearchesRun;
    public static long SearchesFailed;
    public static long SearchesSkipped;
    public static long SearchIterations;
    public static long SearchIterationsFailed;
    public static int WorstSearchIterations;

    public static long WaypointRoutesAttempted;
    public static long WaypointRoutesServed;
    public static long LegCacheHits;
    public static long LegCacheStale;
    public static long LegResolveFailed;

    public static long TrafficWaits;
    public static long TrafficWaitsExpired;
    public static long TrafficSeniorDetours;
    public static long TrafficAbandons;
    public static int WorstClaimTableSize;

    private static readonly Dictionary<string, long> teleportsBySite = new Dictionary<string, long>();

    private static long resetAtMs;

    // Called from both FindPath exits. Failed searches are tracked apart because they are the
    // expensive ones: a hit returns at the goal, a miss runs the budget out.
    public static void RecordSearch(int iterations, bool found)
    {
        SearchesRun++;
        SearchIterations += iterations;
        if (iterations > WorstSearchIterations) WorstSearchIterations = iterations;
        if (found) return;
        SearchesFailed++;
        SearchIterationsFailed += iterations;
    }

    private const int MaxTrips = 500;
    private const int TripsReported = 3;
    private static readonly Dictionary<(long Entity, BlockPos End), (string Who, int Count, long Nodes)> failedTrips = new();

    // The totals alone never said who was failing to get where.
    public static void RecordFailedTrip(Entity owner, BlockPos end, int nodes)
    {
        var key = (owner?.EntityId ?? 0L, end);
        if (failedTrips.TryGetValue(key, out var trip))
        {
            failedTrips[key] = (trip.Who, trip.Count + 1, trip.Nodes + nodes);
            return;
        }
        if (failedTrips.Count >= MaxTrips) return;
        EntityBehaviorVillager villager = owner?.SidedProperties == null ? null : owner.GetBehavior<EntityBehaviorVillager>();
        string who = owner == null ? "waypoint graph" : owner.Code?.Path + " " + owner.EntityId;
        if (villager != null && string.IsNullOrEmpty(villager.VillageId)) who += " (no village)";
        failedTrips[(key.Item1, end.Copy())] = (who, 1, nodes);
    }

    private static void AppendFailedTrips(StringBuilder sb)
    {
        if (failedTrips.Count == 0) return;
        sb.Append(" Costliest failed trips:");
        foreach (var trip in failedTrips.OrderByDescending(t => t.Value.Nodes).Take(TripsReported))
            sb.Append(' ').Append(trip.Value.Who).Append(" to ").Append(trip.Key.End).Append(" x").Append(trip.Value.Count)
              .Append(" = ").Append(trip.Value.Nodes).Append(" nodes;");
    }

    // A villager that cannot reach one target used to write the same line every few seconds.
    private const long WarnIntervalMs = 60_000L;
    private static readonly Dictionary<(long, string), long> lastWarnedMs = new Dictionary<(long, string), long>();

    public static void WarnLimited(Entity entity, string site, string message)
    {
        long now = entity.World.ElapsedMilliseconds;
        var key = (entity.EntityId, site);
        if (lastWarnedMs.TryGetValue(key, out long last) && now - last < WarnIntervalMs) return;
        if (lastWarnedMs.Count > 2000) lastWarnedMs.Clear();
        lastWarnedMs[key] = now;
        entity.World.Logger.Warning(message);
    }

    public static void RecordTeleport(string site)
    {
        teleportsBySite.TryGetValue(site, out long n);
        teleportsBySite[site] = n + 1;
    }

    public static void RecordClaimTableSize(int size)
    {
        if (size > WorstClaimTableSize) WorstClaimTableSize = size;
    }

    public static void Reset(long nowMs)
    {
        SearchesRun = 0;
        SearchesFailed = 0;
        SearchesSkipped = 0;
        SearchIterations = 0;
        SearchIterationsFailed = 0;
        WorstSearchIterations = 0;
        WaypointRoutesAttempted = 0;
        WaypointRoutesServed = 0;
        LegCacheHits = 0;
        LegCacheStale = 0;
        LegResolveFailed = 0;
        TrafficWaits = 0;
        TrafficWaitsExpired = 0;
        TrafficSeniorDetours = 0;
        TrafficAbandons = 0;
        WorstClaimTableSize = 0;
        teleportsBySite.Clear();
        failedTrips.Clear();
        lastWarnedMs.Clear();
        resetAtMs = nowMs;
    }

    public static bool AnythingHappened => SearchesRun > 0 || TrafficWaits > 0 || teleportsBySite.Count > 0;

    public static string Report(long nowMs, int claimTableSize)
    {
        long windowMs = nowMs - resetAtMs;
        double windowSec = windowMs > 0 ? windowMs / 1000.0 : 1.0;

        StringBuilder sb = new StringBuilder();
        sb.Append("[VsVillage] diag over ").Append((int)windowSec).Append("s: ");

        sb.Append("A* ").Append(SearchesRun).Append(" run (")
          .Append(SearchesFailed).Append(" failed, ").Append(SearchesSkipped).Append(" repeats skipped), ")
          .Append(SearchIterations).Append(" nodes total, ")
          .Append(SearchIterationsFailed).Append(" of them on failures, worst ")
          .Append(WorstSearchIterations).Append(". ");

        sb.Append("Rate ").Append((SearchesRun / windowSec).ToString("0.0")).Append(" searches/s, ")
          .Append((SearchIterations / windowSec).ToString("0")).Append(" nodes/s. ");

        sb.Append("Waypoint routes ").Append(WaypointRoutesServed).Append('/').Append(WaypointRoutesAttempted)
          .Append(" served, legs ").Append(LegCacheHits).Append(" cached / ")
          .Append(LegCacheStale).Append(" stale / ").Append(LegResolveFailed).Append(" unsolvable. ");

        sb.Append("Traffic ").Append(TrafficWaits).Append(" waits, ")
          .Append(TrafficWaitsExpired).Append(" timed out, ")
          .Append(TrafficSeniorDetours).Append(" senior detours, ")
          .Append(TrafficAbandons).Append(" abandons, claims now ").Append(claimTableSize)
          .Append(" peak ").Append(WorstClaimTableSize).Append(". ");

        if (teleportsBySite.Count == 0)
        {
            sb.Append("No teleports.");
        }
        else
        {
            sb.Append("Teleports:");
            foreach (KeyValuePair<string, long> kvp in teleportsBySite)
                sb.Append(' ').Append(kvp.Key).Append('=').Append(kvp.Value);
        }

        AppendFailedTrips(sb);
        return sb.ToString();
    }

    // A share alone flags a village that barely searches at all.
    private const long UnhealthyNodesPerSec = 2_500L;

    private static bool WastingSearches(long nowMs) => SearchesRun >= 20
        && SearchIterationsFailed * 2 > SearchIterations
        && SearchIterationsFailed * 1000L > UnhealthyNodesPerSec * Math.Max(1L, nowMs - resetAtMs);

    // Most of the budget going into searches that found nothing is the exact failure this system
    // was built to remove, and a wait that times out means the traffic rules did not resolve.
    public static bool LooksUnhealthy(long nowMs) =>
        WastingSearches(nowMs)
        || (TrafficWaitsExpired > 0 && TrafficWaitsExpired * 20 > TrafficWaits);

    // Plain-language line first so the log is readable without knowing what any counter means.
    public static string Verdict(long nowMs)
    {
        if (SearchesRun == 0) return "idle, no pathfinding this window.";
        if (TrafficWaitsExpired > 0 && TrafficWaitsExpired * 20 > TrafficWaits)
            return "PROBLEM: " + TrafficWaitsExpired + " of " + TrafficWaits + " waits timed out - traffic is not clearing.";
        if (WastingSearches(nowMs))
            return "PROBLEM: most search effort went into paths that do not exist.";
        return "healthy.";
    }

    // Everything a test session needs lands in the log on its own; nobody has to run a command.
    // Unhealthy windows go out at Warning so they stand out from the routine lines.
    public static void RegisterAutoDump(ICoreAPI api, int intervalMs)
    {
        Reset(api.World.ElapsedMilliseconds);
        api.World.RegisterGameTickListener(delegate
        {
            long now = api.World.ElapsedMilliseconds;
            if (AnythingHappened)
            {
                string line = Verdict(now) + " " + Report(now, VillageTraffic.ClaimCount);
                if (LooksUnhealthy(now)) api.Logger.Warning(line);
                else api.Logger.Notification(line);
            }
            Reset(now);
        }, intervalMs);
    }
}
