using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.Datastructures;
using Vintagestory.API.MathTools;
using Vintagestory.GameContent;

namespace VsVillage;

public class AiTaskVillagerFillTrough : AiTaskGotoAndInteract
{
	private BlockEntityTrough nearestTrough;
	private bool fillingPending;

	private BlockPos lastTroughPos;

	private Dictionary<BlockPos, long> recentlyFilledTroughs;

	private long troughCooldownMs = 60000L;

	// Trough claiming so multiple shepherds don't converge on the same one. Owner dict + separate timestamp dict for stale-claim expiry.
	private static readonly ConcurrentDictionary<BlockPos, long> TroughClaimOwner =
		new ConcurrentDictionary<BlockPos, long>();
	private static readonly ConcurrentDictionary<BlockPos, long> TroughClaimTime =
		new ConcurrentDictionary<BlockPos, long>();

	// How long a claim is valid before being treated as stale (ms).
	private const long TroughClaimExpiryMs = 120_000L;

	public AiTaskVillagerFillTrough(EntityAgent entity, JsonObject taskConfig, JsonObject aiConfig)
		: base(entity, taskConfig, aiConfig)
	{
		recentlyFilledTroughs = new Dictionary<BlockPos, long>();
		if (taskConfig["troughCooldownSeconds"] != null)
		{
			troughCooldownMs = taskConfig["troughCooldownSeconds"].AsInt(60) * 1000;
		}
	}

	public override bool CanEverRun => base.CanEverRun && IsShepherd();

	protected override Vec3d GetTargetPos()
	{
		if (fillingPending) return null;
		if (!IsShepherd())
		{
			return null;
		}

		// Release our previous claim and evict globally-stale entries so they
		// don't permanently prevent other shepherds from accessing those troughs.
		ReleaseClaim(lastTroughPos);
		PurgeExpiredClaims(entity.World.ElapsedMilliseconds);

		POIRegistry poiReg = SystemCache<POIRegistry>.Get(entity.Api);
		Vec3d myPos = entity.Pos.XYZ;
		BlockPos skipPos = lastTroughPos;
		nearestTrough = null;

		// Match BOTH BlockEntityTrough (large trough) and BlockEntityTroughMiniBowl
		// (small trough) - they share no common base class beyond IPointOfInterest, so
		// we fall back to a block-code check for anything that isn't BlockEntityTrough.
		if (skipPos != null)
		{
			nearestTrough = poiReg.GetNearestPoi(myPos, base.maxDistance,
				poi => IsTroughPoi(poi) && !IsClaimedByOther(GetTroughPos(poi))
				    && !GetTroughPos(poi).Equals(skipPos) && isEmptyTrough(poi)) as BlockEntityTrough;
		}
		if (nearestTrough == null)
		{
			nearestTrough = poiReg.GetNearestPoi(myPos, base.maxDistance,
				poi => IsTroughPoi(poi) && !IsClaimedByOther(GetTroughPos(poi))
				    && isEmptyTrough(poi)) as BlockEntityTrough;
		}
		if (nearestTrough == null && skipPos != null)
		{
			nearestTrough = poiReg.GetNearestPoi(myPos, base.maxDistance,
				poi => IsTroughPoi(poi) && !IsClaimedByOther(GetTroughPos(poi))
				    && !GetTroughPos(poi).Equals(skipPos) && isValidTrough(poi)) as BlockEntityTrough;
		}
		if (nearestTrough == null)
		{
			nearestTrough = poiReg.GetNearestPoi(myPos, base.maxDistance,
				poi => IsTroughPoi(poi) && !IsClaimedByOther(GetTroughPos(poi))
				    && isValidTrough(poi)) as BlockEntityTrough;
		}
		if (nearestTrough == null)
		{
			return null;
		}

		// Claim this trough so other shepherds pick a different one.
		lastTroughPos = nearestTrough.Pos.Copy();
		ClaimTrough(lastTroughPos);

		return GetTroughApproachPos(nearestTrough);
	}

	// Returns true for any block entity that represents a creature trough,
	// regardless of whether it is the large (BlockEntityTrough) or small
	// (BlockEntityTroughMiniBowl / any other VS variant) trough type.
	private static bool IsTroughPoi(IPointOfInterest poi)
	{
		if (poi is BlockEntityTrough) return true;
		if (poi is BlockEntity be)
			return be.Block?.Code?.Path?.Contains("trough") == true;
		return false;
	}

	private static BlockPos GetTroughPos(IPointOfInterest poi)
	{
		return (poi as BlockEntity)?.Pos;
	}

