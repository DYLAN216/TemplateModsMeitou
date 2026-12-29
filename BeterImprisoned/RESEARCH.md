# BeterImprisoned research

## Scope

BeterImprisoned is a native Meitou code mod. It does not depend on KenshiLua, RE_Kenshi or BepInEx, and does not reuse the previous confiscation mod or PR #1.

The intended behavior is to preserve the captive's backpack and all backpack contents, then place the backpack in the correct destination after a real capture or imprisonment. Weapons and armour remain under vanilla behavior.

## Original mod behavior reference

The supplied original Lua mod registered these capture-related callbacks:

- `Character::setChainedMode`
- `Character::changeSlaveOwner`
- `Character::setPrisonMode`

It queued the callback information and performed inventory changes later from `GameWorld::charsUpdate`, rather than mutating inventories in the event callback. This is documented from inspection of the supplied ZIP in the migration notes.

These Lua event names are not assumed to be public C# API names. The native implementation must use Meitou's verified observer/system contracts.

## Verified Meitou observer API

Source reviewed in `VlcekM/MeitouClient`:

- `IHeldStateObserver` is a public observer interface in `Meitou.Simulation.Locks` and extends `ITickSystem`.
- Meitou registers a system against every observer interface it implements.
- `HeldStateChanged(World, in HeldStateChange)` is delivered serially after the slow world.
- `HeldStateChange` provides tick, character, before/after `HeldState`, fixture id, `HeldCause`, and actor.
- Observer callbacks are read-only. They may read the world and update their own state, but must not mutate characters or other world state.
- Therefore, the observer records the transition and defers inventory changes to the next `Inputs` phase.
- A transition into `HeldState.Imprisoned` has `HeldCause.Other` in the current engine contract; that cause alone does not distinguish voluntary cage entry from capture.
- Release causes include `Released`, `Bought`, `Lifted`, `GotOut`, and `Bailed`.

## Detection implementation

The system uses three complementary signals:

1. `World.Fixtures.CagingsOf(world.Tick)` after `StandardParts.Ai`, when a carrier or newly started sentence/slave state validates the event.
2. `IHeldStateObserver` for transitions into `HeldState.Imprisoned`. The observer queues the notice and the system processes it during `Inputs`, never inside the read-only callback.
3. A serial snapshot of `CharacterCold.SlaveState` to detect transitions into slave state when enslavement happens without a caging event.

A held-state transition alone is not enough to confiscate because voluntary cage entry is also reported as `HeldCause.Other`. The queued observer path requires independent evidence: a positive sentence length or slave state 1. This avoids treating an ordinary voluntary cage entry as capture.

The caging path and held-observer path share a per-tick/character de-duplication set so the same capture is not processed twice. Release transitions are observed for diagnostics but do not trigger confiscation.

## Destination policy

- Prison sentence: use a container in the cage's placed building.
- Slavery in a city, camp, or mine: use a container in the cage's placed building.
- Slavery in the open, or where no valid local container exists: use the slave master's squad leader inventory.
- If a carrier is recorded and the slave-owner route is unavailable, use the carrier inventory as fallback.
- If no valid destination can be resolved, leave the backpack equipped.
- Preserve the backpack as the same item instance with its contents intact.
- Do not manage weapons or armour; vanilla behavior owns those.

The current nearest-container choice inside the cage's building is still a heuristic and requires in-game verification. Do not claim it always selects the correct prison storage until tested.

## Inventory API findings

- `InventoryCommands.MoveUnits(Inventory owner, ItemInstance item, int count, Inventory into)` moves an item to a destination inventory's main grid.
- Passing count 0 attempts to move the whole item.
- If the destination rejects the item, the engine restores it to its original source inventory. This is the rollback path.
- The implementation moves the backpack item itself, not its contents individually.

## Template and project constraints

