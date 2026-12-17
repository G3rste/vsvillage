using System;
using System.Collections.Generic;
using System.Linq;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.Datastructures;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;

namespace VsVillage;

// Gives generated villages room for everyone who lives there: first beds beside the ones they have,
// then whole houses on open ground. Never touches anything that did not grow or form by itself.
public class VillageHousing : ModSystem
{
	public const int MaxExtraBeds = 30;
	public const int MaxExtraHouses = 8;

	private const int BedSearch = 6;
	private const int MaxPerHouse = 4;
	private const int MaxPerRoom = 6;
	private const int SiteReach = 24;
	private const int SiteStep = 2;
	private const int SiteMargin = 2;
	private const int PlayerGap = 10;
	private const long RetryMs = 600_000L;
	private const int ReachDepth = 6000;
	private const int AuditPerTick = 4;

	// Homes only. The rest of the builder's catalogue is workshops, pens and forts.
	private static readonly string[] homes =
	{
		"builder_house_medium_1", "builder_house_medium_2", "builder_house_medium_3", "builder_farmhouse_medium1",
		"builder_peasanthouse_medium_1", "builder_peasanthouse_medium_2", "builder_slantedhouse_medium_1"
	};

	private static readonly string[] colours = { "blueplaid", "greenplaid", "orangeplaid", "redplaid", "whiteplaid" };

	private readonly Dictionary<string, long> gaveUpMs = new Dictionary<string, long>();
	private ICoreServerAPI sapi;
	private ILogger Logger => sapi.Logger;
	private VillageManager manager;
	private BuildingCatalog catalog;
	private ICachingBlockAccessor reachAccessor;
	private VillagerAStarNew reach;
	private List<BlockPos> starts = new List<BlockPos>();
	private Cuboidf body = new Cuboidf(-0.3f, 0f, -0.3f, 0.3f, 1.75f, 0.3f);
	private readonly Dictionary<string, Queue<BlockPos>> audits = new Dictionary<string, Queue<BlockPos>>();
	private readonly Dictionary<string, (long Signature, List<BlockPos> Starts, Cuboidf Body)> walkers =
		new Dictionary<string, (long, List<BlockPos>, Cuboidf)>();

	public override bool ShouldLoad(EnumAppSide side) => side == EnumAppSide.Server;

	public override void StartServerSide(ICoreServerAPI api)
	{
		sapi = api;
		manager = api.ModLoader.GetModSystem<VillageManager>();
		catalog = api.ModLoader.GetModSystem<BuildingCatalog>();
	}

	// Outdoor places every villager can get to: where they gather, the village middle, and anyone standing
	// outside. Indoors could be the very room being checked. Cached per village because checking beds and
	// making room use the same starts, and rebuilding them is most of the cost of a housing pass.
	private void SetWalkers(Village village, IEnumerable<Entity> people)
	{
		List<Entity> list = people.Where(e => e is EntityAgent && e.Alive).OrderBy(e => e.EntityId).ToList();
		long signature = 17;
		unchecked
		{
			signature = signature * 31 + village.Pos.X;
			signature = signature * 31 + village.Pos.Y;
			signature = signature * 31 + village.Pos.Z;
			signature = signature * 31 + village.Gatherplaces.Count;
			foreach (BlockPos g in village.Gatherplaces)
				signature ^= ((long)g.X * 73856093L) ^ ((long)g.Y * 19349663L) ^ ((long)g.Z * 83492791L);
			foreach (Entity e in list)
			{
				signature = signature * 31 + e.EntityId;
				signature = signature * 31 + (long)Math.Floor(e.Pos.X);
				signature = signature * 31 + (long)Math.Floor(e.Pos.Y);
				signature = signature * 31 + (long)Math.Floor(e.Pos.Z);
			}
		}
		if (walkers.TryGetValue(village.Id, out var cached) && cached.Signature == signature)
		{
			starts = cached.Starts;
			body = cached.Body;
			return;
		}
		reachAccessor ??= sapi.World.GetCachingBlockAccessor(synchronize: false, relight: false);
		reach ??= new VillagerAStarNew(reachAccessor, sapi.World);
		body = (list.FirstOrDefault() as EntityAgent)?.CollisionBox ?? body;
		IBlockAccessor ba = sapi.World.BlockAccessor;
		var candidates = village.Gatherplaces.SelectMany(g => BlockFacing.HORIZONTALS.Select(f => g.AddCopy(f)))
			.Append(new BlockPos(village.Pos.X, ba.GetRainMapHeightAt(village.Pos) + 1, village.Pos.Z, village.Pos.dimension))
			.Concat(list.Where(e => ba.GetRainMapHeightAt(e.Pos.AsBlockPos) < (int)Math.Round(e.Pos.Y)).Select(e => e.Pos.AsBlockPos));
		reachAccessor.Begin();
		reach.SetEntityCollisionBox(body);
		starts = candidates.Select(c => reach.GroundNear(c, 2)).Where(c => c != null && ba.GetRainMapHeightAt(c) < c.Y).Take(8).ToList();
		reachAccessor.Commit();
		walkers[village.Id] = (signature, starts, body);
		if (starts.Count == 0) Logger.Debug("[VsVillage] Nowhere outdoors in '{0}' to check beds from.", village.Name);
	}