	private Vec3d GetTroughApproachPos(BlockEntityTrough trough)
	{
		IBlockAccessor ba = entity.World.BlockAccessor;
		BlockPos troughPos = trough.Pos;
		Vec3d myPos = entity.Pos.XYZ;
		Vec3d bestPos = null;
		double bestDist = double.MaxValue;
		foreach (BlockFacing facing in BlockFacing.HORIZONTALS)
		{
			BlockPos neighborPos = troughPos.AddCopy(facing.Normali.X, 0, facing.Normali.Z);
			Block neighborBlock = ba.GetBlock(neighborPos);
			if (neighborBlock.Code == null) continue;
			string blockPath = neighborBlock.Code.Path;

			// Skip solid fence panels but keep gates/doors (closed gates have collision but villagers push through).
			if (blockPath.Contains("fence") && !blockPath.Contains("gate")) continue;

			Block below = ba.GetBlock(neighborPos.DownCopy());
			bool groundSolid = below.CollisionBoxes != null && below.CollisionBoxes.Length != 0;
			if (!groundSolid) continue;

			bool isGate = blockPath.Contains("gate") || blockPath.Contains("door");
			bool neighborClear = isGate
				|| neighborBlock.CollisionBoxes == null
				|| neighborBlock.CollisionBoxes.Length == 0;
			Block above = ba.GetBlock(neighborPos.UpCopy());
			bool headClear = above.CollisionBoxes == null || above.CollisionBoxes.Length == 0;

			if (neighborClear && headClear)
			{
				Vec3d candidate = neighborPos.ToVec3d().Add(0.5, 0.0, 0.5);
				double dist = candidate.SquareDistanceTo(myPos);
				if (dist < bestDist)
				{
					bestDist = dist;
					bestPos = candidate;
				}
			}
		}
		// Return null rather than navigating into the solid trough block.
		return bestPos;
	}

	protected override bool InteractionPossible()
	{
		if (nearestTrough == null)
		{
			return false;
		}
		Vec3d troughCenter = nearestTrough.Pos.ToVec3d().Add(0.5, 0.5, 0.5);
		return entity.Pos.SquareDistanceTo(troughCenter) < 4.0;
	}

	private bool isEmptyTrough(IPointOfInterest poi)
	{
		if (!(poi is BlockEntityTrough blockEntityTrough) || IsTroughOnCooldown(blockEntityTrough.Pos))
		{
			return false;
		}
		return blockEntityTrough.Inventory[0]?.Empty ?? true;
	}

	protected override void ApplyInteractionEffect()
	{
		if (!IsShepherd() || nearestTrough == null)
		{
			return;
		}
		ItemSlot itemSlot = BuildFillSlot(nearestTrough);
		if (itemSlot == null)
		{
			return;
		}
		ContentConfig contentConfig = ItemSlotTrough.getContentConfig(entity.Api.World, nearestTrough.contentConfigs, itemSlot);
		if (contentConfig != null)
		{
			entity.AnimManager.StartAnimation(new AnimationMetaData
			{
				Animation = "hoe-till",
				Code = "hoe-till",
				AnimationSpeed = 1f,
				BlendMode = EnumAnimationBlendMode.Average
			}.Init());
			BlockEntityTrough capturedTrough = nearestTrough;
			BlockPos claimPos = capturedTrough.Pos.Copy();
			fillingPending = true;
			entity.World.RegisterCallback(delegate
			{
				try
				{
					if (entity.Alive && entity.World.BlockAccessor.GetBlockEntity(claimPos) == capturedTrough)
						PerformFilling(itemSlot, contentConfig, capturedTrough);
				}
				finally
				{
					fillingPending = false;
					ReleaseClaim(claimPos);
				}
			}, 1500);
		}
		else
		{
			// No valid content config - release the claim immediately so another
			// shepherd can try a different item or the trough isn't locked forever.
			ReleaseClaim(nearestTrough.Pos);
		}
	}

	public override void FinishExecute(bool cancelled)
	{
		entity.AnimManager.StopAnimation("hoe-till");
		base.FinishExecute(cancelled);
		// Successful interaction schedules the fill; retain ownership until that callback completes.
		if (!fillingPending) ReleaseClaim(lastTroughPos);
	}

	internal static void ClearStatics()
	{
		TroughClaimOwner.Clear();
		TroughClaimTime.Clear();
	}

	private bool IsShepherd()
	{
		return entity != null && entity.Code != null && entity.Code.Path != null && entity.Code.Path.EndsWith("-shepherd");
	}

