using Vintagestory.API.Common;

namespace VsVillage;

public class BlockEntityVillagerWaypoint : BlockEntityVillagerPOI
{
	public override void AddToVillage(Village village)
	{
		if (village != null && Api.Side == EnumAppSide.Server)
		{
			// Add reports whether this is genuinely new. Re-registering on chunk load used to rebuild
			// the whole graph regardless, which is where the repeated rebuilds came from.
			if (village.Waypoints.Add(Pos))
			{
				village.Api?.Logger.Notification("[VsVillage] Waypoint added at " + Pos + " to '" + village.Name
					+ "' (" + village.Waypoints.Count + " placed).");
				village.RequestWaypointGraphRebuild();
			}
		}
	}

	// No Initialize override: base AddToVillage handles it. Earlier override double-added and skipped a null guard.

	public override void RemoveFromVillage(Village village)
	{
		village?.RemoveWaypoint(Pos);
	}

	public override bool BelongsToVillage(Village village)
	{
		if (village.Id == base.VillageId && village.Name == base.VillageName)
		{
			return village.Waypoints.Contains(Pos);
		}
		return false;
	}
}
