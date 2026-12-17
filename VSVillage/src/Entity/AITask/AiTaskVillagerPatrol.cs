using System;
using System.Collections.Generic;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.Datastructures;
using Vintagestory.API.MathTools;

namespace VsVillage;

public class AiTaskVillagerPatrol : AiTaskBase, IVillagerTask
{
	private Vec3d targetPos;

	private float moveSpeed = 0.008f;

	private float patrolOffset = 5f;

	private VillagerAStarNew pathfinder;

	private List<VillagerPathNode> currentPath;

	private int currentPathIndex;

	private bool stuck;

	private Vec3d lastPosition;

	private long stuckCheckTime;

	private int timesStuck;

	//Pre-computed: false when this patrol entry doesn't apply to this entity type (e.g. soldier-only night patrol skipped by archers).
	private readonly bool _isApplicableToThisEntity;

	// Null when the entry has no guard gate. Assignment changes at runtime, so unlike the suffix
	// gate above this cannot be precomputed.
	private readonly EnumGuardShift? _guardShiftGate;

	// Mini-patrol entries set this to circle the assigned post instead of roaming the village.
	private readonly bool centerOnGuardPost;

	public AiTaskVillagerPatrol(EntityAgent entity, JsonObject taskConfig, JsonObject aiConfig)
		: base(entity, taskConfig, aiConfig)
	{
		_guardShiftGate = GuardDuty.ParseGate(taskConfig["guardShift"].AsString(null));
		centerOnGuardPost = taskConfig["centerOnGuardPost"].AsBool();
		if (taskConfig["moveSpeed"] != null)
		{
			moveSpeed = taskConfig["moveSpeed"].AsFloat(0.008f);
		}
		if (taskConfig["patrolOffset"] != null)
		{
			patrolOffset = taskConfig["patrolOffset"].AsFloat(5f);
		}
		pathfinder = VillagerAStarNew.For(entity);

		string codePath = entity.Code?.Path ?? "";
		string onlyFor  = taskConfig["onlyForEntitySuffix"].AsString(null);
		string exclude  = taskConfig["excludeEntitySuffix"].AsString(null);
		_isApplicableToThisEntity =
			(onlyFor  == null || codePath.EndsWith(onlyFor))  &&
			(exclude  == null || !codePath.EndsWith(exclude));
	}

	public bool CanEverRun => _isApplicableToThisEntity && IsSoldierOrArcher();

	public override bool ShouldExecute()
	{
		if (!_isApplicableToThisEntity || !IsSoldierOrArcher())
		{
			return false;
		}
		if (!GuardDuty.GatePasses(entity, _guardShiftGate))
		{
			return false;
		}

		if (duringDayTimeFrames != null && duringDayTimeFrames.Length != 0 && !IntervalUtil.matchesCurrentTime(duringDayTimeFrames, entity.World))
		{
			return false;
		}
		if (cooldownUntilMs > entity.World.ElapsedMilliseconds)
		{
			return false;
		}
		return entity.World.Rand.NextDouble() < 0.7;
	}

	public override void StartExecute()
	{
		base.StartExecute();
		targetPos = null;
		stuck = false;
		currentPath = null;
		currentPathIndex = 0;
		timesStuck = 0;
		Village village = entity.GetBehavior<EntityBehaviorVillager>()?.Village;
		if (village == null)
		{
			return;
		}
		bool foundTarget = false;
		if (centerOnGuardPost)
		{
			// A mini-patrol circles the post only. The village-wide fallbacks below would send a
			// guard roaming off mid-shift, so this branch never uses them.
			BlockPos post = GuardDuty.PostOf(entity);
			if (post != null)
			{
				targetPos = FindPatrolPoint(post.ToVec3d().Add(0.5, 0.0, 0.5));
			}
		}
		else
		{
			// Unassigned guards treat posts as check-in points: path there, then on somewhere else.
			if (village.GuardPosts.Count > 0 && entity.World.Rand.NextDouble() < 0.4)
			{
				List<BlockPos> postPositions = new List<BlockPos>(village.GuardPosts.Keys);
				BlockPos gp = postPositions[entity.World.Rand.Next(postPositions.Count)];
				targetPos = FindPatrolPoint(gp.ToVec3d().Add(0.5, 0.0, 0.5));
				foundTarget = targetPos != null;
			}
			if (!foundTarget && entity.World.Rand.NextDouble() < 0.7 && village.Workstations.Count > 0)
			{
				List<BlockPos> workstationPositions = new List<BlockPos>(village.Workstations.Keys);
				BlockPos ws = workstationPositions[entity.World.Rand.Next(workstationPositions.Count)];
				targetPos = FindPatrolPoint(ws.ToVec3d().Add(0.5, 0.0, 0.5));
				foundTarget = targetPos != null;
			}
			if (!foundTarget)
			{
				Entity[] villagerEntities = entity.World.GetEntitiesAround(entity.Pos.XYZ, (float)village.Radius + 10f, 6f, (Entity e) => e != entity && e.Alive && e.HasBehavior<EntityBehaviorVillager>());
				if (villagerEntities.Length != 0)
				{
					Entity randomVillager = villagerEntities[entity.World.Rand.Next(villagerEntities.Length)];
					targetPos = FindPatrolPoint(randomVillager.Pos.XYZ);
				}
			}
		}
		if (!(targetPos == null))
		{
			pathfinder.blockAccessor.Begin();
			pathfinder.SetEntityCollisionBox(entity);
			BlockPos startPos = pathfinder.GetStartPos(entity.Pos.XYZ);
			currentPath = pathfinder.FindPath(startPos, targetPos.AsBlockPos, 1000);
			pathfinder.blockAccessor.Commit();
			if (currentPath == null || currentPath.Count == 0)
			{
				targetPos = null;
				stuck = true;
			}
			else
			{
				currentPathIndex = 0;
				lastPosition = entity.Pos.XYZ.Clone();
				stuckCheckTime = entity.World.ElapsedMilliseconds;
			}
		}
	}