	private bool IsTroughOnCooldown(BlockPos pos)
	{
		long elapsedMilliseconds = entity.World.ElapsedMilliseconds;
		// Fast path: nothing has been filled recently - no allocation needed.
		if (recentlyFilledTroughs.Count == 0) return false;
		// Purge expired entries; only allocate the removal list when there are entries.
		List<BlockPos> list = null;
		foreach (KeyValuePair<BlockPos, long> recentlyFilledTrough in recentlyFilledTroughs)
		{
			if (elapsedMilliseconds - recentlyFilledTrough.Value > troughCooldownMs)
			{
				(list ??= new List<BlockPos>()).Add(recentlyFilledTrough.Key);
			}
		}
		if (list != null)
		{
			for (int i = 0; i < list.Count; i++)
				recentlyFilledTroughs.Remove(list[i]);
		}
		return recentlyFilledTroughs.TryGetValue(pos, out long value) && elapsedMilliseconds - value < troughCooldownMs;
	}

	private void MarkTroughFilled(BlockPos pos)
	{
		recentlyFilledTroughs[pos.Copy()] = entity.World.ElapsedMilliseconds;
	}

	private void PerformFilling(ItemSlot itemSlot, ContentConfig contentConfig, BlockEntityTrough trough)
	{
		if (trough == null) return;

		int transferred = itemSlot.TryPutInto(entity.World, trough.Inventory[0], contentConfig.QuantityPerFillLevel);
		if (transferred > 0)
		{
			// Only mark filled and show particles when food was actually placed.
			trough.Inventory[0].MarkDirty();
			MarkTroughFilled(trough.Pos);
			SimpleParticleProperties simpleParticleProperties = new SimpleParticleProperties(10f, 15f, ColorUtil.ToRgba(255, 255, 233, 83), trough.Position.AddCopy(-0.4, 0.8, -0.4), trough.Position.AddCopy(-0.6, 0.8, -0.6), new Vec3f(-0.25f, 0f, -0.25f), new Vec3f(0.25f, 0f, 0.25f), 2f, 1f, 0.2f);
			simpleParticleProperties.MinPos = trough.Position.AddCopy(0.5, 1.0, 0.5);
			entity.World.SpawnParticles(simpleParticleProperties);
		}
		entity.AnimManager.StopAnimation("hoe-till");
	}

	private bool isValidTrough(IPointOfInterest poi)
	{
		if (!(poi is BlockEntityTrough blockEntityTrough) || IsTroughOnCooldown(blockEntityTrough.Pos))
		{
			return false;
		}
		ItemSlot itemSlot = blockEntityTrough.Inventory[0];
		if (itemSlot == null || itemSlot.Empty)
		{
			return true;
		}
		int stackSize = itemSlot.StackSize;
		int maxStackSize = itemSlot.Itemstack.Collectible.MaxStackSize;
		return stackSize < maxStackSize;
	}

	// === Feed selection ===

	// Pasture with no fence returns no pen cells, so the served animals are taken from a radius instead.
	private const float UnfencedFeedRadius = 12f;
	private const float FeedYScan = 5f;

	// Topping up keeps whatever is already in the trough. Only an empty one gets a fresh choice.
	private ItemSlot BuildFillSlot(BlockEntityTrough trough)
	{
		ItemStack existing = trough.Inventory[0].Itemstack;
		if (existing != null)
		{
			ItemStack topUp = existing.Clone();
			topUp.StackSize = 16;
			return new DummySlot(topUp);
		}

		ItemStack picked = PickFeedFor(trough);
		if (picked != null)
		{
			return new DummySlot(picked);
		}

		// Nothing identifiable penned with it - the old fixed choice, so an undetected pen still gets fed.
		Item flax = entity.World.GetItem(new AssetLocation("grain-flax"));
		return flax == null ? null : new DummySlot(new ItemStack(flax, 16));
	}

	// Scores every content this trough accepts against the diets of the animals it actually serves,
	// weighted by headcount so the majority species wins a mixed pen.
	private ItemStack PickFeedFor(BlockEntityTrough trough)
	{
		ContentConfig[] configs = trough.contentConfigs;
		if (configs == null || configs.Length == 0) return null;

		Dictionary<string, DietCount> served = GatherServedDiets(trough);
		if (served.Count == 0) return null;

		ItemStack best = null;
		int bestScore = 0;
		foreach (ContentConfig cfg in configs)
		{
			// Wildcard contents (pressedmash-*) never resolve to one stack, so they are not fillable.
			ItemStack stack = cfg?.Content?.ResolvedItemstack;
			if (stack == null) continue;

			int score = 0;
			foreach (KeyValuePair<string, DietCount> pair in served)
			{
				if (pair.Value.Diet.Matches(stack)) score += pair.Value.Count;
			}
			// Strict > holds the first config in JSON order on a tie, so refills stay on one food.
			if (score > bestScore)
			{
				bestScore = score;
				best = stack;
			}
		}

		if (best == null) return null;
		ItemStack fill = best.Clone();
		fill.StackSize = 16;
		return fill;
	}