	// Drops per-village runtime state once its one-time settlement is finished.
	internal void Release(string villageId)
	{
		walkers.Remove(villageId);
		audits.Remove(villageId);
		gaveUpMs.Remove(villageId);
	}

	// The same search villagers use to walk to bed.
	private bool CanReach(BlockPos goal)
	{
		foreach (BlockPos start in starts.OrderBy(s => s.DistanceSqTo(goal.X, goal.Y, goal.Z)).Take(3))
		{
			reachAccessor.Begin();
			reach.SetEntityCollisionBox(body);
			List<VillagerPathNode> path = reach.FindPath(start, goal, ReachDepth);
			reachAccessor.Commit();
			if (path != null) return true;
		}
		return false;
	}

	private BlockPos StandingBeside(BlockPos bed)
	{
		reachAccessor ??= sapi.World.GetCachingBlockAccessor(synchronize: false, relight: false);
		reach ??= new VillagerAStarNew(reachAccessor, sapi.World);
		reachAccessor.Begin();
		BlockPos found = BesideBed(bed).FirstOrDefault(p => reach.CanStandAt(p.X, p.Y, p.Z, p.dimension));
		reachAccessor.Commit();
		return found;
	}

	// Takes away beds this placed that nobody can walk to, a few per call, so they can go somewhere better.
	// Villages from 6.1.0 did not list them, so there any bed counts, but never more than it added.
	public bool HasBedsToCheck(Village village) => !audits.TryGetValue(village.Id, out Queue<BlockPos> queue) || queue.Count > 0;

	// -1 when no audit has started, otherwise the number of beds still waiting to be checked.
	internal int PendingBedChecks(Village village) => audits.TryGetValue(village.Id, out Queue<BlockPos> queue) ? queue.Count : -1;

