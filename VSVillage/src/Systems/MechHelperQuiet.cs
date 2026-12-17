using HarmonyLib;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.Util;

namespace VsVillage;

// The Settlement Keeper is a vanilla trader entity, so it babbles in the trader voice. It is a
// machine: only its talk voice is muted, its bell-like hurt, death and idle sounds still play.
public class MechHelperQuiet : ModSystem
{
    private const string PatchId = "vsvillage.mechhelperquiet";
    private Harmony harmony;

    public override bool ShouldLoad(EnumAppSide forSide) => forSide == EnumAppSide.Client;

    public override void StartClientSide(ICoreClientAPI api)
    {
        try
        {
            harmony = new Harmony(PatchId);
            harmony.Patch(AccessTools.Method(typeof(EntityTalkUtil), nameof(EntityTalkUtil.Talk)),
                prefix: new HarmonyMethod(typeof(MechHelperQuiet), nameof(MayTalk)));
        }
        catch (System.Exception ex)
        {
            api.Logger.Warning("[VsVillage] Could not mute the Settlement Keeper's voice: " + ex.Message);
        }
    }

    public static bool MayTalk(Entity ___entity) =>
        ___entity?.Code is not { Domain: "vsvillage" } code || !code.Path.Contains("mechhelper");

    public override void Dispose() => harmony?.UnpatchAll(PatchId);
}
