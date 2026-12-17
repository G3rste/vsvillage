using System.Text;
using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.API.Datastructures;

namespace VsVillage;

public class BlockEntityVillagerGuardPost : BlockEntityVillagerPOI
{
	// Second copy of the two watches, saved in this block's own chunk. The village record stays the
	// live one; this is what re-seeds it when the post re-registers, instead of coming back empty.
	public long DayOwnerId = -1L;

	public long NightOwnerId = -1L;

	public override void AddToVillage(Village village)
	{
		// Chunk reload re-runs registration whenever the cached village id/name drifts. Overwriting
		// the entry here wiped both watches, which is what emptied posts after a reload.
		if (village.GuardPosts.ContainsKey(Pos)) return;

		village.GuardPosts[Pos] = new VillagerGuardPost
		{
			Pos = Pos,
			DayOwnerId = DayOwnerId,
			NightOwnerId = NightOwnerId
		};
		Api?.Logger.Notification("[VsVillage] Guard post at " + Pos + " registered to village '" + village.Name +
			"' (day " + DayOwnerId + ", night " + NightOwnerId + ").");
	}

	// Called by every path that changes an owner, so the block copy never drifts from the village.
	public void SyncFromVillage(VillagerGuardPost post)
	{
		if (post == null) return;
		DayOwnerId = post.DayOwnerId;
		NightOwnerId = post.NightOwnerId;
		MarkDirty();
	}

	public override void FromTreeAttributes(ITreeAttribute tree, IWorldAccessor worldAccessForResolve)
	{
		base.FromTreeAttributes(tree, worldAccessForResolve);
		DayOwnerId = tree.GetLong("guardDayOwnerId", -1L);
		NightOwnerId = tree.GetLong("guardNightOwnerId", -1L);
	}

	public override void ToTreeAttributes(ITreeAttribute tree)
	{
		base.ToTreeAttributes(tree);
		tree.SetLong("guardDayOwnerId", DayOwnerId);
		tree.SetLong("guardNightOwnerId", NightOwnerId);
	}

	// Two owners, so the POI base's single OwnerName cannot represent this block. Opting out keeps
	// the base from writing a half-truth; GetBlockInfo resolves both names live instead.
	protected override long GetCurrentOwnerId(Village village)
	{
		return -1L;
	}

	public override void RemoveFromVillage(Village village)
	{
		if (village == null || !village.GuardPosts.TryGetValue(Pos, out VillagerGuardPost post)) return;

		ReleaseGuard(post.DayOwnerId);
		ReleaseGuard(post.NightOwnerId);
		village.GuardPosts.Remove(Pos);
	}

	public override bool BelongsToVillage(Village village)
	{
		if (village.Id == base.VillageId && village.Name == base.VillageName)
		{
			return village.GuardPosts.ContainsKey(Pos);
		}
		return false;
	}

	// Unloaded guards keep a stale post attribute; GuardDuty.ValidateAssignment clears those on next tick.
	private void ReleaseGuard(long ownerId)
	{
		if (ownerId == -1L) return;
		EntityBehaviorVillager beh = Api?.World.GetEntityById(ownerId)?.GetBehavior<EntityBehaviorVillager>();
		if (beh == null) return;
		beh.GuardPost = null;
		beh.GuardShift = EnumGuardShift.none;
	}

	public override void GetBlockInfo(IPlayer forPlayer, StringBuilder dsc)
	{
		base.GetBlockInfo(forPlayer, dsc);

		Village village = Api?.ModLoader.GetModSystem<VillageManager>()?.GetVillage(VillageId);
		if (village == null || !village.GuardPosts.TryGetValue(Pos, out VillagerGuardPost post)) return;

		dsc.AppendLine().Append(Lang.Get("vsvillage:guardpost-day-watch", OwnerNameOf(village, post.DayOwnerId)));
		dsc.AppendLine().Append(Lang.Get("vsvillage:guardpost-night-watch", OwnerNameOf(village, post.NightOwnerId)));
	}

	private static string OwnerNameOf(Village village, long ownerId)
	{
		if (ownerId != -1L && village.VillagerSaveData.TryGetValue(ownerId, out VillagerData data))
			return data.Name;
		return Lang.Get("vsvillage:nobody");
	}
}
