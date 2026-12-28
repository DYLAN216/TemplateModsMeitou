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
        context.AddSystem(
            "prisoner-item-restoration",
            build => new PrisonerRestorationSystem(context, build.Find<PopulationSystem>()!.Data),
            SystemAnchor.End);
        context.AddSystem(
            "guard-prisoner-loot-deposit",
            _ => new GuardLootDepositSystem(context),
            SystemAnchor.End);
    }
}

internal sealed class CaptureTransferSystem : ITickSystem, IHeldStateObserver
{
    private readonly ModContext _context;
    private readonly PopulationData _population;
    private readonly ModSettings _settings;
    private readonly List<CaptureRequest> _pending = [];
    private readonly Dictionary<CharacterId, byte> _lastSlaveState = [];
    private readonly Dictionary<CharacterId, CharacterId> _lastSlaveOwner = [];
    private const float NearbyRecipientRadius = 1000f;
    private const int SlaveStateScanIntervalTicks = 10;
    private int _ticksUntilSlaveStateScan;

    public CaptureTransferSystem(ModContext context, PopulationData population, ModSettings settings)
    {
        this._context = context;
        this._population = population;
        this._settings = settings;
    }

    public void HeldStateChanged(World world, in HeldStateChange change)
    {
        if (change.Before == HeldState.Imprisoned || change.After != HeldState.Imprisoned)
            return;

        // Snapshot the captor position while the observer still has a reliable
        // reference. Inputs may run after the captor has moved or unloaded.
        Vector3? captorPosition = null;
        if (!change.By.IsNone && world.Characters.IsAlive(change.By))
            captorPosition = world.Characters.Previous[change.By.Slot].Position;

        _pending.Add(new CaptureRequest(change.Character, CaptureKind.Prison, change.Fixture, change.By, captorPosition));
    }

    public void SlowWorld(World world)
    {
        // Slave-state transitions persist long enough to be detected by this
        // short polling interval. Avoid walking every character slot each tick.
        if (++_ticksUntilSlaveStateScan < SlaveStateScanIntervalTicks)
            return;

        _ticksUntilSlaveStateScan = 0;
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

            if (!_lastSlaveState.TryGetValue(id, out var previousState))
            {
                // Establish a baseline for NPCs already enslaved before the mod
                // started. The player's own character is the exception: if a save
                // is loaded while the player is already captured, handle it too.
                _lastSlaveState[id] = currentState;
                _lastSlaveOwner[id] = currentOwner;

                if (cold.Faction == _population.PlayerFaction &&
                    (currentState == 1 || !currentOwner.IsNone))
                {
                    var inferredCaptor = currentOwner.IsNone ? FindCapturingCharacter(world, id) : currentOwner;
                    _pending.Add(new CaptureRequest(id, CaptureKind.Slavery, null, inferredCaptor));
                }
                continue;
            }

            _lastSlaveOwner.TryGetValue(id, out var previousOwner);

            var becameSlave = previousState != 1 && currentState == 1;
            var receivedNewOwner = !currentOwner.IsNone && currentOwner != previousOwner;

            if (becameSlave || receivedNewOwner)
            {
                var inferredCaptor = currentOwner.IsNone
                    ? FindCapturingCharacter(world, id)
                    : currentOwner;
                _pending.Add(new CaptureRequest(id, CaptureKind.Slavery, null, inferredCaptor));
            }

            _lastSlaveState[id] = currentState;
            _lastSlaveOwner[id] = currentOwner;
        }

