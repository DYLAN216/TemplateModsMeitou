using Meitou.Modding;
using Meitou.Simulation;
using Meitou.Simulation.Items;
using Meitou.Simulation.Locks;
using Meitou.Simulation.Population;
using System.Numerics;
using System.Reflection;

namespace ConfiscateBackpackOnCaptureMeitou;

public sealed class ModEntry : IMod
{
    public void Initialize(ModContext context)
    {
        context.Log("Confiscate Backpack on Capture initialized.");
        var settings = new ModSettings();
        context.AddSettings(settings);
        context.AddSystem(
            "capture-backpack-transfer",
            build => new CaptureTransferSystem(context, build.Find<PopulationSystem>()!.Data, settings),
            SystemAnchor.End);
        context.AddSystem(
            "post-capture-looting",
            build => new PostCaptureLootSystem(context, build.Find<PopulationSystem>()!.Data),
            SystemAnchor.End);
    }
}

internal sealed class CaptureTransferSystem : ITickSystem, IHeldStateObserver
{
    private readonly ModContext context;
    private readonly PopulationData population;
    private readonly ModSettings settings;
    private readonly List<CaptureRequest> pending = [];
    private readonly Dictionary<CharacterId, byte> lastSlaveState = [];
    private readonly Dictionary<CharacterId, CharacterId> lastSlaveOwner = [];
    private int slowWorldPasses;
    private const float NearbyRecipientRadius = 1000f;

    public CaptureTransferSystem(ModContext context, PopulationData population, ModSettings settings)
    {
        this.context = context;
        this.population = population;
        this.settings = settings;
    }

    public void HeldStateChanged(World world, in HeldStateChange change)
    {
        if (change.Before != change.After)
            context.Log($"[CaptureDebug] Held-state event: character={change.Character}, before={change.Before}, after={change.After}, by={change.By}, fixture={change.Fixture}");

        if (change.Before == HeldState.Imprisoned || change.After != HeldState.Imprisoned)
            return;

        context.Log($"[CaptureDebug] Prison capture queued: character={change.Character}, captor={change.By}, fixture={change.Fixture}");
        pending.Add(new CaptureRequest(change.Character, CaptureKind.Prison, change.Fixture, change.By));
    }

    public void SlowWorld(World world)
    {
        var characters = world.Characters;
        for (var slot = 0; slot < characters.HighWater; slot++)
        {
            var hot = characters.Previous[slot];
            if (!hot.Alive)
                continue;

            var id = characters.IdOf(slot);
            var cold = characters.Cold(slot);
            if (cold is null) continue;

            var currentState = cold.SlaveState;
            var currentOwner = cold.SlaveOwnerCharacter;

            if (!lastSlaveState.TryGetValue(id, out var previousState))
            {
                lastSlaveState[id] = currentState;
                lastSlaveOwner[id] = currentOwner;

                if (cold.Faction == population.PlayerFaction &&
                    (currentState == 1 || !currentOwner.IsNone))
                {
                    var inferredCaptor = currentOwner.IsNone ? FindCapturingCharacter(world, id) : currentOwner;
                    context.Log($"[CaptureDebug] Player character already captured when first observed: character={id}, name={cold.Name}, slaveState={currentState}, owner={currentOwner}, inferredCaptor={inferredCaptor}");
                    pending.Add(new CaptureRequest(id, CaptureKind.Slavery, null, inferredCaptor));
                }
                continue;
            }

            lastSlaveOwner.TryGetValue(id, out var previousOwner);
            var becameSlave = previousState != 1 && currentState == 1;
            var receivedNewOwner = !currentOwner.IsNone && currentOwner != previousOwner;

            if (becameSlave || receivedNewOwner)
            {
                var inferredCaptor = currentOwner.IsNone ? FindCapturingCharacter(world, id) : currentOwner;
                context.Log($"[CaptureDebug] Slavery transition: character={id}, name={cold.Name}, slaveState={previousState}->{currentState}, owner={previousOwner}->{currentOwner}, inferredCaptor={inferredCaptor}");
                pending.Add(new CaptureRequest(id, CaptureKind.Slavery, null, inferredCaptor));
            }

            lastSlaveState[id] = currentState;
            lastSlaveOwner[id] = currentOwner;
        }

        foreach (var stale in lastSlaveState.Keys.Where(id => !characters.IsAlive(id)).ToArray())
        {
            lastSlaveState.Remove(stale);
            lastSlaveOwner.Remove(stale);
        }

        slowWorldPasses++;
        if (slowWorldPasses % 30 == 0)
        {
            for (var slot = 0; slot < characters.HighWater; slot++)
            {
                if (!characters.Previous[slot].Alive) continue;
                var cold = characters.Cold(slot);
                if (cold is not null && cold.Faction == population.PlayerFaction)
                    context.Log($"[CaptureDebug] Player poll: name={cold.Name}, slaveState={cold.SlaveState}, owner={cold.SlaveOwnerCharacter}, hasInventory={cold.Inventory is not null}, hasBackpack={cold.Inventory?.Backpack is not null}");
            }
        }
    }

