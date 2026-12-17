using System;
using System.Collections.Generic;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.Datastructures;
using Vintagestory.API.MathTools;
using Vintagestory.GameContent;

namespace VsVillage;

// Anglers leave their workstation in the morning, sit on a fishingspot block (or, failing that,
// any shoreline inside the village boundary) and fish until their morning window ends.
// They then walk back to the workstation so the regular work-idle task can take over.
public class AiTaskVillagerAnglerFish : AiTaskBase, IVillagerTask
{
    private enum Phase
    {
        GoToFishingSpot,
        Fishing,
        GoHome
    }

    private const double ArrivalDistanceSq = 0.64;
    private const string SitAnimationCode = "sitedgefish";
    private const int ExplicitSpotSearchRadius = 30;
    private const long UnreachableSpotCooldownMs = 120_000L;
    private const int LongRouteThresholdSq = 24 * 24;
    private const int InitialSearchDepth = 6000;
    private const int RepathSearchDepth = 3000;

    private readonly float moveSpeed;
    private readonly int pathfindNodes;
    private readonly int villageBoundaryPadding;
    private readonly long spotCacheMs;
    private readonly VillagerAStarNew pathfinder;

    private Phase phase;
    private BlockPos workstationPos;
    private BlockPos fishingSpotBlock;
    private Vec3d returnSpotPos;
    private float fishingYaw;
    private Vec3d targetPos;
    private List<VillagerPathNode> currentPath;
    private int currentPathIndex;
    private bool stuck;
    private Vec3d lastPosition;
    private long stuckCheckTime;
    private int timesStuck;
    private long lastRepathTime;
    private long lastCompletedDay = long.MinValue;
    private FishingSpot cachedSpot;
    private long cacheExpiresMs = -1L;
    private long lastFailureLogMs = -1L;
    private string lastFailureReason;
    private readonly RouteBackoff routeBackoff = new RouteBackoff();
    private long nextSpotValidationMs;
    private bool isFallbackSpot;
    private static readonly Dictionary<BlockPos, long> ReservedSpots = new Dictionary<BlockPos, long>();
    private readonly Dictionary<BlockPos, long> unreachableSpotsUntil = new Dictionary<BlockPos, long>();

    public AiTaskVillagerAnglerFish(EntityAgent entity, JsonObject taskConfig, JsonObject aiConfig)
        : base(entity, taskConfig, aiConfig)
    {
        moveSpeed = taskConfig["movespeed"].AsFloat(0.08f);
        pathfindNodes = taskConfig["pathfindNodes"].AsInt(9000);
        villageBoundaryPadding = taskConfig["villageBoundaryPadding"].AsInt(2);
        spotCacheMs = taskConfig["spotCacheSeconds"].AsInt(120) * 1000L;
        pathfinder = VillagerAStarNew.For(entity);
    }

    public bool CanEverRun => IsAngler();

    public override bool ShouldExecute()
    {
        if (!IsAngler()) return false;
        if (!IntervalUtil.matchesCurrentTime(duringDayTimeFrames, entity.World)) return false;
        if (routeBackoff.Waiting(entity.World.ElapsedMilliseconds, entity.Pos.AsBlockPos)) return false;

        long currentDay = (long)Math.Floor(entity.World.Calendar.TotalDays);
        if (currentDay == lastCompletedDay) return false;

        EntityBehaviorVillager behavior = entity.GetBehavior<EntityBehaviorVillager>();
        Village village = behavior?.Village;
        workstationPos = behavior?.Workstation;
        if (village == null || workstationPos == null)
        {
            LogFailure("missing village or workstation");
            return false;
        }

        FishingSpot spot = GetCachedFishingSpot(village);
        if (spot == null)
        {
            LogFailure("no fishingspot block or fishable shoreline found for workstation " + workstationPos);
            return false;
        }

        fishingSpotBlock = spot.StandPos;
        fishingYaw = spot.FacingYaw;
        returnSpotPos = FindWorkstationStandingPos(workstationPos);
        if (returnSpotPos == null)
        {
            LogFailure("could not resolve a return spot for workstation " + workstationPos);
            return false;
        }

        if (IsReservedByOther(fishingSpotBlock))
        {
            cachedSpot = null;
            cacheExpiresMs = -1L;
            LogFailure("fishing spot already reserved by another angler");
            return false;
        }

        targetPos = spot.SitPos.Clone();
        lastFailureReason = null;
        return true;
    }

