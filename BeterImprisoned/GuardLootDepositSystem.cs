using Meitou.Modding;
using Meitou.Data.Gameplay.Ai;
using Meitou.Simulation;
using Meitou.Simulation.Ai;
using Meitou.Simulation.Items;
using Meitou.Simulation.Kidnap;
using Meitou.Simulation.Locks;
using Meitou.Simulation.Movement;
using Meitou.Simulation.Population;
using System.Globalization;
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
    private const string EscapedTagPrefix = "escaped:";
    private const string BailedTagPrefix = "bailed:";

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
        // The observer fires after the guard has let go of the captive and the
        // prisoner has entered the cage.
        if (change.After == HeldState.Imprisoned && change.Before != HeldState.Imprisoned)
        {
            QueueCarriersForPrisoner(world, change.Character, escaped: false);
            AddRequest(change.Character, change.By);
            return;
        }

        if (change.Before != HeldState.Imprisoned || change.After != HeldState.None)
            return;

        if (change.Cause == HeldCause.Bailed)
            QueueCarriersForPrisoner(world, change.Character, bailed: true, escaped: false);
        else if (change.Cause == HeldCause.GotOut)
            QueueCarriersForPrisoner(world, change.Character, escaped: true);
    }

    public void SlowWorld(World world)
    {
        // Recover pending work after save/load without scanning every character
        // on every tick. Only NPC carriers holding this mod's durable prisoner
        // tags are added, including items already marked for bail or escape.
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
            if (guard is not { IsPlayer: false, Inventory: { } inventory })
                continue;

            foreach (var item in inventory.Items)
            {
                var tag = item.TagOf(_context.Id);
                if (string.IsNullOrWhiteSpace(tag))
                    continue;

                var bailed = tag.StartsWith(BailedTagPrefix, StringComparison.Ordinal);
                var escaped = tag.StartsWith(EscapedTagPrefix, StringComparison.Ordinal);
                var ownerTag = bailed ? tag[BailedTagPrefix.Length..]
                    : escaped ? tag[EscapedTagPrefix.Length..]
                    : tag;

                if (!ulong.TryParse(ownerTag, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var value))
                    continue;

                var prisonerId = world.LastingIds.Find(new LastingId(value));
                if (prisonerId.IsNone)
                    prisonerId = item.Owner;
                if (prisonerId.IsNone)
                    continue;

                var request = AddRequest(prisonerId, guardId);
                if (request is not null)
                {
                    request.Bailed |= bailed;
                    request.Escaped |= escaped;
                }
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

            if (guard.IsPlayer)
            {
                if (request.WalkStarted)
                    TaskStart.Stand(world.Characters, guardSlot);
                _pending.RemoveAt(index);
                continue;
            }

            // Preserve the restoration state even if bail or escape happens
            // while the guard is still walking to storage.
            var prisonerTag = world.LastingIds.GetOrGive(request.Prisoner).ToString();
            var durableTag = request.Bailed ? BailedTagPrefix + prisonerTag
                : request.Escaped ? EscapedTagPrefix + prisonerTag
                : prisonerTag;

            var items = inventory.Items
                .Where(item => !item.LockedOn &&
                    item.Contents is null &&
                    item.Section == "main" &&
                    IsPrisonerItem(item, request.Prisoner, prisonerTag))
                .ToArray();

            if (items.Length == 0)
            {
                if (request.WalkStarted)
                    TaskStart.Stand(world.Characters, guardSlot);
                _pending.RemoveAt(index);
                continue;
            }

            foreach (var item in items)
            {
                if (item.TagOf(_context.Id) != durableTag)
                    item.SetTag(_context.Id, durableTag);
            }

            if (guard.InCombat || guard.Medical is { Incapacitated: true })
                continue;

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
                if (request.ExcludedContainers.Count > 0)
                {
                    request.ExcludedContainers.Clear();
                    request.RetryTicks = RetryDelayTicks * 4;
                }
                else
                {
                    request.RetryTicks = RetryDelayTicks;
                }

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

            if (request.WalkStarted)
            {
                if (world.Characters.Next[guardSlot].Task == (byte)CharacterTask.GoTo &&
                    guard.Running is { Row: TaskType.MoveOnFreeWill, Source: TaskSource.Goal })
                    continue;

                // The previous walk ended without reaching the storage.
                request.ExcludedContainers.Add(fixture.Id);
                request.ContainerId = null;
                request.WalkStarted = false;
                request.RetryTicks = 1;
                continue;
            }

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

    private DepositRequest? AddRequest(CharacterId prisoner, CharacterId guard)
    {
        // A prisoner can carry their own tagged gear after release; only a
        // different NPC carrier should receive a deposit task.
        if (prisoner.IsNone || guard.IsNone || prisoner == guard)
            return null;

        var existing = _pending.FirstOrDefault(request =>
            request.Prisoner == prisoner && request.Guard == guard);
        if (existing is not null)
            return existing;

        var created = new DepositRequest(prisoner, guard);
        _pending.Add(created);
        return created;
    }

    // A prisoner may have been bailed, escaped or recaptured after a save/load,
    // when the in-memory request no longer exists. Rebuild requests for every
    // NPC currently carrying this prisoner's tagged items at those rare events.
    private void QueueCarriersForPrisoner(
        World world,
        CharacterId prisoner,
        bool? bailed = null,
        bool? escaped = null)
    {
        if (prisoner.IsNone)
            return;

        var prisonerTag = world.LastingIds.GetOrGive(prisoner).ToString();
        var characters = world.Characters;

        for (var slot = 0; slot < characters.HighWater; slot++)
        {
            if (!characters.Previous[slot].Alive)
                continue;

            var carrier = characters.Cold(slot);
            if (carrier is not { IsPlayer: false, Inventory: { } inventory })
                continue;

            if (!inventory.Items.Any(item =>
                !item.LockedOn &&
                item.Contents is null &&
                item.Section == "main" &&
                IsPrisonerItem(item, prisoner, prisonerTag)))
                continue;

            var request = AddRequest(prisoner, characters.IdOf(slot));
            if (request is null)
                continue;

            if (bailed.HasValue)
                request.Bailed = bailed.Value;
            if (escaped.HasValue)
                request.Escaped = escaped.Value;
        }
    }

    private bool IsPrisonerItem(ItemInstance item, CharacterId prisoner, string prisonerTag)
    {
        if (item.Owner == prisoner)
            return true;

        var tag = item.TagOf(_context.Id);
        if (tag.StartsWith(BailedTagPrefix, StringComparison.Ordinal))
            tag = tag[BailedTagPrefix.Length..];
        else if (tag.StartsWith(EscapedTagPrefix, StringComparison.Ordinal))
            tag = tag[EscapedTagPrefix.Length..];

        return tag == prisonerTag;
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
        TaskStart.Stand(world.Characters, guardSlot);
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
        var prisonerTag = world.LastingIds.GetOrGive(request.Prisoner).ToString();
        var deposited = 0;

        foreach (var item in items)
        {
            if (!inventory.Items.Contains(item) ||
                !IsPrisonerItem(item, request.Prisoner, prisonerTag) ||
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
            !item.LockedOn &&
            item.Contents is null &&
            item.Section == "main" &&
            IsPrisonerItem(item, request.Prisoner, prisonerTag));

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
        public bool Bailed { get; set; }
        public bool Escaped { get; set; }
        public HashSet<string> ExcludedContainers { get; } = [];
    }
}
