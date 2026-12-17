using System;
using System.Collections.Generic;
using System.Linq;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.Datastructures;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;

namespace VsVillage;

// Saved with the village as a number. Do not renumber.
public enum EnumResidentState
{
	Pending = 0,
	// Its own spawners, or a player, brought people in.
	Inhabited = 1,
	Populated = 2,
	// Founded by a player, so nobody moves in unasked.
	NotGenerated = 3
}

// Moves one villager in per workstation, as long as there is a bed. Runs at most once per village.
public class VillageResidents : ModSystem
{
	private const string SpawnerEvent = "onattemptspawnerspawn";
	private const string DisabledSpawn = "vsvillage:disabled-village-spawner";
	private const int TickMs = 3000;
	private const int OwnWaitTicks = 4;
	private const int BackupWaitTicks = 30;

	// Their spawners still name "humanoid-villager-*" entities, which no longer exist.
	private static readonly string[] ownTypes = { "simple-", "desert-", "viking-" };
	// Earth Village Regions fills these itself and keeps its own list of who it has spawned.
	private static readonly string[] earthTypes = { "desert-", "viking-", "japangen-", "ind-medium" };

	private sealed class Watch { public int Ticks, Fixtures; }

	private readonly Dictionary<string, Watch> watches = new Dictionary<string, Watch>();
	private ICoreServerAPI sapi;
	private VillageManager manager;
	private VillageGenerator generator;
	private bool earthRegions;
	private long listener;

	public override bool ShouldLoad(EnumAppSide side) => side == EnumAppSide.Server;

	public override void StartServerSide(ICoreServerAPI api)
	{
		sapi = api;
		manager = api.ModLoader.GetModSystem<VillageManager>();
		generator = api.ModLoader.GetModSystem<VillageGenerator>();
		earthRegions = api.ModLoader.IsModEnabled("earthvillageregions");
		api.Event.RegisterEventBusListener(OnSpawner, filterByEventName: SpawnerEvent);
		listener = api.Event.RegisterGameTickListener(OnTick, TickMs);
	}

	public override void Dispose()
	{
		if (sapi == null) return;
		sapi.Event.UnregisterGameTickListener(listener);
		watches.Clear();
	}

	internal static bool IsOwnType(string code) => code != null && ownTypes.Any(code.StartsWith);

	internal static bool IsLeftToEarth(string code, bool earthRegions) => earthRegions && code != null && earthTypes.Any(code.StartsWith);

	internal bool IsLeftToEarth(Village village) => IsLeftToEarth(village.TypeCode, earthRegions);

	private bool Enabled => generator?.Config?.PopulateGeneratedVillages ?? true;

	private void OnTick(float dt)
	{
		IPlayer[] players = sapi.World.AllOnlinePlayers;
		if (players.Length == 0) return;

		foreach (Village village in manager.Villages.Values)
		{
			if (village.Residents != EnumResidentState.Pending || village.Pos == null) continue;
			if (!players.Any(p => p.Entity != null
				&& Math.Abs(p.Entity.Pos.X - village.Pos.X) <= village.Radius + 64
				&& Math.Abs(p.Entity.Pos.Z - village.Pos.Z) <= village.Radius + 64)) continue;
			try
			{
				Check(village);
			}
			catch (Exception ex)
			{
				village.Residents = EnumResidentState.Inhabited;
				sapi.Logger.Error("[VsVillage] Could not populate village '" + village.Id + "': " + ex);
			}
		}
	}

