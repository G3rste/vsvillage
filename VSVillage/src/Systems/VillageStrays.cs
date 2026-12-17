using System;
using System.Collections.Generic;
using System.Linq;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;
using Vintagestory.GameContent;

namespace VsVillage;

// Village addons place villagers through spawners that never say which village they belong to.
// Without one a villager has no bed or job, cannot use waypoints and is not rescued when stuck.
// This settles a generated village once (and applies an enabled existing-village overflow choice
// once): waits until its chunks and fixtures have loaded, takes in addon villagers, adds missing
// beds/houses, then records the work on the village so later ticks leave it alone.
public class VillageStrays : ModSystem
{
	private const int TickMs = 5000;
	// Beds and stations register as their chunks load, so let the count stop changing first.
	private const int SettledTicks = 3;
	// Safety cap for a village that keeps failing to become settled (for example terrain or claims
	// blocking every house site); it is written off instead of costing a pass every 5 seconds forever.
	private const int MaxSettlePasses = 20;
	private const int Margin = 8;
	// Bits recorded on Village.SettlementApplied so each village's settlement runs once.
	private const int AppliedGenerated = 1, AppliedBasic = 2, AppliedAddBeds = 4, AppliedRemoveVillagers = 8;

	private sealed class Watch { public int Ticks, Fixtures, Passes; }

	private readonly Dictionary<string, Watch> watches = new Dictionary<string, Watch>();
	private ICoreServerAPI sapi;
	private VillageManager manager;
	private VillageHousing housing;
	private VillageGenerator generator;
	private VillageResidents residents;
	private long listener;

	public override bool ShouldLoad(EnumAppSide side) => side == EnumAppSide.Server;

	public override void StartServerSide(ICoreServerAPI api)
	{
		sapi = api;
		manager = api.ModLoader.GetModSystem<VillageManager>();
		generator = api.ModLoader.GetModSystem<VillageGenerator>();
		residents = api.ModLoader.GetModSystem<VillageResidents>();
		housing = api.ModLoader.GetModSystem<VillageHousing>();
		listener = api.Event.RegisterGameTickListener(OnTick, TickMs);
	}

	public override void Dispose()
	{
		if (sapi == null) return;
		sapi.Event.UnregisterGameTickListener(listener);
		watches.Clear();
	}

	// Null only when never assigned. Dismissing a villager leaves an empty id, and someone a player
	// dismissed must not move back in.
	internal static bool IsStray(Entity entity) =>
		entity.Alive && entity.GetBehavior<EntityBehaviorVillager>() is { VillageId: null };

	private void OnTick(float dt)
	{
		if (sapi.World.AllOnlinePlayers.Length == 0) return;
		Pass();
	}

	private static int AppliedBit(Village village, EnumOverflow mode)
	{
		if (village.MakesRoom) return AppliedGenerated;
		return mode switch
		{
			EnumOverflow.AddBeds => AppliedAddBeds,
			EnumOverflow.RemoveVillagers => AppliedRemoveVillagers,
			_ => AppliedBasic
		};
	}

	internal void Pass()
	{
		foreach (Village village in manager.Villages.Values)
		{
			if (village == null || village.Pos == null || village.ClaimStart == null || village.ClaimEnd == null) continue;
			EnumOverflow mode = generator?.Config?.ModeFor(village) ?? EnumOverflow.Disabled;
			int bit = AppliedBit(village, mode);
			if ((village.SettlementApplied & bit) != 0)
			{
				watches.Remove(village.Id);
				continue;
			}
			if (!Settled(village)) continue;

			bool done;
			try
			{
				done = Settle(village, mode);
			}
			catch (Exception ex)
			{
				sapi.Logger.Error("[VsVillage] Could not settle village '{0}': {1}", village.Name, ex.Message);
				done = true;
			}
			if (done)
			{
				village.SettlementApplied |= bit;
				if (!village.MakesRoom) village.SettlementApplied |= AppliedBasic;
				watches.Remove(village.Id);
				housing?.Release(village.Id);
				continue;
			}
			if (!watches.TryGetValue(village.Id, out Watch watch)) watches[village.Id] = watch = new Watch();
			if (++watch.Passes >= MaxSettlePasses)
			{
				sapi.Logger.Warning("[VsVillage] Village '{0}' still had unresolved beds after {1} passes; leaving it as it is.", village.Name, watch.Passes);
				village.SettlementApplied |= bit;
				if (!village.MakesRoom) village.SettlementApplied |= AppliedBasic;
				watches.Remove(village.Id);
				housing?.Release(village.Id);
			}
		}
	}