    public override void StartExecute()
    {
        base.StartExecute();
        // Not in ShouldExecute: a trip vetoed afterwards (someone talking to them) never reaches FinishExecute.
        ReserveSpot(fishingSpotBlock);
        phase = Phase.GoToFishingSpot;
        StopFishingAnimation();
        BuildPathToTarget(targetPos);

        // Never keep a bad cached target. If the chosen fishing spot can't be pathed to,
        // invalidate cache now so the next ShouldExecute performs a fresh search.
        if (stuck || currentPath == null || currentPath.Count == 0)
        {
            cachedSpot = null;
            cacheExpiresMs = -1L;
            return;
        }

        if (!stuck && HasReachedTarget())
        {
            BeginFishing();
        }
    }

    public override bool ContinueExecute(float dt)
    {
        if (phase == Phase.GoToFishingSpot)
        {
            if (!IntervalUtil.matchesCurrentTime(duringDayTimeFrames, entity.World))
            {
                BeginGoHome();
                return true;
            }
            if (!ContinuePathing()) return false;
            if (HasReachedTarget())
            {
                BeginFishing();
            }
            return true;
        }

        if (phase == Phase.Fishing)
        {
            if (!IntervalUtil.matchesCurrentTime(duringDayTimeFrames, entity.World))
            {
                BeginGoHome();
                return true;
            }

            // A push, another task, or a removed platform must not leave a fishing pose on a road.
            if (!HasReachedTarget())
            {
                StopFishingAnimation();
                phase = Phase.GoToFishingSpot;
                BuildPathToTarget(targetPos);
                return !stuck;
            }
            long now = entity.World.ElapsedMilliseconds;
            if (now >= nextSpotValidationMs)
            {
                nextSpotValidationMs = now + 1000;
                IBlockAccessor ba = entity.World.BlockAccessor;
                bool valid = fishingSpotBlock != null && (isFallbackSpot
                    ? IsStandableSpot(fishingSpotBlock, ba) && FishingSpotHasWaterEdge(fishingSpotBlock, ba)
                    : IsUsableExplicitFishingSpot(fishingSpotBlock, ba));
                if (!valid)
                {
                    StopFishingAnimation();
                    FailRoute();
                    return false;
                }
            }
            entity.Controls.WalkVector.Set(0.0, 0.0, 0.0);
            entity.Controls.StopAllMovement();
            entity.Pos.Motion.Set(0.0, 0.0, 0.0);
            entity.Pos.Yaw = fishingYaw;
            EnsureFishingAnimation();
            return true;
        }

        if (phase == Phase.GoHome)
        {
            if (!ContinuePathing()) return false;
            if (HasReachedTarget())
            {
                lastCompletedDay = (long)Math.Floor(entity.World.Calendar.TotalDays);
                return false;
            }
            return true;
        }

        return false;
    }

    public override void FinishExecute(bool cancelled)
    {
        UnreserveSpot(fishingSpotBlock);
        base.FinishExecute(cancelled);
        entity.Controls.WalkVector.Set(0.0, 0.0, 0.0);
        entity.Controls.StopAllMovement();
        entity.Pos.Motion.Set(0.0, 0.0, 0.0);
        if (animMeta != null) entity.AnimManager.StopAnimation(animMeta.Code);
        StopFishingAnimation();
        DoorPathHelper.CloseOpenDoorsAlongPath(entity, currentPath);
        currentPath = null;
        currentPathIndex = 0;
        targetPos = null;
        lastPosition = null;
        timesStuck = 0;
        stuck = false;
    }