	public override bool ContinueExecute(float dt)
	{
		if (targetPos == null || stuck || currentPath == null)
		{
			return false;
		}
		if (!GuardDuty.GatePasses(entity, _guardShiftGate))
		{
			return false;
		}
		if (duringDayTimeFrames != null && duringDayTimeFrames.Length != 0 && !IntervalUtil.matchesCurrentTime(duringDayTimeFrames, entity.World))
		{
			return false;
		}
		CheckIfStuck();
		if (currentPathIndex >= currentPath.Count)
		{
			return false;
		}
		if (entity.Pos.SquareDistanceTo(targetPos) < 2.0)
		{
			return false;
		}
		HandlePathTraversal();
		return true;
	}

	public override void FinishExecute(bool cancelled)
	{
		base.FinishExecute(cancelled);
		entity.Controls.WalkVector.Set(0.0, 0.0, 0.0);
		entity.Controls.StopAllMovement();
		if (animMeta != null)
		{
			entity.AnimManager.StopAnimation(animMeta.Code);
		}
		entity.Pos.Motion.X = 0.0;
		entity.Pos.Motion.Z = 0.0;
		DoorPathHelper.CloseOpenDoorsAlongPath(entity, currentPath);
		targetPos = null;
		currentPath = null;
		currentPathIndex = 0;
		lastPosition = null;
		timesStuck = 0;
	}

	private Vec3d FindPatrolPoint(Vec3d center)
	{
		for (int attempt = 0; attempt < 10; attempt++)
		{
			double angle = entity.World.Rand.NextDouble() * Math.PI * 2.0;
			double dist = 2.0 + entity.World.Rand.NextDouble() * (double)patrolOffset;
			int tx = (int)(center.X + Math.Cos(angle) * dist);
			int tz = (int)(center.Z + Math.Sin(angle) * dist);
			int ty = (int)center.Y;
			BlockPos candidate = new BlockPos(tx, ty, tz, 0);
			for (int dy = 3; dy >= -3; dy--)
			{
				BlockPos check = candidate.AddCopy(0, dy, 0);
				Block floor = entity.World.BlockAccessor.GetBlock(check);
				Block space = entity.World.BlockAccessor.GetBlock(check.UpCopy());
				bool hasFloor = floor.CollisionBoxes != null && floor.CollisionBoxes.Length != 0;
				bool spaceClear = space.CollisionBoxes == null || space.CollisionBoxes.Length == 0;
				if (hasFloor && spaceClear)
				{
					return check.UpCopy().ToVec3d().Add(0.5, 0.0, 0.5);
				}
			}
		}
		return null;
	}

	private bool IsSoldierOrArcher()
	{
		string path = entity?.Code?.Path;
		return path != null && (path.EndsWith("-soldier") || path.EndsWith("-archer"));
	}

	private void HandlePathTraversal()
	{
		if (currentPath == null || currentPathIndex >= currentPath.Count)
		{
			stuck = true;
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
				VillagerPathNode nextNode = currentPath[currentPathIndex];
				if (nextNode.IsDoor)
				{
					DoorPathHelper.ToggleDoor(entity, nextNode.BlockPos, opened: true);
				}
			}
			if (node.IsDoor)
			{
				BlockPos doorPos = node.BlockPos.Copy();
				DoorPathHelper.ScheduleDoorClose(entity, doorPos, 5000);
			}
		}
		if (currentPathIndex < currentPath.Count)
		{
			VillagerPathNode next = currentPath[currentPathIndex];
			Vec3d nextPos = next.BlockPos.ToVec3d().Add(0.5, 0.0, 0.5);
			Vec3d dir = nextPos.Clone().Sub(myPos);
			dir.Y = 0.0;
			dir = dir.Normalize();
			entity.Pos.Yaw = (float)Math.Atan2(dir.X, dir.Z);
			entity.Controls.WalkVector.Set(dir.X * (double)moveSpeed, 0.0, dir.Z * (double)moveSpeed);
			if (animMeta != null && !entity.AnimManager.IsAnimationActive(animMeta.Code))
			{
				entity.AnimManager.StartAnimation(animMeta);
			}
		}
	}

	private void CheckIfStuck()
	{
		long now = entity.World.ElapsedMilliseconds;
		if (now - stuckCheckTime < 3000)
		{
			return;
		}
		Vec3d myPos = entity.Pos.XYZ;
		if (lastPosition != null && (double)myPos.DistanceTo(lastPosition) < 0.5)
		{
			if (++timesStuck >= 4)
			{
				stuck = true;
				timesStuck = 0;
			}
		}
		else
		{
			timesStuck = 0;
		}
		lastPosition = myPos.Clone();
		stuckCheckTime = now;
	}
}
