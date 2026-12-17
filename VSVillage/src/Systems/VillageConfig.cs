using Newtonsoft.Json;

namespace VsVillage;

public enum EnumOverflow { Disabled, AddBeds, RemoveVillagers }

public class VillageConfig
{
	public float VillageChance = 0.05f;

	public int WorldgenBufferBlocks = 20;

	// When true, chiseled and microblocks count as room walls. Lets builders use
	// chiseled walls for villager rooms without failing vanilla room checks.
	public bool ChiseledBlocksCountAsWalls = true;

	// Broadcast travelling-trader arriving/departing messages to all players. False silences them.
	public bool ShowTravellingTraderMessages = true;

	// Broadcast village guard "spotted enemy" contact reports to nearby players. False silences them.
	public bool ShowGuardAlertMessages = true;

	// Announce shepherd tamings to nearby players. False silences them.
	public bool ShowTamingMessages = true;

	// Land-claim villages that generated before claims existed. Off by default: on an established
	// world this locks players out of bases they already built inside generated villages.
	public bool BackfillClaimsOnExistingVillages = false;

	// Keep trees off the buildings and streets of newly generated villages.
	public bool ClearTreesFromVillages = true;

	// Move villagers into generated villages whose own spawners bring nobody.
	public bool PopulateGeneratedVillages = true;

	// Newly generated villages only. Existing ones use the setting below.
	public bool AddBedsForVillagers = true;

	// JSON has no comments, and the file is rewritten on every start, so the help is a value in it.
	[JsonProperty(Order = 1)]
	public string[] ExistingVillagesHelp => new[]
	{
		"ExistingVillages decides what happens to villages that were generated before 6.1.0 and have more villagers than beds. Villages founded by players are never changed.",
		"Type one of these between the quotes, save this file and restart the server:",
		"disabled = the default. Adds nothing and removes nobody.",
		"addbeds = adds beds next to the ones already there, then new houses with beds on open ground in or near the village (up to 30 beds and 8 houses per village). These are permanent.",
		"removevillagers = removes villagers that have no bed and belong to no village, and stops the village's spawners so they do not come back. This cannot be undone. Villagers that belong to the village, including hired ones, are kept.",
		"Each village changes the next time all of it is loaded near a player. Back up your save first. Changing the setting back to disabled does not undo anything.",
		"Example: \"ExistingVillages\": \"addbeds\""
	};

	[JsonProperty(Order = 2)]
	public string ExistingVillages = "disabled";

	internal EnumOverflow ExistingVillagesMode => TryReadMode(ExistingVillages, out EnumOverflow mode) ? mode : EnumOverflow.Disabled;

	internal static bool TryReadMode(string text, out EnumOverflow mode)
	{
		switch (text?.Trim().ToLowerInvariant())
		{
			case "disabled": mode = EnumOverflow.Disabled; return true;
			case "addbeds": mode = EnumOverflow.AddBeds; return true;
			case "removevillagers": mode = EnumOverflow.RemoveVillagers; return true;
			default: mode = EnumOverflow.Disabled; return false;
		}
	}

	internal EnumOverflow ModeFor(Village village)
	{
		if (!village.MakesRoom) return ExistingVillagesMode;
		return AddBedsForVillagers ? EnumOverflow.AddBeds : EnumOverflow.Disabled;
	}
}
