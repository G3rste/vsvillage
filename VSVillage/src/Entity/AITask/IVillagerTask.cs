namespace VsVillage;

// Implemented by tasks that know from the entity code alone that they can never run on this
// villager. Those are dropped once at load instead of being asked twenty times a second.
public interface IVillagerTask
{
    bool CanEverRun { get; }
}