        foreach (var stale in _lastSlaveState.Keys.Where(id => !characters.IsAlive(id)).ToArray())
        {
            _lastSlaveState.Remove(stale);
            _lastSlaveOwner.Remove(stale);
        }


    }

    public void Inputs(World world, IReadOnlyList<SimCommand> commands)
    {
        if (_pending.Count == 0)
            return;

        var requests = _pending
            .GroupBy(request => request.Character)
            .Select(group => group
                // If prison and slavery signals arrive together, retain the
                // prison request. Otherwise prefer the request with a known captor.
                .OrderByDescending(request => request.Kind == CaptureKind.Prison)
                .ThenByDescending(request => !request.FallbackCharacter.IsNone)
                .First())
            .ToArray();
        _pending.Clear();

        foreach (var request in requests)
        {
            if (!world.Characters.IsAlive(request.Character))
                continue;

            var captive = world.Characters.Cold(request.Character.Slot);
            if (captive is null) continue;

            // This mod is for human characters only; animal squad members are
            // left untouched, including their natural equipment and inventories.
            if (Meitou.Simulation.Factions.SquadRegistry.IsAnimal(captive))
                continue;

            if (request.Kind == CaptureKind.Prison && !_settings.ConfiscateInPrison) continue;
            if (request.Kind == CaptureKind.Slavery && !_settings.ConfiscateForSlaves) continue;
            if (_settings.OnlyPlayerCharacters && captive.Faction != _population.PlayerFaction) continue;
            var sourceInventory = captive.Inventory;
            if (sourceInventory is null)
            {
                RetryOrFinish(request, $"No inventory found on captive {captive.Name}.");
                continue;
            }

            var position = world.Characters.Previous[request.Character.Slot].Position;
            var destinations = FindDestinations(world, _population, request, captive, position, _settings);
            if (request.Kind == CaptureKind.Prison && destinations.Count == 0)
            {
                // Do not drop prisoner's belongings on the floor or hand them to
                // the guard when no nearby chest is available. Keep them intact
                // and retry the chest search on a later Inputs pass.
                RetryOrFinish(request, $"No nearby container found around the prison captor for {captive.Name}.");
                continue;
            }
            // Confiscate the complete inventory, not only equipped slots.
            // Inventory.All() is the same source used by the original working
            // version; keep Prisoner Shackles excluded and preserve the existing
            // backpack/limb handling below.
            var wornItems = sourceInventory.All()
                .Where(IsConfiscatableInventoryItem)
                .Distinct()
                .ToArray();

            if (wornItems.Length == 0)
            {
                continue;
            }

            // A lasting id survives streaming, save/load and character renames.
            // Store it on each prison-confiscated item so restoration can find
            // the exact owner even when the mod system itself is recreated.
            var prisonerTag = request.Kind == CaptureKind.Prison
                ? world.LastingIds.GetOrGive(request.Character).ToString()
                : null;

            var movedToCaptor = 0;
            var dropped = 0;
            var failed = 0;
            var backpackTransferFailed = false;
            var prisonTransferFailed = false;

            foreach (var originalItem in wornItems)
            {
                // Moving a backpack also moves its contents. Do not process those
                // nested items a second time after their parent has left the source.
                if (!sourceInventory.All().Contains(originalItem))
                    continue;

                var item = originalItem;
                var isBackpack = IsBackpackItem(sourceInventory, item);
                var isLimb = IsLimbItem(item);
                if (isLimb && !TryDetachLimb(world, request.Character, item, request.FallbackCharacter, out item))
                {
                    _context.LogError($"[Capture] Could not detach prosthetic '{originalItem.Name}' from {captive.Name}; it was left untouched.");
                    failed++;
                    continue;
                }

                // Mark prison items before Inventory.Add so the mark is copied
                // into any split stack and prevents merging with unrelated items.
                // SetTag preserves tags belonging to other mods.
                if (prisonerTag is not null)
                    item.SetTag(_context.Id, prisonerTag);

                // Every non-excluded item gets a transfer attempt, regardless of
                // grade or value. If no destination can accept it, the item is
                // dropped below. Backpacks are the sole exception: never drop them.
                var moved = false;
                foreach (var destination in destinations)
                {
                    var recipient = FindCharacterForInventory(world, new[] { destination }, request.FallbackCharacter);
                    var accepted = false;

                    if (isLimb && recipient is not null)
                        accepted = TryFitLimbOnRecipient(world, _population, recipient, item);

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
                        TryRefreshCharacterEquipment(_population, recipient, out _);
                    break;
                }

                if (moved)
                    continue;

                // Prison confiscation must not spill rejected items onto the
                // ground. Restore a detached limb to the captive if necessary,
                // leave ordinary items in the source inventory, and retry.
                if (request.Kind == CaptureKind.Prison)
                {
                    if (isLimb && !TryFitLimbOnRecipient(world, _population, captive, item))
                    {
                        try { sourceInventory.Add(item, false); } catch { }
                    }
                    prisonTransferFailed = true;
                    failed++;
                    continue;
                }

                // Never drop a backpack. If no recipient can accept it this pass,
                // leave it on the captive and retry the capture transfer.
                if (isBackpack)
                {
                    backpackTransferFailed = true;
                    failed++;
                    _context.LogError($"[Capture] No recipient could accept backpack '{item.Name}' from {captive.Name}; it was kept on the captive for retry.");
                    continue;
                }

                // Any non-backpack item that no destination could accept is dropped
                // at the captive's feet. Detached limbs use the detached-item drop path.
                var didDrop = isLimb
                    ? TryDropDetachedItem(world, item, position)
                    : TryDropItem(world, sourceInventory, item, position);
                if (didDrop)
                    dropped++;
                else
                    failed++;
            }

            // Fitted prosthetics are not part of Inventory.All() in Meitou.
            // Enumerate the medical limb slots and detach replacements explicitly
            // so artificial limbs are confiscated along with ordinary equipment.
            var fittedLimbSlots = captive.Medical?.Parts
                .Where(part => part.Limb == Meitou.Simulation.Bodies.LimbState.Replaced)
                .Select(part => part.Template.LimbSlot)
                .Distinct()
                .ToArray() ?? Array.Empty<int>();

            foreach (var limbSlot in fittedLimbSlots)
            {
                if (!Meitou.Simulation.Bodies.LimbSurgery.Detach(
                        world, request.Character, limbSlot, out var prosthetic, request.FallbackCharacter)
                    || prosthetic is null)
                    continue;

                if (prisonerTag is not null)
                    prosthetic.SetTag(_context.Id, prisonerTag);

                var moved = false;
                foreach (var destination in destinations)
                {
                    var recipient = FindCharacterForInventory(world, new[] { destination }, request.FallbackCharacter);
                    var accepted = recipient is not null
                        && TryFitLimbOnRecipient(world, _population, recipient, prosthetic);

                    if (!accepted)
                        accepted = destination.Add(prosthetic, false);

                    if (!accepted)
                        continue;

                    moved = true;
                    movedToCaptor++;
                    if (recipient is not null)
                        TryRefreshCharacterEquipment(_population, recipient, out _);
                    break;
                }

                if (moved)
                    continue;

                if (request.Kind == CaptureKind.Prison)
                {
                    // No chest accepted it. Put the prosthetic back on its owner
                    // rather than dropping it or leaving the character maimed.
                    prosthetic.SetTag(_context.Id, string.Empty);
                    if (!Meitou.Simulation.Bodies.LimbSurgery.Fit(world, _population, request.Character, prosthetic))
                    {
                        try { sourceInventory.Add(prosthetic, false); }
                        catch { _context.LogError($"[Capture] Could not return prosthetic '{prosthetic.Name}' to {captive.Name}."); }
                    }
                    prisonTransferFailed = true;
                    failed++;
                }
                else if (TryDropDetachedItem(world, prosthetic, position))
                {
                    dropped++;
                }
                else
                {
                    try { sourceInventory.Add(prosthetic, false); }
                    catch { _context.LogError($"[Capture] Could not preserve detached prosthetic '{prosthetic.Name}' for {captive.Name}."); }
                    failed++;
                }
            }

            if (!TryRefreshCharacterEquipment(_population, captive, out var refreshDetail))
                _context.LogError($"[Capture] Equipment moved, but captive refresh failed: {refreshDetail}");

            if (request.Kind == CaptureKind.Slavery && dropped > 0 && !request.FallbackCharacter.IsNone)
                PostCaptureLootSystem.RegisterLootSite(position, request.FallbackCharacter);

            if (failed > 0 && !backpackTransferFailed && !prisonTransferFailed)
                _context.LogError($"[Capture] {failed} item operation(s) failed while processing {captive.Name}; failed items were retained or rolled back where possible.");

            if (movedToCaptor + dropped > 0)
            {
                ShowConfiscationMessage(world, request.Character);
            }

            if (backpackTransferFailed)
            {
                // Keep retrying until a recipient inventory accepts the backpack.
                // Unlike ordinary equipment, a backpack must never be abandoned or dropped.
                _pending.Add(request with { Attempts = request.Attempts + 1 });
            }
            else if (prisonTransferFailed)
            {
                RetryOrFinish(request, $"Some prison items could not fit in nearby containers for {captive.Name}.");
            }
            else if (movedToCaptor + dropped == 0)
                RetryOrFinish(request, $"No equipment could be moved from {captive.Name}.");
        }
    }


    // Resolve Meitou's refresh entry point once instead of scanning loaded assemblies on every refresh.
    private static readonly Lazy<MethodInfo?> CharacterRefreshMethod = new(ResolveCharacterRefreshMethod);

    private static MethodInfo? ResolveCharacterRefreshMethod()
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
                var method = type.GetMethods(flags).FirstOrDefault(m =>
                {
                    if (m.Name != "Refresh") return false;
                    var parameters = m.GetParameters();
                    return parameters.Length == 3
                        && parameters.Any(p => p.ParameterType == typeof(PopulationData))
                        && parameters.Any(p => p.ParameterType.IsAssignableFrom(typeof(CharacterCold)))
                        && parameters.Any(p => p.ParameterType.IsEnum);
                });
                if (method is not null) return method;
            }
        }

        return null;
    }

    private static bool TryRefreshCharacterEquipment(PopulationData population, CharacterCold captive, out string detail)
    {
        var method = CharacterRefreshMethod.Value;
        if (method is null)
        {
            detail = "No compatible static CharacterRefresh.Refresh overload found in loaded Meitou assemblies.";
            return false;
        }

        var parameters = method.GetParameters();
        var args = new object?[parameters.Length];
        var usedPopulation = false;
        var usedCaptive = false;
        var usedKind = false;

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
                try
                {
                    args[i] = Enum.Parse(parameterType, "Equipment", ignoreCase: true);
                    usedKind = true;
                }
                catch (Exception ex)
                {
                    detail = $"Could not resolve Equipment refresh kind: {ex.GetBaseException().Message}";
                    return false;
                }
            }
            else
            {
                detail = $"Cached CharacterRefresh.Refresh overload has an unsupported parameter: {parameterType.FullName}.";
                return false;
            }
        }

        if (!usedPopulation || !usedCaptive || !usedKind)
        {
            detail = "Cached CharacterRefresh.Refresh overload no longer matches the expected parameters.";
            return false;
        }

        try
        {
            method.Invoke(null, args);
            detail = $"{method.DeclaringType?.FullName}.{method.Name}";
            return true;
        }
        catch (Exception ex)
        {
            detail = $"{method.DeclaringType?.FullName}.{method.Name} threw {ex.GetBaseException().GetType().Name}: {ex.GetBaseException().Message}";
            return false;
        }
    }

    private void RetryOrFinish(CaptureRequest request, string reason)
    {
        const int maxRetries = 5;
        if (request.Attempts < maxRetries)
        {
            var retry = request with { Attempts = request.Attempts + 1 };
            _pending.Add(retry);
        }
        else
        {
            _context.LogError($"[Capture] {reason} Giving up after {maxRetries} retries. No item was intentionally destroyed.");
        }
    }

    // Meitou 0.51 does not expose the captor in SlaveOwnerCharacter for every
    // wilderness capture. Resolve it from the live character action/target data
    // without binding this mod to undocumented concrete action types.
    private CharacterId FindCapturingCharacter(World world, CharacterId captiveId)
    {
        var characters = world.Characters;
        var matches = new List<CharacterId>();

        for (var slot = 0; slot < characters.HighWater; slot++)
        {
            if (!characters.Previous[slot].Alive)
                continue;

            var actorId = characters.IdOf(slot);
            if (actorId == captiveId)
                continue;

            var actor = characters.Cold(slot);
            if (actor is null)
                continue;

            var hot = characters.Previous[slot];
            var captureText = ReadActionText(actor) + " | " + ReadActionText(hot);
            if (!ContainsCaptureAction(captureText))
                continue;

            if (HasTarget(actor, captiveId) || HasTarget(hot, captiveId))
            {
                matches.Add(actorId);
            }
        }

        if (matches.Count == 1)
            return matches[0];

        // CharacterId's default value can be a real character (for example 0.0).
        // Never use default as the "not found" sentinel.
        return CharacterId.None;
    }

    private void ShowConfiscationMessage(World world, CharacterId character)
    {
        const string message = "EQUIPMENT CONFISCATED!";
        if (TryPublishSpeechBubble(world, character, message))
        {
            return;
        }

        _context.LogError($"[Capture] Backpack was transferred, but Meitou's speech-bubble API could not be resolved for character={character}. Message not displayed.");
    }

    // Meitou exposes speech-bubble publishing in its simulation/client assemblies,
    // but the exact public surface differs between builds. Resolve only a method
    // whose name clearly indicates bubble/speech publishing and whose parameters
    // can be mapped unambiguously to this character and the message.
    private static bool TryPublishSpeechBubble(World world, CharacterId character, string message)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        var targets = new List<object> { world };

        // The publisher may live on a world-owned speech/message service.
        foreach (var memberName in new[] { "Speech", "SpeechBubbles", "Messages", "Bubbles", "Population" })
        {
            var value = ReadMember(world, memberName);
            if (value is not null)
                targets.Add(value);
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
                    if (type == typeof(string) && !mappedText)
                    {
                        args[i] = message;
                        mappedText = true;
                    }
                    else if (type == typeof(CharacterId) && !mappedCharacter)
                    {
                        args[i] = character;
                        mappedCharacter = true;
                    }
                    else if (parameter.HasDefaultValue)
                    {
                        args[i] = parameter.DefaultValue;
                    }
                    else if (type == typeof(bool))
                    {
                        args[i] = false;
                    }
                    else if (type.IsEnum)
                    {
                        args[i] = Activator.CreateInstance(type);
                    }
                    else
                    {
                        valid = false;
                        break;
                    }
                }

                if (!valid || !mappedCharacter || !mappedText)
                    continue;

                try
                {
                    method.Invoke(target, args);
                    return true;
                }
                catch
                {
                    // Try another compatible overload/publisher. No game state is changed here.
                }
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
            if (value is not null)
                parts.Add(value.ToString() ?? string.Empty);
        }
        return string.Join(" | ", parts);
    }

    private static bool ContainsCaptureAction(string value)
    {
        return value.Contains("captur", StringComparison.OrdinalIgnoreCase)
            || value.Contains("enslav", StringComparison.OrdinalIgnoreCase);
    }

    private static bool HasTarget(object actor, CharacterId captiveId)
    {
        foreach (var name in new[] { "Target", "FightTarget", "AssaultTarget", "FollowTarget", "Slave", "SlaveMaster" })
        {
            var value = ReadMember(actor, name);
            if (value is null)
                continue;

            if (value.Equals(captiveId) || string.Equals(value.ToString(), captiveId.ToString(), StringComparison.Ordinal))
                return true;

            // Some action wrappers expose their target one level below the action.
            foreach (var nestedName in new[] { "Target", "Character", "CharacterId", "Actor", "Victim" })
            {
                var nested = ReadMember(value, nestedName);
                if (nested is not null && (nested.Equals(captiveId)
                    || string.Equals(nested.ToString(), captiveId.ToString(), StringComparison.Ordinal)))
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
            if (property is not null && property.GetIndexParameters().Length == 0)
                return property.GetValue(instance);
            var field = type.GetField(name, flags);
            return field?.GetValue(instance);
        }
        catch
        {
            return null;
        }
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

        if (request.Kind == CaptureKind.Prison)
        {
            // Prison confiscation is deliberately separate from slavery:
            // the captor is only the spatial anchor, never an item recipient.
            // Prefer the captor's position captured by the observer; if it was
            // unavailable, use the cage position, then the captive's position.
            var cage = request.FixtureId is { Length: > 0 } fixtureId
                ? world.Fixtures.Find(fixtureId)
                : null;
            var searchOrigin = request.CaptorPosition ?? cage?.Position ?? position;
            const float nearbyContainerRadius = 1000f;
            var radiusSquared = nearbyContainerRadius * nearbyContainerRadius;

            foreach (var container in world.Fixtures.All
                .Where(f => f.Kind == FixtureKind.Container && f.Contents is not null)
                .Select(f => new
                {
                    f.Position,
                    Inventory = f.Contents!,
                    DistanceSquared = Vector3.DistanceSquared(f.Position, searchOrigin)
                })
                .Where(f => f.DistanceSquared <= radiusSquared)
                .OrderBy(f => f.DistanceSquared))
            {
                Add(container.Inventory);
            }

            return result;
        }

        // Slavery retains its existing recipient rules and behavior.
        if (settings.GiveToCaptorFirst)
            Add(InventoryOf(world, request.FallbackCharacter));

        if (request.Kind == CaptureKind.Slavery)
        {
            // If the owner/captor is unavailable (common for wilderness captures),
            // use a nearby living character with an inventory as a safe fallback.
            // Prefer members of the captor's faction when that faction can be resolved.
            foreach (var nearbyInventory in FindNearbyRecipientInventories(
                world, request.Character, request.FallbackCharacter, position, NearbyRecipientRadius))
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

        return result;
    }

    private static IReadOnlyList<Inventory> FindNearbyRecipientInventories(
        World world, CharacterId captiveId, CharacterId captorId, Vector3 captivePosition, float radius)
    {
        var characters = world.Characters;
        var radiusSquared = radius * radius;
        var captor = !captorId.IsNone && characters.IsAlive(captorId)
            ? characters.Cold(captorId.Slot)
            : null;
        var captorFaction = captor?.Faction;

        return Enumerable.Range(0, characters.HighWater)
            .Where(slot => characters.Previous[slot].Alive)
            .Select(slot => new
            {
                Id = characters.IdOf(slot),
                Hot = characters.Previous[slot],
                Cold = characters.Cold(slot)
            })
            .Where(candidate => candidate.Id != captiveId && candidate.Cold?.Inventory is not null)
            .Select(candidate => new
            {
                candidate.Id,
                Inventory = candidate.Cold!.Inventory!,
                DistanceSquared = Vector3.DistanceSquared(candidate.Hot.Position, captivePosition),
                SameCaptorFaction = captorFaction is not null && Equals(candidate.Cold.Faction, captorFaction)
            })
            .Where(candidate => candidate.DistanceSquared <= radiusSquared)
            .OrderByDescending(candidate => candidate.SameCaptorFaction)
            .ThenBy(candidate => candidate.DistanceSquared)
            .Select(candidate => candidate.Inventory)
            .ToArray();
    }

    private static Inventory? InventoryOf(World world, CharacterId id)
    {
        if (id.IsNone || !world.Characters.IsAlive(id))
            return null;
        return world.Characters.Cold(id.Slot)?.Inventory;
    }

    private static bool TransferBackpackToFirstAvailable(Inventory source, IReadOnlyList<Inventory> destinations, ItemInstance item)
    {
        foreach (var destination in destinations)
        {
            if (TransferBackpack(source, destination, item))
                return true;
        }
        return false;
    }

    private static bool TransferBackpack(Inventory source, Inventory destination, ItemInstance item)
    {
        if (!source.Remove(item))
            return false;

        try
        {
            if (destination.Add(item, false))
                return true;
        }
        catch
        {
            // Restore below. The same ItemInstance, including its contents, is retained.
        }

        try
        {
            return source.Add(item, false);
        }
        catch
        {
            return false;
        }
    }

    private static bool IsBackpackItem(Inventory inventory, ItemInstance item)
    {
        var backpack = inventory.Backpack;
        return backpack is not null && (ReferenceEquals(backpack, item) || backpack.Equals(item));
    }

    private static bool IsConfiscatableInventoryItem(ItemInstance item)
    {
        // Meitou identifies shackles by their lock state, independently of the
        // localized display name (including Hive prisoner shackles).
        return !LockSystem.IsShackles(item);
    }

    private static bool IsLimbItem(ItemInstance item)
    {
        var section = item.Section ?? string.Empty;
        return InventoryCommands.IsLimbSection(section)
            || string.Equals(item.Type.ToString(), "Limb", StringComparison.OrdinalIgnoreCase);
    }

    // Meitou exposes GearLevel on ItemInstance. Standard is grade 3 in the
    // Kenshi equipment ladder (Rusted Junk=0, Rusting=1, Shoddy=2, Standard=3).
    private static bool IsStandardGradeOrBetter(ItemInstance item) => item.GearLevel >= 3;

    // The 0.51 public ItemInstance surface does not expose a direct Cats value.
    // Probe the saved FCS record and its nested record data by known value names.
    // Unknown/unreadable values deliberately return false rather than guessing.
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
        try
        {
            if (destination.Add(item, false)) return true;
        }
        catch { }
        try { source.Add(item, false); } catch { }
        return false;
    }

    private static void TryEquipOnRecipient(Inventory inventory, ItemInstance item, CharacterCold recipient)
    {
        try { InventoryCommands.TryEquip(inventory, item, recipient); }
        catch { /* It remains safely in the recipient's general inventory. */ }
    }

    private static bool TryDetachLimb(World world, CharacterId patient, ItemInstance item, CharacterId by, out ItemInstance detached)
    {
        detached = item;
        var limbSlot = InventoryCommands.LimbSlotOf(item.Section ?? string.Empty);
        if (limbSlot < 0)
            return false;

        try
        {
            if (!Meitou.Simulation.Bodies.LimbSurgery.Detach(
                    world, patient, limbSlot, out var prosthetic, by.IsNone ? null : by)
                || prosthetic is null)
                return false;

            detached = prosthetic;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool TryFitLimbOnRecipient(World world, PopulationData population, CharacterCold recipient, ItemInstance limb)
    {
        var table = world.Characters;
        CharacterId recipientId = CharacterId.None;
        for (var slot = 0; slot < table.HighWater; slot++)
        {
            if (!table.Previous[slot].Alive) continue;
            var cold = table.Cold(slot);
            if (ReferenceEquals(cold, recipient))
            {
                recipientId = table.IdOf(slot);
                break;
            }
        }
        if (recipientId.IsNone) return false;

        try
        {
            return Meitou.Simulation.Bodies.LimbSurgery.Fit(world, population, recipientId, limb);
        }
        catch
        {
            return false;
        }
    }

    private static bool TryDropDetachedItem(World world, ItemInstance item, Vector3 position)
    {
        try
        {
            var groundItems = ReadMember(world, "GroundItems");
            if (groundItems is null) return false;
            var method = groundItems.GetType().GetMethods(BindingFlags.Instance | BindingFlags.Public)
                .FirstOrDefault(m => m.Name == "Drop" && m.GetParameters().Length == 4
                    && m.GetParameters()[0].ParameterType == typeof(ItemInstance));
            if (method is null) return false;
            method.Invoke(groundItems, new object?[] { item, position, 0f, null });
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool TryDropItem(World world, Inventory source, ItemInstance item, Vector3 position)
    {
        if (!source.Remove(item)) return false;
        try
        {
            var groundItems = ReadMember(world, "GroundItems");
            if (groundItems is null) throw new InvalidOperationException("World.GroundItems unavailable.");
            var method = groundItems.GetType().GetMethods(BindingFlags.Instance | BindingFlags.Public)
                .FirstOrDefault(m => m.Name == "Drop" && m.GetParameters().Length == 4
                    && m.GetParameters()[0].ParameterType == typeof(ItemInstance));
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
    private sealed record CaptureRequest(CharacterId Character, CaptureKind Kind, string? FixtureId, CharacterId FallbackCharacter, Vector3? CaptorPosition = null, int Attempts = 0);
}




// Opportunistic post-capture looting. It delegates movement and pickup to
// Meitou's own LootGoals.StartPickUp routine instead of teleporting items or
// manually editing inventories. A loot site is only registered for the captor's
// group, and is suspended whenever a nearby non-allied faction is present or
// any group member appears to be fighting/retreating.
internal sealed class PostCaptureLootSystem : ITickSystem
{
    private readonly ModContext _context;
    private readonly PopulationData _population;
    private static readonly object SiteLock = new();
    private static readonly List<LootSite> Sites = new();
    private readonly Dictionary<(CharacterId Npc, int Item), long> _issued = new();
    private long _tick;

    private const float SiteRadius = 1800f;
    private const float ThreatRadius = 2600f;
    private const int RetryTicks = 90;
    private const int LootScanIntervalTicks = 15;
    private static readonly Lazy<MethodInfo?> HostilityMethod = new(() =>
        ResolveStaticMethod("SlaveShipping", "IsHostileTo", method => method.GetParameters().Length == 3));

    public PostCaptureLootSystem(ModContext context, PopulationData population)
    {
        this._context = context;
        this._population = population;
    }

    public static void RegisterLootSite(Vector3 position, CharacterId captor)
    {
        lock (SiteLock)
        {
            var existing = Sites.FindIndex(s => s.Captor == captor &&
                Vector3.DistanceSquared(s.Position, position) < 250000f);
            if (existing >= 0)
                Sites[existing] = Sites[existing] with { Position = position, Age = 0 };
            else
                Sites.Add(new LootSite(position, captor, 0));
        }
    }

    public void Think(World world, Partition partition)
    {
        _tick++;
        if (_tick % LootScanIntervalTicks != 0)
            return;
        LootSite[] sites;
        lock (SiteLock)
            sites = Sites.ToArray();

        if (sites.Length == 0)
            return;

        var groundItems = ReadMember(world, "GroundItems");
        var allGround = ReadMember(groundItems ?? world, "All") as System.Collections.IEnumerable;
        if (allGround is null)
            return;

        // Index ground items once per scan. Each loot site then visits only nearby
        // spatial cells instead of filtering the complete world item list.
        var items = new List<(int Id, Vector3 Position)>();
        foreach (var ground in allGround)
        {
            if (ground is null) continue;
            var id = ReadMember(ground, "Id");
            var position = ReadMember(ground, "Position");
            if (id is int itemId && position is Vector3 p)
                items.Add((itemId, p));
        }

        var itemIndex = BuildSpatialIndex(items, item => item.Position, SiteRadius);
        Dictionary<GridCell, List<SpatialEntry<(int Slot, CharacterCold Cold, Vector3 Position)>>>? characterIndex = null;
        var aliveSites = new List<LootSite>();
        foreach (var site in sites)
        {
            if (!world.Characters.IsAlive(site.Captor))
                continue;

            var captor = world.Characters.Cold(site.Captor.Slot);
            if (captor is null)
                continue;

            var siteItems = FindSpatialCandidates(itemIndex, site.Position, SiteRadius, SiteRadius);
            if (siteItems.Count == 0)
                continue;

            // Build the living-character snapshot/index only once per Think pass,
            // and only if at least one site has loot worth considering.
            if (characterIndex is null)
            {
                var characters = new List<(int Slot, CharacterCold Cold, Vector3 Position)>();
                for (var slot = 0; slot < world.Characters.HighWater; slot++)
                {
                    if (!world.Characters.Previous[slot].Alive) continue;
                    var cold = world.Characters.Cold(slot);
                    if (cold?.Inventory is null) continue;
                    characters.Add((slot, cold, world.Characters.Previous[slot].Position));
                }

                characterIndex = BuildSpatialIndex(characters, character => character.Position, ThreatRadius);
            }

            var nearby = FindSpatialCandidates(characterIndex, site.Position, ThreatRadius, ThreatRadius);
            // Only factions that Meitou currently considers hostile pause looting.
            // Neutral and allied factions may be nearby without blocking the captor's group.
            var hostileNearby = nearby.Any(n =>
                !Equals(n.Value.Cold.Faction, captor.Faction) &&
                IsCurrentlyHostile(n.Value.Cold.Faction, captor.Faction));
            var groupBusy = nearby.Any(n =>
                Equals(n.Value.Cold.Faction, captor.Faction) && LooksCombatBusy(n.Value.Cold));
            if (hostileNearby || groupBusy)
            {
                aliveSites.Add(site with { Age = site.Age + 1 });
                continue;
            }

            foreach (var candidate in nearby)
            {
                var npc = candidate.Value;
                if (!Equals(npc.Cold.Faction, captor.Faction) || LooksCombatBusy(npc.Cold))
                    continue;

                foreach (var itemEntry in siteItems)
                {
                    var item = itemEntry.Value;
                    var key = (world.Characters.IdOf(npc.Slot), item.Id);
                    if (_issued.TryGetValue(key, out var last) && _tick - last < RetryTicks)
                        continue;

                    if (TryStartNativePickup(world, npc.Slot, item.Id, item.Position))
                    {
                        _issued[key] = _tick;
                        // One assignment per NPC per pass. Native AI handles the walk,
                        // pickup, inventory placement, and its own task arbitration.
                        break;
                    }
                }
            }

            aliveSites.Add(site with { Age = site.Age + 1 });
        }

        lock (SiteLock)
        {
            Sites.Clear();
            Sites.AddRange(aliveSites);
        }

        foreach (var old in _issued.Where(p => _tick - p.Value > RetryTicks * 8).Select(p => p.Key).ToArray())
            _issued.Remove(old);
    }


    private bool IsCurrentlyHostile(object? otherFaction, object? groupFaction)
    {
        if (otherFaction is null || groupFaction is null)
            return false;

        if (!TryGetFactionIndex(otherFaction, out var otherIndex) ||
            !TryGetFactionIndex(groupFaction, out var groupIndex))
            return false;

        try
        {
            // Resolve Meitou's faction relation helper once; keep querying live relations for current diplomacy.
            var helper = HostilityMethod.Value;
            if (helper is null)
                return false;

            var args = new object[] { _population, otherIndex, groupIndex };
            var otherHostileToGroup = helper.Invoke(null, args) is bool a && a;
            args[1] = groupIndex;
            args[2] = otherIndex;
            var groupHostileToOther = helper.Invoke(null, args) is bool b && b;
            return otherHostileToGroup || groupHostileToOther;
        }
        catch
        {
            return false;
        }
    }

    private static bool TryGetFactionIndex(object faction, out int index)
    {
        if (faction is int direct)
        {
            index = direct;
            return true;
        }

        foreach (var name in new[] { "Id", "Index", "Ordinal", "FactionId", "Value" })
        {
            var value = ReadMember(faction, name);
            if (value is int number)
            {
                index = number;
                return true;
            }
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

    private static readonly Lazy<MethodInfo?> NativePickupMethod = new(() =>
        ResolveStaticMethod("LootGoals", "StartPickUp", method =>
        {
            var p = method.GetParameters();
            return p.Length == 4
                && p[0].ParameterType == typeof(World)
                && p[1].ParameterType == typeof(int)
                && p[2].ParameterType == typeof(int)
                && p[3].ParameterType == typeof(Vector3);
        }));

    private static bool TryStartNativePickup(World world, int characterSlot, int groundItemId, Vector3 at)
    {
        try
        {
            var method = NativePickupMethod.Value;
            if (method is null) return false;
            var result = method.Invoke(null, new object[] { world, characterSlot, groundItemId, at });
            return result is bool accepted && accepted;
        }
        catch
        {
            return false;
        }
    }

    private static MethodInfo? ResolveStaticMethod(string typeName, string methodName, Func<MethodInfo, bool> signature)
    {
        const BindingFlags flags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
        foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
        {
            Type[] types;
            try { types = assembly.GetTypes(); }
            catch (ReflectionTypeLoadException ex) { types = ex.Types.Where(t => t is not null).Cast<Type>().ToArray(); }
            catch { continue; }

            var type = types.FirstOrDefault(t => t.Name == typeName);
            var method = type?.GetMethods(flags).FirstOrDefault(m => m.Name == methodName && signature(m));
            if (method is not null) return method;
        }

        return null;
    }

    private readonly record struct GridCell(int X, int Y, int Z);
    private readonly record struct SpatialEntry<T>(int Order, T Value, Vector3 Position);

    private static GridCell ToGridCell(Vector3 position, float cellSize) => new(
        (int)MathF.Floor(position.X / cellSize),
        (int)MathF.Floor(position.Y / cellSize),
        (int)MathF.Floor(position.Z / cellSize));

    private static Dictionary<GridCell, List<SpatialEntry<T>>> BuildSpatialIndex<T>(
        IReadOnlyList<T> values,
        Func<T, Vector3> getPosition,
        float cellSize)
    {
        var index = new Dictionary<GridCell, List<SpatialEntry<T>>>();
        for (var i = 0; i < values.Count; i++)
        {
            var value = values[i];
            var position = getPosition(value);
            var cell = ToGridCell(position, cellSize);
            if (!index.TryGetValue(cell, out var bucket))
            {
                bucket = new List<SpatialEntry<T>>();
                index.Add(cell, bucket);
            }
            bucket.Add(new SpatialEntry<T>(i, value, position));
        }
        return index;
    }

    private static List<SpatialEntry<T>> FindSpatialCandidates<T>(
        Dictionary<GridCell, List<SpatialEntry<T>>> index,
        Vector3 center,
        float cellSize,
        float radius)
    {
        var centerCell = ToGridCell(center, cellSize);
        var candidates = new List<SpatialEntry<T>>();
        for (var x = -1; x <= 1; x++)
        for (var y = -1; y <= 1; y++)
        for (var z = -1; z <= 1; z++)
        {
            var cell = new GridCell(centerCell.X + x, centerCell.Y + y, centerCell.Z + z);
            if (index.TryGetValue(cell, out var bucket))
                candidates.AddRange(bucket);
        }

        // Preserve the original world enumeration / character-slot order. That
        // keeps NPC target selection deterministic relative to the previous code.
        candidates.Sort((a, b) => a.Order.CompareTo(b.Order));
        var radiusSquared = radius * radius;
        candidates.RemoveAll(candidate => Vector3.DistanceSquared(candidate.Position, center) > radiusSquared);
        return candidates;
    }

    private static object? ReadMember(object? instance, string name)
    {
        if (instance is null) return null;
        try
        {
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            var type = instance.GetType();
            var property = type.GetProperty(name, flags);
            if (property is not null && property.GetIndexParameters().Length == 0)
                return property.GetValue(instance);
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

