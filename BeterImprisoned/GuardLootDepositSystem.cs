using Meitou.Modding;
using Meitou.Data.Gameplay.Ai;
using Meitou.Simulation;
using Meitou.Simulation.Ai;
using Meitou.Simulation.Items;
using Meitou.Simulation.Kidnap;
using Meitou.Simulation.Locks;
using Meitou.Simulation.Movement;
using Meitou.Simulation.Population;
using System.Numerics;
using System.Reflection;

namespace ConfiscateBackpackOnCaptureMeitou;

/// <summary>
/// After a guard has put a prisoner in a cage, move only the items marked as
/// stolen from that prisoner out of the guard's inventory and into a nearby
/// storage. The item owner mark is the source of truth; unrelated guard loot
/// is never included.
/// </summary>
internal sealed class GuardLootDepositSystem : ITickSystem, IHeldStateObserver
{
    private const float StorageSearchRadius = 1000f;
    private const float ArrivalRadius = 20f;
    private const int RetryDelayTicks = 30;
    private const int RecoveryScanIntervalTicks = 60;

    private readonly ModContext _context;
    private readonly List<DepositRequest> _pending = [];
    private int _recoveryTicks;
    private bool _warnedStorageApi;

    private static readonly Lazy<MethodInfo?> TakesLootMethod = new(() =>
        typeof(TownDutySystem).GetMethod(
            "TakesLoot",
            BindingFlags.Instance | BindingFlags.NonPublic,
            binder: null,
            types: new[] { typeof(Fixture), typeof(ItemInstance) },
            modifiers: null));

    // Use Meitou's own walk spot calculation. Walking to Fixture.Position can
    // end inside a storage's collision or outside the room containing it.
    private static readonly Lazy<MethodInfo?> StoreSpotMethod = new(() =>
        typeof(TownDutySystem).GetMethods(BindingFlags.Static | BindingFlags.NonPublic)
            .FirstOrDefault(method => method.Name == "StoreSpot" && method.GetParameters().Length == 4));

    public GuardLootDepositSystem(ModContext context) => _context = context;

    public void HeldStateChanged(World world, in HeldStateChange change)
    {
        // The observer fires when the captive enters the cage, after the guard
        // has completed the carry-and-put-down part of the arrest.
        if (change.Before == HeldState.Imprisoned ||
            change.After != HeldState.Imprisoned ||
            change.By.IsNone)
            return;

        AddRequest(change.Character, change.By);
    }

    public void SlowWorld(World world)
    {
        // Recover pending work after save/load without scanning every character
        // on every tick. Only guards carrying items owned by a current prisoner
        // are added.
        if (++_recoveryTicks < RecoveryScanIntervalTicks)
            return;

        _recoveryTicks = 0;
        var characters = world.Characters;

        for (var slot = 0; slot < characters.HighWater; slot++)
        {
            if (!characters.Previous[slot].Alive)
                continue;

            var guardId = characters.IdOf(slot);
            var guard = characters.Cold(slot);
            if (guard?.Inventory is not { } inventory)
                continue;

            foreach (var item in inventory.Items)
            {
                var prisonerId = item.Owner;
                if (prisonerId.IsNone ||
                    !characters.TryResolveNext(prisonerId, out var prisonerSlot) ||
                    characters.Cold(prisonerSlot) is not { IsImprisoned: true })
                    continue;

                AddRequest(prisonerId, guardId);
            }
        }
    }

