# Changelog

## 2.0.0-rc.1

- Use one managed task source with generation-checked handles and a shared idle cache. Synchronous successful results stay in the task value.
- Add storage statistics, an idle cache budget and explicit trimming for scene transitions.
- Add a Unity Editor task monitor and a read-only snapshot API for active slot generations.
- Reduce work and retained queue storage for frame waits. Release Unity subscriptions and settle waits on cancellation and native coroutine host destruction.
- Add `net11.0` assets for Core and AsyncEx. Run managed CI, tests and benchmarks on .NET 11.
- Bundle Core, AsyncEx, the analyzer and IDE code fixes in the NuGet package. Ship a Unity archive with optional adapters.
- Add cross-platform CI, replayable interleaving fuzzing, paired runtime benchmarks and Unity WebGL smoke coverage.
- Validate package APIs and Source Link, execute trimmed and NativeAOT consumers and attach build provenance to tagged releases.
