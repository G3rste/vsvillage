using System;
using System.Collections.Generic;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.Datastructures;
using Vintagestory.API.MathTools;
using Vintagestory.GameContent;

namespace VsVillage;

public abstract class AiTaskGotoAndInteract : AiTaskBase, IVillagerTask
{
    protected float moveSpeed;

    protected long lastSearch;

    protected long lastExecution;

    protected bool stuck;

    protected Vec3d targetPos;

    protected AnimationMetaData interactAnim;

    protected bool targetReached;

    protected List<VillagerPathNode> currentPath;

    protected int currentPathIndex;

    protected VillagerAStarNew pathfinder;

    protected Vec3d lastPosition;

    protected long stuckCheckTime;

    protected int timesStuck;

    protected long lastRepathTime;

    // Traffic state. blockedSinceMs is when the current wait began, blockedRepathTried gates the
    // single detour a villager that outranks the holder is allowed before it drops the task.
    private long blockedSinceMs;
    private bool blockedRepathTried;

    private const long TrafficWaitLimitMs = 3000L;
    private const long TrafficTargetCooldownMs = 10_000L;
    private Vec3d trafficCooldownTarget;
    private long trafficCooldownUntilMs;
    private int consecutiveTrafficAbandons;

    // Consecutive AttemptRepath failures. Past the cap the task abandons instead of rerunning a
    // full-budget A* every 3s, which pinned the server whenever a target was unreachable.
    private int repathFailures;
    private const int MaxRepathFailures = 3;

    // Failed destinations used to restart a full-budget search every couple of seconds. That is
    // especially expensive when many villagers discover the same broken target at once.
    private long routeFailureStartedAtMs;
    private BlockPos routeFailureTarget;
    private readonly RouteBackoff routeBackoff = new RouteBackoff();
    private const long RecoveryTeleportDelayMs = 60_000L;
    private const int LongRouteThresholdSq = 24 * 24;

    // Combat tasks chase a moving goal, so they search less per try and wait less after a miss.
    protected virtual int InitialSearchDepth => 6000;
    protected virtual int RepathSearchDepth => 3000;
    protected virtual int FailureCapMs => RouteBackoff.DefaultCapMs;

    // Scheduled gather tasks (mayor meetup, brazier socialize) override to false
    // because N villagers converging on one point would deadlock the avoidance.
    protected virtual bool RespectCrowdAvoidance => true;

    // Sentry tasks override to true to stay at the target instead of ending when the interact
    // animation stops. Such a task must end itself; nothing below will end it for it.
    protected virtual bool HoldAtTarget => false;

    // Far from the workstation: subclasses can call this from GetTargetPos to redirect
    // there first. Avoids long bedroom-to-workpiece pathfinds that fail under crowd
    // avoidance. Returns null when close (< 3 blocks).
    protected Vec3d GetWorkstationApproachPosOrNull()
    {
        BlockPos ws = entity.GetBehavior<EntityBehaviorVillager>()?.Workstation;
        if (ws == null) return null;
        double dx = entity.Pos.X - (ws.X + 0.5);
        double dz = entity.Pos.Z - (ws.Z + 0.5);
        if (dx * dx + dz * dz < 9.0) return null;
        return ws.ToVec3d().Add(0.5, 0.0, 0.5);
    }

    protected BlockPos currentlyOpeningDoor;

    protected long doorOpenedTime;

    private int separationCheckTick = 0;

    private long maxTaskDurationMs;

    // Post-arrival interaction cap, prevents sticky looping anims (default "nod") from parking the villager forever. JSON: maxInteractionSeconds.
    private long maxInteractionMs;
    private long targetReachedAtMs;

    protected float maxDistance { get; set; }

    protected long taskStartedAtMs;

    // Re-call cadence for GetTargetPos in ShouldExecute. Civilians default 2000ms, combat tasks override to ~250ms. JSON: targetSearchIntervalMs.
    protected long targetSearchIntervalMs;

    // Entity-suffix gating, singular or plural array form. Vanilla AiTaskBase ignores these per-instance; all GotoAndInteract subclasses inherit via SuffixGatePasses.
    private readonly string[] onlyForSuffixes;
    private readonly string[] excludeSuffixes;