	public int CheckBeds(Village village, IEnumerable<Entity> people)
	{
		try
		{
			village.AddedBeds ??= new List<BlockPos>();
			if (village.ExtraBeds <= 0)
			{
				audits.Remove(village.Id);
				return 0;
			}
			if (audits.TryGetValue(village.Id, out Queue<BlockPos> existing) && existing.Count == 0) return 0;
			if (!audits.TryGetValue(village.Id, out Queue<BlockPos> queue))
			{
				bool listed = village.AddedBeds.Count >= village.ExtraBeds;
				audits[village.Id] = queue = new Queue<BlockPos>((listed ? (IEnumerable<BlockPos>)village.AddedBeds : village.Beds.Keys).Select(p => p.Copy()));
			}
			if (queue.Count == 0) return 0;
			SetWalkers(village, people);
			if (starts.Count == 0)
			{
				// Leave the beds as they are rather than trying again every pass with no outdoor start.
				audits[village.Id] = new Queue<BlockPos>();
				return 0;
			}
			int removed = 0;
			for (int i = 0; i < AuditPerTick && queue.Count > 0 && village.ExtraBeds > 0; i++)
			{
				BlockPos pos = queue.Dequeue();
				if (sapi.World.BlockAccessor.GetBlockEntity(pos) is not BlockEntityVillagerBed) continue;
				BlockPos stand = StandingBeside(pos);
				if (stand != null && CanReach(stand)) continue;
				RemoveBed(village, pos);
				removed++;
			}
			if (removed > 0)
				sapi.Logger.Notification("[VsVillage] Took away {0} bed(s) nobody could walk to in '{1}'; they will be put somewhere reachable.", removed, village.Name);
			return removed;
		}
		catch (Exception ex)
		{
			audits[village.Id] = new Queue<BlockPos>();
			sapi.Logger.Error("[VsVillage] Could not check the beds of village '" + village.Id + "': " + ex);
			return 0;
		}
	}

	private void RemoveBed(Village village, BlockPos pos)
	{
		if (village.Beds.TryGetValue(pos, out VillagerBed bed) && bed.OwnerId >= 0
			&& sapi.World.GetEntityById(bed.OwnerId)?.GetBehavior<EntityBehaviorVillager>() is { } owner && pos.Equals(owner.Bed))
			owner.Bed = null;
		sapi.World.BlockAccessor.BreakBlock(pos, null, 0f);
		village.Beds.Remove(pos);
		village.AddedBeds.RemoveAll(p => p.Equals(pos));
		village.ExtraBeds--;
		Keep(pos.X - 1, pos.Y, pos.Z - 1, pos.X + 1, pos.Y, pos.Z + 1);
	}

	// At most one house per call, so a large village grows over a few ticks instead of in one.
	public int MakeRoom(Village village, int people, int houseFor, IEnumerable<Entity> walking)
	{
		try
		{
			village.AddedBeds ??= new List<BlockPos>();
			if (village.ClaimStart == null) return 0;
			if (Math.Min(people, MaxExtraBeds - village.ExtraBeds) <= 0) return 0;
			long nowMs = sapi.World.ElapsedMilliseconds;
			if (gaveUpMs.TryGetValue(village.Id, out long atMs) && nowMs - atMs < RetryMs) return 0;
			SetWalkers(village, walking);
			// Without someone outdoors to start from, no spot can be checked.
			if (starts.Count == 0) return 0;
			return Extend(village, people, houseFor);
		}
		catch (Exception ex)
		{
			gaveUpMs[village.Id] = sapi.World.ElapsedMilliseconds;
			sapi.Logger.Error("[VsVillage] Could not add beds to village '" + village.Id + "': " + ex);
			return 0;
		}
	}

	private int Extend(Village village, int people, int houseFor)
	{
		if (village.ClaimStart == null) return 0;
		int wanted = Math.Min(people, MaxExtraBeds - village.ExtraBeds);
		if (wanted <= 0) return 0;
		long nowMs = sapi.World.ElapsedMilliseconds;
		if (gaveUpMs.TryGetValue(village.Id, out long atMs) && nowMs - atMs < RetryMs) return 0;

		int beds = 0;
		foreach (VillagerBed bed in village.Beds.Values.ToList())
		{
			if (beds >= wanted) break;
			if (bed.Pos == null || sapi.World.BlockAccessor.GetBlockEntity(bed.Pos) is not BlockEntityVillagerBed) continue;
			int around = village.Beds.Keys.Count(pos => SearchBox(bed.Pos).ContainsOrTouches(pos));
			int most = Math.Min(Math.Min(2, MaxPerRoom - around), wanted - beds);
			if (most > 0) beds += FillRoom(village, SearchBox(bed.Pos), most, bed.Pos, BesideBed(bed.Pos));
		}
		bool built = false;
		if (beds < Math.Min(wanted, houseFor) && village.ExtraHouses < MaxExtraHouses)
		{
			int housed = BuildHouse(village, wanted - beds);
			built = housed > 0;
			beds += housed;
		}
		if (beds == 0) gaveUpMs[village.Id] = nowMs;
		village.ExtraBeds += beds;
		if (beds > 0)
			sapi.Logger.Notification("[VsVillage] '{0}' gained {1} bed(s){2} for {3} villager(s) without one.", village.Name, beds, built ? " and a house" : "", people);
		return beds;
	}

