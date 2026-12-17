using System;
using System.Collections.Generic;
using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.API.MathTools;

namespace VsVillage;

// Reads the loaded chunks' own block entity lists. A village-sized box holds up to a billion blocks
// but only a few hundred block entities.
public static class LoadedBlockEntities
{
    // Returns a copy, so callers may add or remove block entities while they work through it.
    public static List<BlockEntity> InBox(IBlockAccessor ba, BlockPos min, BlockPos max, Predicate<BlockEntity> match)
    {
        const int cs = GlobalConstants.ChunkSize;
        int dim = min.dimension;
        int y1 = Math.Max(0, min.Y), y2 = Math.Min(ba.MapSizeY - 1, max.Y);
        var found = new List<BlockEntity>();

        for (int cx = FloorChunk(min.X); cx <= FloorChunk(max.X); cx++)
        for (int cz = FloorChunk(min.Z); cz <= FloorChunk(max.Z); cz++)
        for (int cy = y1 / cs; cy <= y2 / cs; cy++)
        {
            IWorldChunk chunk = ba.GetChunk(cx, cy + dim * (BlockPos.DimensionBoundary / cs), cz);
            if (chunk?.BlockEntities == null) continue;
            foreach (BlockEntity be in chunk.BlockEntities.Values)
            {
                BlockPos p = be?.Pos;
                if (p == null || p.X < min.X || p.X > max.X || p.Y < y1 || p.Y > y2 || p.Z < min.Z || p.Z > max.Z) continue;
                if (match(be)) found.Add(be);
            }
        }
        return found;
    }

    private static int FloorChunk(int v) => (int)Math.Floor(v / (double)GlobalConstants.ChunkSize);
}
