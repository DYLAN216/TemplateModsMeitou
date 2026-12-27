using System.Numerics;
using Meitou.Simulation;
using Meitou.Simulation.Factions;
using Meitou.Simulation.Items;
using Meitou.Simulation.Locks;

namespace BeterImprisoned;

/// <summary>
/// Moves a captive's worn backpack as one item after a real caging. The engine's own transfer command preserves its contents and rolls back
/// when the destination cannot accept it.
/// </summary>
public sealed class BackpackRoutingSystem : ITickSystem
{
    /// <summary>
    /// Runs after the standard AI part, where all systems that can cage a character during this tick have already recorded their event.
    /// </summary>
    public void SlowWorld(World world)
    {
        foreach (var caging in world.Fixtures.CagingsOf(world.Tick))
            RouteBackpack(world, caging);
    }

    void RouteBackpack(World world, in Imprisonment caging)
    {
        var table = world.Characters;
        if (!table.TryResolveNext(caging.Captive, out int captiveSlot)
                || table.Cold(captiveSlot) is not { IsImprisoned: true, Inventory: { } source } captive)
            return;

        // GetIn (a character entering a cage by itself) also records a caging, but has no carrier and does not start a sentence.
        // Requiring one of these capture signals prevents a voluntary cage entry from being treated as a confiscation.
        bool newlySentenced = captive.SentenceLength > 0 && captive.SentenceStart == world.GameHours;
        if (caging.Carrier.IsNone && !newlySentenced)
            return;

        var backpack = source.Items.Find(item => item.Section == "backpack_attach");
        if (backpack is null)
            return;

        Inventory? destination = FindBuildingContainer(world, caging.Cage);

        // Slaves without a usable holding container are handed to their actual owner, not to an arbitrary ally or faction member.
        if (destination is null && captive.SlaveState == 1)
            destination = OwnerInventory(world, captive);

        if (destination is null || ReferenceEquals(destination, source))
            return;

        // MoveUnits transfers the existing ItemInstance. A failed Add restores it to its original source index.
        _ = InventoryCommands.MoveUnits(source, backpack, 0, destination);
    }

    /// <summary>
    /// Finds the closest registered container belonging to the same placed building as the cage.
    /// </summary>
    static Inventory? FindBuildingContainer(World world, Fixture cage)
    {
        if (string.IsNullOrEmpty(cage.Building))
            return null;

        Fixture? nearest = null;
        float best = float.PositiveInfinity;

        foreach (var fixture in world.Fixtures.OfBuilding(cage.Building))
        {
            if (fixture.Kind != FixtureKind.Container || fixture.Contents is null)
                continue;

            float distance = Vector3.DistanceSquared(fixture.Position, cage.Position);
            if (distance >= best)
                continue;

            (nearest, best) = (fixture, distance);
        }

        return nearest?.Contents;
    }

    /// <summary>
    /// Resolves the character owner, falling back to the leader of the recorded owning squad.
    /// </summary>
    static Inventory? OwnerInventory(World world, CharacterCold captive)
    {
        var table = world.Characters;
        var owner = captive.SlaveOwnerCharacter;

        if (!owner.IsNone && table.TryResolveNext(owner, out int ownerSlot)
                && table.Cold(ownerSlot) is { Inventory: { } ownerInventory })
            return ownerInventory;

        if (captive.SlaveMaster >= 0 && world.Squads.Find(captive.SlaveMaster) is { Leader: var leader }
                && !leader.IsNone && table.TryResolveNext(leader, out int leaderSlot)
                && table.Cold(leaderSlot) is { Inventory: { } leaderInventory })
            return leaderInventory;

        return null;
    }
}