    public AiTaskGotoAndInteract(EntityAgent entity, JsonObject taskConfig, JsonObject aiConfig)
        : base(entity, taskConfig, aiConfig)
    {
        maxDistance = taskConfig["maxdistance"].AsFloat(5f);
        moveSpeed = taskConfig["movespeed"].AsFloat(0.008f);
        maxTaskDurationMs = (long)(taskConfig["maxtaskduration"].AsFloat(90f) * 1000f);
        maxInteractionMs = (long)(taskConfig["maxInteractionSeconds"].AsFloat(5f) * 1000f);
        targetSearchIntervalMs = taskConfig["targetSearchIntervalMs"].AsInt(2000);
        onlyForSuffixes = ReadSuffixList(taskConfig, "onlyForEntitySuffix", "onlyForEntitySuffixes");
        excludeSuffixes = ReadSuffixList(taskConfig, "excludeEntitySuffix", "excludeEntitySuffixes");
        interactAnim = new AnimationMetaData
        {
            Code = "nod",
            Animation = taskConfig["interact"].AsString("nod"),
            // Ease in/out smooths the walk-to-interact anim transition. Without it pose snaps mid-stride to interact, visible "hop".
            EaseInSpeed  = 3f,
            EaseOutSpeed = 3f
        }.Init();
        pathfinder = VillagerAStarNew.For(entity);
        lastPosition = null;
        stuckCheckTime = 0L;
        timesStuck = 0;
        lastRepathTime = 0L;
        currentlyOpeningDoor = null;
        doorOpenedTime = 0L;
    }

    // True if entity passes the onlyFor/exclude suffix gate. Subclasses with custom ShouldExecute call this manually.
    protected bool SuffixGatePasses()
    {
        string path = entity.Code?.Path ?? "";
        if (onlyForSuffixes != null)
        {
            bool any = false;
            for (int i = 0; i < onlyForSuffixes.Length; i++)
            {
                if (path.EndsWith(onlyForSuffixes[i])) { any = true; break; }
            }
            if (!any) return false;
        }
        if (excludeSuffixes != null)
        {
            for (int i = 0; i < excludeSuffixes.Length; i++)
            {
                if (path.EndsWith(excludeSuffixes[i])) return false;
            }
        }
        return true;
    }

    private static string[] ReadSuffixList(JsonObject cfg, string singularKey, string pluralKey)
    {
        JsonObject[] arr = cfg[pluralKey].AsArray();
        if (arr != null && arr.Length > 0)
        {
            var list = new System.Collections.Generic.List<string>(arr.Length);
            for (int i = 0; i < arr.Length; i++)
            {
                string s = arr[i].AsString();
                if (!string.IsNullOrEmpty(s)) list.Add(s);
            }
            if (list.Count > 0) return list.ToArray();
        }
        string single = cfg[singularKey].AsString(null);
        if (!string.IsNullOrEmpty(single)) return new[] { single };
        return null;
    }

    public virtual bool CanEverRun => SuffixGatePasses();

    public override bool ShouldExecute()
    {
        if (!PreconditionsSatisfied()) return false;
        if (!SuffixGatePasses()) return false;

        // Vanilla cooldownUntilMs is an absolute timestamp; gate on it alone (don't add lastExecution).
        long elapsedMilliseconds = entity.World.ElapsedMilliseconds;
        if (routeBackoff.Waiting(elapsedMilliseconds, entity.Pos.AsBlockPos, routeFailureTarget, FailureCapMs)) return false;
        if (targetSearchIntervalMs + lastSearch < elapsedMilliseconds && cooldownUntilMs < elapsedMilliseconds)
        {
            lastSearch = elapsedMilliseconds;
            targetPos = GetTargetPos();
        }

        // Standing down from a target we just abandoned in traffic, so the priority system gets a
        // chance to pick something else rather than us walking back into the same jam.
        if (targetPos != null && trafficCooldownTarget != null && elapsedMilliseconds < trafficCooldownUntilMs
            && targetPos.SquareDistanceTo(trafficCooldownTarget) < 4.0) return false;

        return targetPos != null && cooldownUntilMs < elapsedMilliseconds;
    }

    protected abstract Vec3d GetTargetPos();

    // Counts failed trips to the current target, so each retry of a snapped one uses another side.
    private int standAttempt;

    private BlockPos RouteEnd()
    {
        pathfinder.blockAccessor.Begin();
        BlockPos raw = targetPos.AsBlockPos;
        BlockPos end = pathfinder.ReachableNear(raw, entity.Pos.XYZ, standAttempt, CanInteractFrom);
        standCell = end.Equals(raw) ? null : end;
        return end;
    }

    // Walking stops up to half a block short of a cell's centre, which can be just outside reach of
    // the target, so standing in the chosen cell counts as arriving.
    private BlockPos standCell;