    private FishingSpot GetCachedFishingSpot(Village village)
    {
        long now = entity.World.ElapsedMilliseconds;
        if (now < cacheExpiresMs)
        {
            // Cache MISSES too. The scan is village.Radius squared times 7 block reads and runs on
            // every ShouldExecute tick, so an angler with no reachable spot was pinning the server.
            if (cachedSpot == null) return null;
            bool stillValid = isFallbackSpot
                ? cachedSpot.IsStillValid(village, villageBoundaryPadding)
                    && IsStandableSpot(cachedSpot.StandPos, entity.World.BlockAccessor)
                    && FishingSpotHasWaterEdge(cachedSpot.StandPos, entity.World.BlockAccessor)
                : IsUsableExplicitFishingSpot(cachedSpot.StandPos, entity.World.BlockAccessor);
            if (stillValid && !IsTemporarilyUnreachable(cachedSpot.StandPos, now)
                && !IsSpotOccupied(cachedSpot.StandPos, isFallbackSpot) && !IsReservedByOther(cachedSpot.StandPos))
                return cachedSpot;
        }

        cachedSpot = FindNearestFishingSpot(village);
        if (cachedSpot == null)
        {
            // Shoreline fallback only when there is a real body of water. A placed fishingspot
            // block bypasses the volume check so small docked ponds still work.
            if (VillagerHireRequirementChecker.HasValidFishableWaterNearby(workstationPos, entity.Api))
            {
                cachedSpot = FindWaterEdgeFishingSpot(village);
            }
            isFallbackSpot = cachedSpot != null;
        }
        else
        {
            isFallbackSpot = false;
        }
        cacheExpiresMs = now + spotCacheMs;
        return cachedSpot;
    }

    private FishingSpot FindNearestFishingSpot(Village village)
    {
        IBlockAccessor ba = entity.World.BlockAccessor;
        BlockPos best = null;
        double bestSq = double.MaxValue;
        BlockPos tmp = new BlockPos(workstationPos.dimension);
        long now = entity.World.ElapsedMilliseconds;

        // Match the hiring rule: a player-placed spot belongs to this angler when it is within
        // 30 blocks of the assigned workstation and has water beside or directly below its edge.
        if (!explicitScan.Fresh(now, workstationPos))
        {
            List<BlockPos> found = explicitScan.Restart(now, workstationPos);
            for (int dx = -ExplicitSpotSearchRadius; dx <= ExplicitSpotSearchRadius; dx++)
            for (int dz = -ExplicitSpotSearchRadius; dz <= ExplicitSpotSearchRadius; dz++)
            {
                if (dx * dx + dz * dz > ExplicitSpotSearchRadius * ExplicitSpotSearchRadius) continue;
                for (int dy = -3; dy <= 3; dy++)
                {
                    tmp.Set(workstationPos.X + dx, workstationPos.Y + dy, workstationPos.Z + dz);
                    if (IsFishingSpotBlock(tmp, ba)) found.Add(tmp.Copy());
                }
            }
        }

        foreach (BlockPos spot in explicitScan.Spots)
        {
            double dsq = DistSqToWork(spot);
            if (dsq >= bestSq || !IsUsableExplicitFishingSpot(spot, ba)) continue;
            if (IsSpotOccupied(spot, fallback: false)) continue;
            if (IsReservedByOther(spot)) continue;
            if (IsTemporarilyUnreachable(spot, now)) continue;
            bestSq = dsq;
            best = spot;
        }

        if (best == null) return null;

        Vec3d sitPos = best.ToVec3d().Add(0.5, FishingPlatformHeight(best, ba), 0.5);
        float yaw = GetYawFromFishingSpotBlock(best, ba);
        return new FishingSpot(best, sitPos, yaw);
    }

    private static double FishingPlatformHeight(BlockPos pos, IBlockAccessor ba)
    {
        double top = 0;
        Cuboidf[] boxes = ba.GetBlock(pos).GetCollisionBoxes(ba, pos);
        if (boxes != null)
            foreach (Cuboidf box in boxes) top = Math.Max(top, box.Y2);
        return top;
    }

    private static bool IsUsableExplicitFishingSpot(BlockPos pos, IBlockAccessor ba)
    {
        return IsFishingSpotBlock(pos, ba) && FishingSpotHasWaterEdge(pos, ba);
    }

