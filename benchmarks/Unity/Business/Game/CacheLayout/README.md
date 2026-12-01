# Win64 cache attribution

Use Windows x64, Python 3.10 or newer, PowerShell 7, and the Mono.Cecil DLL shipped with the matching Unity IL2CPP installation. Keep both Win64 Game build directories and the per-process reports from the Unity Game residency run.

```powershell
python -B benchmarks/Unity/Business/Game/measure-cached-objects.py `
    --build-root artifacts/unity-business `
    --residency artifacts/unity-business/Game-Win64-residency-<run> `
    --details
```

Pass `--unity-editor` with the Editor directory or `Unity.exe` if the Editor is outside the default Unity Hub installation. `--cecil` accepts the exact `Mono.Cecil.dll` path. The tool reads existing artifacts and requires at least two successful processes per library for each measured actor count.

The output `cached-object-bounds.csv` can be passed to `benchmarks/make-charts.py --cached-objects`. The `unitask_idle_objects_run_a_bytes` and `unitask_idle_objects_run_b_bytes` columns give the lowest and highest per-process totals across the input runs. Each UniTask total counts the idle nodes and their exclusive runner delegates. The sizes come from the stripped Player metadata under the Win64 IL2CPP field-layout rules. The tool checks representative types against the matching native image and PDB.

The LuminTask value is an upper bound across the measured steady windows. The tool checks the Player's idle-cache producers in stripped IL. Each possible idle runner contributes up to 40 B over its logged charge in the current Win64 build because the runner base is separate from the 128 B allowance used by its delegate. The other supported node families fit their charges. The optional `cached-object-details.csv` gives the process counts, range of UniTask pool and node counts, and a broader LuminTask bound that includes its idle index, Bag pages and arrays, and scheduler work arrays. That broader bound allows three work arrays per player-loop timing.

All values describe shallow object and array sizes including their headers. GC size classes, allocator pages, fixed scheduler objects, registries, type metadata, and the business object's own data have separate costs. The Unity residency report gives the whole-process and heap counters.