    private bool InStandCell()
    {
        if (standCell == null || Math.Abs(entity.Pos.InternalY - standCell.InternalY) > 1.1) return false;
        double dx = entity.Pos.X - (standCell.X + 0.5), dz = entity.Pos.Z - (standCell.Z + 0.5);
        return dx * dx + dz * dz < 0.36;
    }

    public override void StartExecute()
    {
        taskStartedAtMs = entity.World.ElapsedMilliseconds;
        entity.GetBehavior<EntityBehaviorVillager>()?.TouchBusy();
        pathfinder.blockAccessor.Begin();
        pathfinder.SetEntityCollisionBox(entity);
        BlockPos startPos = pathfinder.GetStartPos(entity.Pos.XYZ);
        BlockPos rawTarget = targetPos.AsBlockPos;
        if (routeFailureTarget == null || !routeFailureTarget.Equals(rawTarget))
        {
            routeFailureStartedAtMs = 0;
            routeFailureTarget = rawTarget.Copy();
            standAttempt = 0;
        }
        BlockPos asBlockPos = RouteEnd();
        pathfinder.blockAccessor.Commit();

        // Try a cached return only when its endpoints match this trip.
        // Cross-village trips use the waypoint graph before one large direct solve.
        bool waypointTried = false;
        if (TryCachedReturnRoute(asBlockPos))
        {
            // State set by TryCachedReturnRoute.
        }
        else if (IsLongRoute(startPos, asBlockPos) && (waypointTried = true) && TryWaypointRoute(startPos, asBlockPos))
        {
            // State set by TryWaypointRoute.
        }
        else
        {
            pathfinder.blockAccessor.Begin();
            pathfinder.SetEntityCollisionBox(entity);
            currentPath = pathfinder.FindPath(startPos, asBlockPos, InitialSearchDepth, FailureCapMs);
            pathfinder.blockAccessor.Commit();

            if (currentPath != null && currentPath.Count > 0)
            {
                VillagerRecovery.RememberRoute(entity, currentPath);
                OnPathAcquired();
            }
            else if (!waypointTried && TryWaypointRoute(startPos, asBlockPos))
            {
                // State set by TryWaypointRoute.
            }
            else
            {
                RecordRouteFailure();
                if (TryRecoveryTeleportToMayor())
                {
                    // Last resort after a sustained failure: retry once from a safe village cell.
                    pathfinder.blockAccessor.Begin();
                    pathfinder.SetEntityCollisionBox(entity);
                    startPos = pathfinder.GetStartPos(entity.Pos.XYZ);
                    currentPath = pathfinder.FindPath(startPos, asBlockPos, RepathSearchDepth, FailureCapMs);
                    pathfinder.blockAccessor.Commit();
                    if (currentPath != null && currentPath.Count > 0) OnPathAcquired();
                    else stuck = true;
                }
                else
                {
                    stuck = true;
                }
            }
        }
        blockedSinceMs = 0;
        blockedRepathTried = false;
        repathFailures = 0;
        base.StartExecute();
    }

    private void OnPathAcquired()
    {
        currentPathIndex = 0;
        stuck = false;
        targetReached = false;
        lastPosition = entity.Pos.XYZ.Clone();
        stuckCheckTime = entity.World.ElapsedMilliseconds;
        timesStuck = 0;
    }

    private static bool IsLongRoute(BlockPos start, BlockPos end)
    {
        int dx = start.X - end.X;
        int dz = start.Z - end.Z;
        return dx * dx + dz * dz >= LongRouteThresholdSq;
    }

    private void RecordRouteFailure()
    {
        long now = entity.World.ElapsedMilliseconds;
        if (routeFailureStartedAtMs == 0) routeFailureStartedAtMs = now;
        routeBackoff.Fail(now, FailureCapMs);
        standAttempt++;
    }

    private bool TryWaypointRoute(BlockPos startPos, BlockPos endPos)
    {
        List<VillagerPathNode> route = VillagerRecovery.TryWaypointPath(entity, pathfinder, startPos, endPos, FailureCapMs);
        if (route == null) return false;
        currentPath = route;
        OnPathAcquired();
        return true;
    }

    private bool TryCachedReturnRoute(BlockPos destination)
    {
        if (!VillagerRecovery.TryCachedReturnRoute(entity, destination, out List<VillagerPathNode> route)) return false;
        currentPath = route;
        OnPathAcquired();
        return true;
    }

