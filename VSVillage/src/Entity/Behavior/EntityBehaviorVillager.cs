using System;
using System.Text;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.Config;
using Vintagestory.API.Datastructures;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;
using Vintagestory.GameContent;

namespace VsVillage;

public class EntityBehaviorVillager : EntityBehavior
{
    private VillagerPathfind pathfind;
    public VillagerPathfind Pathfind => pathfind ??= entity.Api is ICoreServerAPI sapi ? new VillagerPathfind(sapi) : null;

    public EnumVillagerProfession Profession;

    private Village _village;

    // Stored callback IDs so we can cancel them on early despawn.
    private long _initCallbackId = -1;
    private long _deathCleanupCallbackId = -1;

    public string VillageId => entity.WatchedAttributes.GetString("villageId");

    public string VillageName => entity.WatchedAttributes.GetString("villageName");

    // SetBlockPos stores codeX/Y/Z, so removing "code" alone left the old position in place.
    private void ClearPos(string code)
    {
        entity.WatchedAttributes.RemoveAttribute(code + "X");
        entity.WatchedAttributes.RemoveAttribute(code + "Y");
        entity.WatchedAttributes.RemoveAttribute(code + "Z");
    }

    public BlockPos Workstation
    {
        get
        {
            return entity.WatchedAttributes.GetBlockPos("workstation");
        }
        set
        {
            if (value != null)
            {
                entity.WatchedAttributes.SetBlockPos("workstation", value);
            }
            else
            {
                ClearPos("workstation");
            }
            entity.WatchedAttributes.MarkPathDirty("workstation");
        }
    }

    public BlockPos Bed
    {
        get
        {
            return entity.WatchedAttributes.GetBlockPos("bed");
        }
        set
        {
            if (value != null)
            {
                entity.WatchedAttributes.SetBlockPos("bed", value);
            }
            else
            {
                ClearPos("bed");
            }
            entity.WatchedAttributes.MarkPathDirty("bed");
        }
    }

    public BlockPos GuardPost
    {
        get
        {
            return entity.WatchedAttributes.GetBlockPos("guardpost");
        }
        set
        {
            if (value != null)
            {
                entity.WatchedAttributes.SetBlockPos("guardpost", value);
            }
            else
            {
                ClearPos("guardpost");
            }
            entity.WatchedAttributes.MarkPathDirty("guardpost");
        }
    }

    public EnumGuardShift GuardShift
    {
        get
        {
            return GuardDuty.ParseShift(entity.WatchedAttributes.GetString("guardshift"));
        }
        set
        {
            if (value != EnumGuardShift.none)
            {
                entity.WatchedAttributes.SetString("guardshift", value.ToString());
            }
            else
            {
                entity.WatchedAttributes.RemoveAttribute("guardshift");
            }
            entity.WatchedAttributes.MarkPathDirty("guardshift");
        }
    }

    public Village Village
    {
        get
        {
            if (_village == null && !string.IsNullOrEmpty(VillageId))
            {
                _village = SystemCache<VillageManager>.Get(entity.Api)?.GetVillage(VillageId);
            }
            return _village;
        }
        set
        {
            _village = value;
            entity.WatchedAttributes.SetString("villageId", value?.Id ?? "");
            entity.WatchedAttributes.MarkPathDirty("villageId");
            entity.WatchedAttributes.SetString("villageName", value?.Name ?? "");
            entity.WatchedAttributes.MarkPathDirty("villageName");
        }
    }

    // Updated by AiTaskGotoAndInteract.StartExecute whenever a path-based task fires.
    // AiTaskVillagerGotoWork reads this to bypass its time-window gate when the
    // villager has been idle for too long (catches a baker whose oven task is failing).
    public long LastBusyAtMs;

    public void TouchBusy() => LastBusyAtMs = entity.World.ElapsedMilliseconds;

    public EntityBehaviorVillager(Entity entity)
        : base(entity)
    {
    }

    public override void Initialize(EntityProperties properties, JsonObject attributes)
    {
        LastBusyAtMs = entity.World.ElapsedMilliseconds;
        if (!Enum.TryParse(attributes["profession"].AsString(), ignoreCase: true, out EnumVillagerProfession parsedProfession))
        {
            entity.World.Logger.Warning("[VsVillage] Unknown profession '" + attributes["profession"].AsString() + "' on entity " + entity.EntityId + ", defaulting to villager.");
            parsedProfession = EnumVillagerProfession.farmer;
        }
        Profession = parsedProfession;
        if (entity.Api is ICoreServerAPI)
        {
            _initCallbackId = entity.World.RegisterCallback(delegate
            {
                _initCallbackId = -1;
                InitVillageAfterChunkLoading();
            }, 5000);
        }
    }

