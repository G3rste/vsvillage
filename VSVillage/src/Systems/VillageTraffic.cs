using System.Collections.Generic;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.MathTools;

namespace VsVillage;

// Cell reservations for walking villagers, replacing the impassable-cell set the A* used to carry.
// Crowding resolves while walking, so no search can fail because somebody is standing somewhere.
public static class VillageTraffic
{
    private struct Claim
    {
        public long EntityId;
        public int Tier;
        public long ExpiresAtMs;
    }

    // Renewed every tick by whoever is walking, so this only has to outlive one tick. A despawned
    // or frozen villager therefore stops blocking others without anything knowing its walk speed.
    public const long ClaimTtlMs = 1500L;

    // Enough to stop two villagers entering one doorway, short enough that nobody reserves a
    // corridor it has not committed to.
    private const int LookaheadCells = 3;

    private static readonly Dictionary<BlockPos, Claim> claims = new Dictionary<BlockPos, Claim>();
    private static readonly Dictionary<long, List<BlockPos>> heldByEntity = new Dictionary<long, List<BlockPos>>();

    public static int ClaimCount => claims.Count;

    // Lower rank wins, and EntityId is unique among loaded entities so the order is always total.
    // MayWaitOn depends on that totality for deadlock freedom; do not tiebreak on anything dynamic.
    public static int TierOf(Entity e)
    {
        EntityBehaviorVillager beh = e?.GetBehavior<EntityBehaviorVillager>();
        if (beh == null) return 2;
        switch (beh.Profession)
        {
            case EnumVillagerProfession.mayor: return 0;
            case EnumVillagerProfession.soldier: return 0;
            default: return 1;
        }
    }

    private static bool Outranks(int tierA, long idA, int tierB, long idB)
    {
        if (tierA != tierB) return tierA < tierB;
        return idA < idB;
    }

    private static bool TryGetLiveClaim(BlockPos cell, long nowMs, out Claim claim)
    {
        if (!claims.TryGetValue(cell, out claim)) return false;
        if (claim.ExpiresAtMs > nowMs) return true;
        Release(claim.EntityId, cell);
        return false;
    }

    // True when the cell is ours or free. Renews in place rather than stacking a second claim.
    public static bool TryClaim(Entity e, BlockPos cell, long nowMs)
    {
        if (e == null || cell == null) return true;

        if (TryGetLiveClaim(cell, nowMs, out Claim held) && held.EntityId != e.EntityId) return false;

        BlockPos key = cell.Copy();
        claims[key] = new Claim { EntityId = e.EntityId, Tier = TierOf(e), ExpiresAtMs = nowMs + ClaimTtlMs };
        if (!heldByEntity.TryGetValue(e.EntityId, out List<BlockPos> mine))
        {
            mine = new List<BlockPos>(LookaheadCells + 1);
            heldByEntity[e.EntityId] = mine;
        }
        if (!mine.Contains(key)) mine.Add(key);
        VillageDiagnostics.RecordClaimTableSize(claims.Count);
        return true;
    }

    // Only ever true against a holder that outranks the asker, so every wait edge points one way
    // down a strict total order and a wait cycle would need a key strictly less than itself.
    public static bool MayWaitOn(Entity e, BlockPos cell, long nowMs)
    {
        if (e == null || cell == null) return false;
        if (!TryGetLiveClaim(cell, nowMs, out Claim held)) return false;
        if (held.EntityId == e.EntityId) return false;
        return Outranks(held.Tier, held.EntityId, TierOf(e), e.EntityId);
    }

    // Failures are ignored on purpose: a walker only has to hold the cell it is stepping into.
    public static void ClaimAhead(Entity e, IList<VillagerPathNode> path, int index, long nowMs)
    {
        if (e == null || path == null) return;
        int last = System.Math.Min(index + LookaheadCells, path.Count);
        for (int i = index; i < last; i++)
        {
            VillagerPathNode node = path[i];
            if (node?.BlockPos != null) TryClaim(e, node.BlockPos, nowMs);
        }
    }

    private static void Release(long entityId, BlockPos cell)
    {
        claims.Remove(cell);
        if (heldByEntity.TryGetValue(entityId, out List<BlockPos> mine))
        {
            mine.Remove(cell);
            if (mine.Count == 0) heldByEntity.Remove(entityId);
        }
    }

    // The lease would lapse anyway; this frees the cells a tick sooner so a waiting villager does
    // not sit out the whole TTL after the holder is already gone.
    public static void ReleaseAll(long entityId)
    {
        if (!heldByEntity.TryGetValue(entityId, out List<BlockPos> mine)) return;
        for (int i = 0; i < mine.Count; i++) claims.Remove(mine[i]);
        heldByEntity.Remove(entityId);
    }

    // Lapsed leases drop on read, but a cell nobody asks about again would sit in the table forever.
    public static void Sweep(long nowMs)
    {
        if (claims.Count == 0) return;
        List<BlockPos> dead = null;
        foreach (KeyValuePair<BlockPos, Claim> kvp in claims)
        {
            if (kvp.Value.ExpiresAtMs > nowMs) continue;
            (dead ??= new List<BlockPos>()).Add(kvp.Key);
        }
        if (dead == null) return;
        for (int i = 0; i < dead.Count; i++)
        {
            claims.TryGetValue(dead[i], out Claim c);
            Release(c.EntityId, dead[i]);
        }
    }

    public static void Clear()
    {
        claims.Clear();
        heldByEntity.Clear();
    }
}