	private static Cuboidi SearchBox(BlockPos at) =>
		new Cuboidi(at.X - BedSearch, at.Y - 1, at.Z - BedSearch, at.X + BedSearch, at.Y + 1, at.Z + BedSearch);

	private IEnumerable<BlockPos> BesideBed(BlockPos pos)
	{
		BlockFacing side = BlockFacing.FromCode(sapi.World.BlockAccessor.GetBlock(pos).LastCodePart());
		foreach (BlockFacing face in BlockFacing.HORIZONTALS)
		{
			yield return pos.AddCopy(face);
			if (side != null) yield return pos.AddCopy(side).AddCopy(face);
		}
	}

	private int FillRoom(Village village, Cuboidi box, int most, BlockPos near, IEnumerable<BlockPos> from)
	{
		IBlockAccessor ba = sapi.World.BlockAccessor;
		List<BlockPos> starts = from.ToList();
		int placed = 0;
		bool checkedRoom = false;
		while (placed < most)
		{
			HashSet<BlockPos> room = Walk(ba, box, starts, null, null);
			if (room.Count == 0) break;
			// A room may look fine and still be up a ladder or behind a wall villagers cannot pass.
			if (!checkedRoom)
			{
				checkedRoom = true;
				BlockPos door = room.OrderBy(cell => cell.DistanceSqTo(starts[0].X, starts[0].Y, starts[0].Z)).First();
				if (!CanReach(door)) return 0;
			}
			var spots = new List<(BlockPos Pos, BlockFacing Side, double Score)>();
			foreach (BlockPos pos in room.SelectMany(cell => BlockFacing.HORIZONTALS.Select(face => cell.AddCopy(face))).Concat(room).Distinct())
				foreach (BlockFacing side in BlockFacing.HORIZONTALS)
					if (IsBedSpot(ba, pos, side, room))
						spots.Add((pos, side, near.DistanceTo(pos) - WallsBeside(ba, pos, side) * 2));

			bool any = false;
			foreach (var (pos, side, _) in spots.OrderBy(s => s.Score).Take(40))
			{
				BlockPos foot = pos.AddCopy(side);
				// Nobody may be cut off from the rest of the room.
				int lost = (room.Contains(pos) ? 1 : 0) + (room.Contains(foot) ? 1 : 0);
				if (room.Count == lost || Walk(ba, box, starts, pos, foot).Count < room.Count - lost) continue;
				if (manager.GetVillage(pos) != village || !village.FootprintContains(pos.X, pos.Z, SiteReach) || IsClaimed(pos) || IsClaimed(foot)) continue;
				if (!PlaceBed(village, pos, side)) continue;
				placed++;
				any = true;
				break;
			}
			if (!any) break;
		}
		return placed;
	}

	// The roofed floor that can be walked to without opening a door.
	private static HashSet<BlockPos> Walk(IBlockAccessor ba, Cuboidi box, List<BlockPos> starts, BlockPos head, BlockPos foot)
	{
		bool Free(BlockPos pos) => pos.X >= box.X1 && pos.X <= box.X2 && pos.Y >= box.Y1 && pos.Y <= box.Y2 && pos.Z >= box.Z1 && pos.Z <= box.Z2
			&& !pos.Equals(head) && !pos.Equals(foot) && IsFloor(ba, pos) && IsRoofed(ba, pos);

		var seen = new HashSet<BlockPos>();
		var queue = new Queue<BlockPos>();
		// One start only, so two halves of a split room cannot both count.
		foreach (BlockPos start in starts)
			if (queue.Count == 0 && Free(start) && seen.Add(start)) queue.Enqueue(start);
		while (queue.Count > 0)
		{
			BlockPos cell = queue.Dequeue();
			foreach (BlockFacing face in BlockFacing.HORIZONTALS)
				for (int dy = -1; dy <= 1; dy++)
				{
					BlockPos next = cell.AddCopy(face).Add(0, dy, 0);
					if (Free(next) && seen.Add(next)) queue.Enqueue(next);
				}
		}
		return seen;
	}