    public override void AfterInitialized(bool onFirstSpawn)
    {
        base.AfterInitialized(onFirstSpawn);
        if (entity.Api is not ICoreServerAPI) return;
        SmithStock.Apply(entity, onFirstSpawn);
        AiTaskManager tasks = entity.GetBehavior<EntityBehaviorTaskAI>()?.TaskManager;
        tasks?.AllTasks.RemoveAll(task => task is IVillagerTask { CanEverRun: false });
    }

    private void InitVillageAfterChunkLoading()
    {
        entity.AnimManager?.StopAnimation("Lie");

        // Dead villagers should not persist - despawn the corpse immediately.
        if (!entity.Alive)
        {
            (entity.Api as ICoreServerAPI)?.World.DespawnEntity(entity, new EntityDespawnData
            {
                Reason = EnumDespawnReason.Death
            });
            return;
        }

        string savedVillageId = VillageId;
        VillageManager vm = SystemCache<VillageManager>.Get(entity.Api);

        if (string.IsNullOrEmpty(savedVillageId))
        {
            // No VillageId - world-gen entity or unassigned founding villager. Leave it alone.
            entity.Api?.Logger.Debug(
                "[VsVillage] Villager " + entity.EntityId + " (" + entity.Code?.Path +
                ") has no VillageId - skipping auto-assignment.");
            return;
        }

        Village village = vm?.GetVillage(savedVillageId);

        if (village != null)
        {
            Village = village;
            village.VillagerSaveData[entity.EntityId] = new VillagerData
            {
                Id = entity.EntityId,
                Profession = Profession,
                Name = (entity.GetBehavior<EntityBehaviorNameTag>()?.DisplayName ?? "")
            };

            // Self-heal: if the villager remembers a workstation/bed and the village
            // entry is unowned (pre-fix save file, or some other path nulled the
            // OwnerId), re-claim it. We only re-claim free slots - if the player has
            // since reassigned that structure to someone else, leave it alone.
            BlockPos savedWs = Workstation;
            if (savedWs != null && village.Workstations.TryGetValue(savedWs, out VillagerWorkstation ws))
            {
                if (ws.OwnerId == -1L && ws.Profession == Profession)
                {
                    ws.OwnerId = entity.EntityId;
                    BlockEntityVillagerWorkstation wsBe = entity.World.BlockAccessor.GetBlockEntity<BlockEntityVillagerWorkstation>(savedWs);
                    if (wsBe != null)
                    {
                        wsBe.OwnerName = entity.GetBehavior<EntityBehaviorNameTag>()?.DisplayName;
                        wsBe.MarkDirty();
                    }
                }
                else if (ws.OwnerId != entity.EntityId)
                {
                    // Someone else owns it now - drop the stale reference.
                    Workstation = null;
                }
            }

            BlockPos savedBed = Bed;
            if (savedBed != null && village.Beds.TryGetValue(savedBed, out VillagerBed bedEntry))
            {
                if (bedEntry.OwnerId == -1L)
                {
                    bedEntry.OwnerId = entity.EntityId;
                    BlockEntityVillagerBed bedBe = entity.World.BlockAccessor.GetBlockEntity<BlockEntityVillagerBed>(savedBed);
                    if (bedBe != null)
                    {
                        bedBe.OwnerName = entity.GetBehavior<EntityBehaviorNameTag>()?.DisplayName;
                        bedBe.MarkDirty();
                    }
                }
                else if (bedEntry.OwnerId != entity.EntityId)
                {
                    Bed = null;
                }
            }

            ReconcileGuardDuty(village);

            ApplyShopType(village);
        }
        else
        {
            // Stale VillageId - village was deleted or renamed. No auto-despawn.
            // Player can recover this villager via Management GUI "Recover Villagers".
            entity.Api?.Logger.Warning(
                "[VsVillage] Villager " + entity.EntityId + " (" + entity.Code?.Path +
                ") has stale VillageId '" + savedVillageId + "' - village not found. Use Recover Villagers in the Management GUI.");
        }
    }

    // Guard duty lives in two places and either one can be the survivor: the GUI writes the village
    // record even when the guard's chunk is unloaded, and a re-registered post comes back empty.
    private void ReconcileGuardDuty(Village village)
    {
        foreach (var entry in village.GuardPosts)
        {
            if (entry.Value.DayOwnerId == entity.EntityId)
            {
                GuardPost = entry.Key;
                GuardShift = EnumGuardShift.day;
                return;
            }
            if (entry.Value.NightOwnerId == entity.EntityId)
            {
                GuardPost = entry.Key;
                GuardShift = EnumGuardShift.night;
                return;
            }
        }

        BlockPos savedPost = GuardPost;
        if (savedPost == null) return;

        EnumGuardShift savedShift = GuardShift;
        if (savedShift == EnumGuardShift.none)
        {
            GuardPost = null;
            return;
        }

        // Post not registered means an unloaded chunk more often than a deleted post, so the
        // attributes stay put and the post re-seeds the village record when its chunk comes back.
        if (!village.GuardPosts.TryGetValue(savedPost, out VillagerGuardPost gp)) return;

        long owner = gp.OwnerFor(savedShift);
        if (owner == entity.EntityId) return;

        entity.Api?.Logger.Notification("[VsVillage] Villager " + entity.EntityId +
            " lost its " + savedShift + " watch at guard post " + savedPost + " to entity " + owner + ".");
        GuardPost = null;
        GuardShift = EnumGuardShift.none;
    }

