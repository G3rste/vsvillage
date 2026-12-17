using System;
using System.Collections.Generic;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.MathTools;

namespace VsVillage;

// Cheap recovery steps every task must exhaust before it resorts to a teleport.
// Shared so the sleep and storm tasks get the same ladder as AiTaskGotoAndInteract.
public static class VillagerRecovery
{
    private struct RouteStep
    {
        public BlockPos Pos;
        public bool IsDoor;
    }

    private class CachedRoute
    {
        public List<RouteStep> Steps;
        public long StoredAtMs;
    }

    // A route the villager previously solved. A trip that ends past the A* search
    // budget then has a proven way back instead of a warp home.
    private static readonly Dictionary<long, CachedRoute> walkedRoutes = new();

    // Short hops are never worth caching; the direct solve always finds them again.
    private const int RouteCacheMinLength = 12;
    private const int RouteCacheMaxEntries = 256;
    private const long RouteCacheTtlMs = 600_000L;

    // No connector is solved for a replay, so both endpoints must match the actual trip.
    private const double RouteStartToleranceSq = 0.64;

    // Stable per villager, 0 to 5 seconds. Entity ids are near-sequential, hence the mixing.
    public static long StaggerMs(Entity entity) => (long)((((ulong)entity.EntityId * 11400714819323198485UL) >> 32) % 5000UL);

    public static bool HasCachedRoute(long entityId) => walkedRoutes.ContainsKey(entityId);

    public static void Clear() => walkedRoutes.Clear();

    public static void ForgetRoute(long entityId) => walkedRoutes.Remove(entityId);

    public static void RememberRoute(EntityAgent entity, List<VillagerPathNode> path)
    {
        if (entity == null || path == null || path.Count < RouteCacheMinLength) return;

        List<RouteStep> steps = new(path.Count);
        for (int i = 0; i < path.Count; i++)
        {
            VillagerPathNode node = path[i];
            if (node?.BlockPos == null) return;
            steps.Add(new RouteStep { Pos = node.BlockPos.Copy(), IsDoor = node.IsDoor });
        }

        long now = entity.World.ElapsedMilliseconds;
        walkedRoutes[entity.EntityId] = new CachedRoute { Steps = steps, StoredAtMs = now };
        if (walkedRoutes.Count > RouteCacheMaxEntries) EvictStale(now);
    }

    // Villagers despawn without notice, so the cache is trimmed by age rather than by lifecycle.
    private static void EvictStale(long now)
    {
        List<long> stale = new();
        foreach (KeyValuePair<long, CachedRoute> kvp in walkedRoutes)
        {
            if (now - kvp.Value.StoredAtMs > RouteCacheTtlMs) stale.Add(kvp.Key);
        }
        for (int i = 0; i < stale.Count; i++) walkedRoutes.Remove(stale[i]);
    }

    // Replays the outbound route reversed. Only valid when the villager is still standing at the
    // far end and the destination is where that route began, which is the "walk back" case alone.
    public static bool TryCachedReturnRoute(EntityAgent entity, BlockPos destination, out List<VillagerPathNode> path)
    {
        path = null;
        if (entity == null || destination == null) return false;
        if (!walkedRoutes.TryGetValue(entity.EntityId, out CachedRoute cached)) return false;

        List<RouteStep> steps = cached.Steps;
        if (steps == null || steps.Count == 0) { walkedRoutes.Remove(entity.EntityId); return false; }

        if (entity.World.ElapsedMilliseconds - cached.StoredAtMs > RouteCacheTtlMs)
        {
            walkedRoutes.Remove(entity.EntityId);
            return false;
        }

        BlockPos origin = steps[0].Pos;
        BlockPos farEnd = steps[steps.Count - 1].Pos;
        if (origin.dimension != destination.dimension) return false;
        if (farEnd.dimension != entity.Pos.Dimension) return false;
        if (!origin.Equals(destination)) return false;

        // Without this the villager could have been moved since, and replaying from a node it is
        // nowhere near just walks it into whatever sits between.
        double ex = entity.Pos.X - (farEnd.X + 0.5);
        double ez = entity.Pos.Z - (farEnd.Z + 0.5);
        if (ex * ex + ez * ez > RouteStartToleranceSq || Math.Abs(entity.Pos.Y - farEnd.Y) > 1.0) return false;

        // Walking down a two-block ledge does not prove it can be climbed in reverse.
        for (int i = steps.Count - 1; i > 0; i--)
        {
            if (steps[i - 1].Pos.Y - steps[i].Pos.Y > VillagerAStarNew.stepHeight) return false;
        }

        List<VillagerPathNode> reversed = new(steps.Count);
        for (int i = steps.Count - 1; i >= 0; i--)
        {
            reversed.Add(new VillagerPathNode(steps[i].Pos.Copy(), destination, steps[i].IsDoor));
        }

        walkedRoutes.Remove(entity.EntityId);
        path = reversed;
        return true;
    }