	// The bed's foot lies one block towards its side.
	private static bool IsBedSpot(IBlockAccessor ba, BlockPos pos, BlockFacing side, HashSet<BlockPos> room)
	{
		BlockPos foot = pos.AddCopy(side);
		if (!IsBedCell(ba, pos) || !IsBedCell(ba, foot)) return false;

		int way = 0;
		foreach (BlockPos cell in new[] { pos, foot })
		{
			foreach (BlockFacing face in BlockFacing.HORIZONTALS)
			{
				BlockPos next = cell.AddCopy(face);
				if (next.Equals(pos) || next.Equals(foot)) continue;
				if (IsKeptClear(ba.GetBlock(next))) return false;
				if (room.Contains(next)) way++;
			}
			if (IsKeptClear(ba.GetBlock(cell.UpCopy())) || IsKeptClear(ba.GetBlock(cell.DownCopy()))) return false;
		}
		return way > 0;
	}

	private static bool IsBedCell(IBlockAccessor ba, BlockPos pos)
	{
		return ba.GetBlock(pos, BlockLayersAccess.Solid).Id == 0 && ba.GetBlock(pos, BlockLayersAccess.Fluid).Id == 0 && IsRoofed(ba, pos)
			&& ba.GetBlock(pos.DownCopy(), BlockLayersAccess.Solid).SideSolid[BlockFacing.UP.Index];
	}

	private static bool IsFloor(IBlockAccessor ba, BlockPos pos)
	{
		return IsBedCell(ba, pos) && ba.GetBlock(pos.UpCopy(), BlockLayersAccess.Solid).Id == 0;
	}

	private bool IsClaimed(BlockPos pos) => sapi.World.Claims.Get(pos)?.Any(claim => !VillageManager.IsVillageClaim(claim)) ?? false;

	private static bool IsRoofed(IBlockAccessor ba, BlockPos pos) => ba.GetRainMapHeightAt(pos) > pos.Y;

	// Doors, ladders and anything people stand at to work.
	internal static bool IsKeptClear(Block block)
	{
		string path = block?.Code?.Path;
		if (path == null || block.Id == 0) return false;
		return path.Contains("door") || path.Contains("gate") || path.Contains("ladder")
			|| path.Contains("workstation") || path.Contains("firepit") || path.Contains("oven") || path.Contains("forge")
			|| path.Contains("anvil") || path.Contains("spawner");
	}

	private static int WallsBeside(IBlockAccessor ba, BlockPos pos, BlockFacing side)
	{
		int walls = 0;
		foreach (BlockFacing face in BlockFacing.HORIZONTALS)
			if (face != side && ba.GetBlock(pos.AddCopy(face), BlockLayersAccess.Solid).SideSolid[face.Opposite.Index]) walls++;
		return walls;
	}

	// The server compresses idle chunks in the background and may put that copy back minutes later,
	// losing anything built in between. Compressing again here makes it drop the old copy.
	private void Keep(int x1, int y1, int z1, int x2, int y2, int z2)
	{
		for (int cx = x1 / 32; cx <= x2 / 32; cx++)
			for (int cy = y1 / 32; cy <= y2 / 32; cy++)
				for (int cz = z1 / 32; cz <= z2 / 32; cz++)
				{
					IWorldChunk chunk = sapi.World.BlockAccessor.GetChunk(cx, cy, cz);
					chunk?.GetType().GetMethod("TryPackAndCommit", new[] { typeof(int) })?.Invoke(chunk, new object[] { 0 });
				}
	}

