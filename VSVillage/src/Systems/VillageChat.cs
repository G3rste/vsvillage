using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.Config;
using Vintagestory.API.Server;
using Vintagestory.GameContent;

namespace VsVillage;

// Ambient village chat goes to the vanilla info-log tab so it stays out of general chat.
// The client hardcodes that tab (HudDialogChat builds chat-group--6 unconditionally), so it
// needs no group registration or membership and works the same in single player.
public static class VillageChat
{
    // Village-local events: only players actually inside the village hear them.
    public static void SendToVillage(ICoreServerAPI sapi, Village village, string message)
    {
        if (sapi == null || village == null || string.IsNullOrEmpty(message)) return;

        IPlayer[] all = sapi.World.AllOnlinePlayers;
        for (int i = 0; i < all.Length; i++)
        {
            IServerPlayer sp = all[i] as IServerPlayer;
            if (sp?.Entity == null) continue;
            if (village.IsInside(sp.Entity.Pos.X, sp.Entity.Pos.Z))
                sp.SendMessage(GlobalConstants.InfoLogChatGroup, message, EnumChatType.Notification);
        }
    }

    // Direct feedback for something this player just did (button, item use, admin op).
    public static void SendToPlayer(IServerPlayer player, string message)
    {
        if (player == null || string.IsNullOrEmpty(message)) return;
        player.SendMessage(GlobalConstants.InfoLogChatGroup, message, EnumChatType.Notification);
    }

    // Deaths are server-wide because a village has no persisted player membership model yet.
    // Localising per recipient also gives creature names and profession labels in that player's language.
    public static void SendVillagerDeath(ICoreServerAPI sapi, Entity villager,
        EnumVillagerProfession profession, DamageSource damageSource)
    {
        if (sapi == null || villager == null) return;

        string villagerName = villager.GetBehavior<EntityBehaviorNameTag>()?.DisplayName;
        if (string.IsNullOrWhiteSpace(villagerName)) villagerName = villager.Code?.Path ?? "Villager";

        foreach (IPlayer onlinePlayer in sapi.World.AllOnlinePlayers)
        {
            if (onlinePlayer is not IServerPlayer player) continue;

            string languageCode = player.LanguageCode;
            string professionName = Lang.GetL(languageCode,
                "vsvillage:management-profession-" + profession.ToString().ToLowerInvariant());
            string message = FormatDeathMessage(languageCode, villagerName, professionName,
                villager, damageSource);
            player.SendMessage(GlobalConstants.InfoLogChatGroup, message, EnumChatType.Notification);
        }
    }

    private static string FormatDeathMessage(string languageCode, string villagerName,
        string professionName, Entity villager, DamageSource damageSource)
    {
        Entity attacker = damageSource?.GetCauseEntity();
        if (attacker != null && attacker != villager)
        {
            string attackerName = attacker is EntityPlayer entityPlayer
                ? entityPlayer.Player?.PlayerName
                : attacker.GetBehavior<EntityBehaviorNameTag>()?.DisplayName;
            if (string.IsNullOrWhiteSpace(attackerName))
                attackerName = attacker.GetPrefixAndCreatureName(languageCode);
            return Lang.GetL(languageCode, "vsvillage:villager-death-by-entity",
                villagerName, professionName, attackerName);
        }

        if (damageSource?.Source == EnumDamageSource.Fall)
            return Lang.GetL(languageCode, "vsvillage:villager-death-fall", villagerName, professionName);
        if (damageSource?.Source == EnumDamageSource.Drown)
            return Lang.GetL(languageCode, "vsvillage:villager-death-drown", villagerName, professionName);
        if (damageSource?.Source == EnumDamageSource.Void)
            return Lang.GetL(languageCode, "vsvillage:villager-death-void", villagerName, professionName);

        if (damageSource != null)
        {
            string cause = Lang.GetL(languageCode,
                "damagetype-" + damageSource.Type.ToString().ToLowerInvariant());
            return Lang.GetL(languageCode, "vsvillage:villager-death-by-cause",
                villagerName, professionName, cause);
        }

        return Lang.GetL(languageCode, "vsvillage:villager-death-unknown",
            villagerName, professionName);
    }
}
