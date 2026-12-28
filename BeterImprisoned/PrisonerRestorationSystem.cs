using Meitou.Modding;
using Meitou.Simulation;
using Meitou.Simulation.Crime;
using Meitou.Simulation.Bodies;
using Meitou.Simulation.Items;
using Meitou.Simulation.Locks;
using Meitou.Simulation.Population;
using System.Globalization;

namespace ConfiscateBackpackOnCaptureMeitou;

/// <summary>
/// Returns prison-confiscated items to their original character after the
/// character is no longer imprisoned and Meitou reports the sentence served.
/// The ownership mark is stored on each ItemInstance, so it survives saves,
/// streaming and recreation of this system.
/// </summary>
internal sealed class PrisonerRestorationSystem : ITickSystem, IHeldStateObserver, ICrimeObserver
{
    private readonly ModContext _context;
    private readonly PopulationData _population;
    private readonly string _modId;
    private readonly HashSet<CharacterId> _pendingPrisonEscapes = [];
    private readonly HashSet<CharacterId> _pendingPrisonRecaptures = [];
    private readonly HashSet<CharacterId> _pendingBailRestorations = [];
    private const int RestorationScanIntervalTicks = 30;
    private int _ticksSinceRestorationScan;
    private const string EscapedTagPrefix = "escaped:";
    private const string BailedTagPrefix = "bailed:";

    public PrisonerRestorationSystem(ModContext context, PopulationData population)
    {
        this._context = context;
        this._population = population;
        _modId = context.Id;
    }

    public void HeldStateChanged(World world, in HeldStateChange change)
    {
        // A new transition into imprisonment reactivates confiscated items from
        // earlier escapes. Queue the identity here and rewrite durable item tags
        // later in the serial Inputs phase.
        if (change.After == HeldState.Imprisoned && change.Before != HeldState.Imprisoned)
        {
            _pendingPrisonRecaptures.Add(change.Character);
            _context.Log($"[Restoration] Prison recapture detected for {change.Character}; previously escaped items are eligible after the new sentence.");
            return;
        }

        if (change.Before != HeldState.Imprisoned || change.After != HeldState.None)
            return;

        // GotOut is Meitou's explicit self-escape cause. Queue only the character
        // identity here; persistent item tags are changed later in the serial Inputs phase.
        if (change.Cause == HeldCause.GotOut)
        {
            _pendingPrisonEscapes.Add(change.Character);
            _context.Log($"[Restoration] Prison escape detected for {change.Character}; confiscated items will remain forfeited.");
            return;
        }

        if (change.Cause == HeldCause.Bailed)
        {
            // Bail is a legitimate restoration path even though the sentence
            // has not elapsed. Persist that eligibility on the confiscated items
            // during the next serial Inputs phase.
            _pendingBailRestorations.Add(change.Character);
            _context.Log($"[Restoration] Bail detected for {change.Character}; confiscated items will be returned.");
            return;
        }

        if (change.Cause != HeldCause.Released)
            return;

        if (!world.Characters.IsAlive(change.Character))
            return;

        var captive = world.Characters.Cold(change.Character.Slot);
        if (captive is null)
            return;

        var served = FixtureRegistry.SentenceServed(captive, world.GameHours);
        _context.Log(
            $"[Restoration] Prisoner released: {captive.Name}; cause={change.Cause}; " +
            $"sentenceServed={served}; by={change.By}.");
    }

    public void CrimeNoted(World world, in CrimeEvent crime)
    {
        if (crime.Kind != CrimeEventKind.Cleared)
            return;

        if (crime.EndReason == CrimeEndReason.SentenceServed)
        {
            _context.Log($"[Restoration] Meitou confirmed sentence completion for {crime.Culprit}.");
        }
        else if (crime.EndReason == CrimeEndReason.Bailed)
        {
            // The crime event is a second signal for bail. HashSet deduplicates
            // it with HeldCause.Bailed if both observer callbacks are delivered.
            _pendingBailRestorations.Add(crime.Culprit);
            _context.Log($"[Restoration] Meitou confirmed bail for {crime.Culprit}; restoration queued.");
        }
    }

