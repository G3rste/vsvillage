using System;
using System.Collections.Generic;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;
using Vintagestory.ServerMods;
using Vintagestory.ServerMods.NoObf;

namespace VsVillage;

// Keeps forests off a village without touching the ground or any water.
public static class VillageClearing
{
	private const int ClearHeight = 40;
	private const int TrunkReach = 10;
	private const int MaxTrunkBlocks = 8000;
	private const int LeafDepth = 4;

	public const string StructureGroup = "village-building";

	// Trees generate in a later pass than villages, so most of the work is done by these records
	// together with VillageTreeBlocker.
	public static List<GeneratedStructure> SuppressionBoxes(List<Cuboidi> occupied, string code, int minY, int maxY, int margin)
	{
		var boxes = new List<GeneratedStructure>(occupied.Count);
		foreach (Cuboidi area in occupied)
		{
			boxes.Add(new GeneratedStructure
			{
				Code = code,
				Group = StructureGroup,
				Location = new Cuboidi(area.X1 - margin, minY, area.Z1 - margin, area.X2 + margin, maxY, area.Z2 + margin),
				SuppressTreesAndShrubs = true
			});
		}
		return boxes;
	}

	// For columns that already had their trees before the village was placed. Must run before any
	// building is, or it would eat their logs and gardens.
	public static int ClearVegetation(List<Cuboidi> occupied, IBlockAccessor accessor, int margin, int dimension)
	{
		int removed = 0;
		var seen = new HashSet<long>();
		var trunks = new Queue<(BlockPos pos, BlockPos seed)>();
		var pos = new BlockPos(dimension);

		foreach (Cuboidi area in occupied)
		{
			for (int x = area.X1 - margin; x < area.X2 + margin; x++)
			{
				for (int z = area.Z1 - margin; z < area.Z2 + margin; z++)
				{
					if (!seen.Add(((long)x << 32) | (uint)z) || !IsGenerating(accessor, x, z)) continue;
					pos.Set(x, 0, z);
					int surface = accessor.GetTerrainMapheightAt(pos);
					int top = Math.Min(accessor.MapSizeY - 1, surface + ClearHeight);
					for (int y = surface + 1; y <= top; y++)
					{
						pos.Set(x, y, z);
						Block block = accessor.GetBlock(pos, BlockLayersAccess.Solid);
						bool trunk = IsTrunk(block);
						if (!trunk && !IsFoliage(block)) continue;
						// Reeds and water lilies belong to their pond.
						if (!trunk && accessor.GetBlock(pos, BlockLayersAccess.Fluid).Id != 0) continue;

						accessor.SetBlock(0, pos, BlockLayersAccess.Solid);
						removed++;
						if (trunk)
						{
							BlockPos at = pos.Copy();
							trunks.Enqueue((at, at));
						}
					}
				}
			}
		}

		return removed + FellTrees(trunks, accessor);
	}

	// A trunk cut inside the village leaves its crown hanging outside it.
	private static int FellTrees(Queue<(BlockPos pos, BlockPos seed)> trunks, IBlockAccessor accessor)
	{
		int removed = 0;
		var felled = new List<BlockPos>();
		while (trunks.Count > 0)
		{
			var (from, seed) = trunks.Dequeue();
			felled.Add(from);
			for (int i = 0; i < 27; i++)
			{
				BlockPos next = from.AddCopy(i % 3 - 1, i / 3 % 3 - 1, i / 9 - 1);
				if (removed >= MaxTrunkBlocks || Math.Abs(next.X - seed.X) > TrunkReach || Math.Abs(next.Z - seed.Z) > TrunkReach) continue;
				if (next.Y < 1 || next.Y >= accessor.MapSizeY || !IsGenerating(accessor, next.X, next.Z)) continue;
				if (!IsTrunk(accessor.GetBlock(next, BlockLayersAccess.Solid))) continue;
				accessor.SetBlock(0, next, BlockLayersAccess.Solid);
				removed++;
				trunks.Enqueue((next, seed));
			}
		}

		var edge = felled;
		for (int depth = 0; depth < LeafDepth && edge.Count > 0; depth++)
		{
			var nextEdge = new List<BlockPos>();
			foreach (BlockPos from in edge)
			{
				for (int i = 0; i < 27; i++)
				{
					BlockPos next = from.AddCopy(i % 3 - 1, i / 3 % 3 - 1, i / 9 - 1);
					if (next.Y < 1 || next.Y >= accessor.MapSizeY || !IsGenerating(accessor, next.X, next.Z)) continue;
					if (accessor.GetBlock(next, BlockLayersAccess.Solid).BlockMaterial != EnumBlockMaterial.Leaves) continue;
					accessor.SetBlock(0, next, BlockLayersAccess.Solid);
					removed++;
					nextEdge.Add(next);
				}
			}
			edge = nextEdge;
		}
		return removed;
	}

	private static bool IsGenerating(IBlockAccessor accessor, int x, int z)
	{
		return x >= 0 && z >= 0 && accessor.GetChunk(x / 32, 0, z / 32) != null;
	}

	// Player and ruin timber is "log-placed"; only what grew may go.
	internal static bool IsTrunk(Block block)
	{
		string path = block?.Code?.Path;
		if (path == null || block.Id == 0 || block.BlockMaterial is EnumBlockMaterial.Leaves or EnumBlockMaterial.Soil) return false;
		if (path.Contains("placed")) return false;
		return path.StartsWith("log-") || path.StartsWith("logsection-") || path.StartsWith("fruittree-")
			|| path.StartsWith("ferntree-") || path.StartsWith("wildbeehive-") || path.StartsWith("bamboo-grown-");
	}

	internal static bool IsFoliage(Block block)
	{
		return block != null && block.Id != 0 && block.BlockMaterial is EnumBlockMaterial.Plant or EnumBlockMaterial.Leaves;
	}
}

// The game ignores SuppressTreesAndShrubs on its own: it only asks about a spot when some modifier
// has reported the whole chunk, and the one that reads the flag never does.
public sealed class VillageTreeBlocker : IBlockPatchModifier
{
	private readonly ICoreServerAPI sapi;
	private readonly List<Cuboidi> near = new List<Cuboidi>();
	private readonly BlockPos min = new BlockPos(0);
	private readonly BlockPos max = new BlockPos(0);

	public VillageTreeBlocker(ICoreServerAPI sapi)
	{
		this.sapi = sapi;
	}

	public bool PreventPlacementBroadlyAt(int chunkX, int chunkZ)
	{
		near.Clear();
		min.Set(chunkX * 32, 0, chunkZ * 32);
		max.Set(chunkX * 32 + 32, sapi.WorldManager.MapSizeY, chunkZ * 32 + 32);
		sapi.World.BlockAccessor.WalkStructures(min, max, structure =>
		{
			if (structure.Group == VillageClearing.StructureGroup) near.Add(structure.Location);
		});
		return near.Count > 0;
	}

	public bool PreventPlacementAt(int x, int z, int category)
	{
		if (category != ModStdWorldGen.TreesHashCode && category != ModStdWorldGen.ShrubsHashCode) return false;
		foreach (Cuboidi area in near)
		{
			if (area.Contains(x, z)) return true;
		}
		return false;
	}

	public BlockPatchConfig GetPatchProviderAt(int chunkX, int chunkZ, ref EnumHandling handling) => null;
}