    public override bool ContinueExecute(float dt)
    {
        if (entity.World.ElapsedMilliseconds - taskStartedAtMs > maxTaskDurationMs)
            return false;
        CheckIfStuck();
        if (targetReached)
        {
            // A villager parked at its workstation still occupies the cell, and the search no
            // longer knows about villagers at all, so the claim is what stops others walking in.
            VillageTraffic.TryClaim(entity, entity.Pos.AsBlockPos, entity.World.ElapsedMilliseconds);

            // Zero walk vector first so no residual movement bleeds in,
            // then apply a clamped separation nudge so villagers don't pile up.
            if (++separationCheckTick >= 15)
            {
                separationCheckTick = 0;
                entity.Controls.WalkVector.Set(0.0, 0.0, 0.0);
                ApplySeparationForce();
            }
            // Hard timeout on the interaction phase. Some tasks (the morning
            // GotoMayor gather, ambient chat, etc.) use the default "nod"
            // interactAnim which can be sticky/looping - without this cap the
            // task never ends and the villager freezes at the destination for
            // the rest of the day.
            if (!HoldAtTarget && entity.World.ElapsedMilliseconds - targetReachedAtMs > maxInteractionMs)
                return false;
            if (HoldAtTarget) return true;
            return entity.AnimManager.IsAnimationActive(interactAnim.Code);
        }
        if (!targetReached && targetPos != null && currentPath != null)
        {
            HandlePathTraversal();
            if (++separationCheckTick >= 15)
            {
                separationCheckTick = 0;
                ApplySeparationForce();
            }
        }
        if (InteractionPossible())
        {
            // Zero walk vector only, NOT StopAllMovement (latter resets jump/fly/sneak and can cause a vertical "hop" on uneven ground).
            entity.Controls.WalkVector.Set(0.0, 0.0, 0.0);
            entity.AnimManager.StopAnimation(animMeta.Code);
            entity.AnimManager.StartAnimation(interactAnim);
            targetReached = true;
            routeFailureStartedAtMs = 0;
            routeBackoff.Reset();
            targetReachedAtMs = entity.World.ElapsedMilliseconds;
            consecutiveTrafficAbandons = 0;
            return true;
        }
        return !stuck && currentPath != null;
    }

    protected virtual bool InteractionPossible()
    {
        return targetPos != null && (CanInteractFrom(entity.Pos.XYZ) || InStandCell());
    }

    // Only asked of the default rule; tasks with their own arrival rule override what they need.
    protected virtual bool CanInteractFrom(Vec3d pos) => targetPos != null && pos.SquareDistanceTo(targetPos) < 2.25;

    public override void FinishExecute(bool cancelled)
    {
        base.FinishExecute(cancelled);
        VillageTraffic.ReleaseAll(entity.EntityId);
        entity.Controls.WalkVector.Set(0.0, 0.0, 0.0);
        entity.Controls.StopAllMovement();
        entity.AnimManager.StopAnimation(animMeta.Code);
        DoorPathHelper.CloseOpenDoorsAlongPath(entity, currentPath);
        if (targetReached && !cancelled)
        {
            ApplyInteractionEffect();
            lastExecution = entity.World.ElapsedMilliseconds;
        }
        entity.AnimManager.StopAnimation(interactAnim.Code);
        targetPos = null;
        standCell = null;
        targetReached = false;
        currentPath = null;
        lastPosition = null;
        timesStuck = 0;
        currentlyOpeningDoor = null;
        if (routeFailureStartedAtMs != 0) routeBackoff.Fail(entity.World.ElapsedMilliseconds, FailureCapMs);
    }

    public override void OnEntityDespawn(EntityDespawnData reason)
    {
        VillagerRecovery.ForgetRoute(entity.EntityId);
        VillageTraffic.ReleaseAll(entity.EntityId);
        base.OnEntityDespawn(reason);
    }

    // Virtual no-op default. Override only when there's an actual effect on arrival.
    protected virtual void ApplyInteractionEffect() { }