	private void Check(Village village)
	{
		if (!Identify(village) || !Enabled || IsLeftToEarth(village.TypeCode, earthRegions)) return;

		Cuboidi area = Footprint(village);
		// Beds and stations only register once their chunk loads, and villagers load with theirs, so
		// a half-loaded village looks empty when it is not.
		if (!IsLoaded(area))
		{
			watches.Remove(village.Id);
			return;
		}

		if (HasPeople(village, area))
		{
			village.Residents = EnumResidentState.Inhabited;
			watches.Remove(village.Id);
			return;
		}

		int fixtures = village.Workstations.Count * 1000 + village.Beds.Count;
		if (!watches.TryGetValue(village.Id, out Watch watch)) watches[village.Id] = watch = new Watch();
		if (watch.Fixtures != fixtures)
		{
			watch.Fixtures = fixtures;
			watch.Ticks = 0;
		}
		if (village.Workstations.Count == 0 || village.Beds.Count == 0) return;
		if (++watch.Ticks < (IsOwnType(village.TypeCode) ? OwnWaitTicks : BackupWaitTicks)) return;

		watches.Remove(village.Id);
		int spawned = Populate(village);
		if (spawned == 0) return;
		village.Residents = EnumResidentState.Populated;
		sapi.Logger.Notification("[VsVillage] Moved {0} villager(s) into {1} village '{2}' ({3} workstations, {4} beds).",
			spawned, village.TypeCode, village.Name, village.Workstations.Count, village.Beds.Count);
	}

	// False while the answer is not known yet.
	private bool Identify(Village village)
	{
		if (village.TypeCode != null) return true;

		IMapRegion region = sapi.World.BlockAccessor.GetMapChunk(village.Pos.X / 32, village.Pos.Z / 32)?.MapRegion;
		if (region == null) return false;

		// Villages made before the type was saved. The record sits in the region of the corner chunk,
		// which need not be the region of the centre.
		int size = sapi.WorldManager.RegionSize;
		int rx = village.Pos.X / size, rz = village.Pos.Z / size;
		for (int x = rx - 1; x <= rx + 1; x++)
		{
			for (int z = rz - 1; z <= rz + 1; z++)
			{
				GeneratedStructure found = sapi.World.BlockAccessor.GetMapRegion(x, z)?.GeneratedStructures
					.Find(s => s.Group == "village" && s.Location != null && IsCentre(s.Location, village.Pos));
				if (found == null) continue;
				village.TypeCode = found.Code ?? "";
				village.ClaimStart ??= new BlockPos(found.Location.MinX, 0, found.Location.MinZ, 0);
				village.ClaimEnd ??= new BlockPos(found.Location.MaxX, 0, found.Location.MaxZ, 0);
				return true;
			}
		}

		if (village.ClaimStart != null)
		{
			village.TypeCode = "";
			return true;
		}
		// The record may be in a region that is still to load.
		int corner = village.Radius / 2 + 20;
		if (sapi.World.BlockAccessor.GetMapRegion((village.Pos.X - corner) / size, (village.Pos.Z - corner) / size) == null) return false;
		village.Residents = EnumResidentState.NotGenerated;
		return false;
	}

	internal static bool IsCentre(Cuboidi area, BlockPos pos)
	{
		return Math.Abs((area.MinX + area.MaxX) / 2 - pos.X) <= 1 && Math.Abs((area.MinZ + area.MaxZ) / 2 - pos.Z) <= 1;
	}

	internal static Cuboidi Footprint(Village village)
	{
		if (village.ClaimStart != null && village.ClaimEnd != null) return new Cuboidi(village.ClaimStart, village.ClaimEnd);
		int half = village.Radius / 2 + 2;
		return new Cuboidi(village.Pos.X - half, 0, village.Pos.Z - half, village.Pos.X + half, 0, village.Pos.Z + half);
	}

	private bool IsLoaded(Cuboidi area)
	{
		for (int cx = area.MinX / 32; cx <= area.MaxX / 32; cx++)
			for (int cz = area.MinZ / 32; cz <= area.MaxZ / 32; cz++)
				if (sapi.World.BlockAccessor.GetChunk(cx, 0, cz) == null) return false;
		return true;
	}

	private bool HasPeople(Village village, Cuboidi area)
	{
		if (village.VillagerSaveData.Count > 0) return true;
		if (village.Workstations.Values.Any(ws => ws.OwnerId >= 0) || village.Beds.Values.Any(bed => bed.OwnerId >= 0)) return true;

		foreach (Entity entity in sapi.World.LoadedEntities.Values)
		{
			if (!entity.Alive || !Contains(area, (int)entity.Pos.X, (int)entity.Pos.Z, 8)) continue;
			EntityBehaviorVillager villager = entity.GetBehavior<EntityBehaviorVillager>();
			// Someone from another village passing through is not a resident.
			if (villager != null && (string.IsNullOrEmpty(villager.VillageId) || villager.VillageId == village.Id)) return true;
		}
		return false;
	}

