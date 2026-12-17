using System.Collections.Generic;
using ProtoBuf;
using Vintagestory.API.MathTools;

namespace VsVillage;

// One cell of a stored waypoint-to-waypoint route. IsDoor is kept from the original search so a
// rehydrated leg still drives DoorPathHelper without re-reading every block.
public struct WaypointLegStep
{
	public BlockPos Pos;

	public bool IsDoor;
}

[ProtoContract(ImplicitFields = ImplicitFields.None)]
public class VillageWaypoint
{
	[ProtoMember(1)]
	public BlockPos Pos;

	[ProtoMember(2)]
	public Dictionary<BlockPos, int> _Neighbours = new Dictionary<BlockPos, int>();

	[ProtoMember(3)]
	public Dictionary<BlockPos, VillageWaypointPath> _ReachableNodes = new Dictionary<BlockPos, VillageWaypointPath>();

	public Dictionary<VillageWaypoint, int> Neighbours = new Dictionary<VillageWaypoint, int>();

	public Dictionary<VillageWaypoint, VillageWaypointPath> ReachableNodes = new Dictionary<VillageWaypoint, VillageWaypointPath>();

	// The block-level route to each neighbour, kept from the A* BuildWaypointGraph already runs and
	// then discarded. Transient like the rest of the graph, so it carries no ProtoMember.
	public Dictionary<VillageWaypoint, List<WaypointLegStep>> NeighbourLegs = new Dictionary<VillageWaypoint, List<WaypointLegStep>>();

	// Stamped when a stored leg was found broken and a fresh solve failed too. Without the cooldown a
	// severed edge costs one full search per villager per trip.
	public Dictionary<VillageWaypoint, long> LegFailedAtMs = new Dictionary<VillageWaypoint, long>();

	public void SetNeighbour(VillageWaypoint newNeighbour, int distance)
	{
		Neighbours[newNeighbour] = distance;
		_Neighbours[newNeighbour.Pos] = distance;
	}

	public void SetLeg(VillageWaypoint neighbour, List<WaypointLegStep> leg)
	{
		NeighbourLegs[neighbour] = leg;
		LegFailedAtMs.Remove(neighbour);
	}

	public List<WaypointLegStep> GetLeg(VillageWaypoint neighbour)
	{
		return NeighbourLegs.TryGetValue(neighbour, out List<WaypointLegStep> leg) ? leg : null;
	}

	public void RemoveNeighbour(VillageWaypoint waypoint)
	{
		Neighbours.Remove(waypoint);
		_Neighbours.Remove(waypoint.Pos);
		NeighbourLegs.Remove(waypoint);
		LegFailedAtMs.Remove(waypoint);
	}

	public static List<WaypointLegStep> ToLeg(List<VillagerPathNode> path)
	{
		if (path == null || path.Count < 2) return null;
		List<WaypointLegStep> leg = new List<WaypointLegStep>(path.Count);
		for (int i = 0; i < path.Count; i++)
		{
			if (path[i]?.BlockPos == null) return null;
			leg.Add(new WaypointLegStep { Pos = path[i].BlockPos.Copy(), IsDoor = path[i].IsDoor });
		}
		return leg;
	}

	// Y deltas are the only direction-dependent part of traversable(): a 2-block drop is allowed but
	// only a 1.2 step up, while the diagonal corner test probes the same pair of cells either way.
	public static List<WaypointLegStep> TryReverse(List<WaypointLegStep> leg)
	{
		if (leg == null || leg.Count < 2) return null;
		for (int i = leg.Count - 1; i > 0; i--)
		{
			int rise = leg[i - 1].Pos.Y - leg[i].Pos.Y;
			if (rise > 1) return null;
			if (-rise > VillagerAStarNew.maxFallHeight) return null;
		}
		List<WaypointLegStep> reversed = new List<WaypointLegStep>(leg.Count);
		for (int i = leg.Count - 1; i >= 0; i--) reversed.Add(leg[i]);
		return reversed;
	}

	public void SetReachableNode(VillageWaypoint waypoint, VillageWaypointPath path)
	{
		ReachableNodes[waypoint] = path;
		_ReachableNodes[waypoint.Pos] = path;
	}

	public void RemoveReachableNode(VillageWaypoint waypoint)
	{
		ReachableNodes.Remove(waypoint);
		_ReachableNodes.Remove(waypoint.Pos);
	}

	public List<VillageWaypoint> FindPath(VillageWaypoint target, int maxSearchDepth)
	{
		VillageWaypoint villageWaypoint = this;
		List<VillageWaypoint> list = new List<VillageWaypoint> { villageWaypoint };
		int num = 0;
		while (!villageWaypoint.Equals(target) && num++ < maxSearchDepth)
		{
			VillageWaypoint nextWaypoint = villageWaypoint.GetNextWaypoint(target);
			if (nextWaypoint == null)
			{
				return list;
			}
			list.Add(nextWaypoint);
			villageWaypoint = nextWaypoint;
		}
		return list;
	}

	private VillageWaypoint GetNextWaypoint(VillageWaypoint target)
	{
		if (Neighbours.ContainsKey(target))
		{
			return target;
		}
		ReachableNodes.TryGetValue(target, out var value);
		return value?.NextWaypoint;
	}

	public void UpdateReachableNodes()
	{
		foreach (KeyValuePair<VillageWaypoint, int> neighbour in Neighbours)
		{
			foreach (KeyValuePair<VillageWaypoint, int> neighbour2 in neighbour.Key.Neighbours)
			{
				ReachableNodes.TryGetValue(neighbour2.Key, out var value);
				if (neighbour2.Key != this && (value == null || value.Distance > neighbour2.Value + neighbour.Value))
				{
					SetReachableNode(neighbour2.Key, new VillageWaypointPath
					{
						NextWaypoint = neighbour.Key,
						_NextWaypoint = neighbour.Key.Pos,
						Distance = neighbour.Value + neighbour2.Value
					});
				}
			}
			foreach (KeyValuePair<VillageWaypoint, VillageWaypointPath> reachableNode in neighbour.Key.ReachableNodes)
			{
				ReachableNodes.TryGetValue(reachableNode.Key, out var value2);
				if (reachableNode.Key != this && (value2 == null || value2.Distance > reachableNode.Value.Distance + neighbour.Value))
				{
					SetReachableNode(reachableNode.Key, new VillageWaypointPath
					{
						NextWaypoint = neighbour.Key,
						_NextWaypoint = neighbour.Key.Pos,
						Distance = neighbour.Value + reachableNode.Value.Distance
					});
				}
			}
		}
	}

	public VillageWaypoint FindNearestReachableWaypoint(BlockPos pos)
	{
		if (pos == null)
		{
			return null;
		}
		VillageWaypoint villageWaypoint = null;
		foreach (VillageWaypoint key in Neighbours.Keys)
		{
			if (villageWaypoint == null || key.Pos.ManhattanDistance(pos) < villageWaypoint.Pos.ManhattanDistance(pos))
			{
				villageWaypoint = key;
			}
		}
		foreach (VillageWaypoint key2 in ReachableNodes.Keys)
		{
			if (villageWaypoint == null || key2.Pos.ManhattanDistance(pos) < villageWaypoint.Pos.ManhattanDistance(pos))
			{
				villageWaypoint = key2;
			}
		}
		return villageWaypoint;
	}

	public override bool Equals(object obj)
	{
		return object.Equals(Pos, (obj as VillageWaypoint)?.Pos);
	}

	public override int GetHashCode()
	{
		return Pos?.GetHashCode() ?? (-1);
	}
}
