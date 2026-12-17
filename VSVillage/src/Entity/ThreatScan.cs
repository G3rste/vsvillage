using System;
using System.Collections.Generic;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;

namespace VsVillage;

// The "entityCodes" list of one task. Same rules as before (path only, trailing * is a prefix),
// but each entity code is compared once and remembered.
public class EntityCodeMatcher
{
    private readonly List<string> patterns;
    private readonly Dictionary<string, bool> known = new Dictionary<string, bool>();

    public EntityCodeMatcher(List<string> patterns)
    {
        this.patterns = patterns;
        ThreatScan.AddPatterns(patterns);
    }

    public bool Matches(Entity e)
    {
        string path = e.Code?.Path ?? "";
        if (known.TryGetValue(path, out bool hit)) return hit;
        return known[path] = AnyMatch(patterns, path);
    }

    internal static bool AnyMatch(IEnumerable<string> patterns, string path)
    {
        foreach (string pattern in patterns)
        {
            if (pattern.EndsWith('*'))
            {
                if (path.AsSpan().StartsWith(pattern.AsSpan(0, pattern.Length - 1), StringComparison.OrdinalIgnoreCase)) return true;
            }
            else if (string.Equals(path, pattern, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }
}

// Every villager used to walk all entities in range several times a second looking for hostiles.
// One short list is kept for everyone instead; each task still applies its own rules to it.
public static class ThreatScan
{
    private const long RefreshMs = 250L;

    private static readonly HashSet<string> patterns = new HashSet<string>();
    private static readonly Dictionary<string, bool> known = new Dictionary<string, bool>();
    private static readonly List<Entity> threats = new List<Entity>();
    private static IWorldAccessor listedWorld;
    private static long listedAtMs;

    public static void AddPatterns(IEnumerable<string> added)
    {
        bool changed = false;
        foreach (string p in added) changed |= patterns.Add(p);
        if (!changed) return;
        known.Clear();
        listedWorld = null;
    }

    // Same selection as World.GetNearestEntity(pos, horRange, vertRange, matches).
    public static Entity Nearest(IWorldAccessor world, Vec3d pos, float horRange, float vertRange, ActionConsumable<Entity> matches)
    {
        Refresh(world);
        Entity best = null;
        double bestSq = double.MaxValue;
        for (int i = 0; i < threats.Count; i++)
        {
            Entity e = threats[i];
            if (e.State == EnumEntityState.Despawned) continue;
            if (!e.Pos.InRangeOf(pos, horRange * horRange, vertRange)) continue;
            double sq = e.Pos.SquareDistanceTo(pos);
            if (sq >= bestSq || !matches(e)) continue;
            bestSq = sq;
            best = e;
        }
        return best;
    }

    private static void Refresh(IWorldAccessor world)
    {
        long now = world.ElapsedMilliseconds;
        if (ReferenceEquals(listedWorld, world) && now - listedAtMs < RefreshMs && now >= listedAtMs) return;
        listedWorld = world;
        listedAtMs = now;
        threats.Clear();
        if (world is not IServerWorldAccessor server) return;

        foreach (KeyValuePair<long, Entity> kvp in server.LoadedEntities)
        {
            string path = kvp.Value?.Code?.Path;
            if (path == null) continue;
            if (!known.TryGetValue(path, out bool hit)) known[path] = hit = EntityCodeMatcher.AnyMatch(patterns, path);
            if (hit) threats.Add(kvp.Value);
        }
    }

    public static void Clear()
    {
        patterns.Clear();
        known.Clear();
        threats.Clear();
        listedWorld = null;
    }
}