    private static bool IsFishingSpotBlock(BlockPos pos, IBlockAccessor ba)
        => ba.GetBlock(pos)?.Code?.Path?.Contains("fishingspot") == true;

    private readonly ScanCache explicitScan = new ScanCache();
    private readonly ScanCache shoreScan = new ScanCache();

    private double DistSqToWork(BlockPos pos)
    {
        int dx = pos.X - workstationPos.X, dy = pos.Y - workstationPos.Y, dz = pos.Z - workstationPos.Z;
        return dx * dx + dy * dy + dz * dz;
    }

    private static bool FishingSpotHasWaterEdge(BlockPos spotPos, IBlockAccessor ba)
    {
        BlockPos probe = new BlockPos(spotPos.dimension);
        foreach (BlockFacing facing in BlockFacing.HORIZONTALS)
        {
            probe.Set(spotPos.X + facing.Normali.X, spotPos.Y, spotPos.Z + facing.Normali.Z);
            if (IsWaterAtAnyLayer(ba, probe)) return true;
            probe.Set(spotPos.X + facing.Normali.X, spotPos.Y - 1, spotPos.Z + facing.Normali.Z);
            if (IsWaterAtAnyLayer(ba, probe)) return true;
        }
        return false;
    }

    // Fallback: no fishingspot block placed. Find solid ground adjacent to water inside the
    // village boundary; the angler stands at the water's edge and fishes there.
    private FishingSpot FindWaterEdgeFishingSpot(Village village)
    {
        IBlockAccessor ba = entity.World.BlockAccessor;
        // Hiring searches water within 70 blocks of the workstation; village size must not multiply this scan.
        const int searchRadius = 70;
        long now = entity.World.ElapsedMilliseconds;
        BlockPos bestStandPos = null;
        double bestSq = double.MaxValue;

        if (!shoreScan.Fresh(now, workstationPos))
        {
            List<BlockPos> found = shoreScan.Restart(now, workstationPos);
            HashSet<BlockPos> seen = new HashSet<BlockPos>();
            BlockPos tmp = new BlockPos(workstationPos.dimension);
            for (int dx = -searchRadius; dx <= searchRadius; dx++)
            for (int dz = -searchRadius; dz <= searchRadius; dz++)
            {
                if (dx * dx + dz * dz > searchRadius * searchRadius) continue;
                for (int dy = -3; dy <= 3; dy++)
                {
                    tmp.Set(workstationPos.X + dx, workstationPos.Y + dy, workstationPos.Z + dz);
                    if (!IsWaterAtAnyLayer(ba, tmp)) continue;
                    foreach (BlockFacing facing in BlockFacing.HORIZONTALS)
                    {
                        BlockPos edge = tmp.AddCopy(facing);
                        if (!seen.Contains(edge) && IsStandableSpot(edge, ba) && seen.Add(edge)) found.Add(edge);
                    }
                }
            }
        }

        foreach (BlockPos edge in shoreScan.Spots)
        {
            double dsq = DistSqToWork(edge);
            if (dsq >= bestSq || !IsWithinVillageBoundary(edge, village)) continue;
            if (!IsStandableSpot(edge, ba) || !FishingSpotHasWaterEdge(edge, ba)) continue;
            if (IsSpotOccupied(edge, fallback: true)) continue;
            if (IsReservedByOther(edge)) continue;
            if (IsTemporarilyUnreachable(edge, now)) continue;
            bestSq = dsq;
            bestStandPos = edge;
        }

        if (bestStandPos == null) return null;

        Vec3d sitPos = bestStandPos.ToVec3d().Add(0.5, 0.0, 0.5);
        float yaw = GetYawFromFishingSpotBlock(bestStandPos, ba);
        return new FishingSpot(bestStandPos, sitPos, yaw);
    }

    private bool IsWithinVillageBoundary(BlockPos pos, Village village)
    {
        int allowedRadius = Math.Max(4, village.Radius - villageBoundaryPadding);
        int dx = pos.X - village.Pos.X;
        int dz = pos.Z - village.Pos.Z;
        return dx * dx + dz * dz <= allowedRadius * allowedRadius;
    }