    public void Inputs(World world, IReadOnlyList<SimCommand> commands)
    {
        if (pending.Count == 0)
            return;

        var requests = pending
            .GroupBy(request => request.Character)
            .Select(group => group
                .OrderByDescending(request => request.Kind == CaptureKind.Prison)
                .ThenByDescending(request => !request.FallbackCharacter.IsNone)
                .First())
            .ToArray();
        pending.Clear();

        foreach (var request in requests)
        {
            if (!world.Characters.IsAlive(request.Character))
                continue;

            var captive = world.Characters.Cold(request.Character.Slot);
            if (captive is null) continue;

            context.Log($"[CaptureDebug] Processing request: character={request.Character}, name={captive.Name}, kind={request.Kind}, captorOrOwner={request.FallbackCharacter}");
            if (request.Kind == CaptureKind.Prison && !settings.ConfiscateInPrison) continue;
            if (request.Kind == CaptureKind.Slavery && !settings.ConfiscateForSlaves) continue;
            if (settings.OnlyPlayerCharacters && captive.Faction != population.PlayerFaction) continue;
            var sourceInventory = captive.Inventory;
            if (sourceInventory is null)
            {
                RetryOrFinish(request, $"No inventory found on captive {captive.Name}.");
                continue;
            }

            var position = world.Characters.Previous[request.Character.Slot].Position;
            var destinations = FindDestinations(world, population, request, captive, position, settings);
            var wornItems = sourceInventory.All()
                .Where(IsConfiscatableInventoryItem)
                .Distinct()
                .ToArray();

            if (wornItems.Length == 0)
            {
                context.Log($"[CaptureDebug] Capture detected, but {captive.Name} has no confiscatable inventory items.");
                continue;
            }

            var movedToCaptor = 0;
            var dropped = 0;
            var failed = 0;
            var backpackTransferFailed = false;

            foreach (var originalItem in wornItems)
            {
                var item = originalItem;
                var isBackpack = IsBackpackItem(sourceInventory, item);
                var isLimb = IsLimbItem(item);
                if (isLimb && !TryDetachLimb(world, request.Character, item, request.FallbackCharacter, out item))
                {
                    context.LogError($"[CaptureDebug] Could not detach prosthetic '{originalItem.Name}' from {captive.Name}; it was left untouched.");
                    failed++;
                    continue;
                }

                // Backpacks are always retained intact. Other items are kept only when they meet
                // the Standard grade or the 1000 Cats value threshold; lower-grade/low-value
                // items are dropped rather than occupying the captor's inventory.
                var keepWithCaptor = isBackpack || IsStandardGradeOrBetter(item) || IsValuableEnough(item);
                if (!keepWithCaptor)
                {
                    var lowValueDropped = isLimb
                        ? TryDropDetachedItem(world, item, position)
                        : TryDropItem(world, sourceInventory, item, position);
                    if (lowValueDropped) dropped++;
                    else failed++;
                    continue;
                }

                var moved = false;
                foreach (var destination in destinations)
                {
                    var recipient = FindCharacterForInventory(world, new[] { destination }, request.FallbackCharacter);
                    var accepted = false;

                    if (isLimb && recipient is not null)
                        accepted = TryFitLimbOnRecipient(world, population, recipient, item);

                    if (!accepted)
                        accepted = isLimb
                            ? destination.Add(item, false)
                            : TransferToRecipient(sourceInventory, destination, item);

                    if (!accepted)
                        continue;

                    if (!isLimb && recipient is not null)
                        TryEquipOnRecipient(destination, item, recipient);
                    moved = true;
                    movedToCaptor++;
                    if (recipient is not null)
                        TryRefreshCharacterEquipment(population, recipient, out _);
                    break;
                }

                if (moved)
                    continue;

                if (isBackpack)
                {
                    backpackTransferFailed = true;
                    failed++;
                    context.LogError($"[CaptureDebug] No recipient could accept backpack '{item.Name}' from {captive.Name}; it was kept on the captive for retry.");
                    continue;
                }

                var didDrop = isLimb
                    ? TryDropDetachedItem(world, item, position)
                    : TryDropItem(world, sourceInventory, item, position);
                if (didDrop)
                    dropped++;
                else
                    failed++;
            }

            if (TryRefreshCharacterEquipment(population, captive, out var refreshDetail))
                context.Log($"[CaptureDebug] Captive equipment refreshed: character={request.Character}, {refreshDetail}");
            else
                context.LogError($"[CaptureDebug] Equipment moved, but captive refresh failed: {refreshDetail}");

            if (dropped > 0 && !request.FallbackCharacter.IsNone)
                PostCaptureLootSystem.RegisterLootSite(position, request.FallbackCharacter);

            if (movedToCaptor + dropped > 0)
            {
                context.Log($"[CaptureDebug] Confiscation complete for {captive.Name}: transferred={movedToCaptor}, dropped={dropped}, failed={failed}.");
                ShowConfiscationMessage(world, request.Character);
            }

            if (backpackTransferFailed)
            {
                pending.Add(request with { Attempts = request.Attempts + 1 });
                context.Log($"[CaptureDebug] Backpack transfer for {captive.Name} remains pending; it will be retried.");
            }
            else if (movedToCaptor + dropped == 0)
                RetryOrFinish(request, $"No equipment could be moved from {captive.Name}.");
        }
    }