    // Hard cap so we don't leg-A* across half the map just to reach a distant waypoint.
    private const int MaxWaypointSeekRadius = 40;

    // Both ends are bounded by MaxWaypointSeekRadius and graph edges by connectionRange, so nothing
    // here needs the 12000 a cross-village search does. Matches BuildWaypointGraph's own depth.
    private const int LegSearchDepth = 3000;

    private const long LegRetryCooldownMs = 30_000L;

    private const int EntryCandidates = 3;

    // HPA*-style fallback: route via the village waypoint graph. The waypoint-to-waypoint hops come
    // from legs stored on the graph; only the two stubs onto and off the network cost a search.
    // Returns null when no complete route exists; the caller owns all task state.
    public static List<VillagerPathNode> TryWaypointPath(EntityAgent entity, VillagerAStarNew pathfinder, BlockPos startPos, BlockPos endPos, int failureCapMs = RouteBackoff.DefaultCapMs)
    {
        if (entity == null || pathfinder == null || startPos == null || endPos == null) return null;

        Village village = entity.GetBehavior<EntityBehaviorVillager>()?.Village;
        if (village == null || village.WaypointGraph == null || village.WaypointGraph.Count < 2) return null;

        // The single nearest node is often one a wall away, or the same node for both ends. Trying a
        // few keeps one bad entry point from failing a trip the network could otherwise serve.
        List<BlockPos> startCandidates = village.FindNearestGraphNodes(startPos, EntryCandidates);
        List<BlockPos> endCandidates = village.FindNearestGraphNodes(endPos, EntryCandidates);
        if (startCandidates.Count == 0 || endCandidates.Count == 0) return null;

        List<VillageWaypoint> seq = null;
        foreach (BlockPos sc in startCandidates)
        {
            if (sc.ManhattanDistance(startPos) > MaxWaypointSeekRadius) continue;
            if (!village.WaypointGraph.TryGetValue(sc, out VillageWaypoint swp)) continue;
            foreach (BlockPos ec in endCandidates)
            {
                if (ec.Equals(sc)) continue;
                if (ec.ManhattanDistance(endPos) > MaxWaypointSeekRadius) continue;
                if (!village.WaypointGraph.TryGetValue(ec, out VillageWaypoint ewp)) continue;
                // Some anchors sit on top of furniture no search can climb onto.
                if (!pathfinder.CanBeReached(sc)) break;
                if (!pathfinder.CanBeReached(ec)) continue;

                List<VillageWaypoint> candidate = swp.FindPath(ewp, village.WaypointGraph.Count);
                if (candidate == null || candidate.Count < 2) continue;
                if (!candidate[candidate.Count - 1].Equals(ewp)) continue;

                seq = candidate;
                break;
            }
            if (seq != null) break;
        }
        if (seq == null) return null;

        VillageDiagnostics.WaypointRoutesAttempted++;
        List<VillagerPathNode> combined = new();
        pathfinder.blockAccessor.Begin();
        try
        {
            pathfinder.SetEntityCollisionBox(entity);

            List<VillagerPathNode> firstLeg = pathfinder.FindPath(startPos, seq[0].Pos, LegSearchDepth, failureCapMs);
            if (firstLeg == null || firstLeg.Count == 0) return null;
            AppendLeg(combined, firstLeg);

            for (int i = 1; i < seq.Count; i++)
            {
                List<VillagerPathNode> hop = HopBetween(entity, pathfinder, seq[i - 1], seq[i], endPos);
                if (hop == null) return null;
                AppendLeg(combined, hop);
            }

            List<VillagerPathNode> finalLeg = pathfinder.FindPath(seq[seq.Count - 1].Pos, endPos, LegSearchDepth, failureCapMs);
            if (finalLeg == null || finalLeg.Count == 0) return null;
            AppendLeg(combined, finalLeg);
        }
        finally { pathfinder.blockAccessor.Commit(); }

        if (combined.Count == 0) return null;
        VillageDiagnostics.WaypointRoutesServed++;
        return combined;
    }