    // Face the angler toward adjacent water. Same-Y water wins over Y-1 water so corner spots
    // orient toward open lake instead of a stepped-down edge. Both block layers probed: lake
    // water lives in the fluid layer and can be hidden by a non-empty solid layer.
    private static float GetYawFromFishingSpotBlock(BlockPos pos, IBlockAccessor ba)
    {
        BlockPos probe = new BlockPos(pos.dimension);

        foreach (BlockFacing facing in BlockFacing.HORIZONTALS)
        {
            probe.Set(pos.X + facing.Normali.X, pos.Y, pos.Z + facing.Normali.Z);
            if (IsWaterAtAnyLayer(ba, probe)) return YawForFacing(facing);
        }

        foreach (BlockFacing facing in BlockFacing.HORIZONTALS)
        {
            probe.Set(pos.X + facing.Normali.X, pos.Y - 1, pos.Z + facing.Normali.Z);
            if (IsWaterAtAnyLayer(ba, probe)) return YawForFacing(facing);
        }

        return 0f;
    }

    private static bool IsWaterAtAnyLayer(IBlockAccessor ba, BlockPos pos)
    {
        if (IsAnyWaterFamily(ba.GetBlock(pos, BlockLayersAccess.Solid))) return true;
        if (IsAnyWaterFamily(ba.GetBlock(pos, BlockLayersAccess.Fluid))) return true;
        return false;
    }

    // Yaw is offset +PI/2+PI from bare Atan2(dx,dz) because the sitedgefish pose splays sideways;
    // values were corrected against in-game testing (Sakura 2026-05-09). If a test shows the
    // angler facing 180 degrees from the water, swap NORTH/SOUTH and EAST/WEST signs.
    private static float YawForFacing(BlockFacing facing)
    {
        if (facing == BlockFacing.NORTH) return 0f;
        if (facing == BlockFacing.SOUTH) return (float)Math.PI;
        if (facing == BlockFacing.EAST)  return (float)(Math.PI / 2);
        if (facing == BlockFacing.WEST)  return (float)(-Math.PI / 2);
        return 0f;
    }

    private static bool IsAnyWaterFamily(Block block)
    {
        string path = block?.Code?.Path;
        if (path == null) return false;
        return path.StartsWith("water-", StringComparison.OrdinalIgnoreCase)
            || path.StartsWith("saltwater-", StringComparison.OrdinalIgnoreCase);
    }

    private Vec3d FindWorkstationStandingPos(BlockPos wsPos)
    {
        Vec3d workstationCenter = wsPos.ToVec3d().Add(0.25, 0.0, 0.25);
        IBlockAccessor blockAccessor = entity.World.BlockAccessor;
        Block block = blockAccessor.GetBlock(wsPos);
        BlockFacing blockFacing = BlockFacing.NORTH;

        if (block?.Variant != null)
        {
            if (block.Variant.TryGetValue("side", out string side))
            {
                blockFacing = BlockFacing.FromCode(side) ?? BlockFacing.NORTH;
            }
            else if (block.Variant.TryGetValue("facing", out string facing))
            {
                blockFacing = BlockFacing.FromCode(facing) ?? BlockFacing.NORTH;
            }
            else if (block.Variant.TryGetValue("orientation", out string orientation))
            {
                blockFacing = BlockFacing.FromCode(orientation) ?? BlockFacing.NORTH;
            }
        }

        List<BlockFacing> candidateFacings = new List<BlockFacing> { blockFacing.Opposite };
        foreach (BlockFacing horizontal in BlockFacing.HORIZONTALS)
        {
            if (horizontal != blockFacing.Opposite) candidateFacings.Add(horizontal);
        }

        foreach (BlockFacing facing in candidateFacings)
        {
            Vec3d candidate = workstationCenter.AddCopy(facing.Normalf.X * 0.75, 0.0, facing.Normalf.Z * 0.75);
            if (IsStandableSpot(candidate.AsBlockPos, blockAccessor))
                return candidate;
        }

        return workstationCenter;
    }

