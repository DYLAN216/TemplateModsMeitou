# BeterImprisoned research

## Scope

This branch is a clean implementation of BeterImprisoned. It does not reuse the previous confiscation mod or PR #1.

The intended behavior is to preserve the captive's backpack and all backpack contents, then place the backpack in the correct destination after a real capture or imprisonment. Weapons and armour remain under vanilla behavior.

## Verified Meitou API facts

Source reviewed in `VlcekM/MeitouClient`:

- `CharacterCold.InSomething` is the held state: `None`, `Bed`, or `Imprisoned`.
- `CharacterCold.InWhat` is the fixture id when known. It can be null for a loaded prisoner whose cage has not been mapped.
- `CharacterCold.IsImprisoned` is derived from `InSomething == HeldState.Imprisoned`.
- `CharacterCold.SlaveState`: 0 free, 1 slave, 2 escaped slave, 3 ex-slave.
- `CharacterCold.SlaveOwner` is the owning faction id; `SlaveOwnerCharacter` is the owning character when known.
- `IHeldStateObserver.HeldStateChanged(World, in HeldStateChange)` reports transitions serially after the slow world.
- `HeldStateChange` contains tick, character, before/after held states, fixture id, cause and actor.
- Named release causes include `Released`, `Bought`, `Lifted`, `GotOut`, and `Bailed`. Entry into a cage is not given a dedicated capture cause; it is generally `HeldCause.Other`.
- Observer callbacks are explicitly read-only: they may read the world and update their own hashed state, but must not mutate characters or other world state. Mutations must be queued and applied in a permitted serial phase such as `Inputs`.
- `ModContext.AddSystem` registers an `ITickSystem` at a `SystemAnchor`.

## Detection design

A held-state transition to `HeldState.Imprisoned` is the primary signal that a character has entered a cage or restraint. It is not sufficient by itself to infer slavery: `SlaveState` is a separate state machine.

The implementation must:
1. Observe the transition from a non-imprisoned state to `Imprisoned`.
2. Record the character id and fixture id from the observer without mutating the world there.
3. In a later serial phase, resolve the character again and validate that it is still imprisoned.
4. Classify the event using live state and fixture data, not faction-name strings.
5. Avoid treating a voluntary equipment change as capture. Equipping prisoner shackles alone is not a held-state transition.
6. Avoid retriggering on release, escape, or later state changes that do not represent a fresh transition into imprisonment.
7. Handle loaded prisoners whose fixture id is unknown without guessing a destination.

## Destination policy

- Prison sentence: use the prison building's appropriate container.
- Slavery in a city, camp, or mine: use the appropriate holding building or cage destination.
- Slavery in the open, or where no valid container exists: use the owner/captor inventory.
- If no valid destination can be resolved, leave the backpack equipped.
- Preserve the backpack as an item with its contents intact. Do not flatten its contents into a container.
- Do not manage weapons or armour; vanilla behavior owns those.

## Transaction requirements

No transfer implementation is approved yet. Before writing it, inspect the current engine's public inventory APIs and prove:
- how an item is removed from an inventory and inserted into another;
- whether backpack contents remain attached to the same item instance;
- how capacity and ownership are validated;
- how a failed insertion can be rolled back without losing or duplicating the item;
- which serial phase permits the operation.

The transfer must be atomic from the mod's perspective. If the destination cannot accept the backpack, rollback and leave it equipped.

## Open research questions

- Identify the public, version-compatible inventory transfer API and its exact failure semantics.
- Identify how to resolve a prison building container versus a slave holding cage from fixture and town data.
- Determine how Meitou distinguishes sentenced prisoners from kidnapped captives in live state.
- Verify whether a captured NPC's backpack can be transferred to the owning character while preserving the original `ItemInstance`.
- Establish the oldest compatible Meitou API floor using the repository's RefCheck workflow before setting the manifest floor.

## Validation matrix

| Scenario | Expected result |
| --- | --- |
| Player character captured and caged | Backpack preserved and routed to the valid destination |
| NPC captured and caged | Same behavior as player character |
| NPC voluntarily equips shackles | No transfer |
| Character escapes or is released | No new transfer |
| Character is recaptured after escape | One new transfer |
| Prisoner has no mapped fixture | No guessed destination; backpack stays equipped |
| Destination inventory is full or invalid | Rollback; backpack stays equipped |
| Backpack contains items | Backpack and contents remain intact |
| Weapons or armour are stripped by vanilla | Mod does not interfere |


## Inventory API findings

Further source inspection of `Meitou.Simulation.Items.InventoryCommands` found public transfer operations:

- `InventoryCommands.MoveUnits(Inventory owner, ItemInstance item, int count, Inventory into)` moves an item to a destination inventory's main grid. Passing a count of 0 or a count at least the stack quantity attempts to move the whole item.
- For a whole-item move, the method removes the item from the source, clears its death marker, and calls the destination's `Add`. If the destination rejects it, the method restores the original death marker and reinserts the item at its prior source index when it still has quantity. This is the engine's built-in rollback path.
- `InventoryCommands.Transfer(...)` moves a token-identified item between a source inventory and a destination inventory/section. It validates the token, section, capacity, and equipment rules. When the source and destination holders differ, it removes the same `ItemInstance` from the source and adds that instance to the destination. It explicitly preserves a backpack and its contents when moving the backpack as an item; it refuses putting a non-empty backpack inside another backpack's contents.
- `InventoryCommands.HasRoomFor` is a dry-run for character inventory placement, not a replacement for the actual transfer result.

