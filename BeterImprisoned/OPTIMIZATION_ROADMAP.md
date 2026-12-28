# Better Imprisonment — Optimization Roadmap

Branch: `perf/restoration-scan-throttle`
Tracking PR: https://github.com/DYLAN216/TemplateModsMeitou/pull/12
Baseline engine checked: Meitou v0.56.0
Rule: preserve gameplay behavior already validated in-game. Do not merge or publish without explicit approval.

## Status

- [x] Stage 0 — Audit current branch and verify the relevant Meitou v0.56.0 APIs.
- [x] Stage 1 — Cache reflection entry points; CI passed on commit `6715e7c` (gameplay validation remains pending).
- [x] Stage 2 — Reduce repeated NPC-looting scans without changing target choice, threat rules, or native pickup behavior (implementation committed; CI passed on PR head `b2d5b86`; in-game validation pending).
- [ ] Stage 3 — Optimize prisoner-restoration indexing while preserving durable item tags, save/load recovery, and retry behavior.
- [ ] Stage 4 — Investigate native slavery/owner-change observers; retain polling as fallback until coverage is proven.
- [ ] Stage 5 — Add low-overhead measurements and complete the performance/gameplay regression matrix.

## Stage 0 — Audit and API verification

Completed.

Verified the current PR head and inspected the actual v0.56.0 engine source:

- `CharacterRefresh.Refresh(PopulationData, CharacterCold, CharacterRefreshKind)` is public and static.
- `SlaveShipping.IsHostileTo(PopulationData, int, int)` is private and static.
- `LootGoals.StartPickUp(World, int, int, Vector3)` is private and static.

The implementation keeps reflection for these internal/version-sensitive entry points, but caches the resolved methods. It does not cache faction relationship results; diplomacy is queried live.

Upstream v0.56.0 source:
- https://github.com/VlcekM/MeitouClient/blob/v0.56.0/src/Meitou.Simulation/Bodies/CharacterRefresh.cs
- https://github.com/VlcekM/MeitouClient/blob/v0.56.0/src/Meitou.Simulation/Ai/SlaveShipping.cs
- https://github.com/VlcekM/MeitouClient/blob/v0.56.0/src/Meitou.Simulation/Carrying/LootGoals.cs

## Stage 1 — Cache reflection entry points

Implementation commit: `34f056bca16ed29353978286b8940b5e20b1b524`

Changes:
- Cache the compatible `CharacterRefresh.Refresh` method on first use.
- Cache `SlaveShipping.IsHostileTo` on first use.
- Cache `LootGoals.StartPickUp` on first use.
- Preserve the existing fallback when a method cannot be resolved.
- Keep faction relation checks live on each evaluation.

Automated validation:
- [x] CI/build succeeds on commit `6715e7cf5817cbf655529efd3a9826b4aaaf8071`.
- [x] Package and engine-reference checks pass.

Gameplay validation still required:
- [ ] Capturing a prisoner still refreshes the captive's equipment.
- [ ] NPC looting still starts native pickup tasks.
- [ ] Neutral/allied factions do not pause looting.
- [ ] Hostile factions do pause looting.
- [ ] Test on the oldest Meitou version claimed by the manifest, or narrow the compatibility claim if the required API is absent.

## Stage 2 — NPC looting scan

Scope:
- Inspect repeated enumeration of ground items, characters, and loot sites in `PostCaptureLootSystem.Think`.
- Build reusable per-pass snapshots where safe.
- Avoid scanning the full character table separately for each loot site.
- Avoid filtering the complete ground-item list independently for every site when a single spatial grouping can preserve the same radius semantics.
- Keep the existing 15-tick scan interval, threat radius, site radius, retry window, faction rules, and one-pickup-order-per-NPC-per-pass behavior unless a separately reviewed change is necessary.
- Continue delegating movement and pickup to Meitou's native AI.

Implementation commit: `4569a9bb6dc502573485bd719c2c366479a5be6b`

Changes:
- Build a 3D spatial index for ground items once per scan pass.
- Build a living-character snapshot and spatial index lazily once per scan pass, not once per loot site.
- Query only the 27 neighboring cells and apply the original exact distance check.
- Preserve original ground-item enumeration order and character-slot order before evaluating candidates, so target selection remains deterministic relative to the previous implementation.
- Keep the 15-tick interval, 1800 site radius, 2600 threat radius, 90-tick retry window, faction logic, and native pickup routine unchanged.

Validation pending:
- [x] CI/build and package validation pass on latest PR head `b2d5b86` (run #65, success).
- [ ] No change to which items are eligible for pickup.
- [ ] No neutral/allied faction false threat.
- [ ] Hostiles still pause the affected site.
- [ ] No duplicate or stale pickup orders.
- [ ] CI passes and in-game test passes.

## Stage 3 — Prisoner restoration scan

Scope:
- Profile the fixture/container/item traversal and repeated inventory enumeration.
- Consider a transient index keyed by durable owner tag, rebuilt after load and invalidated/reconciled after transfers.
- Keep item tags as the source of truth; an in-memory index must never be the only record.
- Preserve escaped/bailed tags, recapture behavior, sentence checks, partial restoration, and inventory-space retries.
- Keep periodic recovery scans until an equivalent recovery mechanism is demonstrated.

Acceptance:
- [ ] Ordinary sentence completion restores items.
- [ ] Bail restores items.
- [ ] Escape does not restore items.
- [ ] Recapture followed by a new completed sentence restores items.
- [ ] Save/load preserves all of the above.
- [ ] Items remain recoverable when inventory space is initially unavailable.

## Stage 4 — Slavery transition detection

Scope:
- Inspect v0.56.0 observer/event APIs for changes to `SlaveState` and `SlaveOwnerCharacter`.
- If an observer covers every relevant capture/slavery path, use it for immediate detection.
- Keep the current 10-tick polling as a fallback until tests prove observer coverage.
- Do not increase capture latency or miss wilderness captures.

Acceptance:
- [ ] Town slaver capture detected.
- [ ] Wilderness capture detected.
- [ ] Owner change detected.
- [ ] Save loaded with an already-enslaved player is handled.
- [ ] No duplicate confiscation request.

## Stage 5 — Measurement and regression

Measurements to add only if they can remain low-overhead:
- Scan duration per system.
- Number of characters, ground items, fixtures, containers, and items examined.
- Number of pickup attempts and accepted native orders.
- Restoration attempts, successful returns, and deferred returns.
- Reflection resolver execution count (expected once per cached entry point).

Test matrix:
- [ ] 30 NPCs / low item count.
- [ ] 60 NPCs / medium item count.
- [ ] 100 NPCs / high item count.
- [ ] Multiple simultaneous loot sites.
- [ ] Hostile, neutral, allied, and same-faction characters nearby.
- [ ] Prison capture, slavery capture, bail, release, escape, recapture, save/load.

## Change log

| Date | Commit | Stage | Result |
|---|---|---|---|
| 2026-12-28 | `34f056b` | 1 | Cached reflection entry points; CI passed, in-game validation pending. |
| 2026-12-28 | `4569a9b` / `b2d5b86` | 2 | Added per-pass spatial indexes; CI run #65 passed on PR head, in-game validation pending. |

## Safety boundaries

- No merge, release, or Steam Workshop upload without explicit approval.
- Do not describe a change as gameplay-tested unless it was tested in-game.
- Keep functional fixes separate from performance-only changes where practical.
- If an optimization changes behavior, revert or isolate it rather than silently accepting the regression.