	private bool PlaceBed(Village village, BlockPos pos, BlockFacing side)
	{
		Block block = sapi.World.GetBlock(new AssetLocation("vsvillage", "villagebed-" + colours[sapi.World.Rand.Next(colours.Length)] + "-" + side.Code));
		if (block == null) return false;
		sapi.World.BlockAccessor.SetBlock(block.Id, pos);
		Keep(pos.X - 1, pos.Y, pos.Z - 1, pos.X + 1, pos.Y, pos.Z + 1);
		if (!village.Beds.ContainsKey(pos)) return false;
		village.AddedBeds.Add(pos.Copy());
		if (audits.TryGetValue(village.Id, out Queue<BlockPos> queue)) queue.Enqueue(pos.Copy());
		return true;
	}

	private int BuildHouse(Village village, int wanted)
	{
		List<BuildingDefinition> choices = homes.Select(id => catalog?.Get(id)).Where(def => def?.Schematic != null).ToList();
		if (choices.Count == 0) return 0;
		BuildingDefinition def = choices[sapi.World.Rand.Next(choices.Count)];
		BlockSchematic schematic = def.Schematic.ClonePacked();
		int angle = 90 * sapi.World.Rand.Next(4);
		if (angle != 0) schematic.TransformWhilePacked(sapi.World, EnumOrigin.BottomCenter, angle);
		schematic.Init(sapi.World.BlockAccessor);

		BlockPos corner = FindSite(village, schematic.SizeX, schematic.SizeY, schematic.SizeZ, OutsideDoors(schematic));
		if (corner == null) return 0;

		IBlockAccessor ba = sapi.World.BlockAccessor;
		PrepareGround(ba, corner, schematic);
		schematic.Place(ba, sapi.World, corner, EnumReplaceMode.ReplaceAllNoAir, replaceMetaBlocks: true);
		schematic.PlaceDecors(ba, corner);
		Keep(corner.X - 1, corner.Y - 3, corner.Z - 1, corner.X + schematic.SizeX, corner.Y + schematic.SizeY, corner.Z + schematic.SizeZ);
		village.ExtraHouses++;

		var inside = new Cuboidi(corner.X, corner.Y + 1, corner.Z, corner.X + schematic.SizeX - 1, corner.Y + 1, corner.Z + schematic.SizeZ - 1);
		var middle = corner.AddCopy(schematic.SizeX / 2, 1, schematic.SizeZ / 2);
		int beds = FillRoom(village, inside, Math.Min(MaxPerHouse, wanted), middle, BesideDoor(inside));
		sapi.Logger.Notification("[VsVillage] Built {0} at {1} for '{2}' with {3} bed(s).", def.Id, corner, village.Name, beds);
		return beds;
	}

	private List<BlockPos> BesideDoor(Cuboidi inside)
	{
		IBlockAccessor ba = sapi.World.BlockAccessor;
		var beside = new List<BlockPos>();
		for (int x = inside.X1; x <= inside.X2; x++)
			for (int z = inside.Z1; z <= inside.Z2; z++)
			{
				var pos = new BlockPos(x, inside.Y1, z, 0);
				if (ba.GetBlock(pos).Code.Path.StartsWith("door-"))
					beside.AddRange(BlockFacing.HORIZONTALS.Select(face => pos.AddCopy(face)));
			}
		// A porch has a floor and a roof too.
		beside.RemoveAll(pos => Walk(ba, inside, new List<BlockPos> { pos }, null, null).Any(cell => BlockFacing.HORIZONTALS.Any(face =>
		{
			BlockPos next = cell.AddCopy(face);
			return ba.GetBlock(next, BlockLayersAccess.Solid).Id == 0 && (!inside.ContainsOrTouches(next) || !IsRoofed(ba, next));
		})));
		return beside;
	}