    private static bool IsStandableSpot(BlockPos pos, IBlockAccessor ba)
    {
        Block foot  = ba.GetBlock(pos);
        Block head  = ba.GetBlock(pos.UpCopy());
        Block below = ba.GetBlock(pos.DownCopy());
        bool footClear = foot.CollisionBoxes == null || foot.CollisionBoxes.Length == 0;
        bool headClear = head.CollisionBoxes == null || head.CollisionBoxes.Length == 0;
        bool grounded  = below.CollisionBoxes != null && below.CollisionBoxes.Length > 0;
        return footClear && headClear && grounded;
    }

    private bool IsReservedByOther(BlockPos pos)
    {
        lock (ReservedSpots) return ReservedSpots.TryGetValue(pos, out long owner) && owner != entity.EntityId;
    }

    private void ReserveSpot(BlockPos pos)
    {
        if (pos == null) return;
        lock (ReservedSpots) ReservedSpots[pos.Copy()] = entity.EntityId;
    }

    private void UnreserveSpot(BlockPos pos)
    {
        if (pos == null) return;
        lock (ReservedSpots)
        {
            if (ReservedSpots.TryGetValue(pos, out long owner) && owner == entity.EntityId) ReservedSpots.Remove(pos);
        }
    }

    private bool IsSpotOccupied(BlockPos spotPos, bool fallback)
    {
        double sitY = spotPos.Y + (fallback ? 0.0 : FishingPlatformHeight(spotPos, entity.World.BlockAccessor));
        Vec3d center = new Vec3d(spotPos.X + 0.5, sitY, spotPos.Z + 0.5);
        Entity[] nearby = entity.World.GetEntitiesAround(center, 0.8f, 0.8f, e =>
            e is EntityVillager && e.EntityId != entity.EntityId);
        return nearby.Length > 0;
    }

    private void BeginFishing()
    {
        phase = Phase.Fishing;
        entity.Controls.WalkVector.Set(0.0, 0.0, 0.0);
        entity.Controls.StopAllMovement();
        entity.Pos.Motion.Set(0.0, 0.0, 0.0);
        if (animMeta != null) entity.AnimManager.StopAnimation(animMeta.Code);

        // Sit at the supporting surface. Fallback StandPos is already the air cell above ground.
        if (targetPos != null) entity.Pos.SetPos(targetPos);
        nextSpotValidationMs = 0;

        EnsureFishingAnimation();
        entity.Pos.Yaw = fishingYaw;
    }

    private void BeginGoHome()
    {
        UnreserveSpot(fishingSpotBlock);
        StopFishingAnimation();
        targetPos = returnSpotPos?.Clone();
        if (targetPos == null)
        {
            phase = Phase.GoHome;
            stuck = true;
            return;
        }

        phase = Phase.GoHome;
        BuildPathToTarget(targetPos);
    }

    private bool ContinuePathing()
    {
        if (targetPos == null || stuck || currentPath == null) return false;

        CheckIfStuck();
        if (stuck || currentPath == null) return false;

        if (HasReachedTarget())
        {
            entity.Controls.WalkVector.Set(0.0, 0.0, 0.0);
            entity.Controls.StopAllMovement();
            return true;
        }

        HandlePathTraversal();
        return true;
    }

    private bool HasReachedTarget()
    {
        return targetPos != null && entity.Pos.SquareDistanceTo(targetPos) <= ArrivalDistanceSq;
    }