	// Members whose bed is gone. They pick a free one themselves at bedtime, if there is one.
	private Village HomelessIn(Entity entity)
	{
		if (!entity.Alive || entity.GetBehavior<EntityBehaviorVillager>() is not { } villager || string.IsNullOrEmpty(villager.VillageId)) return null;
		Village village = villager.Village;
		if (village?.ClaimStart == null || (villager.Bed is { } bed && !IsGone(bed))) return null;
		return village;
	}

	// An unloaded bed cannot be judged.
	private bool IsGone(BlockPos bed) =>
		sapi.World.BlockAccessor.GetChunkAtBlockPos(bed) != null && !IsUsable(bed, true);

	private bool Settled(Village village)
	{
		if (!IsLoaded(village))
		{
			watches.Remove(village.Id);
			return false;
		}
		int fixtures = village.Workstations.Count * 1000 + village.Beds.Count;
		if (!watches.TryGetValue(village.Id, out Watch watch)) watches[village.Id] = watch = new Watch { Fixtures = fixtures };
		if (watch.Fixtures != fixtures)
		{
			watch.Fixtures = fixtures;
			watch.Ticks = 0;
		}
		return ++watch.Ticks >= SettledTicks;
	}

	private static bool IsResident(Village village, Entity entity) =>
		entity.Alive && entity.GetBehavior<EntityBehaviorVillager>()?.VillageId == village.Id;

	private bool IsLoaded(Village village)
	{
		if (village.ClaimStart == null || village.ClaimEnd == null) return false;
		Cuboidi area = new Cuboidi(village.ClaimStart, village.ClaimEnd);
		for (int cx = area.MinX / 32; cx <= area.MaxX / 32; cx++)
			for (int cz = area.MinZ / 32; cz <= area.MaxZ / 32; cz++)
				if (sapi.World.BlockAccessor.GetChunk(cx, 0, cz) == null) return false;
		return true;
	}

	// Returns true when this village is settled (or there is nothing more we can safely do), false
	// when another pass should continue the work (more beds/houses to add or added beds to audit).
	private bool Settle(Village village, EnumOverflow mode)
	{
		List<Entity> strays = new List<Entity>();
		foreach (Entity entity in sapi.World.LoadedEntities.Values)
		{
			if (!IsStray(entity) || !village.FootprintContains((int)entity.Pos.X, (int)entity.Pos.Z, Margin)) continue;
			strays.Add(entity);
		}
		strays = strays.Where(entity => !TakeBack(village, entity)).ToList();

		// A bed that went without being broken stays listed, and would be picked over and over.
		foreach (BlockPos gone in village.Beds.Keys.Where(IsGone).ToList()) village.Beds.Remove(gone);

		List<Entity> walking = null;
		if (mode == EnumOverflow.AddBeds && housing != null)
		{
			walking = sapi.World.LoadedEntities.Values.Where(entity => IsResident(village, entity)).Concat(strays).ToList();
			housing.CheckBeds(village, walking);
		}

		int homeless = sapi.World.LoadedEntities.Values.Count(entity => HomelessIn(entity) == village);
		int free = village.Beds.Values.Count(bed => bed?.Pos != null && bed.OwnerId < 0 && IsUsable(bed.Pos, true));
		int needed = strays.Count + homeless - free;
		int added = 0;
		// In a new village a bed a player broke later is replaced, but no house goes up for it.
		if (needed > 0 && mode == EnumOverflow.AddBeds && housing != null)
			added = housing.MakeRoom(village, needed, village.MakesRoom ? strays.Count - free : needed, walking);

		int joined = 0;
		var people = strays.Select(e => (e.GetBehavior<EntityBehaviorVillager>().Profession, e.Pos.AsBlockPos)).ToList();
		foreach (var (index, bed, station) in Match(people, village.Workstations.Values, village.Beds.Values, IsUsable))
		{
			Entity entity = strays[index];
			EntityBehaviorVillager villager = entity.GetBehavior<EntityBehaviorVillager>();
			string name = entity.GetBehavior<EntityBehaviorNameTag>()?.DisplayName ?? "";
			bed.OwnerId = entity.EntityId;
			villager.Bed = bed.Pos;
			ShowOwner(bed.Pos, name);
			if (station != null)
			{
				station.OwnerId = entity.EntityId;
				villager.Workstation = station.Pos;
				ShowOwner(station.Pos, name);
			}
			villager.Village = village;
			village.VillagerSaveData[entity.EntityId] = new VillagerData { Id = entity.EntityId, Profession = villager.Profession, Name = name };
			Save(entity);
			joined++;
		}
		if (joined > 0)
			sapi.Logger.Notification("[VsVillage] {0} of {1} villager(s) without a village joined '{2}'.", joined, strays.Count, village.Name);

		if (mode == EnumOverflow.RemoveVillagers)
		{
			RemoveExtra(village, strays);
			return true;
		}

		int unmatched = strays.Count - joined;
		int freeAfter = village.Beds.Values.Count(bed => bed?.Pos != null && bed.OwnerId < 0 && IsUsable(bed.Pos, true));
		if (unmatched + homeless > freeAfter)
		{
			// Another pass can add the rest only if this pass actually made room.
			if (mode == EnumOverflow.AddBeds && added > 0) return false;
			return true;
		}
		if (mode == EnumOverflow.AddBeds && village.ExtraBeds > 0 && housing != null)
		{
			// Newly placed beds are checked for reachability over subsequent passes; stop once the
			// audit queue is drained, not every 5 seconds forever.
			if (added > 0 || housing.PendingBedChecks(village) != 0) return false;
		}
		return true;
	}

