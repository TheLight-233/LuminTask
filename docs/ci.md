# CI and releases

| Check | Project or entry point |
| --- | --- |
| Runtime semantics, allocation and resource lifetime | `tests/LuminTask.Tests`, .NET 11 with JUnit results |
| Roslyn contracts and IDE code fixes | `tests/LuminTask.Tests.Analyzer` |
| Seeded operations and replayable concurrency | [Fuzzing](fuzzing.md) |
| Runtime assembly boundaries | `tools/LuminTask.RepositoryChecks` |
| Packaged public APIs, Source Link and symbol identity | `eng/release.ps1`, `tools/LuminTask.RepositoryChecks` |
| Single-package installation, trimming and NativeAOT execution | `eng/test-candidate.ps1`, Windows/Linux/macOS x64 and ARM64 |
| Unity release ZIP behaviour, including headless Chromium | `tests/LuminTask.Tests.Unity`, desktop IL2CPP and WebGL |
| Backend benchmark correctness and measurements | `benchmarks/run-business.ps1`, .NET 11 |
| IL2CPP game timing and player package size | `benchmarks/Unity/Business/run.ps1` |
| Desktop and mobile ARM64, scaling, tail latency and residency | [Runtime matrix](../benchmarks/runtime-matrix.md) |
| Same-host comparison of revisions in FullOpts and TieredPGO | [Paired runtime matrix](../benchmarks/runtime-matrix.md#paired-revisions) |

All managed workflows use the .NET 11 SDK and execute .NET 11. The NuGet package also ships the existing compatibility assets and checks their public API surfaces at pack time. Release runtime tests run natively on Windows, Linux and macOS x64 and ARM64. Linux also runs Debug. Unity executes its players with Unity's IL2CPP backend. The hosted Unity workflow runs base and TextMeshPro fixtures on Linux and the base fixture in headless Chromium. The Game and Size benchmarks use local Unity build modules.

## Candidate

Use the .NET 11 SDK and PowerShell 7.

```powershell
./eng/release.ps1 -Version 2.0.0-rc.1 -Output artifacts/rc.1 -Trimmed -NativeAot
./eng/test-unity.ps1 -UnityEditor $editor -Archive artifacts/rc.1/packages/LuminTask.Unity.2.0.0-rc.1.zip
```

The script checks the public APIs across package targets and matches each runtime PDB to its DLL and commit-pinned Source Link map. The isolated consumer restores `LuminTask`, verifies that the .NET 11 assets were selected, executes the runtime, and exercises the analyzer and installed CodeFix provider. The trim and NativeAOT flags publish and execute the consumer and record executable and output directory sizes. Hosted native jobs download the same candidate and verify its checksums before executing it.

Use `-ApiBaselineVersion` to compare against a previously published version in the current compatibility line. A local package feed can be provided with `-ApiBaselineSource`. Configure `LUMINTASK_API_BASELINE` to make the comparison a hosted release gate after the first 2.x publish. The 1.x to 2.x changes are covered by the [migration guide](migration.md).

`BUILDINFO.json` records the input revision, checkout status, SDK, comparison baseline and hashes. Tagged releases require a clean checkout, successful native checks and GitHub artifact provenance before publication. Use `gh attestation verify <file> --repo TheLight-233/LuminTask` to verify the uploaded files. [GitHub artifact attestations](https://docs.github.com/en/actions/how-tos/secure-your-work/use-artifact-attestations/use-artifact-attestations)

## Tagged release

1. Set the version in `eng/Versions.props`, update `CHANGELOG.md`, and check the release candidate.
2. Configure the GitHub `nuget` environment, `NUGET_USER` variable and a NuGet.org Trusted Publishing policy for the repository and `release.yml`. [Trusted Publishing documentation](https://learn.microsoft.com/en-us/nuget/nuget-org/trusted-publishing)
3. Push the matching `v<version>` tag when ready to publish. The tag workflow validates the version and verifies artifact checksums before publishing. The GitHub Release attaches the Unity ZIP and candidate files.

The `unity-ci` GitHub environment requires `UNITY_EMAIL`, `UNITY_PASSWORD`, and `UNITY_LICENSE` (or `UNITY_SERIAL`) for the hosted editor.

To run the WebGL fixture locally with an existing Chromium browser, install the locked browser driver with `npm ci --prefix eng/webgl-smoke` and pass `-WebGL -Browser $browser` to `eng/test-unity.ps1`. The driver serves the player on loopback and waits for the in-player success marker.
