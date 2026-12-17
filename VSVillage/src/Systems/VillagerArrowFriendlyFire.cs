using System;
using HarmonyLib;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.GameContent;

namespace VsVillage;

// Arrows fired by villager archers pass through villagers without hurting them. The exclusion is
// on the arrow itself, so only villager-fired projectiles are harmless to villagers: players and
// other creatures can still hurt villagers, and villager arrows still hurt everyone else.
public class VillagerArrowFriendlyFire : ModSystem
{
	private const string PatchId = "vsvillage.villagerarrowfriendlyfire";
	internal const string ArrowKey = "vsvillage:villagerArrow";
	private static Harmony harmony;
	private static bool patched;

	public override void Start(ICoreAPI api)
	{
		if (patched) return;
		try
		{
			var canHit = AccessTools.Method(typeof(EntityProjectileBase), "CanHitTarget", new[] { typeof(Entity) });
			if (canHit == null)
			{
				api.Logger.Warning("[VsVillage] Projectile hit check not found; villager arrows could hurt villagers.");
				return;
			}
			harmony = new Harmony(PatchId);
			harmony.Patch(canHit, prefix: new HarmonyMethod(typeof(VillagerArrowFriendlyFire), nameof(CanHitTargetPrefix)));
			patched = true;
		}
		catch (Exception ex)
		{
			harmony = null;
			patched = false;
			api.Logger.Warning("[VsVillage] Could not protect villagers from villager arrows: " + ex.Message);
		}
	}

	public override void Dispose()
	{
		if (harmony == null) return;
		harmony.UnpatchAll(PatchId);
		harmony = null;
		patched = false;
	}

	// Runs on both sides so client and server agree that the arrow flies past the villager.
	private static bool CanHitTargetPrefix(EntityProjectileBase __instance, Entity target, ref bool __result)
	{
		if (__instance == null || target == null) return true;
		bool fromVillager = __instance.WatchedAttributes?.GetBool(ArrowKey, false) == true
			|| __instance.FiredBy?.GetBehavior<EntityBehaviorVillager>() != null;
		if (!fromVillager) return true;
		if (target.GetBehavior<EntityBehaviorVillager>() == null) return true;
		__result = false;
		return false;
	}
}