    private void HandlePathTraversal()
    {
        if (currentlyOpeningDoor != null)
        {
            if (entity.World.ElapsedMilliseconds - doorOpenedTime < 500)
            {
                entity.Controls.WalkVector.Set(0.0, 0.0, 0.0);
                return;
            }
            currentlyOpeningDoor = null;
        }
        if (currentPath == null || currentPathIndex >= currentPath.Count)
        {
            stuck = true;
            return;
        }

        // Traffic control. Skipped during gathers, where villagers are meant to cluster.
        long nowMs = entity.World.ElapsedMilliseconds;
        bool gathering = entity.GetBehavior<EntityBehaviorVillager>()?.Village?.IsGatherActive == true;
        if (!gathering && RespectCrowdAvoidance)
        {
            BlockPos nextCell = currentPath[currentPathIndex].BlockPos;
            if (!VillageTraffic.TryClaim(entity, nextCell, nowMs))
            {
                HandleBlockedCell(nextCell, nowMs);
                return;
            }
            blockedSinceMs = 0;
            blockedRepathTried = false;
            VillageTraffic.ClaimAhead(entity, currentPath, currentPathIndex, nowMs);
        }

        VillagerPathNode villagerPathNode = currentPath[currentPathIndex];
        Vec3d vec3d = villagerPathNode.BlockPos.ToVec3d().Add(0.5, 0.0, 0.5);
        Vec3d xYZ = entity.Pos.XYZ;
        double dx = xYZ.X - vec3d.X;
        double dz = xYZ.Z - vec3d.Z;
        if (Math.Sqrt(dx * dx + dz * dz) < 0.5)
        {
            currentPathIndex++;
            if (currentPathIndex < currentPath.Count)
            {
                VillagerPathNode next = currentPath[currentPathIndex];
                if (next.IsDoor)
                {
                    DoorPathHelper.ToggleDoor(entity, next.BlockPos, opened: true);
                    currentlyOpeningDoor = next.BlockPos.Copy();
                    doorOpenedTime = entity.World.ElapsedMilliseconds;
                }
            }
            if (villagerPathNode.IsDoor)
            {
                BlockPos doorPos = villagerPathNode.BlockPos.Copy();
                DoorPathHelper.ScheduleDoorClose(entity, doorPos, 3000);
            }
        }
        if (currentPathIndex < currentPath.Count)
        {
            VillagerPathNode current = currentPath[currentPathIndex];
            Vec3d nextPos = current.BlockPos.ToVec3d().Add(0.5, 0.0, 0.5);
            Vec3d dir = nextPos.Clone().Sub(xYZ);
            dir.Y = 0.0;
            dir = dir.Normalize();
            entity.Pos.Yaw = (float)Math.Atan2(dir.X, dir.Z);
            entity.Controls.WalkVector.Set(dir.X * moveSpeed, 0.0, dir.Z * moveSpeed);
            if (!entity.AnimManager.IsAnimationActive(animMeta.Code))
            {
                entity.AnimManager.StartAnimation(animMeta);
            }
        }
    }

    private void ApplySeparationForce()
    {
        Vec3d myPos = entity.Pos.XYZ;
        Entity[] nearby = entity.World.GetEntitiesAround(myPos, 1.5f, 1.5f, (Entity e) => e != entity && e.Code != null && e.Code.Domain == "vsvillage");
        if (nearby == null || nearby.Length == 0) return;

        double fx = 0.0, fz = 0.0;
        foreach (Entity neighbor in nearby)
        {
            Vec3d theirPos = neighbor.Pos.XYZ;
            double ndx = myPos.X - theirPos.X;
            double ndz = myPos.Z - theirPos.Z;
            double distSq = ndx * ndx + ndz * ndz;
            if (distSq < 1.0 && distSq > 0.0001)
            {
                double dist = Math.Sqrt(distSq);
                double pushStrength = (1.0 - dist) * 0.05;
                fx += ndx / dist * pushStrength;
                fz += ndz / dist * pushStrength;
            }
        }

        // Clamp total force - tighter cap when standing at target so stacked
        // villagers can't push each other away from their workstations.
        double forceMag = Math.Sqrt(fx * fx + fz * fz);
        double maxForce = targetReached ? 0.02 : 0.08;
        if (forceMag > maxForce)
        {
            fx = fx / forceMag * maxForce;
            fz = fz / forceMag * maxForce;
        }

        entity.Controls.WalkVector.X += fx;
        entity.Controls.WalkVector.Z += fz;
    }

