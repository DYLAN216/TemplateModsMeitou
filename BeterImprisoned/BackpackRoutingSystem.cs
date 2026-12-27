using System.Numerics;
using Meitou.Simulation;
using Meitou.Simulation.Items;
using Meitou.Simulation.Locks;

namespace BeterImprisoned;

/// <summary>
/// Routes a captive's backpack after a real caging or a validated transition into slavery.
/// </summary>
public sealed class BackpackRoutingSystem : ITickSystem, IHeldStateObserver
{
    readonly Action<string> _log;
    bool _loggedFirstTick;
    readonly Queue<HeldStateChange> _heldChanges = new();
    readonly HashSet<(long Tick, CharacterId Character)> _handledCagings = [];
    readonly Dictionary<int, (CharacterId Id, byte State)> _slaveStates = [];

    public BackpackRoutingSystem(Action<string> log)
    {
        _log = log;
        _log("[BeterImprisoned][SystemCreated] Diagnostic logger attached.");
    }

    /// <summary>
    /// Held-state observers run after SlowWorld and are read-only. Defer their notices to this serial mutation phase.
    /// </summary>
    public void HeldStateChanged(World world, in HeldStateChange change)
    {
        _log($"[BeterImprisoned][HeldStateObserved] Tick={change.Tick}; character={change.Character}; before={change.Before}; after={change.After}; fixture={change.Fixture ?? "none"}; cause={change.Cause}; by={change.By}.");
        if (change.Before != HeldState.Imprisoned && change.After == HeldState.Imprisoned)
            _heldChanges.Enqueue(change);
    }

    /// <summary>
    /// Apply queued observer notices in the permitted serial Inputs phase.
    /// </summary>
    public void Inputs(World world, IReadOnlyList<SimCommand> _)
    {
        while (_heldChanges.TryDequeue(out var change))
        {
            if (_handledCagings.Contains((change.Tick, change.Character)))
                continue;

            if (!world.Characters.TryResolveNext(change.Character, out int slot)
                || world.Characters.Cold(slot) is not { IsImprisoned: true } captive)
            {
                _log($"[BeterImprisoned][HeldTransitionRejected] Character={change.Character}; no longer imprisoned when queued notice was processed.");
                continue;
            }

            // A held-state transition alone also includes voluntary cage entry. Require an independent capture signal.
            bool captureEvidence = captive.SentenceLength > 0 || captive.SlaveState == 1;
            if (!captureEvidence)
            {
                _log($"[BeterImprisoned][HeldTransitionIgnored] Character={change.Character}; no sentence or slave state. Voluntary/uncorroborated entry.");
                continue;
            }

            Fixture? cage = change.Fixture is { Length: > 0 } fixtureId ? world.Fixtures.Find(fixtureId) : null;
            _log($"[BeterImprisoned][HeldCaptureValidated] Character={change.Character}; slot={slot}; sentenceLength={captive.SentenceLength}; slaveState={captive.SlaveState}; fixture={change.Fixture ?? "none"}.");
            RouteBackpack(world, captive, cage, CharacterId.None, slot, "held-state-observer");
        }

        RememberSlaveStates(world);
    }

    public void SlowWorld(World world)
    {
        if (!_loggedFirstTick)
        {
            _loggedFirstTick = true;
            _log($"[BeterImprisoned][SlowWorldTick] First tick observed. Tick={world.Tick}.");
        }

        foreach (var caging in world.Fixtures.CagingsOf(world.Tick))
        {
            _handledCagings.Add((world.Tick, caging.Captive));
            _log($"[BeterImprisoned][CagingDetected] Tick={world.Tick}; captive={caging.Captive}; carrier={caging.Carrier}; cage={caging.Cage}.");
            RouteCagedBackpack(world, caging);
        }

        DetectNewSlaves(world);

        // Keep this small and deterministic; observer notices are only relevant for the current/next serial phase.
        _handledCagings.RemoveWhere(entry => entry.Tick < world.Tick - 1);
    }