- Keep the official template layout, `meitou.json`, project references, `IMod` entry, `ModContext.AddSystem` registration, solution, tests and CI packaging.
- Do not modify the `engine` submodule.
- Do not push to `beta`, `main` or `release`.
- Keep work on `feature/beter-imprisoned-clean`; PR #1 remains untouched.
- Supported Meitou versions start at v0.43.0 (`gameVersion: >=0.43.0`). The compatibility floor check must validate the oldest released version admitted by that range; versions before v0.43.0 are intentionally out of scope.
- Build and RefCheck must pass before the new DLL is treated as installable.
- In-game verification remains required for capture variants, destination selection, voluntary cage entry, release, escape, recapture and full destinations.


## Prison escape and restoration

- The Meitou engine `HeldCause.GotOut` means a character left an unlocked cage by itself; when the cage belongs to another faction, this is the prison-escape path.
- `HeldCause.Released` and `HeldCause.Bailed` remain legitimate release causes and are not treated as forfeiture.
- `PrisonerRestorationSystem.HeldStateChanged` is read-only: it queues the escaping `CharacterId`. The serial `Inputs` phase resolves its existing `LastingId` and changes each matching confiscated `ItemInstance` tag from the bare owner hex value to `escaped:<owner-hex>`.
- The escaped marker is stored on the item, not in transient system memory. Restoration ignores it, including after the sentence/bounty later expires or the system is recreated after save/load.
- The implementation currently marks items found in loaded fixture containers, which is the same source inventory set scanned by the existing restoration system. In-game tests must verify the escape event and persistence behavior on the target Meitou build.


## Review follow-up: shackles, logging and package contents

- Prisoner shackles are identified with Meitou's public `LockSystem.IsShackles(ItemInstance)` helper. The engine implementation checks the item's lock state, so the result does not depend on translated display text and also covers the alternate Hive shackle record.
- Removed the periodic `Player poll` heartbeat and informational `CaptureDebug` messages from capture observation and processing. Error-level diagnostics remain, with a stable `[Capture]` prefix.
- Both beta and release package workflows remove all top-level publish outputs except `BeterImprisoned.dll`, optional `BeterImprisoned.pdb`, `BeterImprisoned.mod`, and `meitou.json`. The reusable release packer can additionally copy mod-owned `items/` and imported model assets, but this repository contains neither directory. The approximately 100 MB of runtime dependencies is therefore not included in the generated mod ZIP; the game supplies its own assemblies.
- The full-container restoration scan is intentionally unchanged in this patch; performance optimization is deferred to a separate task as requested.


## Bail restoration correction

- Paying bail is a valid restoration path even though the sentence has not been served. The previous implementation logged `HeldCause.Bailed` but then incorrectly required `FixtureRegistry.SentenceServed`, leaving confiscated items in containers.
- Bail eligibility is now queued from both the held-state callback and the cleared-crime event (deduplicated by character identity), then persisted on each confiscated item with a `bailed:<owner-hex>` tag during serial `Inputs`.
- The restoration scan recognizes that durable marker and bypasses only the sentence-served predicate for bailed characters. Escaped markers remain excluded. Partially restored items retain their bail marker for retry after save/load or when inventory space becomes available.
- CI and an in-game bail/save-load test are required before treating the correction as verified.


## Recapture restoration correction

- A transition from any non-imprisoned held state into `HeldState.Imprisoned` is recorded by `PrisonerRestorationSystem` as a recapture signal. The observer remains read-only; it queues the character identity for the serial `Inputs` phase.
- During `Inputs`, the system resolves the character's `LastingId` and changes only that owner's stored item tags from `escaped:<owner-hex>` back to the ordinary `<owner-hex>` marker.
- This does not immediately return items. The normal restoration gate still requires the character to be out of prison and `FixtureRegistry.SentenceServed` to confirm completion of the new sentence. Bail restoration remains an independent valid path.
- If the character escapes again, the next `GotOut` transition marks the currently stored owner-tagged items as escaped again. Items remain durable in containers throughout the cycle.
- Required in-game regression: capture and confiscate; escape; verify no return; get recaptured with an empty inventory; serve the new sentence; verify the original stored items return. Also recheck bail, ordinary sentence completion, and save/load while escaped and after recapture.


## Performance pass: bounded polling intervals