    public void Inputs(World world, IReadOnlyList<SimCommand> commands)
    {
        for (var index = _pending.Count - 1; index >= 0; index--)
        {
            var request = _pending[index];

            if (!world.Characters.TryResolveNext(request.Guard, out var guardSlot) ||
                world.Characters.Cold(guardSlot) is not { Inventory: { } inventory } guard)
            {
                _pending.RemoveAt(index);
                continue;
            }

            if (guard.InCombat || guard.Medical is { Incapacitated: true })
                continue;

            var items = inventory.Items
                .Where(item => item.Owner == request.Prisoner &&
                    !item.LockedOn &&
                    item.Contents is null &&
                    item.Section == "main")
                .ToArray();

            if (items.Length == 0)
            {
                _pending.RemoveAt(index);
                continue;
            }

            // Match the mod's existing durable prisoner tag so the regular
            // restoration system can return these natively stripped weapons
            // after bail or sentence completion.
            var prisonerTag = world.LastingIds.GetOrGive(request.Prisoner).ToString();
            foreach (var item in items)
                item.SetTag(_context.Id, prisonerTag);

            if (request.RetryTicks > 0)
            {
                request.RetryTicks--;
                continue;
            }

            var fixture = request.ContainerId is null
                ? null
                : world.Fixtures.Find(request.ContainerId);

            if (fixture is null || fixture.Contents is null ||
                request.ExcludedContainers.Contains(fixture.Id))
            {
                fixture = FindNearestStorage(world, request, guardSlot, guard, items);
                request.ContainerId = fixture?.Id;
                request.WalkStarted = false;
            }

            if (fixture is null)
            {
                request.RetryTicks = RetryDelayTicks;
                continue;
            }

            var currentPosition = world.Characters.Next[guardSlot].Position;
            var destination = FindStoreSpot(world, fixture.Id, currentPosition);
            if (destination is null)
            {
                request.ExcludedContainers.Add(fixture.Id);
                request.ContainerId = null;
                request.WalkStarted = false;
                request.RetryTicks = 1;
                continue;
            }

            if (Vector3.DistanceSquared(currentPosition, destination.Value) <= ArrivalRadius * ArrivalRadius)
            {
                DepositAt(world, request, guardSlot, guard, inventory, fixture, items);
                continue;
            }

            if (request.WalkStarted &&
                world.Characters.Next[guardSlot].Task == (byte)CharacterTask.GoTo)
                continue;

            var result = TaskStart.Walk(
                world,
                guardSlot,
                destination.Value,
                (byte)SpeedMode.Free,
                TaskType.MoveOnFreeWill,
                TaskSource.Goal);

            if (result == StartResult.Started)
            {
                request.WalkStarted = true;
            }
            else if (result == StartResult.Ordered)
            {
                // A real player order takes precedence. Retry after the order
                // has had a chance to finish.
                request.RetryTicks = 5;
            }
            else
            {
                request.ExcludedContainers.Add(fixture.Id);
                request.ContainerId = null;
                request.WalkStarted = false;
                request.RetryTicks = 1;
            }
        }
    }

    private void AddRequest(CharacterId prisoner, CharacterId guard)
    {
        if (prisoner.IsNone || guard.IsNone)
            return;

        if (_pending.Any(request => request.Prisoner == prisoner && request.Guard == guard))
            return;

        _pending.Add(new DepositRequest(prisoner, guard));
    }

    private Fixture? FindNearestStorage(
        World world,
        DepositRequest request,
        int guardSlot,
        CharacterCold guard,
        IReadOnlyList<ItemInstance> items)
    {
        var dutySystem = world.SystemOf<TownDutySystem>();
        var takesLoot = TakesLootMethod.Value;

        if (dutySystem is null || takesLoot is null)
        {
            if (!_warnedStorageApi)
            {
                _context.LogError("[GuardLoot] Meitou's native storage acceptance API was not available; confiscated items will remain with the guard.");
                _warnedStorageApi = true;
            }

            return null;
        }

        var guardId = world.Characters.IdOf(guardSlot);
        var at = world.Characters.Next[guardSlot].Position;
        var radiusSquared = StorageSearchRadius * StorageSearchRadius;

        Fixture? best = null;
        var bestRank = StoragePriority.Forbidden;
        var bestDistance = float.MaxValue;

        foreach (var candidate in world.Fixtures.All)
        {
            if (candidate.Kind == FixtureKind.Cage ||
                candidate.Lock is { EffectivelyLocked: true } ||
                candidate.Contents is null ||
                request.ExcludedContainers.Contains(candidate.Id) ||
                !world.Fixtures.CanUse(world, guard, candidate))
                continue;

            var distance = Vector3.DistanceSquared(at, candidate.Position);
            if (distance > radiusSquared)
                continue;

            foreach (var item in items)
            {
                var rank = world.StorageRank(guardId, candidate.Id, StorageUse.Put, item.Record);
                if (rank == StoragePriority.Forbidden)
                    continue;

                bool accepts;
                try
                {
                    accepts = takesLoot.Invoke(dutySystem, new object[] { candidate, item }) is true;
                }
                catch (Exception ex)
                {
                    _context.LogError($"[GuardLoot] Native storage check failed: {ex.GetBaseException().Message}");
                    return null;
                }

                if (!accepts)
                    continue;

                if (rank > bestRank || (rank == bestRank && distance < bestDistance))
                {
                    best = candidate;
                    bestRank = rank;
                    bestDistance = distance;
                }
            }
        }

        return best;
    }

