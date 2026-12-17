using System;
using System.Linq;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.Config;
using Vintagestory.API.Datastructures;
using Vintagestory.API.Server;
using Vintagestory.GameContent;

namespace VsVillage;

// Lets a trader sell from one of several lists, picked in dialogue. Vanilla traders have one stock,
// so each list's selling slots are saved when another is shown and come back as they were left.
// Buying slots and money stay shared and keep vanilla's own 7-day refresh.
public sealed class CatalogShop
{
	public const int OpenPacketId = 2100;
	private const double RestockDays = 7.0;

	private readonly EntityTradingHumanoid trader;
	private readonly string trigger;
	private readonly string storeAttribute;
	private readonly string activeAttribute;
	private readonly string[] lists;
	private readonly System.Func<string, AssetLocation> pathFor;

	public CatalogShop(EntityTradingHumanoid trader, string trigger, string storeAttribute, string activeAttribute, string[] lists, System.Func<string, AssetLocation> pathFor)
	{
		this.trader = trader;
		this.trigger = trigger;
		this.storeAttribute = storeAttribute;
		this.activeAttribute = activeAttribute;
		this.lists = lists;
		this.pathFor = pathFor;
	}

	public bool IsTrigger(string value) => value == trigger;

	// Server side. Readies the chosen list and sends it to the player, so their window never opens
	// on the previous list. True when vanilla's opentrade should run next.
	public bool PrepareServer(EntityAgent who, JsonObject data)
	{
		string list = data?["list"].AsString();
		if (Array.IndexOf(lists, list) < 0) return false;
		if (who is not EntityPlayer playerEntity || playerEntity.Player is not IServerPlayer player) return false;
		if (trader.Api is not ICoreServerAPI sapi || trader.Inventory == null) return false;
		if (!CanSwitch(playerEntity)) return false;

		Show(list);

		TreeAttribute tree = new TreeAttribute();
		trader.Inventory.ToTreeAttributes(tree);
		sapi.Network.SendEntityPacket(player, trader.EntityId, OpenPacketId, tree.ToBytes());
		return true;
	}

	// Client side, on OpenPacketId. Returns the trade window for the entity to keep as its dlg.
	public GuiDialog OpenClient(ICoreClientAPI capi, byte[] data, GuiDialog current, Action onClosed)
	{
		TreeAttribute tree = new TreeAttribute();
		tree.FromBytes(data);
		trader.Inventory.FromTreeAttributes(tree);
		if (current?.IsOpened() == true) return current;

		if (capi.Gui.OpenedGuis.FirstOrDefault(g => g is GuiDialogTrader && g.IsOpened()) != null)
		{
			capi.TriggerIngameError(this, "onlyonedialog", Lang.Get("Can only trade with one trader at a time"));
			capi.Network.SendEntityPacket(trader.EntityId, EntityTradingHumanoid.PlayerStoppedInteracting);
			return current;
		}

		trader.GetBehavior<EntityBehaviorConversable>()?.Dialog?.TryClose();
		capi.Network.SendEntityPacket(trader.EntityId, 1001);
		capi.World.Player.InventoryManager.OpenInventory(trader.Inventory);
		GuiDialogTrader dialog = new GuiDialogTrader(trader.Inventory, trader, capi);
		dialog.OnClosed += onClosed;
		dialog.TryOpen();
		EntityPlayer self = capi.World.Player.Entity;
		if (!trader.interactingWithPlayer.Contains(self)) trader.interactingWithPlayer.Add(self);
		return dialog;
	}

	public void ClosedClient(ICoreClientAPI capi)
	{
		trader.interactingWithPlayer.Remove(capi.World.Player.Entity);
		capi.Network.SendEntityPacket(trader.EntityId, EntityTradingHumanoid.PlayerStoppedInteracting);
	}

	// Same reach as vanilla's opentrade, one customer at a time, and nothing left in the carts,
	// so the stock never changes under someone's open trade window.
	private bool CanSwitch(EntityPlayer who)
	{
		if (!trader.Alive || who.Pos.SquareDistanceTo(trader.Pos) > 7) return false;
		string trading = trader.WatchedAttributes.GetString("tradingPlayerUID");
		if (trading != null && trading != who.PlayerUID) return false;
		if (trader.interactingWithPlayer.Any(p => p.PlayerUID != who.PlayerUID)) return false;
		for (int i = 16; i <= 19; i++) if (!trader.Inventory[i].Empty) return false;
		for (int i = 36; i <= 39; i++) if (!trader.Inventory[i].Empty) return false;
		return true;
	}

	private void Show(string list)
	{
		ITreeAttribute store = trader.Attributes.GetOrAddTreeAttribute(storeAttribute);
		string active = trader.Attributes.GetString(activeAttribute);
		double now = trader.World.Calendar.TotalDays;

		if (active != list)
		{
			if (Array.IndexOf(lists, active) >= 0) Save(store, active);
			if (!Load(store, list)) Fill(store, list, now);
			trader.Attributes.SetString(activeAttribute, list);
		}
		if (now - store.GetDouble(list + "-filled", double.MinValue / 2) > RestockDays) Fill(store, list, now);

		(trader.Api as ICoreServerAPI)?.WorldManager.GetChunk(trader.Pos.AsBlockPos)?.MarkModified();
	}

	private void Save(ITreeAttribute store, string list)
	{
		TreeAttribute saved = new TreeAttribute();
		ItemSlotTrade[] slots = trader.Inventory.SellingSlots;
		for (int i = 0; i < slots.Length; i++)
		{
			ResolvedTradeItem item = slots[i]?.TradeItem;
			if (item?.Stack == null) continue;
			TreeAttribute itemTree = new TreeAttribute();
			item.ToTreeAttributes(itemTree);
			saved[i.ToString()] = itemTree;
		}
		store[list] = saved;
	}

	private bool Load(ITreeAttribute store, string list)
	{
		if (store[list] is not ITreeAttribute saved) return false;
		ItemSlotTrade[] slots = trader.Inventory.SellingSlots;
		TraderShopType.ClearSlots(slots);
		for (int i = 0; i < slots.Length; i++)
		{
			if (slots[i] == null || saved[i.ToString()] is not ITreeAttribute itemTree) continue;
			ResolvedTradeItem item = new ResolvedTradeItem(itemTree);
			// Goods from a mod removed since the save cannot resolve; only that slot is dropped.
			if (item.Stack == null || !item.Stack.ResolveBlockOrItem(trader.World)) continue;
			slots[i].SetTradeItem(item);
			slots[i].MarkDirty();
		}
		return true;
	}

	private void Fill(ITreeAttribute store, string list, double now)
	{
		AssetLocation path = pathFor(list);
		TradeList selling;
		try
		{
			selling = trader.Api.Assets.TryGet(path)?.ToObject<TradeProperties>()?.Selling;
		}
		catch (Exception e)
		{
			trader.Api.Logger.Error("[VsVillage] Failed reading trade list '" + path + "'.");
			trader.Api.Logger.Error(e);
			return;
		}
		if (selling?.List == null)
		{
			trader.Api.Logger.Error("[VsVillage] Trade list '" + path + "' is missing or has no selling list.");
			return;
		}

		TraderShopType.ClearSlots(trader.Inventory.SellingSlots);
		TraderShopType.FillSlots(trader, selling, trader.Inventory.SellingSlots, EnumTradeDirection.Sell);
		store.SetDouble(list + "-filled", now);
	}
}