    // TradeProps is set from entity JSON during Initialize, which runs before this, so the
    // stall's specialty has to be re-applied here. Rebuild only when the stock is stale,
    // otherwise a reload would reshuffle every trader's inventory.
    private void ApplyShopType(Village village)
    {
        if (Profession != EnumVillagerProfession.trader) return;

        BlockPos wsPos = Workstation;
        if (wsPos == null || !village.Workstations.TryGetValue(wsPos, out VillagerWorkstation ws)) return;

        TraderShopType.ApplyForWorkstation(entity, ws.ShopType);
    }

    public override void OnEntityDeath(DamageSource damageSourceForDeath)
    {
        Village?.RemoveVillager(entity.EntityId);
        if (entity.Api is ICoreServerAPI deathApi)
        {
            try
            {
                VillageChat.SendVillagerDeath(deathApi, entity, Profession, damageSourceForDeath);
            }
            catch (Exception ex)
            {
                deathApi.Logger.Warning("[VsVillage] Could not send villager death notification: " + ex.Message);
            }
        }
        // Schedule corpse despawn - 60 s gives the player time to see what happened.
        if (entity.Api is ICoreServerAPI sapi)
        {
            long eid = entity.EntityId;
            _deathCleanupCallbackId = entity.World.RegisterCallback(delegate
            {
                _deathCleanupCallbackId = -1;
                Entity e = sapi.World.GetEntityById(eid);
                if (e != null && !e.Alive)
                {
                    sapi.World.DespawnEntity(e, new EntityDespawnData
                    {
                        Reason = EnumDespawnReason.Death
                    });
                }
            }, 60000);
        }
    }

    public override void OnEntityDespawn(EntityDespawnData despawn)
    {
        // Cancel any pending callbacks so they don't fire against a dead entity reference.
        if (_initCallbackId != -1)        { entity.World.UnregisterCallback(_initCallbackId);        _initCallbackId = -1; }
        if (_deathCleanupCallbackId != -1){ entity.World.UnregisterCallback(_deathCleanupCallbackId);_deathCleanupCallbackId = -1; }

        // Only clear village ownership for genuine removal. Transient despawn reasons
        // (OutOfRange = player walked away, Unload = region unloaded, Disconnect =
        // last player left) persist the entity to disk and respawn it intact, so
        // wiping OwnerId on workstations/beds would unassign every villager any time
        // the player took a long trip. Death is handled in OnEntityDeath above; its
        // cleanup callback redundantly fires us with Death later, which we let
        // through (harmless second call once entries are already gone).
        if (despawn != null
            && despawn.Reason != EnumDespawnReason.Death
            && despawn.Reason != EnumDespawnReason.Removed
            && despawn.Reason != EnumDespawnReason.Combusted
            && despawn.Reason != EnumDespawnReason.Expire
            && despawn.Reason != EnumDespawnReason.PickedUp)
        {
            return;
        }

        Village?.RemoveVillager(entity.EntityId);
    }

    public void RemoveVillage()
    {
        Village = null;
    }

    public override string PropertyName()
    {
        return "Villager";
    }

    public override void GetInfoText(StringBuilder infotext)
    {
        base.GetInfoText(infotext);
        if (!string.IsNullOrEmpty(VillageName))
        {
            if (entity.Api is ICoreClientAPI coreClientAPI && coreClientAPI.Settings.Bool["showEntityDebugInfo"])
            {
                infotext.AppendLine(Lang.Get("vsvillage:lives-in-debug", VillageName, (Workstation != null) ? ManagementGui.BlockPosToString(Workstation, entity.Api) : Lang.Get("vsvillage:nowhere"), (Bed != null) ? ManagementGui.BlockPosToString(Bed, entity.Api) : Lang.Get("vsvillage:nowhere")));
            }
            else
            {
                infotext.AppendLine(Lang.Get("vsvillage:lives-in", VillageName));
            }
        }
        infotext.AppendLine(Lang.Get("vsvillage:management-profession", Lang.Get("vsvillage:management-profession-" + Profession)));

        BlockPos post = GuardPost;
        if (post != null && GuardShift != EnumGuardShift.none)
        {
            infotext.AppendLine(Lang.Get("vsvillage:guardpost-duty",
                Lang.Get("vsvillage:guardpost-shift-" + GuardShift),
                ManagementGui.BlockPosToString(post, entity.Api)));
        }
    }
}