    private static bool TryRefreshCharacterEquipment(PopulationData population, object captive, out string detail)
    {
        const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
        foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
        {
            Type[] types;
            try { types = assembly.GetTypes(); }
            catch (ReflectionTypeLoadException ex) { types = ex.Types.Where(t => t is not null).Cast<Type>().ToArray(); }
            catch { continue; }

            foreach (var type in types.Where(t => t.Name == "CharacterRefresh"))
            {
                foreach (var method in type.GetMethods(flags).Where(m => m.Name == "Refresh"))
                {
                    var parameters = method.GetParameters();
                    if (parameters.Length != 3) continue;

                    var args = new object?[3];
                    var usedPopulation = false;
                    var usedCaptive = false;
                    var usedKind = false;
                    var compatible = true;

                    for (var i = 0; i < parameters.Length; i++)
                    {
                        var parameterType = parameters[i].ParameterType;
                        if (!usedPopulation && parameterType.IsInstanceOfType(population))
                        {
                            args[i] = population;
                            usedPopulation = true;
                        }
                        else if (!usedCaptive && parameterType.IsInstanceOfType(captive))
                        {
                            args[i] = captive;
                            usedCaptive = true;
                        }
                        else if (!usedKind && parameterType.IsEnum)
                        {
                            try { args[i] = Enum.Parse(parameterType, "Equipment", ignoreCase: true); usedKind = true; }
                            catch { compatible = false; break; }
                        }
                        else { compatible = false; break; }
                    }

                    if (!compatible || !usedPopulation || !usedCaptive || !usedKind) continue;
                    try
                    {
                        method.Invoke(null, args);
                        detail = $"{type.FullName}.{method.Name}";
                        return true;
                    }
                    catch (Exception ex)
                    {
                        detail = $"{type.FullName}.{method.Name} threw {ex.GetBaseException().GetType().Name}: {ex.GetBaseException().Message}";
                        return false;
                    }
                }
            }
        }

        detail = "No compatible static CharacterRefresh.Refresh overload found in loaded Meitou assemblies.";
        return false;
    }

    private void RetryOrFinish(CaptureRequest request, string reason)
    {
        const int maxRetries = 5;
        if (request.Attempts < maxRetries)
        {
            var retry = request with { Attempts = request.Attempts + 1 };
            pending.Add(retry);
            context.Log($"[CaptureDebug] {reason} Retrying ({retry.Attempts}/{maxRetries}).");
        }
        else
        {
            context.LogError($"[CaptureDebug] {reason} Giving up after {maxRetries} retries. No item was intentionally destroyed.");
        }
    }

    private CharacterId FindCapturingCharacter(World world, CharacterId captiveId)
    {
        var characters = world.Characters;
        var matches = new List<CharacterId>();

        for (var slot = 0; slot < characters.HighWater; slot++)
        {
            if (!characters.Previous[slot].Alive) continue;
            var actorId = characters.IdOf(slot);
            if (actorId == captiveId) continue;
            var actor = characters.Cold(slot);
            if (actor is null) continue;
            var hot = characters.Previous[slot];
            var captureText = ReadActionText(actor) + " | " + ReadActionText(hot);
            if (!ContainsCaptureAction(captureText)) continue;
            if (HasTarget(actor, captiveId) || HasTarget(hot, captiveId))
            {
                matches.Add(actorId);
                context.Log($"[CaptureDebug] Captor inferred from active capture action: actor={actorId}, captive={captiveId}, action={captureText}");
            }
        }

        if (matches.Count == 1) return matches[0];
        if (matches.Count > 1)
            context.Log($"[CaptureDebug] Ambiguous captor inference for captive={captiveId}; matches={string.Join(",", matches)}. No destination selected.");
        else
            context.Log($"[CaptureDebug] No active capture actor with a matching target was exposed for captive={captiveId}.");
        return CharacterId.None;
    }