    private void BuildPathToTarget(Vec3d desiredTarget)
    {
        currentPath = null;
        currentPathIndex = 0;
        targetPos = desiredTarget?.Clone();
        stuck = targetPos == null;
        lastPosition = null;
        timesStuck = 0;
        if (stuck) return;

        pathfinder.blockAccessor.Begin();
        pathfinder.SetEntityCollisionBox(entity);
        BlockPos startPos = pathfinder.GetStartPos(entity.Pos.XYZ);
        pathfinder.blockAccessor.Commit();

        BlockPos destination = targetPos.AsBlockPos;
        bool waypointTried = false;

        // The home trip can usually replay the exact route walked to the water. Longer trips use
        // the village graph before attempting a large direct solve.
        if (phase == Phase.GoHome
            && VillagerRecovery.TryCachedReturnRoute(entity, destination, out List<VillagerPathNode> cachedReturn))
        {
            currentPath = cachedReturn;
        }
        else if (IsLongRoute(startPos, destination))
        {
            waypointTried = true;
            currentPath = VillagerRecovery.TryWaypointPath(entity, pathfinder, startPos, destination);
        }

        if (currentPath == null || currentPath.Count == 0)
        {
            pathfinder.blockAccessor.Begin();
            pathfinder.SetEntityCollisionBox(entity);
            currentPath = pathfinder.FindPath(startPos, destination, Math.Min(pathfindNodes, InitialSearchDepth));
            pathfinder.blockAccessor.Commit();
        }

        if ((currentPath == null || currentPath.Count == 0) && !waypointTried)
        {
            currentPath = VillagerRecovery.TryWaypointPath(entity, pathfinder, startPos, destination);
        }

        if (currentPath == null || currentPath.Count == 0)
        {
            FailRoute();
            return;
        }

        if (phase == Phase.GoToFishingSpot) VillagerRecovery.RememberRoute(entity, currentPath);
        currentPathIndex = 0;
        lastPosition = entity.Pos.XYZ.Clone();
        stuckCheckTime = entity.World.ElapsedMilliseconds;
        timesStuck = 0;
        routeBackoff.Reset();
        stuck = false;
    }

    private void FailRoute()
    {
        stuck = true;
        routeBackoff.Fail(entity.World.ElapsedMilliseconds);
        if (phase != Phase.GoHome)
        {
            RememberUnreachableSpot(fishingSpotBlock);
            cachedSpot = null;
            cacheExpiresMs = -1L;
        }
    }

    private static bool IsLongRoute(BlockPos start, BlockPos end)
    {
        int dx = start.X - end.X;
        int dz = start.Z - end.Z;
        return dx * dx + dz * dz >= LongRouteThresholdSq;
    }

    private void HandlePathTraversal()
    {
        if (currentPath == null || currentPathIndex >= currentPath.Count)
        {
            FailRoute();
            return;
        }

        VillagerPathNode node = currentPath[currentPathIndex];
        Vec3d nodePos = node.BlockPos.ToVec3d().Add(0.5, 0.0, 0.5);
        Vec3d myPos = entity.Pos.XYZ;
        double dx = myPos.X - nodePos.X;
        double dz = myPos.Z - nodePos.Z;

        if (Math.Sqrt(dx * dx + dz * dz) < 0.5)
        {
            currentPathIndex++;
            if (currentPathIndex < currentPath.Count)
            {
                VillagerPathNode next = currentPath[currentPathIndex];
                if (next.IsDoor) DoorPathHelper.ToggleDoor(entity, next.BlockPos, opened: true);
            }

            if (node.IsDoor)
            {
                DoorPathHelper.ScheduleDoorClose(entity, node.BlockPos.Copy(), 5000);
            }
        }

        if (currentPathIndex < currentPath.Count)
        {
            Vec3d nextPos = currentPath[currentPathIndex].BlockPos.ToVec3d().Add(0.5, 0.0, 0.5);
            Vec3d dir = nextPos.Clone().Sub(myPos);
            dir.Y = 0.0;
            if (dir.LengthSq() < 0.001) return;

            dir = dir.Normalize();
            entity.Pos.Yaw = (float)Math.Atan2(dir.X, dir.Z);
            entity.Controls.WalkVector.Set(dir.X * moveSpeed, 0.0, dir.Z * moveSpeed);
            if (animMeta != null && !entity.AnimManager.IsAnimationActive(animMeta.Code))
            {
                entity.AnimManager.StartAnimation(animMeta);
            }
        }
    }

    private void CheckIfStuck()
    {
        long now = entity.World.ElapsedMilliseconds;
        if (now - stuckCheckTime < 3000) return;

        Vec3d currentPos = entity.Pos.XYZ;
        if (lastPosition != null)
        {
            double moved = currentPos.DistanceTo(lastPosition);
            double threshold = Math.Max(0.25, moveSpeed * 60 * 0.4);
            if (moved < threshold)
            {
                timesStuck++;
                if (timesStuck <= 5)
                {
                    if (now - lastRepathTime > 3000)
                    {
                        AttemptRepath();
                        lastRepathTime = now;
                    }
                }
                else
                {
                    FailRoute();
                }
            }
            else
            {
                timesStuck = 0;
            }
        }

        lastPosition = currentPos.Clone();
        stuckCheckTime = now;
    }