- Prison restoration no longer traverses every fixture and container on every simulation tick. Observer events for escape, recapture, and bail still trigger an immediate scan in the serial Inputs phase; otherwise the durable-tag recovery and inventory-space retry scan runs every 30 Inputs ticks.
- Slave-state detection still polls all live character slots, but does so every 10 SlowWorld ticks instead of every tick. The state transition is persistent and is detected on the next poll; prison capture remains event-driven through IHeldStateObserver.
- Opportunistic post-capture looting now scans ground items, nearby characters, and threat conditions every 15 Think ticks rather than every tick. Native pickup task execution remains owned by Meitou.
- These are bounded polling reductions, not a full event-driven rewrite. They intentionally retain periodic recovery for save/load safety and delayed inventory retries. Validate capture-to-confiscation latency, recapture restoration, bail restoration, slave detection, and NPC looting in-game.
- The 0.1.3 install artifact was 53,738 bytes compressed (109,730 bytes uncompressed across DLL, PDB, .mod, and manifest). It contains no bundled Meitou runtime dependencies. The PDB is optional debugging metadata and is retained; removing it would save little and reduce diagnostics. The large engine/runtime dependency set is already excluded by the package allowlist, so there is no meaningful dependency-weight reduction left to make without sacrificing useful symbols or functionality.

## Post-arrest guard loot deposit

- Meitou v0.56.0 performs native weapon stripping in `CaptiveSystem.StripWeapons` during arrest goal 204, before the guard lifts the captive. The items are moved from the captive's `hip`/`back` sections into the guard's inventory, their section becomes `main`, and their `StolenMark` identifies the robbed captive.
- The arrest flow then lifts the captive and calls `FixtureRegistry.Imprison` in `ArrestSystem.LockUp`. The held-state observer receives the transition into `HeldState.Imprisoned` with the guard in `HeldStateChange.By`; this is the correct post-carry/post-put-down trigger. `CarrySystem.BeginPickUp` is deliberately not modified.
- Meitou has native goal 184 (`PutLootInStorage`, “Ditching loot”). Its storage finder and deposit path live in `TownDutySystem.StashStore`, `StoreFor`, `TakesLoot`, and `StashHere`. However, that goal only runs when the NPC's AI package weighs it; the mod cannot assume every prison guard has it.
- The mod's post-arrest system therefore queues the guard/prisoner pair from the held-state observer and runs all mutations in serial `Inputs`. It selects only guard-inventory items whose public `ItemInstance.Owner` matches the imprisoned character, tags them with the mod's durable prisoner id for the existing restoration system, then sends the guard to a nearby usable fixture container.
- Container acceptance is delegated to Meitou's native `TownDutySystem.TakesLoot(Fixture, ItemInstance)` through a cached reflection lookup. The selection also checks `FixtureRegistry.CanUse`, `World.StorageRank(..., StorageUse.Put, item.Record)`, and the native acceptance/capacity test. Cages are explicitly excluded.
- The guard walks using Meitou's `TaskStart.Walk` path and a generic human movement row. Items are removed from the guard only after reaching the selected container; insertion failure rolls back to the guard inventory. If no container is usable or has capacity, items remain with the guard and the system retries. Items from other prisoners or other sources are not selected.
- Capture, bail, escape and recapture transitions rebuild pending requests for any NPC carrier currently holding the prisoner's tagged items. Items receive the existing `bailed:` or `escaped:` durable prefix before leaving the carrier, and recapture clears only the escape prefix. This also covers a save/load or a hand-off to another NPC before the release event.
- A low-frequency recovery scan detects guards still carrying this mod's tagged prisoner items, so a save/load does not permanently lose the pending deposit request.
- This implementation is source-verified against Meitou v0.56.0 but is not yet gameplay-verified. Required tests: one guard/one prisoner with multiple weapons; two prisoners handled by different guards; a nearby full/incompatible container plus a second valid container; no valid nearby storage (items must remain on guard); bail and sentence completion (items must return through the existing restoration system); save/load while the guard is walking to storage.