    private void CheckIfStuck()
    {
        // Standing still at the destination is the goal, not a fault. Without this a HoldAtTarget
        // sentry accumulates timesStuck at its post and gets repathed back out of the hold.
        if (targetReached) return;

        long now = entity.World.ElapsedMilliseconds;
        if (now - stuckCheckTime < 3000) return;

        Vec3d pos = entity.Pos.XYZ;
        if (lastPosition != null)
        {
            double moved = pos.DistanceTo(lastPosition);
            // Scale threshold by moveSpeed so slow tasks don't false-trigger.
            // At 20 ticks/s over 3 s expected = moveSpeed*60; flag below 40% of that.
            double stuckThreshold = Math.Max(0.25, moveSpeed * 60 * 0.4);
            if (moved < stuckThreshold)
            {
                timesStuck++;
                RecordRouteFailure();

                // Stuck at a door/gate (another villager closed it mid-traverse) reopens before repath: cheaper and usually enough.
                TryReopenBlockingGate();

                if (timesStuck <= 5)
                {
                    if (now - lastRepathTime > 3000)
                    {
                        AttemptRepath();
                        lastRepathTime = now;
                    }
                }
                else if (timesStuck >= 6)
                {
                    // Teleporting is the last rung. Repathing through the crowd, replaying the
                    // outbound route and waypoint routing are all cheaper and keep the villager walking.
                    // Repeatedly solving the same blocked route must also yield to other tasks.
                    if (!TryCheapStuckRecovery()) TeleportToRecoveryPosition();
                    else stuck = true;
                    timesStuck = 0;
                }
            }
            else
            {
                timesStuck = 0;
                routeFailureStartedAtMs = 0;
                routeBackoff.Reset();
            }
        }
        lastPosition = pos.Clone();
        stuckCheckTime = now;
    }

    // Reopen the current or just-passed path-node door/gate if another villager closed it on us mid-traverse.
    private void TryReopenBlockingGate()
    {
        if (currentPath == null) return;

        // Check the node we're currently targeting and the one just behind us.
        int[] candidates = { currentPathIndex, currentPathIndex - 1 };
        foreach (int idx in candidates)
        {
            if (idx < 0 || idx >= currentPath.Count) continue;
            VillagerPathNode node = currentPath[idx];
            if (!node.IsDoor) continue;

            Block b = entity.World.BlockAccessor.GetBlock(node.BlockPos);
            if (b?.Code == null) continue;

            // A gate/door is "closed" when its code path does NOT contain "opened".
            bool isClosed = !b.Code.Path.Contains("opened") && !b.Code.Path.Contains("-open");
            if (isClosed)
            {
                DoorPathHelper.ToggleDoor(entity, node.BlockPos, opened: true);
                currentlyOpeningDoor = node.BlockPos.Copy();
                doorOpenedTime = entity.World.ElapsedMilliseconds;
                // Schedule it to close again after we've passed through.
                BlockPos doorPos = node.BlockPos.Copy();
                DoorPathHelper.ScheduleDoorClose(entity, doorPos, 3000);
                return;
            }
        }
    }

    // Waiting is only ever permitted against a holder that outranks us, which is what keeps the
    // wait-for graph acyclic. A senior must act instead: one detour, then it drops the task.
    private void HandleBlockedCell(BlockPos cell, long nowMs)
    {
        entity.Controls.WalkVector.Set(0.0, 0.0, 0.0);
        entity.AnimManager.StopAnimation(animMeta.Code);

        if (VillageTraffic.MayWaitOn(entity, cell, nowMs))
        {
            if (blockedSinceMs == 0) blockedSinceMs = nowMs;
            if (nowMs - blockedSinceMs < TrafficWaitLimitMs)
            {
                VillageDiagnostics.TrafficWaits++;
                return;
            }
            // Even a permitted wait is bounded, so a bug in the ordering degrades to a stall
            // rather than a lock.
            VillageDiagnostics.TrafficWaitsExpired++;
            AbandonForTraffic();
            return;
        }

        if (!blockedRepathTried)
        {
            blockedRepathTried = true;
            lastRepathTime = nowMs;
            VillageDiagnostics.TrafficSeniorDetours++;
            if (AttemptLocalDetour()) return;
        }
        AbandonForTraffic();
    }

    // Reselecting the same target two seconds later walks straight back into the same jam, so the
    // task stands down from this one target for a while instead.
    private void AbandonForTraffic()
    {
        VillageDiagnostics.TrafficAbandons++;
        blockedSinceMs = 0;
        blockedRepathTried = false;

        // One abandon is ordinary congestion. Repeated ones on the same task mean the jam is not
        // clearing on its own, which is what a hole in the wait ordering would look like.
        if (++consecutiveTrafficAbandons == 3)
        {
            entity.World.Logger.Warning("[VsVillage] Entity " + entity.EntityId + " (" + GetType().Name
                + ") gave up in traffic 3 times running at " + entity.Pos.AsBlockPos
                + " - jam is not clearing.");
        }
        if (targetPos != null)
        {
            trafficCooldownTarget = targetPos.Clone();
            trafficCooldownUntilMs = entity.World.ElapsedMilliseconds + TrafficTargetCooldownMs;
        }
        VillageTraffic.ReleaseAll(entity.EntityId);
        stuck = true;
    }