    void RouteCagedBackpack(World world, in Imprisonment caging)
    {
        var table = world.Characters;
        if (!table.TryResolveNext(caging.Captive, out int captiveSlot))
        {
            _log($"[BeterImprisoned][CaptiveResolveFailed] Could not resolve captive {caging.Captive}.");
            return;
        }

        if (table.Cold(captiveSlot) is not { IsImprisoned: true, Inventory: not null } captive)
        {
            _log($"[BeterImprisoned][CaptiveRejected] Slot={captiveSlot}; captive is not imprisoned or has no inventory.");
            return;
        }

        bool newlySentenced = captive.SentenceLength > 0 && captive.SentenceStart == world.GameHours;
        if (caging.Carrier.IsNone && !newlySentenced && captive.SlaveState != 1)
        {
            _log($"[BeterImprisoned][CagingIgnored] No carrier, new sentence, or slave state for slot {captiveSlot}.");
            return;
        }

        RouteBackpack(world, captive, caging.Cage, caging.Carrier, captiveSlot, "caging");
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
            _log($"[BeterImprisoned][SlaveStateChanged] Slot={slot}; previous={previous.State}; current={current}; character={id}.");

            if (current == 1 && previous.State != 1)
            {
                _log($"[BeterImprisoned][SlaveTransitionDetected] Slot={slot}; attempting backpack routing.");
                RouteBackpack(world, captive, captive.IsImprisoned && captive.InWhat is { } fixtureId
                    ? world.Fixtures.Find(fixtureId) : null, CharacterId.None, slot, "slave-transition");
            }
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

    void RouteBackpack(World world, CharacterCold captive, Fixture? cage, CharacterId carrier, int captiveSlot, string reason)
    {
        if (captive.Inventory is not { } source)
        {
            _log($"[BeterImprisoned][NoSourceInventory] Slot={captiveSlot}; reason={reason}.");
            return;
        }

        var backpack = source.Items.Find(item => item.Section == "backpack_attach");
        if (backpack is null)
        {
            _log($"[BeterImprisoned][BackpackNotFound] Slot={captiveSlot}; reason={reason}.");
            return;
        }

        _log($"[BeterImprisoned][BackpackFound] Slot={captiveSlot}; item={backpack}; reason={reason}.");
        Inventory? destination = cage is null ? null : FindBuildingContainer(world, cage);
        if (destination is not null && !ReferenceEquals(destination, source))
        {
            int moved = InventoryCommands.MoveUnits(source, backpack, 0, destination);
            _log($"[BeterImprisoned][ContainerTransferResult] Slot={captiveSlot}; moved={moved}; reason={reason}.");
            if (moved == 1) return;
        }
        else
            _log($"[BeterImprisoned][DestinationNotFound] Slot={captiveSlot}; reason={reason}.");

        if (captive.SlaveState != 1)
        {
            _log($"[BeterImprisoned][TransferStopped] Slot={captiveSlot}; not a slave and no usable local container.");
            return;
        }

        if (OwnerInventory(world, captive) is { } owner && !ReferenceEquals(owner, source))
        {
            int moved = InventoryCommands.MoveUnits(source, backpack, 0, owner);
            _log($"[BeterImprisoned][OwnerTransferResult] Slot={captiveSlot}; moved={moved}.");
            if (moved == 1) return;
        }
        else
            _log($"[BeterImprisoned][OwnerDestinationNotFound] Slot={captiveSlot}.");

        var table = world.Characters;
        if (!carrier.IsNone && table.TryResolveNext(carrier, out int carrierSlot)
            && table.Cold(carrierSlot)?.Inventory is { } carrierInventory && !ReferenceEquals(carrierInventory, source))
        {
            int moved = InventoryCommands.MoveUnits(source, backpack, 0, carrierInventory);
            _log($"[BeterImprisoned][CarrierTransferResult] Slot={captiveSlot}; moved={moved}.");
            return;
        }

        _log($"[BeterImprisoned][NoTransferDestination] Slot={captiveSlot}; backpack remains equipped.");
    }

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
            if (distance >= best) continue;
            (nearest, best) = (fixture, distance);
        }
        return nearest?.Contents;
    }

    static Inventory? OwnerInventory(World world, CharacterCold captive)
    {
        var table = world.Characters;
        if (captive.SlaveMaster < 0 || world.Squads.Find(captive.SlaveMaster) is not { Leader: var leader }
            || leader.IsNone || !table.TryResolveNext(leader, out int leaderSlot))
            return null;
        return table.Cold(leaderSlot)?.Inventory;
    }
}