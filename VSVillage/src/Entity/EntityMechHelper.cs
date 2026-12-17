using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.Datastructures;
using Vintagestory.GameContent;

namespace VsVillage;

// Settlement Keeper. Her shop is split into workstations and equipment, picked in dialogue,
// because one combined list was longer than the trade window's 16 selling slots.
public class EntityMechHelper : EntityTrader
{
	private static readonly string[] Lists = new string[2] { "workstations", "equipment" };

	private CatalogShop shop;

	public override void Initialize(EntityProperties properties, ICoreAPI api, long InChunkIndex3d)
	{
		base.Initialize(properties, api, InChunkIndex3d);
		shop = new CatalogShop(this, "openmechcatalog", "vsvillageMechCatalogs", "vsvillageMechActiveCatalog", Lists,
			list => new AssetLocation("vsvillage", "config/tradelists/village-mechhelper-" + list + ".json"));
	}

	protected override int Dialog_DialogTriggers(EntityAgent triggeringEntity, string value, JsonObject data)
	{
		if (shop == null || !shop.IsTrigger(value)) return base.Dialog_DialogTriggers(triggeringEntity, value, data);
		if (Api.Side == EnumAppSide.Client) return -1;
		if (!shop.PrepareServer(triggeringEntity, data)) return 0;
		return base.Dialog_DialogTriggers(triggeringEntity, "opentrade", data);
	}

	public override void OnReceivedServerPacket(int packetid, byte[] data)
	{
		if (packetid == CatalogShop.OpenPacketId && Api is ICoreClientAPI capi && shop != null)
		{
			dlg = shop.OpenClient(capi, data, dlg, () => { dlg = null; shop.ClosedClient(capi); });
			return;
		}
		base.OnReceivedServerPacket(packetid, data);
	}
}