	// Only those still without a village. A village with no beds at all is not overfull, just different.
	private void RemoveExtra(Village village, List<Entity> strays)
	{
		if (village.Beds.Count == 0 || residents?.IsLeftToEarth(village) == true) return;
		int removed = 0;
		foreach (Entity entity in strays)
		{
			if (!IsStray(entity)) continue;
			entity.Die(EnumDespawnReason.Removed);
			removed++;
		}
		if (removed == 0) return;
		village.SpawnersOff = true;
		sapi.Logger.Notification("[VsVillage] Removed {0} villager(s) without a bed from '{1}', as set in villageconfig.json.", removed, village.Name);
	}

	// Already a resident, but the server stopped before their chunk was saved.
	private bool TakeBack(Village village, Entity entity)
	{
		if (!village.VillagerSaveData.ContainsKey(entity.EntityId)) return false;
		EntityBehaviorVillager villager = entity.GetBehavior<EntityBehaviorVillager>();
		villager.Village = village;
		villager.Bed = village.Beds.Values.FirstOrDefault(bed => bed.OwnerId == entity.EntityId)?.Pos;
		villager.Workstation = village.Workstations.Values.FirstOrDefault(ws => ws.OwnerId == entity.EntityId)?.Pos;
		Save(entity);
		return true;
	}

	// A villager standing still does not get their chunk saved by itself.
	private void Save(Entity entity) => sapi.World.BlockAccessor.GetChunkAtBlockPos(entity.Pos.AsBlockPos)?.MarkModified();

	private void ShowOwner(BlockPos pos, string name)
	{
		if (sapi.World.BlockAccessor.GetBlockEntity(pos) is not BlockEntityVillagerPOI poi) return;
		poi.OwnerName = name;
		poi.MarkDirty();
	}

	private bool IsUsable(BlockPos pos, bool isBed)
	{
		BlockEntity be = sapi.World.BlockAccessor.GetBlockEntity(pos);
		return isBed ? be is BlockEntityVillagerBed : be is BlockEntityVillagerWorkstation;
	}

	// One bed each, and those who can work go first. Anyone left without a bed stays as they are.
	internal static List<(int Person, VillagerBed Bed, VillagerWorkstation Station)> Match(
		List<(EnumVillagerProfession Profession, BlockPos Pos)> people,
		IEnumerable<VillagerWorkstation> stations, IEnumerable<VillagerBed> beds, System.Func<BlockPos, bool, bool> usable)
	{
		var result = new List<(int, VillagerBed, VillagerWorkstation)>();
		List<VillagerBed> freeBeds = beds.Where(b => b?.Pos != null && b.OwnerId < 0 && usable(b.Pos, true)).ToList();
		List<VillagerWorkstation> freeStations = stations.Where(s => s?.Pos != null && s.OwnerId < 0 && usable(s.Pos, false)).ToList();

		var jobs = new VillagerWorkstation[people.Count];
		for (int i = 0; i < people.Count; i++)
		{
			var (profession, at) = people[i];
			jobs[i] = freeStations.Where(s => s.Profession == profession).MinBy(s => s.Pos.DistanceSqTo(at.X, at.Y, at.Z));
			if (jobs[i] != null) freeStations.Remove(jobs[i]);
		}
		foreach (int i in Enumerable.Range(0, people.Count)
			.OrderBy(i => people[i].Profession == EnumVillagerProfession.mayor ? 0 : jobs[i] != null ? 1 : 2))
		{
			if (freeBeds.Count == 0) break;
			BlockPos near = jobs[i]?.Pos ?? people[i].Pos;
			VillagerBed bed = freeBeds.MinBy(b => b.Pos.DistanceSqTo(near.X, near.Y, near.Z));
			freeBeds.Remove(bed);
			result.Add((i, bed, jobs[i]));
		}
		return result;
	}
}