	internal static bool Contains(Cuboidi area, int x, int z, int grow)
	{
		return x >= area.MinX - grow && x <= area.MaxX + grow && z >= area.MinZ - grow && z <= area.MaxZ + grow;
	}

	private int Populate(Village village)
	{
		int spawned = 0;
		foreach (var (station, bed) in Match(village.Workstations.Values, village.Beds.Values, IsUsable))
		{
			string role = station.Profession.ToString();
			// One profession covers both kinds of guard.
			if (station.Profession == EnumVillagerProfession.soldier && sapi.World.Rand.Next(2) == 0) role = "archer";
			string sex = sapi.World.Rand.Next(2) == 0 ? "male" : "female";
			EntityProperties type = sapi.World.GetEntityType(new AssetLocation("vsvillage", "villager-" + sex + "-" + role));
			if (type == null) continue;

			Entity entity = sapi.World.ClassRegistry.CreateEntity(type);
			if (entity == null) continue;
			manager.MoveIn(entity, village, station, bed);
			spawned++;
		}
		return spawned;
	}

	private bool IsUsable(BlockPos pos, bool isBed)
	{
		BlockEntity be = sapi.World.BlockAccessor.GetBlockEntity(pos);
		return isBed ? be is BlockEntityVillagerBed : be is BlockEntityVillagerWorkstation;
	}

	// Mayor first, so a village short of beds still has one.
	internal static List<(VillagerWorkstation, VillagerBed)> Match(IEnumerable<VillagerWorkstation> stations, IEnumerable<VillagerBed> beds, System.Func<BlockPos, bool, bool> usable)
	{
		var pairs = new List<(VillagerWorkstation, VillagerBed)>();
		List<VillagerBed> free = beds.Where(b => b?.Pos != null && b.OwnerId < 0 && usable(b.Pos, true)).ToList();
		foreach (VillagerWorkstation station in stations.Where(s => s?.Pos != null && s.OwnerId < 0 && usable(s.Pos, false))
			.OrderBy(s => s.Profession == EnumVillagerProfession.mayor ? 0 : 1).ToList())
		{
			if (free.Count == 0) break;
			VillagerBed bed = free.MinBy(b => b.Pos.DistanceSqTo(station.Pos.X, station.Pos.Y, station.Pos.Z));
			free.Remove(bed);
			pairs.Add((station, bed));
		}
		return pairs;
	}

	// Stops a late spawner from doubling a village this has filled or is about to.
	private void OnSpawner(string eventName, ref EnumHandling handling, IAttribute data)
	{
		if (data is not ITreeAttribute tree || tree.GetString("type") is not { } type) return;
		// Schematics from older game versions keep renamed animals (Simple Villages' sheep), and the game
		// only remaps those in saves, so such a spawner would never spawn anything.
		var code = new AssetLocation(type);
		if (sapi.World.GetEntityType(code) == null && sapi.World.RemappedEntities.TryGetValue(code.Path, out string renamed))
			tree.SetString("type", type = renamed.Contains(':') ? renamed : code.Domain + ":" + renamed);
		if (!IsVillagerType(type)) return;
		if (tree.GetBlockPos("pos") is not { } pos) return;

		Village village = manager.GetVillage(pos);
		if (village == null || IsLeftToEarth(village.TypeCode, earthRegions)) return;
		bool off = village.SpawnersOff && generator?.Config?.ModeFor(village) == EnumOverflow.RemoveVillagers;
		bool mine = off || !Enabled ? off : village.Residents == EnumResidentState.Populated
			|| (village.Residents == EnumResidentState.Pending && IsOwnType(village.TypeCode));
		if (!mine || !Contains(Footprint(village), pos.X, pos.Z, 0)) return;

		tree.SetString("type", DisabledSpawn);
		handling = EnumHandling.PreventSubsequent;
	}

	internal static bool IsVillagerType(string type)
	{
		int colon = type.IndexOf(':');
		if (colon < 0 || !type.StartsWith("vsvillage")) return false;
		string path = type.Substring(colon + 1);
		return path.StartsWith("villager-") || path.StartsWith("humanoid-villager-");
	}
}
