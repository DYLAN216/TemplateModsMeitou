# Research and porting notes

## Current integration status
- Project is integrated into the template's top-level mod discovery convention.
- Uses engine submodule project references, not copied engine DLLs or Meitou.References NuGet.
- Added manifest test.
- Capture observations retained.
- Inventory movement helpers are currently stubs and must be ported against the pinned engine before use.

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
- Manifest floor set to >=0.53.0 pending RefCheck and in-game verification.