    private static Vector3? FindStoreSpot(World world, string fixtureId, Vector3 from)
    {
        var database = world.SystemOf<PopulationSystem>()?.Data.Db;
        var method = StoreSpotMethod.Value;
        if (database is null || method is null)
            return null;

        try
        {
            return (Vector3?)method.Invoke(null, new object[] { world, database, fixtureId, from });
        }
        catch
        {
            return null;
        }
    }

    private void DepositAt(
        World world,
        DepositRequest request,
        int guardSlot,
        CharacterCold guard,
        Inventory inventory,
        Fixture fixture,
        IReadOnlyList<ItemInstance> items)
    {
        var storage = fixture.Contents;
        if (storage is null)
        {
            request.ExcludedContainers.Add(fixture.Id);
            request.ContainerId = null;
            request.WalkStarted = false;
            request.RetryTicks = 1;
            return;
        }

        var dutySystem = world.SystemOf<TownDutySystem>();
        var takesLoot = TakesLootMethod.Value;
        if (dutySystem is null || takesLoot is null)
        {
            request.RetryTicks = RetryDelayTicks;
            return;
        }

        var guardId = world.Characters.IdOf(guardSlot);
        var deposited = 0;

        foreach (var item in items)
        {
            if (!inventory.Items.Contains(item) ||
                item.Owner != request.Prisoner ||
                fixture.Lock is { EffectivelyLocked: true } ||
                !world.Fixtures.CanUse(world, guard, fixture) ||
                world.StorageRank(guardId, fixture.Id, StorageUse.Put, item.Record) == StoragePriority.Forbidden)
                continue;

            bool accepts;
            try
            {
                accepts = takesLoot.Invoke(dutySystem, new object[] { fixture, item }) is true;
            }
            catch
            {
                accepts = false;
            }

            if (!accepts || !inventory.Remove(item))
                continue;

            if (storage.Add(item))
            {
                deposited++;
                continue;
            }

            // Roll back rather than dropping or destroying an item if the
            // storage changed between the capacity check and the transfer.
            if (!inventory.Add(item))
                _context.LogError($"[GuardLoot] Could not roll back '{item.Name}' to guard '{guard.Name}' after a storage insertion failed.");
        }

        var remaining = inventory.Items.Any(item =>
            item.Owner == request.Prisoner &&
            !item.LockedOn &&
            item.Contents is null &&
            item.Section == "main");

        if (!remaining)
        {
            _context.Log($"[GuardLoot] Guard '{guard.Name}' deposited {deposited} item(s) from prisoner {request.Prisoner} into nearby storage '{fixture.Id}'.");
            TaskStart.Stand(world.Characters, guardSlot);
            _pending.Remove(request);
            return;
        }

        request.ExcludedContainers.Add(fixture.Id);
        request.ContainerId = null;
        request.WalkStarted = false;
        request.RetryTicks = RetryDelayTicks;

        if (deposited > 0)
            _context.Log($"[GuardLoot] Guard '{guard.Name}' deposited {deposited} item(s); remaining items will be sent to another nearby storage.");
    }

    private sealed class DepositRequest(CharacterId prisoner, CharacterId guard)
    {
        public CharacterId Prisoner { get; } = prisoner;
        public CharacterId Guard { get; } = guard;
        public string? ContainerId { get; set; }
        public bool WalkStarted { get; set; }
        public int RetryTicks { get; set; }
        public HashSet<string> ExcludedContainers { get; } = [];
    }
}