    // Bounded on purpose: this only has to get around the villager in front of us, and a failure
    // here is answered by abandoning rather than by searching harder.
    private const int TrafficDetourDepth = 1500;

    private bool AttemptLocalDetour()
    {
        if (targetPos == null) return false;

        pathfinder.blockAccessor.Begin();
        pathfinder.SetEntityCollisionBox(entity);
        BlockPos startPos = pathfinder.GetStartPos(entity.Pos.XYZ);
        List<VillagerPathNode> newPath = pathfinder.FindPath(startPos, RouteEnd(), TrafficDetourDepth);
        pathfinder.blockAccessor.Commit();

        if (newPath == null || newPath.Count == 0) return false;
        currentPath = newPath;
        currentPathIndex = 0;
        stuck = false;
        return true;
    }

    protected bool AttemptRepath()
    {
        if (targetPos == null) return false;

        pathfinder.blockAccessor.Begin();
        pathfinder.SetEntityCollisionBox(entity);
        BlockPos startPos = pathfinder.GetStartPos(entity.Pos.XYZ);
        BlockPos routeEnd = RouteEnd();
        List<VillagerPathNode> newPath = pathfinder.FindPath(startPos, routeEnd, RepathSearchDepth, FailureCapMs);
        pathfinder.blockAccessor.Commit();
        if (newPath != null && newPath.Count > 0)
        {
            currentPath = newPath;
            currentPathIndex = 0;
            stuck = false;
            repathFailures = 0;
            return true;
        }

        // Tier 2, same ladder StartExecute uses. The waypoint graph exists precisely for hops the
        // direct A* budget cannot span; the retry path never used it, so a villager with a distant
        // target reran a doomed exhaustive search every 3s while waypoints sat unused.
        if (TryWaypointRoute(startPos, routeEnd))
        {
            repathFailures = 0;
            return true;
        }

        VillageDiagnostics.WarnLimited(entity, "repath", "[VsVillage] Pathfinder: no alternative path found for entity " + entity.EntityId);
        RecordRouteFailure();

        // Abandon so the priority system can switch tasks, the same idiom HandlePathTraversal uses.
        if (++repathFailures >= MaxRepathFailures) stuck = true;
        return false;
    }

    // Every walking option, tried before any teleport. Returns true when one produced a path.
    // No crowd-blind retry rung: the search already ignores villagers entirely.
    private bool TryCheapStuckRecovery()
    {
        if (targetPos == null) return false;

        BlockPos destination = RouteEnd();
        if (TryCachedReturnRoute(destination)) return true;

        pathfinder.blockAccessor.Begin();
        pathfinder.SetEntityCollisionBox(entity);
        BlockPos startPos = pathfinder.GetStartPos(entity.Pos.XYZ);
        pathfinder.blockAccessor.Commit();
        return TryWaypointRoute(startPos, destination);
    }

    // Tier-3 fallback: teleport to mayor station when we can't compute any path
    // AND we're clearly outside the village. Cooldowned so a permanently broken
    // task doesn't teleport-loop every 5 seconds.
    private long lastRecoveryTeleportMs = 0;
    private const long RecoveryTeleportCooldownMs = 60_000L;

    private bool TryRecoveryTeleportToMayor()
    {
        long now = entity.World.ElapsedMilliseconds;
        if (now - lastRecoveryTeleportMs < RecoveryTeleportCooldownMs) return false;
        if (routeFailureStartedAtMs == 0 || now - routeFailureStartedAtMs < RecoveryTeleportDelayMs) return false;

        Village village = entity.GetBehavior<EntityBehaviorVillager>()?.Village;
        if (village?.Pos == null) return false;

        // A villager holding a route it walked out on is not lost, it can walk back. Without this
        // any profession that works past the village edge is permanently teleport-eligible,
        // because being outside the radius is its normal state rather than evidence of trouble.
        if (VillagerRecovery.HasCachedRoute(entity.EntityId)) return false;

        // Only fire when villager is outside the village. Targets unreachable from
        // inside (walled-off bed) don't benefit from a mid-village teleport.
        double radiusSq = village.Radius * (double)village.Radius;
        if (village.Pos.HorDistanceSqTo(entity.Pos.X, entity.Pos.Z) < radiusSq) return false;

        Vec3d dest = FindStandingPosNearMayor(village.EffectiveCenter());
        if (dest == null) return false;

        entity.TeleportTo(dest);
        VillageDiagnostics.RecordTeleport("goto-mayor");
        lastRecoveryTeleportMs = now;
        return true;
    }