    // Stored legs go stale when the world changes under them, so each is checked before use and
    // re-solved once when broken.
    private static List<VillagerPathNode> HopBetween(EntityAgent entity, VillagerAStarNew pathfinder, VillageWaypoint from, VillageWaypoint to, BlockPos target)
    {
        List<WaypointLegStep> stored = from.GetLeg(to);
        if (stored != null && LegStillWalkable(pathfinder.blockAccessor, stored))
        {
            VillageDiagnostics.LegCacheHits++;
            return Hydrate(stored, target);
        }

        VillageDiagnostics.LegCacheStale++;
        long now = entity.World.ElapsedMilliseconds;
        if (from.LegFailedAtMs.TryGetValue(to, out long failedAt) && now - failedAt < LegRetryCooldownMs) return null;

        List<VillagerPathNode> solved = pathfinder.FindPath(from.Pos, to.Pos, LegSearchDepth);
        if (solved == null || solved.Count == 0)
        {
            VillageDiagnostics.LegResolveFailed++;
            from.LegFailedAtMs[to] = now;
            return null;
        }

        List<WaypointLegStep> fresh = VillageWaypoint.ToLeg(solved);
        if (fresh != null) from.SetLeg(to, fresh);
        return solved;
    }

    // Has to match what traversable() accepts, not just "is the cell empty": a cell with collision
    // is still walkable when it can be stepped onto, which is what every slab and stair is.
    private static bool LegStillWalkable(ICachingBlockAccessor ba, List<WaypointLegStep> leg)
    {
        for (int i = 0; i < leg.Count; i++)
        {
            if (leg[i].IsDoor) continue;
            BlockPos pos = leg[i].Pos;
            Block at = ba.GetBlock(pos);
            if (at == null) return false;

            Cuboidf[] boxes = at.GetCollisionBoxes(ba, pos);
            if (boxes == null || boxes.Length == 0) continue;

            float top = 0f;
            for (int b = 0; b < boxes.Length; b++)
            {
                if (boxes[b].Y2 > top) top = boxes[b].Y2;
            }
            if (top > VillagerAStarNew.stepHeight) return false;
        }
        return true;
    }

    // Copied out: one stored leg is shared by every villager in the village, so handing the same
    // BlockPos objects to a live path would let one villager's bookkeeping reach into the graph.
    private static List<VillagerPathNode> Hydrate(List<WaypointLegStep> leg, BlockPos target)
    {
        List<VillagerPathNode> nodes = new(leg.Count);
        for (int i = 0; i < leg.Count; i++)
        {
            nodes.Add(new VillagerPathNode(leg[i].Pos.Copy(), target, leg[i].IsDoor));
        }
        return nodes;
    }

    // Skip leg start nodes except the first so seams don't duplicate the waypoint cell.
    private static void AppendLeg(List<VillagerPathNode> combined, List<VillagerPathNode> leg)
    {
        int from = combined.Count == 0 ? 0 : 1;
        for (int i = from; i < leg.Count; i++) combined.Add(leg[i]);
    }

    // Samples the straight line between two points at half-block steps and rejects it if any
    // body-height cell is solid. Teleport nudges are straight lines and otherwise punch walls.
    public static bool PathIsClear(EntityAgent entity, Vec3d from, Vec3d to)
    {
        if (entity == null || from == null || to == null) return false;

        IBlockAccessor ba = entity.World.BlockAccessor;
        double distance = Math.Sqrt(from.SquareDistanceTo(to));
        int steps = Math.Max(2, (int)Math.Ceiling(distance * 2));
        BlockPos probe = new(entity.Pos.Dimension);

        for (int i = 1; i <= steps; i++)
        {
            double t = i / (double)steps;
            probe.Set((int)Math.Floor(from.X + (to.X - from.X) * t),
                      (int)Math.Floor(from.Y + (to.Y - from.Y) * t),
                      (int)Math.Floor(from.Z + (to.Z - from.Z) * t));
            if (!CellPassable(ba, probe) || !CellPassable(ba, probe.UpCopy())) return false;
        }
        return true;
    }

    public static bool CellPassable(IBlockAccessor ba, BlockPos pos)
    {
        Block block = ba.GetBlock(pos);
        return block?.CollisionBoxes == null || block.CollisionBoxes.Length == 0;
    }
}