    /// <summary>
    /// The tagged items themselves are the durable queue. Scanning them also
    /// recovers a release that happened immediately before a save or reload.
    /// </summary>
    public void Inputs(World world, IReadOnlyList<SimCommand> commands)
    {
        // Durable item tags recover after save/load, but a full fixture/container
        // walk every simulation tick is unnecessary. Process observer signals
        // immediately; otherwise run a periodic recovery and retry scan.
        var hasPendingEvents = _pendingPrisonEscapes.Count > 0
            || _pendingPrisonRecaptures.Count > 0
            || _pendingBailRestorations.Count > 0;
        if (!hasPendingEvents && ++_ticksSinceRestorationScan < RestorationScanIntervalTicks)
            return;

        _ticksSinceRestorationScan = 0;
        // Convert the ordinary owner tag into a durable forfeiture marker before
        // evaluating sentence completion. ItemInstance tags survive save/load.
        var escapedOwnerTags = new HashSet<string>(StringComparer.Ordinal);
        foreach (var escapedCharacter in _pendingPrisonEscapes)
        {
            if (!world.Characters.IsAlive(escapedCharacter))
                continue;

            escapedOwnerTags.Add(world.LastingIds.GetOrGive(escapedCharacter).ToString());
        }
        _pendingPrisonEscapes.Clear();

        // A recapture reverses the forfeiture state for that character's stored
        // items. The ordinary owner tag is restored, but the sentence predicate
        // below still prevents delivery until the new sentence is served.
        var recapturedOwnerTags = new HashSet<string>(StringComparer.Ordinal);
        foreach (var recapturedCharacter in _pendingPrisonRecaptures)
        {
            if (!world.Characters.IsAlive(recapturedCharacter))
                continue;

            recapturedOwnerTags.Add(world.LastingIds.GetOrGive(recapturedCharacter).ToString());
        }
        _pendingPrisonRecaptures.Clear();

        var bailedOwnerTags = new HashSet<string>(StringComparer.Ordinal);
        foreach (var bailedCharacter in _pendingBailRestorations)
        {
            if (!world.Characters.IsAlive(bailedCharacter))
                continue;

            bailedOwnerTags.Add(world.LastingIds.GetOrGive(bailedCharacter).ToString());
        }
        _pendingBailRestorations.Clear();

        var taggedByOwner = new Dictionary<string, List<(Inventory Source, ItemInstance Item)>>();

        foreach (var fixture in world.Fixtures.All)
        {
            if (fixture.Kind != FixtureKind.Container || fixture.Contents is not { } contents)
                continue;

            foreach (var item in contents.All())
            {
                var ownerTag = item.TagOf(_modId);
                if (string.IsNullOrWhiteSpace(ownerTag))
                    continue;

                // Escaped items stay excluded until the same character is
                // captured again. Recapture removes only the escape prefix;
                // restoration still waits for the new sentence to be served.
                if (ownerTag.StartsWith(EscapedTagPrefix, StringComparison.Ordinal))
                {
                    var escapedOwnerTag = ownerTag[EscapedTagPrefix.Length..];
                    if (!recapturedOwnerTags.Contains(escapedOwnerTag))
                        continue;

                    ownerTag = escapedOwnerTag;
                    item.SetTag(_modId, ownerTag);
                }

                if (ownerTag.StartsWith(BailedTagPrefix, StringComparison.Ordinal))
                {
                    ownerTag = ownerTag[BailedTagPrefix.Length..];
                    bailedOwnerTags.Add(ownerTag);
                }
                else if (escapedOwnerTags.Contains(ownerTag))
                {
                    item.SetTag(_modId, EscapedTagPrefix + ownerTag);
                    continue;
                }
                else if (bailedOwnerTags.Contains(ownerTag))
                {
                    // Persist bail eligibility on the item so it survives a
                    // save/load before the character's inventory has room.
                    item.SetTag(_modId, BailedTagPrefix + ownerTag);
                }

                if (!taggedByOwner.TryGetValue(ownerTag, out var items))
                    taggedByOwner.Add(ownerTag, items = []);

                items.Add((contents, item));
            }
        }

        foreach (var (ownerTag, items) in taggedByOwner)
        {
            if (!ulong.TryParse(ownerTag, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var value))
            {
                _context.LogError($"[Restoration] Invalid prisoner lasting id on confiscated item: '{ownerTag}'.");
                continue;
            }

            var lastingId = new LastingId(value);
            var characterId = world.LastingIds.Find(lastingId);
            if (characterId.IsNone || !world.Characters.IsAlive(characterId))
                continue;

            var captive = world.Characters.Cold(characterId.Slot);
            if (captive is null || captive.Inventory is not { } destination || captive.IsImprisoned
                || Meitou.Simulation.Factions.SquadRegistry.IsAnimal(captive))
                continue;

            // This is Meitou's own sentence predicate. It excludes kidnapped
            // characters and slaves and uses SentenceStart + SentenceLength
            // against the world's game-hour clock.
            if (!bailedOwnerTags.Contains(ownerTag)
                && !FixtureRegistry.SentenceServed(captive, world.GameHours))
                continue;

            var restored = 0;
            var failed = 0;
            var equipmentChanged = false;

            foreach (var (source, item) in items)
            {
                // Prosthetics use Meitou's limb surgery path, not ordinary
                // equipment slots. Remove them temporarily because Fit owns the
                // transfer into the character's medical/limb state.
                if (IsLimbItem(item))
                {
                    if (!source.Remove(item))
                        continue;

                    item.SetTag(_modId, string.Empty);
                    if (TryFitLimb(world, characterId, item))
                    {
                        restored++;
                        equipmentChanged = true;
                        continue;
                    }

                    // If it cannot be fitted, keep it as a normal inventory item.
                    // The item is already untagged. Keep it that way while adding it so
                    // Inventory.Add can merge it with ordinary stacks without a destination scan.
                    bool limbStored = false;
                    try
                    {
                        limbStored = destination.Add(item, false);
                    }
                    catch (Exception ex)
                    {
                        _context.LogError(
                            $"[Restoration] Prosthetic fallback threw for '{item.Name}' -> {captive.Name}: {ex.GetBaseException().Message}");
                    }

                    if (limbStored)
                    {
                        ClearOwnerTag(destination, ownerTag);
                        restored++;
                    }
                    else
                    {
                        // Preserve the tagged prosthetic in its original chest
                        // so the next pass can retry without losing the item.
                        try
                        {
                            item.SetTag(_modId, ownerTag);
                            if (!source.Add(item, false))
                                _context.LogError($"[Restoration] Could not roll back prosthetic '{item.Name}' to its source container.");
                        }
                        catch (Exception ex)
                        {
                            _context.LogError(
                                $"[Restoration] Could not roll back prosthetic '{item.Name}': {ex.GetBaseException().Message}");
                        }
                        failed++;
                    }
                    continue;
                }

                // MoveInto is Meitou's native character-transfer routine. It
                // tries the item's equipment slot first (weapons: back, then hip;
                // armour/clothing: their matching slot), then the main grid.
                // Crucially, the item must still belong to 'source' when called.
                var quantityBefore = item.Quantity;
                var originalOwnerTag = item.TagOf(_modId);
                int moved;
                bool equipped = false;

                // MoveInto splits stacks with ItemInstance.WithQuantity(), which copies
                // Tags. Remove only this mod's tag before the transfer: moved units then
                // arrive untagged and can merge with ordinary destination stacks.
                // If any units remain in the source inventory, restore their durable tag.
                item.SetTag(_modId, string.Empty);
                try
                {
                    moved = InventoryCommands.MoveInto(
                        source, item, 0, destination, bagFirst: false,
                        out equipped, captive);
                }
                catch (Exception ex)
                {
                    _context.LogError(
                        $"[Restoration] Transfer threw for '{item.Name}' -> {captive.Name}: {ex.GetBaseException().Message}");
                    moved = 0;
                }
                finally
                {
                    if (source.Items.Contains(item))
                        item.SetTag(_modId, originalOwnerTag);
                }

                if (moved > 0)
                {
                    restored++;
                    equipmentChanged |= equipped;
                }

                if (moved < quantityBefore)
                {
                    failed++;
                    _context.Log(
                        $"[Restoration] {quantityBefore - moved} unit(s) of '{item.Name}' remain stored; retrying when inventory space is available.");
                }
            }

            if (equipmentChanged)
                CharacterRefresh.Refresh(_population, captive, CharacterRefreshKind.Equipment);

            // A failed/partial item remains tagged in a container and is picked
            // up again next tick. Successfully restored items have their tag
            // cleared and therefore cannot be duplicated by another scan.
            if (restored > 0)
                _context.Log($"[Restoration] Returned {restored} confiscated item(s) to {captive.Name}.");

            if (failed > 0)
                _context.Log($"[Restoration] {failed} item(s) still need room in {captive.Name}'s inventory; retrying.");
        }
    }

    private static bool IsLimbItem(ItemInstance item)
    {
        var section = item.Section ?? string.Empty;
        return InventoryCommands.IsLimbSection(section)
            || item.Type == Meitou.Data.Fcs.FcsRecordType.LimbReplacement
            || string.Equals(item.Type.ToString(), "Limb", StringComparison.OrdinalIgnoreCase);
    }

    private bool TryFitLimb(World world, CharacterId owner, ItemInstance item)
    {
        try
        {
            return Meitou.Simulation.Bodies.LimbSurgery.Fit(world, _population, owner, item);
        }
        catch (Exception ex)
        {
            _context.LogError($"[Restoration] Could not refit prosthetic '{item.Name}': {ex.GetBaseException().Message}");
            return false;
        }
    }

    public void SlowWorld(World world) { }
    public void Schedule(World world) { }
    public void Think(World world, Partition partition) { }
    public void Move(World world, Partition partition) { }
    public void BeforeAct(World world, Partition partition) { }
    public void Act(World world, Partition partition) { }
    public void Apply(World world, ref Effect effect) { }
}