using System;
using System.Collections.Generic;
using System.Linq;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.GameContent;

namespace VsVillage;

public static class SmithStock
{
	// Bumped when prices change, so smiths already in a world restock once instead of over weeks.
	private const int Version = 1;
	private const string VersionAttribute = "vsvillageSmithStock";

	private static readonly string[] staples = { "metalnailsandstrips-", "rod-", "metalplate-" };

	public static void Apply(Entity entity, bool firstSpawn)
	{
		if (entity.Code?.Path?.EndsWith("-smith") != true) return;
		if (entity is not EntityTradingHumanoid trader || trader.TradeProps?.Selling?.List == null) return;

		TradeList selling = trader.TradeProps.Selling;
		selling.List = Pick(selling.List, Math.Min(selling.MaxItems, 16), trader.World.Rand);

		if (trader.WatchedAttributes.GetInt(VersionAttribute) >= Version) return;
		trader.WatchedAttributes.SetInt(VersionAttribute, Version);
		if (!firstSpawn && trader.TradeProps.Buying?.List != null && trader.Inventory != null) TraderShopType.Restock(trader);
	}

	// A restock draws slots at random, so staples are only dependable when nothing else competes
	// for their slots. Other goods share what is left.
	internal static TradeItem[] Pick(TradeItem[] all, int slots, Random rand)
	{
		List<TradeItem> keep = all.Where(IsStaple).ToList();
		List<TradeItem> rest = all.Where(i => !IsStaple(i)).OrderBy(_ => rand.Next()).ToList();
		keep.AddRange(rest.Take(Math.Max(0, slots - keep.Count)));
		return keep.ToArray();
	}

	private static bool IsStaple(TradeItem item)
	{
		string path = item?.Code?.Path;
		return path != null && Array.Exists(staples, path.StartsWith);
	}
}