    private Vec3d FindStandingPosNearMayor(Vec3d centre)
    {
        IBlockAccessor ba = entity.World.BlockAccessor;
        BlockPos bp = centre.AsBlockPos;
        foreach (BlockFacing facing in BlockFacing.HORIZONTALS)
        {
            BlockPos n = bp.AddCopy(facing.Normali.X, 0, facing.Normali.Z);
            Block at    = ba.GetBlock(n);
            Block above = ba.GetBlock(n.UpCopy());
            Block below = ba.GetBlock(n.DownCopy());
            bool posClear  = at.CollisionBoxes    == null || at.CollisionBoxes.Length    == 0;
            bool headClear = above.CollisionBoxes == null || above.CollisionBoxes.Length == 0;
            bool grounded  = below.CollisionBoxes != null && below.CollisionBoxes.Length != 0;
            if (posClear && headClear && grounded) return n.ToVec3d().Add(0.5, 0.0, 0.5);
        }
        return null;
    }

    private void TeleportToRecoveryPosition()
    {
        long now = entity.World.ElapsedMilliseconds;
        if (now - lastRecoveryTeleportMs < RecoveryTeleportCooldownMs
            || routeFailureStartedAtMs == 0 || now - routeFailureStartedAtMs < RecoveryTeleportDelayMs)
        {
            stuck = true;
            return;
        }

        Vec3d dest = null;
        Vec3d myPos = entity.Pos.XYZ;

        // Try skipping a couple of nodes along the existing path first. Two path cells apart can
        // still cut a corner, so the hop is only taken when the straight line is open.
        if (currentPath != null && currentPathIndex < currentPath.Count)
        {
            int skip = Math.Min(2, currentPath.Count - currentPathIndex - 1);
            if (skip > 0)
            {
                Vec3d candidate = currentPath[currentPathIndex + skip].BlockPos.ToVec3d().Add(0.5, 0.1, 0.5);
                if (VillagerRecovery.PathIsClear(entity, myPos, candidate))
                {
                    dest = candidate;
                    currentPathIndex += skip;
                }
            }
        }

        // Fall back to nudging toward the target.
        if (dest == null && targetPos != null)
        {
            Vec3d diff = targetPos.Clone().Sub(myPos);
            // Avoid NaN from normalising a near-zero vector.
            if (diff.LengthSq() < 0.0001) return;
            Vec3d dir = diff.Normalize();
            // AddCopy, not Add: Vec3d.Add mutates in place and returns this, which would make
            // candidate and myPos the same object and reduce the check below to a single cell.
            Vec3d candidate = myPos.AddCopy(dir.X * 2.0, 0.5, dir.Z * 2.0);
            // The nudge is a straight line and would otherwise pass through walls, which threw
            // villagers out of enclosed rooms. Only take it when the line is genuinely open.
            if (VillagerRecovery.PathIsClear(entity, myPos, candidate)) dest = candidate;
        }

        if (dest != null)
        {
            IBlockAccessor ba = entity.World.BlockAccessor;
            BlockPos bp = dest.AsBlockPos;
            bool floorClear = ba.GetBlock(bp).CollisionBoxes == null || ba.GetBlock(bp).CollisionBoxes.Length == 0;
            bool headClear = ba.GetBlock(bp.UpCopy()).CollisionBoxes == null || ba.GetBlock(bp.UpCopy()).CollisionBoxes.Length == 0;
            bool grounded = ba.GetBlock(bp.DownCopy()).CollisionBoxes != null && ba.GetBlock(bp.DownCopy()).CollisionBoxes.Length != 0;
            if (floorClear && headClear && grounded)
            {
                entity.TeleportTo(dest);
                VillageDiagnostics.RecordTeleport("goto-nudge");
                lastRecoveryTeleportMs = now;
                entity.Pos.Motion.Y = 0.1;
            }
            else
            {
                entity.World.Logger.Warning("[VsVillage] Teleport recovery: unsafe destination at " + dest + " - skipping");
                stuck = true;
            }
        }
    }
}