	private void PrepareGround(IBlockAccessor ba, BlockPos corner, BlockSchematic schematic)
	{
		for (int x = 0; x < schematic.SizeX; x++)
			for (int z = 0; z < schematic.SizeZ; z++)
			{
				BlockPos pos = corner.AddCopy(x, 0, z);
				Block ground = ba.GetBlock(new BlockPos(pos.X, ba.GetTerrainMapheightAt(pos), pos.Z, pos.dimension));
				for (BlockPos below = pos.DownCopy(); below.Y > corner.Y - 3 && !ba.GetBlock(below, BlockLayersAccess.Solid).SideSolid[BlockFacing.UP.Index]; below = below.DownCopy())
					ba.SetBlock(ground.Id, below);
				for (int y = 1; y < schematic.SizeY; y++) ba.SetBlock(0, pos.AddCopy(0, y, 0));
			}
	}

	// Inside the village first, then just beyond its edge.
	// The ground cell in front of each door, relative to the corner: the nearest edge is the outside.
	private List<Vec3i> OutsideDoors(BlockSchematic schematic)
	{
		var outside = new List<Vec3i>();
		for (int i = 0; i < schematic.Indices.Count; i++)
		{
			uint index = schematic.Indices[i];
			int x = (int)(index & 0x3ff), y = (int)((index >> 20) & 0x3ff), z = (int)((index >> 10) & 0x3ff);
			if (y != 1 || !schematic.BlockCodes.TryGetValue(schematic.BlockIds[i], out AssetLocation code) || !code.Path.StartsWith("door-")) continue;
			int west = x, east = schematic.SizeX - 1 - x, north = z, south = schematic.SizeZ - 1 - z;
			int near = Math.Min(Math.Min(west, east), Math.Min(north, south));
			if (near == west) outside.Add(new Vec3i(-1, 1, z));
			else if (near == east) outside.Add(new Vec3i(schematic.SizeX, 1, z));
			else if (near == north) outside.Add(new Vec3i(x, 1, -1));
			else outside.Add(new Vec3i(x, 1, schematic.SizeZ));
		}
		return outside;
	}

	private bool DoorReachable(BlockPos corner, List<Vec3i> outside)
	{
		if (outside.Count == 0) return true;
		foreach (Vec3i at in outside)
		{
			reachAccessor.Begin();
			reach.SetEntityCollisionBox(body);
			BlockPos ground = reach.GroundNear(corner.AddCopy(at.X, at.Y, at.Z), 2);
			reachAccessor.Commit();
			if (ground != null && CanReach(ground)) return true;
		}
		return false;
	}

	private BlockPos FindSite(Village village, int sizeX, int sizeY, int sizeZ, List<Vec3i> outside)
	{
		int tried = 0;
		Cuboidi foot = VillageResidents.Footprint(village);
		var sites = new List<(int X, int Z, int Score)>();
		for (int x = foot.MinX - SiteReach; x <= foot.MaxX + SiteReach - sizeX; x += SiteStep)
			for (int z = foot.MinZ - SiteReach; z <= foot.MaxZ + SiteReach - sizeZ; z += SiteStep)
			{
				bool inside = x >= foot.MinX && z >= foot.MinZ && x + sizeX <= foot.MaxX && z + sizeZ <= foot.MaxZ;
				int far = Math.Abs(x + sizeX / 2 - village.Pos.X) + Math.Abs(z + sizeZ / 2 - village.Pos.Z);
				sites.Add((x, z, far + (inside ? 0 : 1000)));
			}
		foreach (var (x, z, _) in sites.OrderBy(s => s.Score))
		{
			int y = SurfaceFor(village, x, z, sizeX, sizeY, sizeZ);
			if (y <= 0) continue;
			var corner = new BlockPos(x, y, z, village.Pos.dimension);
			if (DoorReachable(corner, outside)) return corner;
			// Each try is a path search.
			if (++tried >= 6) return null;
		}
		return null;
	}

