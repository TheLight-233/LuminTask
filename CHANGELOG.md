# Changelog

## 2.0.0-rc.2

- Resolve omitted player-loop timings through `PlayerLoopHelper.DefaultTiming`. Managed hosts default to `DotNet`. Unity selects `Update` at startup. Recompile callers to pick up the new defaults and tokenless wait overloads.
- Reduce IL2CPP metadata and WebGL code size by keeping unused cancellation, context-capture and tuple-race paths out of ordinary waits and joins.
- Use block copies for unaligned 64-bit awaiter handles and wide inline results on 32-bit targets.
- Reduce slot and frame queue storage, reuse callback state across cancellation registrations and avoid renting sources for fully inline joins and races.
- Reduce allocations for short `WhenEach` batches and reuse AsyncEx deque blocks across range removals.
- Streamline suspended async chains, park long .NET delays until their deadlines and honor scheduling and execution context flags in ValueTask adapters.

## 2.0.0-rc.1

- Use one managed task source with generation-checked handles and a shared idle cache. Synchronous successful results stay in the task value.
- Add storage statistics, an idle cache budget and explicit trimming for scene transitions.
- Add a Unity Editor task monitor and a read-only snapshot API for active slot generations.
- Reduce work and retained queue storage for frame waits. Release Unity subscriptions and settle waits on cancellation and native coroutine host destruction.
- Add `net11.0` assets for Core and AsyncEx. Run managed CI, tests and benchmarks on .NET 11.
- Bundle Core, AsyncEx, the analyzer and IDE code fixes in the NuGet package. Ship a Unity archive with optional adapters.
- Add cross-platform CI, replayable interleaving fuzzing, paired runtime benchmarks and Unity WebGL smoke coverage.
- Validate package APIs and Source Link, execute trimmed and NativeAOT consumers and attach build provenance to tagged releases.
