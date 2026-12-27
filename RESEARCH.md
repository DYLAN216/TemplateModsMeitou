# Research and porting notes

## Current integration status
- Project is integrated into the template's top-level mod discovery convention.
- Uses engine submodule project references, not copied engine DLLs or Meitou.References NuGet.
- Added a manifest test.
- Capture observation and request processing are implemented.
- Inventory transfer, rollback, prosthetic detachment/attachment, ground-drop, and post-capture looting helpers are present in `ModEntry.cs`.
- These helpers have not yet been confirmed by a successful CI build and in-game testing. They must not be treated as runtime-verified.
- Some operations use reflection to discover engine methods; compatibility with the pinned engine API still needs validation.

## Behavior requirements to preserve
- Prison capture and slavery transition detection.
- Include equipped items, backpacks, prostheses and artificial limbs.
- Exclude Prisoner Shackles.
- Transfer only to captors of the same faction.
- Keep valuable/high-grade items; drop items that do not qualify or do not fit.
- Avoid filling captor grid unnecessarily.
- Preserve safe ItemInstance transfer/rollback.
- Keep CHANGELOG.md and RESEARCH.md separate.

## Compatibility
- Manifest floor is set to >=0.53.0.
- RefCheck, CI, and in-game verification are still pending.