	// Pen is rooted on the trough, not the workstation: a shepherd tends pens she does not stand in,
	// and each trough has to be judged by the animals penned with it.
	private Dictionary<string, DietCount> GatherServedDiets(BlockEntityTrough trough)
	{
		var served = new Dictionary<string, DietCount>();
		BlockPos troughPos = trough.Pos;
		BlockTroughBase troughBlock = trough.Block as BlockTroughBase;

		HashSet<(int x, int z)> cells = VillagerHireRequirementChecker.GetPenCells(troughPos, entity.Api);
		float radius = cells.Count == 0 ? UnfencedFeedRadius : CellReach(cells, troughPos);

		Vec3d centre = troughPos.ToVec3d().Add(0.5, 0.5, 0.5);
		Entity[] nearby = entity.World.GetEntitiesAround(centre, radius, FeedYScan);
		foreach (Entity e in nearby)
		{
			if (!VillagerHireRequirementChecker.IsLivestockEntity(e)) continue;

			BlockPos ePos = e.Pos.XYZ.AsBlockPos;
			if (cells.Count > 0 && !cells.Contains((ePos.X, ePos.Z))) continue;

			// Vanilla refuses the wrong-size trough at eat time, so filling for these feeds nobody.
			string path = e.Code.Path;
			if (troughBlock != null && troughBlock.UnsuitableForEntity(path)) continue;

			if (served.TryGetValue(path, out DietCount hit))
			{
				served[path] = new DietCount(hit.Diet, hit.Count + 1);
				continue;
			}

			CreatureDiet diet = e.Properties?.Attributes?["creatureDiet"].AsObject<CreatureDiet>();
			if (diet == null) continue;
			served[path] = new DietCount(diet, 1);
		}
		return served;
	}

	// Cells reach MaxPenRadius per axis, so a radius cut to one axis would clip the pen's corners.
	private static float CellReach(HashSet<(int x, int z)> cells, BlockPos from)
	{
		double worstSq = 0.0;
		foreach (var (cx, cz) in cells)
		{
			double dx = cx - from.X;
			double dz = cz - from.Z;
			double sq = dx * dx + dz * dz;
			if (sq > worstSq) worstSq = sq;
		}
		return (float)Math.Sqrt(worstSq) + 2f;
	}

	private readonly struct DietCount
	{
		public readonly CreatureDiet Diet;
		public readonly int Count;

		public DietCount(CreatureDiet diet, int count)
		{
			Diet = diet;
			Count = count;
		}
	}

	// === Claim helpers ===

	private bool IsClaimedByOther(BlockPos pos)
	{
		if (pos == null) return false;
		if (!TroughClaimOwner.TryGetValue(pos, out long owner)) return false;
		if (owner == entity.EntityId) return false; // our own claim
		// Treat the claim as void if it has expired.
		if (TroughClaimTime.TryGetValue(pos, out long claimedAt)
		    && entity.World.ElapsedMilliseconds - claimedAt > TroughClaimExpiryMs)
		{
			TroughClaimOwner.TryRemove(pos, out _);
			TroughClaimTime.TryRemove(pos, out _);
			return false;
		}
		return true;
	}

	private void ClaimTrough(BlockPos pos)
	{
		if (pos == null) return;
		TroughClaimOwner[pos] = entity.EntityId;
		TroughClaimTime[pos]  = entity.World.ElapsedMilliseconds;
	}

	private static void ReleaseClaim(BlockPos pos)
	{
		if (pos == null) return;
		TroughClaimOwner.TryRemove(pos, out _);
		TroughClaimTime.TryRemove(pos, out _);
	}

	// Caller passes world tick time (entity.World.ElapsedMilliseconds) so the clock matches the other claim methods.
	private static void PurgeExpiredClaims(long now)
	{
		foreach (BlockPos pos in TroughClaimTime.Keys)
		{
			if (TroughClaimTime.TryGetValue(pos, out long t) && now - t > TroughClaimExpiryMs)
			{
				TroughClaimOwner.TryRemove(pos, out _);
				TroughClaimTime.TryRemove(pos, out _);
			}
		}
	}
}
