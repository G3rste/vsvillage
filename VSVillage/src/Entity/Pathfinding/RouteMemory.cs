using System;
using System.Collections.Generic;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;

namespace VsVillage;

// Remembers which trips just failed so the same villager does not search the same ground again,
// and where players changed blocks so it can try again as soon as a way may have opened.
// Server main thread only.
public static class RouteMemory
{
    private struct Trip : IEquatable<Trip>
    {
        public long EntityId;
        public int X, Y, Z, Dim;
        public int StartX, StartY, StartZ;

        public bool Equals(Trip o) => EntityId == o.EntityId && X == o.X && Y == o.Y && Z == o.Z && Dim == o.Dim
            && StartX == o.StartX && StartY == o.StartY && StartZ == o.StartZ;
        public override bool Equals(object obj) => obj is Trip t && Equals(t);
        public override int GetHashCode() => HashCode.Combine(EntityId, X, Y, Z, Dim, StartX, StartY, StartZ);
    }

    private class Failure
    {
        public readonly RouteBackoff Backoff = new RouteBackoff();
        public int Depth;
        public bool Exhausted;
    }

    private const int StartCellShift = 2;
    private const int ChangeCellShift = 4;
    private const int ChangeRangeBlocks = 64;
    private const long ChangeKeptMs = 20_000L;
    private const long HistoryKeptMs = 660_000L;
    private const long FailureKeptMs = 60_000L;
    private const int FlushIntervalMs = 2_000;

    private static readonly Dictionary<Trip, Failure> failures = new Dictionary<Trip, Failure>();
    private static readonly Dictionary<(int X, int Z, int Dim), long> changes = new Dictionary<(int, int, int), long>();
    private static readonly HashSet<(int X, int Z, int Dim)> pending = new HashSet<(int, int, int)>();
    // Same cells kept longer for ScanCache, apart from the short list every waiting villager walks.
    private static readonly Dictionary<(int X, int Z, int Dim), long> history = new Dictionary<(int, int, int), long>();
    private static long lastChangeMs = long.MinValue;
    private static long historyPrunedMs;

    public static int FailureCount => failures.Count;

    public static void Register(ICoreServerAPI api)
    {
        Clear();
        api.Event.DidPlaceBlock += (player, oldBlockId, sel, stack) => NoteChange(sel?.Position);
        api.Event.DidBreakBlock += (player, oldBlockId, sel) => NoteChange(sel?.Position);
        api.Event.DidUseBlock += (player, sel) =>
        {
            if (sel?.Position != null && IsDoorLike(api.World.BlockAccessor.GetBlock(sel.Position))) NoteChange(sel.Position);
        };
        // Grouped so a player mining or building costs one sweep, not one per block.
        api.World.RegisterGameTickListener(dt => Flush(api.World.ElapsedMilliseconds), FlushIntervalMs);
    }

    private static bool IsDoorLike(Block block)
    {
        string path = block?.Code?.Path;
        return path != null && (path.Contains("door") || path.Contains("gate"));
    }

    public static void NoteChange(BlockPos pos)
    {
        if (pos != null) pending.Add((pos.X >> ChangeCellShift, pos.Z >> ChangeCellShift, pos.dimension));
    }

    public static void Flush(long nowMs)
    {
        if (pending.Count > 0)
        {
            foreach (var cell in pending) changes[cell] = history[cell] = nowMs;
            pending.Clear();
            lastChangeMs = nowMs;
        }
        if (nowMs - historyPrunedMs > ChangeKeptMs)
        {
            historyPrunedMs = nowMs;
            Prune(history, at => nowMs - at > HistoryKeptMs);
        }
        if (changes.Count > 0) Prune(changes, at => nowMs - at > ChangeKeptMs);
        if (failures.Count > 0) Prune(failures, f => nowMs - f.Backoff.FailedAtMs > FailureKeptMs);
    }

    private static void Prune<K, V>(Dictionary<K, V> dict, System.Func<V, bool> stale)
    {
        List<K> drop = null;
        foreach (KeyValuePair<K, V> kvp in dict)
        {
            if (stale(kvp.Value)) (drop ??= new List<K>()).Add(kvp.Key);
        }
        if (drop == null) return;
        foreach (K key in drop) dict.Remove(key);
    }

    public static bool ChangedSince(long sinceMs, BlockPos a, BlockPos b)
    {
        if (lastChangeMs < sinceMs) return false;
        foreach (var kvp in changes)
        {
            if (kvp.Value < sinceMs) continue;
            if (Near(kvp.Key, a) || Near(kvp.Key, b)) return true;
        }
        return false;
    }

    // Counts changes not yet flushed too, so a spot placed a moment ago is not missed.
    public static bool ChangedNear(long sinceMs, BlockPos pos, int range)
    {
        foreach (var cell in pending)
        {
            if (Near(cell, pos, range)) return true;
        }
        if (lastChangeMs < sinceMs) return false;
        foreach (var kvp in history)
        {
            if (kvp.Value >= sinceMs && Near(kvp.Key, pos, range)) return true;
        }
        return false;
    }

    private static bool Near((int X, int Z, int Dim) cell, BlockPos pos, int range = ChangeRangeBlocks)
    {
        if (pos == null || cell.Dim != pos.dimension) return false;
        int half = 1 << (ChangeCellShift - 1);
        return Math.Abs((cell.X << ChangeCellShift) + half - pos.X) <= range + half
            && Math.Abs((cell.Z << ChangeCellShift) + half - pos.Z) <= range + half;
    }

    private static Trip KeyOf(long entityId, BlockPos start, BlockPos end) => new Trip
    {
        EntityId = entityId,
        X = end.X, Y = end.Y, Z = end.Z, Dim = end.dimension,
        StartX = start.X >> StartCellShift, StartY = start.Y >> StartCellShift, StartZ = start.Z >> StartCellShift
    };

    // A search that ran out of budget says nothing about a deeper one, so only equal or shallower
    // searches are skipped. One that ran out of ground is hopeless at any depth.
    public static bool ShouldSkip(long entityId, BlockPos start, BlockPos end, int depth, long nowMs, int capMs)
    {
        if (failures.Count == 0 || !failures.TryGetValue(KeyOf(entityId, start, end), out Failure f)) return false;
        if (!f.Exhausted && depth > f.Depth) return false;
        return f.Backoff.Waiting(nowMs, start, end, capMs);
    }

    public static void RecordFailure(long entityId, BlockPos start, BlockPos end, int depth, bool exhausted, long nowMs)
    {
        Trip key = KeyOf(entityId, start, end);
        if (!failures.TryGetValue(key, out Failure f)) failures[key] = f = new Failure();
        f.Backoff.Fail(nowMs);
        f.Depth = Math.Max(f.Depth, depth);
        f.Exhausted = exhausted;
    }

    public static void RecordSuccess(long entityId, BlockPos start, BlockPos end)
    {
        if (failures.Count > 0) failures.Remove(KeyOf(entityId, start, end));
    }

    public static void Clear()
    {
        failures.Clear();
        changes.Clear();
        history.Clear();
        historyPrunedMs = 0;
        pending.Clear();
        lastChangeMs = long.MinValue;
    }
}
