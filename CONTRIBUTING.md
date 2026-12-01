# Contributing to LuminTask

Use the .NET 11 SDK and PowerShell 7. The managed tests and benchmarks run on .NET 11.

```sh
dotnet build LuminTask.sln -c Release
dotnet run --project tests/LuminTask.Tests -c Release --no-build -- artifacts/tests/runtime.xml
dotnet run --project tests/LuminTask.Tests.Analyzer -c Release --no-build
dotnet run --project tests/LuminTask.Fuzzing -c Release -- 20261120 2000
dotnet run --project tests/LuminTask.Fuzzing -c Release -- --guided 20261120 2000 artifacts/fuzz/guided
dotnet run --project tests/LuminTask.Fuzzing -c Release -- --replay artifacts/fuzz/guided/example.json
dotnet run --project tests/LuminTask.Fuzzing -c Release -- --regressions tests/LuminTask.Fuzzing/Regressions
dotnet run --project tools/LuminTask.RepositoryChecks -c Release --no-build -- . Release
pwsh ./benchmarks/run-business.ps1 -Mode Verify
pwsh ./benchmarks/run-runtime-matrix.ps1 -Profile Smoke
```

Describe the affected task lifetime and validation when contributing a change. Include reproducible results for changes to performance or AOT reachability. [Architecture](docs/architecture.md) · [CI and release](docs/ci.md) · [Benchmarks](benchmarks/README.md)

After editing the root README, run `pwsh ./eng/sync-readme.ps1` to update the NuGet package README. The release script verifies its contents and uses tag-specific chart and documentation links for tagged packages.

- `src/` contains the runtime, optional async primitives, analyzer and Unity integration.
- `tests/` contains runtime, analyzer, fuzz, package, AOT and Unity checks.
- `benchmarks/` contains managed and Unity fixtures.
- `eng/` contains version metadata and release entry points.
- `tools/` contains repository validation utilities.
