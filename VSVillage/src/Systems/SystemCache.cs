using Vintagestory.API.Common;

namespace VsVillage;

// GetModSystem walks every mod system in the pack. Villager tasks ask for the same few constantly.
// One slot per side, because a singleplayer process runs a client and a server at once.
public static class SystemCache<T> where T : ModSystem
{
    private sealed record Entry(ICoreAPI Api, T System);

    private static Entry server;
    private static Entry client;

    public static T Get(ICoreAPI api)
    {
        if (api == null) return null;
        bool isServer = api.Side == EnumAppSide.Server;
        Entry entry = isServer ? server : client;
        if (entry != null && ReferenceEquals(entry.Api, api)) return entry.System;

        T system = api.ModLoader?.GetModSystem<T>();
        if (system == null) return null;
        entry = new Entry(api, system);
        if (isServer) server = entry; else client = entry;
        return system;
    }
}