	// Height to build at, or 0 when the ground is not free. Cheap refusals first: most sites fail.
	private int SurfaceFor(Village village, int x, int z, int sizeX, int sizeY, int sizeZ)
	{
		IBlockAccessor ba = sapi.World.BlockAccessor;
		int dim = village.Pos.dimension, high = 0, low = int.MaxValue;
		var pos = new BlockPos(dim);
		for (int cx = x - SiteMargin; cx < x + sizeX + SiteMargin; cx++)
			for (int cz = z - SiteMargin; cz < z + sizeZ + SiteMargin; cz++)
			{
				pos.Set(cx, 0, cz);
				if (ba.GetChunk(cx / 32, 0, cz / 32) == null) return 0;
				int surface = ba.GetTerrainMapheightAt(pos);
				high = Math.Max(high, surface);
				low = Math.Min(low, surface);
				if (high - low > 2) return 0;
			}

		for (int cx = x - SiteMargin; cx < x + sizeX + SiteMargin; cx++)
			for (int cz = z - SiteMargin; cz < z + sizeZ + SiteMargin; cz++)
			{
				pos.Set(cx, 0, cz);
				int surface = ba.GetTerrainMapheightAt(pos);
				for (int cy = surface - 3; cy <= high + sizeY + 2; cy++)
				{
					pos.Set(cx, cy, cz);
					if (ba.GetBlock(pos, BlockLayersAccess.Fluid).Id != 0) return 0;
					Block block = ba.GetBlock(pos, BlockLayersAccess.Solid);
					if (cy <= surface ? !IsNaturalGround(block) : !IsNaturalCover(block)) return 0;
				}
			}

		// Between the two, so the door is never more than a step up or down.
		int level = high - low == 2 ? low + 1 : high;
		var box = new Cuboidi(x, high, z, x + sizeX, high + sizeY, z + sizeZ);
		foreach (Vec2i at in new[] { new Vec2i(box.X1, box.Z1), new Vec2i(box.X2, box.Z1), new Vec2i(box.X1, box.Z2), new Vec2i(box.X2, box.Z2), new Vec2i(x + sizeX / 2, z + sizeZ / 2) })
		{
			pos.Set(at.X, high, at.Y);
			if (manager.GetVillage(pos) != village || Math.Abs(at.X - village.Pos.X) > village.Radius || Math.Abs(at.Y - village.Pos.Z) > village.Radius) return 0;
			if (IsClaimed(pos)) return 0;
		}
		foreach (Entity entity in sapi.World.LoadedEntities.Values)
		{
			int gap = entity is EntityPlayer ? PlayerGap : entity is EntityAgent ? 1 : -1;
			if (gap >= 0 && entity.Pos.X > box.X1 - gap && entity.Pos.X < box.X2 + gap && entity.Pos.Z > box.Z1 - gap && entity.Pos.Z < box.Z2 + gap) return 0;
		}
		return level;
	}

	// Farmland, paths and anything laid by hand are left out on purpose.
	internal static bool IsNaturalGround(Block block)
	{
		string path = block?.Code?.Path;
		if (path == null) return false;
		return path.StartsWith("soil-") || path.StartsWith("forestfloor-") || path.StartsWith("sand-")
			|| path.StartsWith("gravel-") || path.StartsWith("rock-") || path.StartsWith("peat-")
			|| path.StartsWith("rawclay-") || path.StartsWith("muddygravel");
	}

	internal static bool IsNaturalCover(Block block)
	{
		if (block == null) return false;
		if (block.Id == 0) return true;
		string path = block.Code.Path;
		if (path.StartsWith("crop-") || path.Contains("sapling") || path.Contains("planted") || path.Contains("placed") || path.Contains("bush")) return false;
		if (block.BlockMaterial == EnumBlockMaterial.Plant && block.Replaceable >= 6000) return true;
		return path.StartsWith("tallgrass-") || path.StartsWith("flower-") || path.StartsWith("tallfern") || path.StartsWith("fern-")
			|| path.StartsWith("snowlayer-") || path.StartsWith("loosestones-") || path.StartsWith("loosestick-")
			|| path.StartsWith("looseflints-") || path.StartsWith("looseboulders-") || path.StartsWith("looseores-") || path.StartsWith("mushroom-");
	}
}