    private void ShowConfiscationMessage(World world, CharacterId character)
    {
        const string message = "EQUIPMENT CONFISCATED!";
        if (TryPublishSpeechBubble(world, character, message))
        {
            context.Log($"[CaptureDebug] Overhead message displayed for character={character}: {message}");
            return;
        }
        context.LogError($"[CaptureDebug] Backpack was transferred, but Meitou's speech-bubble API could not be resolved for character={character}. Message not displayed.");
    }

    private static bool TryPublishSpeechBubble(World world, CharacterId character, string message)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        var targets = new List<object> { world };
        foreach (var memberName in new[] { "Speech", "SpeechBubbles", "Messages", "Bubbles", "Population" })
        {
            var value = ReadMember(world, memberName);
            if (value is not null) targets.Add(value);
        }

        foreach (var target in targets.Distinct(ReferenceEqualityComparer.Instance))
        {
            foreach (var method in target.GetType().GetMethods(flags))
            {
                var name = method.Name;
                if (!(name.Contains("SayBubble", StringComparison.OrdinalIgnoreCase)
                    || name.Contains("AddSpeech", StringComparison.OrdinalIgnoreCase)
                    || name.Contains("PublishSpeech", StringComparison.OrdinalIgnoreCase)
                    || name.Contains("ShowBubble", StringComparison.OrdinalIgnoreCase)))
                    continue;

                var parameters = method.GetParameters();
                var args = new object?[parameters.Length];
                var mappedCharacter = false;
                var mappedText = false;
                var valid = true;
                for (var i = 0; i < parameters.Length; i++)
                {
                    var parameter = parameters[i];
                    var type = parameter.ParameterType;
                    if (type == typeof(string) && !mappedText) { args[i] = message; mappedText = true; }
                    else if (type == typeof(CharacterId) && !mappedCharacter) { args[i] = character; mappedCharacter = true; }
                    else if (parameter.HasDefaultValue) args[i] = parameter.DefaultValue;
                    else if (type == typeof(bool)) args[i] = false;
                    else if (type.IsEnum) args[i] = Activator.CreateInstance(type);
                    else { valid = false; break; }
                }

                if (!valid || !mappedCharacter || !mappedText) continue;
                try { method.Invoke(target, args); return true; }
                catch { }
            }
        }
        return false;
    }

    private static string ReadActionText(object actor)
    {
        var parts = new List<string>();
        foreach (var name in new[] { "Action", "ActionWork", "ActionLog", "Actions", "Enslave" })
        {
            var value = ReadMember(actor, name);
            if (value is not null) parts.Add(value.ToString() ?? string.Empty);
        }
        return string.Join(" | ", parts);
    }

    private static bool ContainsCaptureAction(string value)
        => value.Contains("captur", StringComparison.OrdinalIgnoreCase)
            || value.Contains("enslav", StringComparison.OrdinalIgnoreCase);

    private static bool HasTarget(object actor, CharacterId captiveId)
    {
        foreach (var name in new[] { "Target", "FightTarget", "AssaultTarget", "FollowTarget", "Slave", "SlaveMaster" })
        {
            var value = ReadMember(actor, name);
            if (value is null) continue;
            if (value.Equals(captiveId) || string.Equals(value.ToString(), captiveId.ToString(), StringComparison.Ordinal)) return true;
            foreach (var nestedName in new[] { "Target", "Character", "CharacterId", "Actor", "Victim" })
            {
                var nested = ReadMember(value, nestedName);
                if (nested is not null && (nested.Equals(captiveId) || string.Equals(nested.ToString(), captiveId.ToString(), StringComparison.Ordinal)))
                    return true;
            }
        }
        return false;
    }

    private static object? ReadMember(object instance, string name)
    {
        try
        {
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            var type = instance.GetType();
            var property = type.GetProperty(name, flags);
            if (property is not null && property.GetIndexParameters().Length == 0) return property.GetValue(instance);
            return type.GetField(name, flags)?.GetValue(instance);
        }
        catch { return null; }
    }

    private static IReadOnlyList<Inventory> FindDestinations(World world, PopulationData population, CaptureRequest request, CharacterCold captive, Vector3 position, ModSettings settings)
    {
        var result = new List<Inventory>();
        var seen = new HashSet<Inventory>();
        void Add(Inventory? inventory)
        {
            if (inventory is not null && !ReferenceEquals(inventory, captive.Inventory) && seen.Add(inventory))
                result.Add(inventory);
        }

        if (settings.GiveToCaptorFirst)
            Add(InventoryOf(world, request.FallbackCharacter));

        if (request.Kind == CaptureKind.Prison && request.FixtureId is { Length: > 0 } fixtureId)
        {
            var cage = world.Fixtures.Find(fixtureId);
            Add(cage?.Contents);
            if (settings.GiveToGuardIfNoContainer)
                Add(InventoryOf(world, request.FallbackCharacter));
        }
        else if (request.Kind == CaptureKind.Slavery)
        {
            foreach (var nearbyInventory in FindNearbyRecipientInventories(world, request.Character, request.FallbackCharacter, position, NearbyRecipientRadius))
                Add(nearbyInventory);

            var town = population.TownAt(position);
            if (town >= 0 && settings.SlaverTownToContainer)
            {
                var localContainer = world.Fixtures.All
                    .Where(f => f.Kind == FixtureKind.Container && f.Site == town && f.Contents is not null)
                    .OrderBy(f => Vector3.DistanceSquared(f.Position, position))
                    .FirstOrDefault();
                Add(localContainer?.Contents);
            }

            var owner = request.FallbackCharacter.IsNone ? captive.SlaveOwnerCharacter : request.FallbackCharacter;
            if ((town >= 0 || settings.SlaverWildernessToOwner) && settings.FallbackToOwner)
                Add(InventoryOf(world, owner));
        }
        else if (request.Kind == CaptureKind.Prison && settings.GiveToGuardIfNoContainer)
        {
            Add(InventoryOf(world, request.FallbackCharacter));
        }

        return result;
    }

    private static IReadOnlyList<Inventory> FindNearbyRecipientInventories(World world, CharacterId captiveId, CharacterId captorId, Vector3 captivePosition, float radius)
    {
        var characters = world.Characters;
        var radiusSquared = radius * radius;
        var captor = !captorId.IsNone && characters.IsAlive(captorId) ? characters.Cold(captorId.Slot) : null;
        var captorFaction = captor?.Faction;

        return Enumerable.Range(0, characters.HighWater)
            .Where(slot => characters.Previous[slot].Alive)
            .Select(slot => new { Id = characters.IdOf(slot), Hot = characters.Previous[slot], Cold = characters.Cold(slot) })
            .Where(candidate => candidate.Id != captiveId && candidate.Cold?.Inventory is not null)
            .Select(candidate => new
            {
                candidate.Id,
                Inventory = candidate.Cold!.Inventory!,
                DistanceSquared = Vector3.DistanceSquared(candidate.Hot.Position, captivePosition),
                SameCaptorFaction = captorFaction is not null && Equals(candidate.Cold.Faction, captorFaction)
            })
            // A nearby recipient must belong to the resolved captor's faction.
            // If the captor/faction cannot be resolved, do not send equipment to an arbitrary ally.
            .Where(candidate => candidate.DistanceSquared <= radiusSquared && candidate.SameCaptorFaction)
            .OrderByDescending(candidate => candidate.DistanceSquared)
            .ThenBy(candidate => candidate.DistanceSquared)
            .Select(candidate => candidate.Inventory)
            .ToArray();
    }

    private static Inventory? InventoryOf(World world, CharacterId id)
    {
        if (id.IsNone || !world.Characters.IsAlive(id)) return null;
        return world.Characters.Cold(id.Slot)?.Inventory;
    }

    private static bool TransferBackpackToFirstAvailable(Inventory source, IReadOnlyList<Inventory> destinations, ItemInstance item)
    {
        foreach (var destination in destinations)
            if (TransferBackpack(source, destination, item)) return true;
        return false;
    }

    private static bool TransferBackpack(Inventory source, Inventory destination, ItemInstance item)
    {
        if (!source.Remove(item)) return false;
        try { if (destination.Add(item, false)) return true; }
        catch { }
        try { return source.Add(item, false); }
        catch { return false; }
    }

    private static bool IsBackpackItem(Inventory inventory, ItemInstance item)
    {
        var backpack = inventory.Backpack;
        return backpack is not null && (ReferenceEquals(backpack, item) || backpack.Equals(item));
    }

    private static bool IsConfiscatableInventoryItem(ItemInstance item)
        => !string.Equals(item.Name, "Prisoner Shackles", StringComparison.OrdinalIgnoreCase);

    private static bool IsLimbItem(ItemInstance item)
    {
        var section = item.Section ?? string.Empty;
        return InventoryCommands.IsLimbSection(section)
            || string.Equals(item.Type.ToString(), "Limb", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsStandardGradeOrBetter(ItemInstance item) => item.GearLevel >= 3;

    private static bool IsValuableEnough(ItemInstance item)
    {
        var saved = item.Saved;
        if (saved is null) return false;
        foreach (var name in new[] { "Value", "BaseValue", "Cost", "Price", "BuyValue", "ItemValue" })
        {
            var value = ReadNumericMember(saved, name);
            if (value.HasValue && value.Value >= 1000d) return true;
        }
        foreach (var memberName in new[] { "Data", "Fields", "Properties", "Record" })
        {
            var nested = ReadMember(saved, memberName);
            if (nested is null) continue;
            foreach (var name in new[] { "Value", "BaseValue", "Cost", "Price", "BuyValue", "ItemValue" })
            {
                var value = ReadNumericMember(nested, name);
                if (value.HasValue && value.Value >= 1000d) return true;
            }
        }
        return false;
    }

    private static double? ReadNumericMember(object instance, string name)
    {
        var value = ReadMember(instance, name);
        if (value is null) return null;
        try { return Convert.ToDouble(value, System.Globalization.CultureInfo.InvariantCulture); }
        catch { return null; }
    }

    private static CharacterCold? FindCharacterForInventory(World world, IEnumerable<Inventory> inventories, CharacterId preferred)
    {
        var candidates = inventories.Where(i => i is not null).ToHashSet();
        if (!preferred.IsNone && world.Characters.IsAlive(preferred))
        {
            var preferredCold = world.Characters.Cold(preferred.Slot);
            if (preferredCold?.Inventory is not null && candidates.Contains(preferredCold.Inventory))
                return preferredCold;
        }
        for (var slot = 0; slot < world.Characters.HighWater; slot++)
        {
            if (!world.Characters.Previous[slot].Alive) continue;
            var cold = world.Characters.Cold(slot);
            if (cold?.Inventory is not null && candidates.Contains(cold.Inventory)) return cold;
        }
        return null;
    }

    private static bool TransferToRecipient(Inventory source, Inventory destination, ItemInstance item)
    {
        if (!source.Remove(item)) return false;
        try { if (destination.Add(item, false)) return true; }
        catch { }
        try { source.Add(item, false); }
        catch { }
        return false;
    }

    private static void TryEquipOnRecipient(Inventory inventory, ItemInstance item, CharacterCold recipient)
    {
        try { InventoryCommands.TryEquip(inventory, item, recipient); }
        catch { }
    }

    private static bool TryDetachLimb(World world, CharacterId patient, ItemInstance item, CharacterId by, out ItemInstance detached)
    {
        detached = item;
        var section = item.Section ?? string.Empty;
        var limbSlot = InventoryCommands.LimbSlotOf(section);
        if (limbSlot < 0) return false;

        const BindingFlags flags = BindingFlags.Public | BindingFlags.Static;
        var method = typeof(Meitou.Simulation.Bodies.LimbSurgery).GetMethods(flags)
            .FirstOrDefault(m => m.Name == "Detach" && m.GetParameters().Length == 5);
        if (method is null) return false;

        var args = new object?[] { world, patient, limbSlot, null, by.IsNone ? null : by };
        try
        {
            var success = method.Invoke(null, args) is true;
            if (!success || args[3] is not ItemInstance limb) return false;
            detached = limb;
            return true;
        }
        catch { return false; }
    }

    private static bool TryFitLimbOnRecipient(World world, PopulationData population, CharacterCold recipient, ItemInstance limb)
    {
        var table = world.Characters;
        CharacterId recipientId = CharacterId.None;
        for (var slot = 0; slot < table.HighWater; slot++)
        {
            if (!table.Previous[slot].Alive) continue;
            var cold = table.Cold(slot);
            if (ReferenceEquals(cold, recipient)) { recipientId = table.IdOf(slot); break; }
        }
        if (recipientId.IsNone) return false;
        try { return Meitou.Simulation.Bodies.LimbSurgery.Fit(world, population, recipientId, limb); }
        catch { return false; }
    }

    private static bool TryDropDetachedItem(World world, ItemInstance item, Vector3 position)
    {
        try
        {
            var groundItems = ReadMember(world, "GroundItems");
            if (groundItems is null) return false;
            var method = groundItems.GetType().GetMethods(BindingFlags.Instance | BindingFlags.Public)
                .FirstOrDefault(m => m.Name == "Drop" && m.GetParameters().Length == 4 && m.GetParameters()[0].ParameterType == typeof(ItemInstance));
            if (method is null) return false;
            method.Invoke(groundItems, new object?[] { item, position, 0f, null });
            return true;
        }
        catch { return false; }
    }

    private static bool TryDropItem(World world, Inventory source, ItemInstance item, Vector3 position)
    {
        if (!source.Remove(item)) return false;
        try
        {
            var groundItems = ReadMember(world, "GroundItems");
            if (groundItems is null) throw new InvalidOperationException("World.GroundItems unavailable.");
            var method = groundItems.GetType().GetMethods(BindingFlags.Instance | BindingFlags.Public)
                .FirstOrDefault(m => m.Name == "Drop" && m.GetParameters().Length == 4 && m.GetParameters()[0].ParameterType == typeof(ItemInstance));
            if (method is null) throw new MissingMethodException("GroundItems.Drop(ItemInstance, Vector3, Single, Nullable<FallSource>) not found.");
            method.Invoke(groundItems, new object?[] { item, position, 0f, null });
            return true;
        }
        catch
        {
            try { source.Add(item, false); } catch { }
            return false;
        }
    }

    public void Schedule(World world) { }
    public void Think(World world, Partition partition) { }
    public void Move(World world, Partition partition) { }
    public void BeforeAct(World world, Partition partition) { }
    public void Act(World world, Partition partition) { }
    public void Apply(World world, ref Effect effect) { }

    private enum CaptureKind { Prison, Slavery }
    private sealed record CaptureRequest(CharacterId Character, CaptureKind Kind, string? FixtureId, CharacterId FallbackCharacter, int Attempts = 0);
}

internal sealed class PostCaptureLootSystem : ITickSystem
{
    private readonly ModContext context;
    private readonly PopulationData population;
    private static readonly object SiteLock = new();
    private static readonly List<LootSite> Sites = new();
    private readonly Dictionary<(CharacterId Npc, int Item), long> issued = new();
    private long tick;
    private const float SiteRadius = 1800f;
    private const float ThreatRadius = 2600f;
    private const int RetryTicks = 90;

    public PostCaptureLootSystem(ModContext context, PopulationData population)
    {
        this.context = context;
        this.population = population;
    }

    public static void RegisterLootSite(Vector3 position, CharacterId captor)
    {
        lock (SiteLock)
        {
            var existing = Sites.FindIndex(s => s.Captor == captor && Vector3.DistanceSquared(s.Position, position) < 250000f);
            if (existing >= 0) Sites[existing] = Sites[existing] with { Position = position, Age = 0 };
            else Sites.Add(new LootSite(position, captor, 0));
        }
    }

    public void Think(World world, Partition partition)
    {
        tick++;
        LootSite[] sites;
        lock (SiteLock) sites = Sites.ToArray();
        if (sites.Length == 0) return;

        var groundItems = ReadMember(world, "GroundItems");
        var allGround = ReadMember(groundItems ?? world, "All") as System.Collections.IEnumerable;
        if (allGround is null) return;

        var items = new List<(int Id, Vector3 Position)>();
        foreach (var ground in allGround)
        {
            if (ground is null) continue;
            var id = ReadMember(ground, "Id");
            var position = ReadMember(ground, "Position");
            if (id is int itemId && position is Vector3 p) items.Add((itemId, p));
        }

        var aliveSites = new List<LootSite>();
        foreach (var site in sites)
        {
            if (!world.Characters.IsAlive(site.Captor)) continue;
            var captor = world.Characters.Cold(site.Captor.Slot);
            if (captor is null) continue;

            var siteItems = items.Where(i => Vector3.DistanceSquared(i.Position, site.Position) <= SiteRadius * SiteRadius).ToArray();
            if (siteItems.Length == 0) continue;

            var nearby = new List<(int Slot, CharacterCold Cold, Vector3 Position)>();
            for (var slot = 0; slot < world.Characters.HighWater; slot++)
            {
                if (!world.Characters.Previous[slot].Alive) continue;
                var cold = world.Characters.Cold(slot);
                if (cold?.Inventory is null) continue;
                var pos = world.Characters.Previous[slot].Position;
                if (Vector3.DistanceSquared(pos, site.Position) > ThreatRadius * ThreatRadius) continue;
                nearby.Add((slot, cold, pos));
            }

            var hostileOrUnknownNearby = nearby.Any(n => !Equals(n.Cold.Faction, captor.Faction));
            var groupBusy = nearby.Any(n => Equals(n.Cold.Faction, captor.Faction) && LooksCombatBusy(n.Cold));
            if (hostileOrUnknownNearby || groupBusy)
            {
                aliveSites.Add(site with { Age = site.Age + 1 });
                continue;
            }

            foreach (var npc in nearby.Where(n => Equals(n.Cold.Faction, captor.Faction)))
            {
                if (LooksCombatBusy(npc.Cold)) continue;
                foreach (var item in siteItems)
                {
                    var key = (world.Characters.IdOf(npc.Slot), item.Id);
                    if (issued.TryGetValue(key, out var last) && tick - last < RetryTicks) continue;
                    if (TryStartNativePickup(world, npc.Slot, item.Id, item.Position))
                    {
                        issued[key] = tick;
                        break;
                    }
                }
            }
            aliveSites.Add(site with { Age = site.Age + 1 });
        }

        lock (SiteLock) { Sites.Clear(); Sites.AddRange(aliveSites); }
        foreach (var old in issued.Where(p => tick - p.Value > RetryTicks * 8).Select(p => p.Key).ToArray())
            issued.Remove(old);
    }

    private bool IsCurrentlyHostile(object? otherFaction, object? groupFaction)
    {
        if (otherFaction is null || groupFaction is null) return false;
        if (!TryGetFactionIndex(otherFaction, out var otherIndex) || !TryGetFactionIndex(groupFaction, out var groupIndex)) return false;
        try
        {
            var helperType = AppDomain.CurrentDomain.GetAssemblies().SelectMany(SafeTypes).FirstOrDefault(t => t.Name == "SlaveShipping");
            var helper = helperType?.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
                .FirstOrDefault(m => m.Name == "IsHostileTo" && m.GetParameters().Length == 3);
            if (helper is null) return false;
            var args = new object[] { population, otherIndex, groupIndex };
            var otherHostileToGroup = helper.Invoke(null, args) is bool a && a;
            args[1] = groupIndex;
            args[2] = otherIndex;
            var groupHostileToOther = helper.Invoke(null, args) is bool b && b;
            return otherHostileToGroup || groupHostileToOther;
        }
        catch { return false; }
    }

    private static bool TryGetFactionIndex(object faction, out int index)
    {
        if (faction is int direct) { index = direct; return true; }
        foreach (var name in new[] { "Id", "Index", "Ordinal", "FactionId", "Value" })
        {
            var value = ReadMember(faction, name);
            if (value is int number) { index = number; return true; }
        }
        index = -1;
        return false;
    }

    private static bool LooksCombatBusy(object actor)
    {
        foreach (var name in new[] { "Action", "ActionWork", "ActionLog", "Actions", "FightTarget", "AssaultTarget", "Retreat", "Fighting", "InCombat" })
        {
            var value = ReadMember(actor, name);
            if (value is null) continue;
            var text = value.ToString() ?? string.Empty;
            if (text.Contains("fight", StringComparison.OrdinalIgnoreCase)
                || text.Contains("attack", StringComparison.OrdinalIgnoreCase)
                || text.Contains("combat", StringComparison.OrdinalIgnoreCase)
                || text.Contains("retreat", StringComparison.OrdinalIgnoreCase)
                || text.Contains("flee", StringComparison.OrdinalIgnoreCase))
                return true;
            if (value is bool flag && flag && (name == "Retreat" || name == "Fighting" || name == "InCombat"))
                return true;
        }
        return false;
    }

    private static bool TryStartNativePickup(World world, int characterSlot, int groundItemId, Vector3 at)
    {
        try
        {
            var type = AppDomain.CurrentDomain.GetAssemblies().SelectMany(SafeTypes).FirstOrDefault(t => t.Name == "LootGoals");
            if (type is null) return false;
            var method = type.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
                .FirstOrDefault(m => m.Name == "StartPickUp" && m.GetParameters().Length == 4);
            if (method is null) return false;
            var p = method.GetParameters();
            if (p[0].ParameterType != typeof(World) || p[1].ParameterType != typeof(int)
                || p[2].ParameterType != typeof(int) || p[3].ParameterType != typeof(Vector3))
                return false;
            var result = method.Invoke(null, new object[] { world, characterSlot, groundItemId, at });
            return result is bool accepted && accepted;
        }
        catch { return false; }
    }

    private static IEnumerable<Type> SafeTypes(Assembly assembly)
    {
        try { return assembly.GetTypes(); }
        catch (ReflectionTypeLoadException ex) { return ex.Types.Where(t => t is not null).Cast<Type>(); }
        catch { return Array.Empty<Type>(); }
    }

    private static object? ReadMember(object? instance, string name)
    {
        if (instance is null) return null;
        try
        {
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            var type = instance.GetType();
            var property = type.GetProperty(name, flags);
            if (property is not null && property.GetIndexParameters().Length == 0) return property.GetValue(instance);
            return type.GetField(name, flags)?.GetValue(instance);
        }
        catch { return null; }
    }

    public void Inputs(World world, IReadOnlyList<SimCommand> commands) { }
    public void SlowWorld(World world) { }
    public void Schedule(World world) { }
    public void Move(World world, Partition partition) { }
    public void BeforeAct(World world, Partition partition) { }
    public void Act(World world, Partition partition) { }
    public void Apply(World world, ref Effect effect) { }
    private sealed record LootSite(Vector3 Position, CharacterId Captor, int Age);
}

internal sealed class ModSettings
{
    [Setting("Only player characters")] public bool OnlyPlayerCharacters { get; set; } = false;
    [Setting("Confiscate in prison")] public bool ConfiscateInPrison { get; set; } = true;
    [Setting("Confiscate for slaves")] public bool ConfiscateForSlaves { get; set; } = true;
    [Setting("Wilderness slaves: give to owner")] public bool SlaverWildernessToOwner { get; set; } = true;
    [Setting("Town slaves: use local container")] public bool SlaverTownToContainer { get; set; } = true;
    [Setting("Fallback to owner")] public bool FallbackToOwner { get; set; } = true;
    [Setting("Give to guard if prison container is unavailable")] public bool GiveToGuardIfNoContainer { get; set; } = true;
    [Setting("Give backpack to captor first")] public bool GiveToCaptorFirst { get; set; } = true;
}