    private void AttemptRepath()
    {
        if (targetPos == null) return;

        pathfinder.blockAccessor.Begin();
        pathfinder.SetEntityCollisionBox(entity);
        BlockPos startPos = pathfinder.GetStartPos(entity.Pos.XYZ);
        BlockPos destination = targetPos.AsBlockPos;
        List<VillagerPathNode> newPath = pathfinder.FindPath(startPos, destination, RepathSearchDepth);
        pathfinder.blockAccessor.Commit();

        if (newPath == null || newPath.Count == 0)
        {
            newPath = VillagerRecovery.TryWaypointPath(entity, pathfinder, startPos, destination);
        }

        if (newPath != null && newPath.Count > 0)
        {
            currentPath = newPath;
            currentPathIndex = 0;
            stuck = false;
        }
    }

    private void EnsureFishingAnimation()
    {
        if (!entity.AnimManager.IsAnimationActive(SitAnimationCode))
        {
            entity.AnimManager.StartAnimation(new AnimationMetaData
            {
                Animation = SitAnimationCode,
                Code = SitAnimationCode,
                AnimationSpeed = 1.0f,
                BlendMode = EnumAnimationBlendMode.Average,
                EaseInSpeed = 2f,
                EaseOutSpeed = 2f
            }.Init());
        }
    }

    private void StopFishingAnimation()
    {
        entity.AnimManager.StopAnimation(SitAnimationCode);
    }

    // ReservedSpots is static and only cleared in FinishExecute, so an angler that despawned or
    // unloaded mid-task held its spot for the life of the process, blocking every other angler
    // and surviving a world reload within the same session.
    public override void OnEntityDespawn(EntityDespawnData reason)
    {
        UnreserveSpot(fishingSpotBlock);
        VillagerRecovery.ForgetRoute(entity.EntityId);
        fishingSpotBlock = null;
        base.OnEntityDespawn(reason);
    }

    private void RememberUnreachableSpot(BlockPos spot)
    {
        if (spot == null) return;
        unreachableSpotsUntil[spot.Copy()] = entity.World.ElapsedMilliseconds + UnreachableSpotCooldownMs;
    }

    private bool IsTemporarilyUnreachable(BlockPos spot, long now)
    {
        if (!unreachableSpotsUntil.TryGetValue(spot, out long until)) return false;
        if (now < until) return true;
        unreachableSpotsUntil.Remove(spot);
        return false;
    }

    internal static void ClearStatics()
    {
        lock (ReservedSpots) ReservedSpots.Clear();
    }

    private bool IsAngler()
    {
        return entity?.Code?.Path?.EndsWith("-angler") == true;
    }

    private void LogFailure(string reason)
    {
        long now = entity.World.ElapsedMilliseconds;
        if (reason == lastFailureReason && lastFailureLogMs >= 0 && now - lastFailureLogMs < 30000)
        {
            return;
        }

        lastFailureReason = reason;
        lastFailureLogMs = now;
        entity.World.Logger.Warning("[VsVillage] Angler " + entity.EntityId + " will not start fishing: " + reason);
    }

    private sealed class FishingSpot
    {
        public BlockPos StandPos { get; }
        public Vec3d SitPos { get; }
        public float FacingYaw { get; }

        public FishingSpot(BlockPos standPos, Vec3d sitPos, float facingYaw)
        {
            StandPos = standPos;
            SitPos = sitPos;
            FacingYaw = facingYaw;
        }

        public bool IsStillValid(Village village, int boundaryPadding)
        {
            int allowedRadius = Math.Max(4, village.Radius - boundaryPadding);
            int dx = StandPos.X - village.Pos.X;
            int dz = StandPos.Z - village.Pos.Z;
            return dx * dx + dz * dz <= allowedRadius * allowedRadius;
        }
    }
}
