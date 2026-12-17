using System;
using Vintagestory.API.Common;
using Vintagestory.API.Datastructures;
using Vintagestory.API.MathTools;
using Vintagestory.GameContent;

namespace VsVillage;

// Stonemason work bout: walk to the mason's bench near the workstation, set a stone block on it
// and chisel at it for workDurationSeconds. Same approach as AiTaskVillagerWoodworkerSaw.
public class AiTaskVillagerStonemasonWork : AiTaskGotoAndInteract
{
	private const int BenchSearchRadius = 8;

	private string workAnimCode;
	private long workDurationMs;
	private long workStartedAtMs;

	private BlockPos benchPos;
	private Vec3d benchLookPos;

	public AiTaskVillagerStonemasonWork(EntityAgent entity, JsonObject taskConfig, JsonObject aiConfig)
		: base(entity, taskConfig, aiConfig)
	{
		workDurationMs = (long)(taskConfig["workDurationSeconds"].AsFloat(30f) * 1000f);
		workAnimCode = taskConfig["workAnimation"].AsString("tinkering-table");
	}

	public override bool CanEverRun => base.CanEverRun && IsStonemason();

	protected override Vec3d GetTargetPos()
	{
		if (!IsStonemason()) return null;

		BlockPos ws = entity.GetBehavior<EntityBehaviorVillager>()?.Workstation;
		if (ws == null) return null;

		BlockPos bench = FindBench(ws);
		if (bench == null) return null;

		BlockPos standBlock = FindAdjacentStandSpot(bench, entity.World.BlockAccessor);
		if (standBlock == null) return null;

		benchPos = bench;
		benchLookPos = bench.ToVec3d().Add(0.5, 0.5, 0.5);
		return standBlock.ToVec3d().Add(0.5, 0.0, 0.5);
	}

	protected override bool CanInteractFrom(Vec3d pos)
	{
		if (targetPos == null) return false;
		double dx = pos.X - targetPos.X;
		double dz = pos.Z - targetPos.Z;
		return dx * dx + dz * dz < 2.25;
	}

	public override void StartExecute()
	{
		base.StartExecute();
		workStartedAtMs = 0L;
	}

	public override bool ContinueExecute(float dt)
	{
		if (!targetReached) return base.ContinueExecute(dt);

		if (workStartedAtMs == 0L)
		{
			workStartedAtMs = entity.World.ElapsedMilliseconds;
			SetBenchState("stone");
		}

		entity.Controls.WalkVector.Set(0.0, 0.0, 0.0);
		entity.Controls.StopAllMovement();

		if (benchLookPos != null)
		{
			double dx = benchLookPos.X - entity.Pos.X;
			double dz = benchLookPos.Z - entity.Pos.Z;
			entity.Pos.Yaw = (float)Math.Atan2(dx, dz);
		}

		if (!entity.AnimManager.IsAnimationActive(workAnimCode))
		{
			entity.AnimManager.StartAnimation(new AnimationMetaData
			{
				Animation = workAnimCode,
				Code = workAnimCode,
				AnimationSpeed = 1.0f,
				BlendMode = EnumAnimationBlendMode.Add,
				EaseInSpeed = 3f,
				EaseOutSpeed = 3f
			}.Init());
		}

		return entity.World.ElapsedMilliseconds - workStartedAtMs < workDurationMs;
	}

	protected override void ApplyInteractionEffect()
	{
	}

	public override void FinishExecute(bool cancelled)
	{
		entity.AnimManager.StopAnimation(workAnimCode);
		if (workStartedAtMs != 0L) SetBenchState("empty");

		benchPos = null;
		benchLookPos = null;

		base.FinishExecute(cancelled);

		lastExecution = entity.World.ElapsedMilliseconds;
	}

	// The stone on the bench is a block variant, so it shows for every player without a block entity.
	private void SetBenchState(string state)
	{
		if (benchPos == null) return;
		IBlockAccessor ba = entity.World.BlockAccessor;
		Block block = ba.GetBlock(benchPos);
		if (!IsBench(block) || block.Variant["state"] == state) return;
		Block swapped = entity.World.GetBlock(block.CodeWithVariant("state", state));
		if (swapped != null) ba.ExchangeBlock(swapped.Id, benchPos);
	}

	private BlockPos FindAdjacentStandSpot(BlockPos bench, IBlockAccessor ba)
	{
		BlockPos best = null;
		double bestSq = double.MaxValue;
		foreach (BlockFacing facing in BlockFacing.HORIZONTALS)
		{
			BlockPos candidate = new BlockPos(bench.X + facing.Normali.X, bench.Y, bench.Z + facing.Normali.Z, bench.dimension);
			if (!IsStandable(candidate, ba)) continue;

			double dx = candidate.X + 0.5 - entity.Pos.X;
			double dz = candidate.Z + 0.5 - entity.Pos.Z;
			double dsq = dx * dx + dz * dz;
			if (dsq < bestSq)
			{
				bestSq = dsq;
				best = candidate;
			}
		}
		return best;
	}

	private static bool IsStandable(BlockPos pos, IBlockAccessor ba)
	{
		Block foot = ba.GetBlock(pos);
		Block head = ba.GetBlock(pos.UpCopy());
		Block below = ba.GetBlock(pos.DownCopy());
		bool footClear = foot.CollisionBoxes == null || foot.CollisionBoxes.Length == 0;
		bool headClear = head.CollisionBoxes == null || head.CollisionBoxes.Length == 0;
		bool grounded = below.CollisionBoxes != null && below.CollisionBoxes.Length != 0;
		return footClear && headClear && grounded;
	}

	private BlockPos FindBench(BlockPos ws)
	{
		IBlockAccessor ba = entity.World.BlockAccessor;
		BlockPos tmp = new BlockPos(ws.dimension);
		BlockPos best = null;
		int bestSq = int.MaxValue;
		for (int dx = -BenchSearchRadius; dx <= BenchSearchRadius; dx++)
		{
			for (int dy = -2; dy <= 2; dy++)
			{
				for (int dz = -BenchSearchRadius; dz <= BenchSearchRadius; dz++)
				{
					tmp.Set(ws.X + dx, ws.Y + dy, ws.Z + dz);
					if (!IsBench(ba.GetBlock(tmp))) continue;
					int dsq = dx * dx + dy * dy + dz * dz;
					if (dsq < bestSq)
					{
						bestSq = dsq;
						best = tmp.Copy();
					}
				}
			}
		}
		return best;
	}

	internal static bool IsBench(Block block)
	{
		return block?.Code?.Domain == "vsvillage" && block.Code.Path.StartsWith("masonbench-");
	}

	private bool IsStonemason()
	{
		return entity?.Code?.Path?.EndsWith("-stonemason") == true;
	}
}
