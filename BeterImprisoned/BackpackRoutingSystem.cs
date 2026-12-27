using System.Numerics;
using Meitou.Simulation;
using Meitou.Simulation.Items;
using Meitou.Simulation.Locks;

namespace BeterImprisoned;

/// <summary>
/// Moves a captive's worn backpack as one item after a real caging or a transition into slave state. The engine's own transfer command preserves
/// its contents and rolls back when the destination cannot accept it.
/// </summary>
public sealed class BackpackRoutingSystem : ITickSystem
{
    /// <summary>
    /// The last observed slave state, keyed by slot and guarded by the character id so a reused slot cannot inherit another character's state.
    /// </summary>
    readonly Dictionary<int, (CharacterId Id, byte State)> _slaveStates = [];

    /// <summary>
    /// Takes the state baseline before the standard AI work of this tick.
    /// </summary>
    public void Inputs(World world, IReadOnlyList<SimCommand> _) => RememberSlaveStates(world);

    /// <summary>
    /// Runs after the standard AI part, where all systems that can cage or enslave a character during this tick have already run.
    /// </summary>
    public void SlowWorld(World world)
    {
        foreach (var caging in world.Fixtures.CagingsOf(world.Tick))
            RouteCagedBackpack(world, caging);

        DetectNewSlaves(world);
    }

    void RouteCagedBackpack(World world, in Imprisonment caging)
    {
        var table = world.Characters;
        if (!table.TryResolveNext(caging.Captive, out int captiveSlot)
                || table.Cold(captiveSlot) is not { IsImprisoned: true, Inventory: not null } captive)
            return;

        // GetIn (a character entering a cage by itself) also records a caging, but has no carrier and does not start a sentence.
        // Requiring one of these capture signals prevents a voluntary cage entry from being treated as a confiscation.
        bool newlySentenced = captive.SentenceLength > 0 && captive.SentenceStart == world.GameHours;
        if (caging.Carrier.IsNone && !newlySentenced)
            return;

        RouteBackpack(world, captive, caging.Cage, caging.Carrier);
    }

    void DetectNewSlaves(World world)
    {
        var table = world.Characters;
        for (int slot = 0; slot < table.HighWater; slot++)
        {
            if (table.Cold(slot) is not { } captive)
                continue;

            var id = table.IdOf(slot);
            if (!_slaveStates.TryGetValue(slot, out var previous) || previous.Id != id)
            {
                _slaveStates[slot] = (id, captive.SlaveState);
                continue;
            }

            byte current = captive.SlaveState;
            if (current == previous.State)
                continue;

            _slaveStates[slot] = (id, current);
            if (current == 1 && previous.State != 1)
                RouteBackpack(world, captive, captive.IsImprisoned && captive.InWhat is { } fixtureId
                        ? world.Fixtures.Find(fixtureId) : null, CharacterId.None);
        }
    }

    void RememberSlaveStates(World world)
    {
        var table = world.Characters;
        for (int slot = 0; slot < table.HighWater; slot++)
        {
            if (table.Cold(slot) is not { } captive)
                continue;

            _slaveStates[slot] = (table.IdOf(slot), captive.SlaveState);
        }
    }

    void RouteBackpack(World world, CharacterCold captive, Fixture? cage, CharacterId carrier)
    {
        if (captive.Inventory is not { } source)
            return;

        var backpack = source.Items.Find(item => item.Section == "backpack_attach");
        if (backpack is null)
            return;

        Inventory? destination = cage is null ? null : FindBuildingContainer(world, cage);
        if (destination is not null && !ReferenceEquals(destination, source)
                && InventoryCommands.MoveUnits(source, backpack, 0, destination) == 1)
            return;

        if (captive.SlaveState != 1)
            return;

        // In the open field, or when no local holding container can accept it, use the recorded slave master's leader.
        if (OwnerInventory(world, captive) is { } owner && !ReferenceEquals(owner, source)
                && InventoryCommands.MoveUnits(source, backpack, 0, owner) == 1)
            return;

        // Some system-driven handovers have no resolvable master squad. In that case, the actual carrier is the safe fallback.
        var table = world.Characters;
        if (!carrier.IsNone && table.TryResolveNext(carrier, out int carrierSlot)
                && table.Cold(carrierSlot)?.Inventory is { } carrierInventory && !ReferenceEquals(carrierInventory, source))
            _ = InventoryCommands.MoveUnits(source, backpack, 0, carrierInventory);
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
    /// Resolves the leader of the squad recorded as the slave's master. The leader is Meitou's public stand-in for an owner character
    /// when the original owner handle is not available to a mod.
    /// </summary>
    static Inventory? OwnerInventory(World world, CharacterCold captive)
    {
        var table = world.Characters;
        if (captive.SlaveMaster < 0 || world.Squads.Find(captive.SlaveMaster) is not { Leader: var leader }
                || leader.IsNone || !table.TryResolveNext(leader, out int leaderSlot))
            return null;

        return table.Cold(leaderSlot)?.Inventory;
    }
}