Implication: prefer the engine's `MoveUnits` for a whole backpack from the captive's root inventory into a resolved destination inventory. Check that the backpack item is actually held by the root inventory (not nested in its own contents), then treat a return value of 1 as success and 0 as failure. Do not manually detach or reconstruct the backpack. This API gives an explicit rollback path if the destination rejects the item.

Still unresolved: the public API for finding the correct building/container inventory for each imprisonment kind, and the exact distinction between sentenced prison custody and slave/kidnap custody. Those must be proven before implementing destination routing.

## Fixture destination data

- `World.Fixtures.Find(id)` resolves a registered fixture by id.
- A `Fixture` exposes its `Building`, `Kind`, `Owner`, and `Contents`; `Contents` is the fixture's own `Inventory` and is null for fixtures without an inventory.
- `FixtureRegistry.OfBuilding(buildingInstance)` returns fixtures belonging to a placed building.
- `FixtureRegistry.Containers` / `ContainersIn(TownArea)` expose registered containers for broader searches.
- The held-state event's fixture id can therefore lead to the containing fixture when it is still registered, but a held character may have a null/unknown fixture id after loading. A fallback search must use verified town/building relationships and must not select an arbitrary nearby container.

The exact policy mapping from prison sentence / slave custody to a specific building's container remains open. The mere presence of `Fixture.Contents` does not establish that the fixture is the correct destination.

## Confirmed capture event source

The engine exposes a stronger event source than a generic held-state observer:

- `World.Fixtures.CagingsOf(world.Tick)` returns the caging events recorded in the current tick.
- Each `Imprisonment` carries `Carrier`, `Captive`, and the exact `Cage` fixture.
- The engine records the event in `NoteCaging` for both `Imprison` and `GetIn`. A self-entry uses no carrier and does not set a new sentence. A capture can have a carrier, or may be system-driven and create a new sentence.
- The system is registered after `StandardParts.Ai`, so it can inspect the current tick's cage events after the standard capture and AI systems have run.
- The implementation therefore accepts a cage event when it has a carrier or the captive's sentence starts in the current game hour. This excludes a normal voluntary `GetIn` event, which has neither signal.

The exact engine call sites were checked:
- `ArrestSystem` passes the arresting guard as carrier.
- `TownDutySystem` passes the duty member as carrier.
- `ArrestSystem.Bounties` can make a system-driven put-in with no carrier; it sets a sentence when a booked bounty exists.
- `FixtureRegistry.GetIn` is the self-entry path and leaves the sentence unchanged.

## Initial implementation behavior

The first implementation is intentionally narrow:
- It only processes the exact caging events for the current tick.
- It finds the captive's worn backpack in the root inventory and moves the existing item instance, not its contents individually.
- It searches the cage's own placed building for registered container fixtures and selects the closest one with a live inventory.
- If no building container exists and the captive is a slave, it resolves the recorded owning squad leader through `SlaveMaster`, then attempts the transfer to that inventory.
- If no destination exists or the engine rejects the move, the backpack remains equipped through the engine's rollback behavior.

Open verification remains: whether the closest container is the intended storage in every police station / slave holding building, and whether the oldest API floor contains all public members used by the implementation. This must be checked by CI/RefCheck and in-game scenarios before calling the behavior complete.

## API floor check

The implementation's public API members were checked against the upstream `v0.23.0` source:
- `FixtureRegistry.CagingsOf` and `Imprisonment` exist.
- `InventoryCommands.MoveUnits` exists with the whole-item transfer overload.
- `SystemAnchor.AfterPart` and `StandardParts.Ai` exist.
- `FixtureRegistry.OfBuilding`, `FixtureKind.Container`, and the fixture inventory are available.
- `CharacterCold.SlaveMaster` and the squad registry's public `Find` are available.

The newer `CharacterCold.SlaveOwnerCharacter` property is not present at this floor, so the implementation deliberately uses the owning squad's leader instead. This avoids raising the compatibility floor solely for a more direct owner-character lookup. RefCheck and CI remain the final authority.

## Open-field enslavement detection

A caging-only trigger would miss a slave transition that occurs without entering a cage. The implementation now also snapshots `CharacterCold.SlaveState` at the start of each tick and detects transitions into state 1 during the serial tick. This is independent of equipment changes, so voluntarily equipping shackles does not trigger it. Transitions out of state 1 do not trigger; a later recapture into state 1 can trigger again.

For an open-field slave with no local fixture/container, the fallback order is:
1. the leader of `SlaveMaster`'s squad;
2. the actual carrier recorded by the caging event, when one exists;
3. otherwise leave the backpack equipped.

The state snapshot is keyed by slot plus `CharacterId`, so a reused character slot cannot inherit a previous occupant's slave-state history.
