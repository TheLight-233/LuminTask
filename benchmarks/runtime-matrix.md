# Runtime benchmark matrix

The matrix exercises batch source lifetime (`burst`) and cross-thread publication into suspended LuminTask state machines (`handoff`). Every cell runs in a fresh process with the same typed payloads and checked outcomes. A handoff worker has one dedicated producer peer. Reported CPU counts are logical CPUs.

| Target | Smoke scale | Soak scale | Execution |
| --- | --- | --- | --- |
| Windows x64 and ARM64, Linux x64 and ARM64 | 1, 2, 4, …, N | 1 and N | Process CPU affinity and matching .NET processor count |
| macOS x64 and ARM64 | 1, 2, 4, …, N | 1 and N | Workers with OS scheduling |
| Android and iOS ARM64 | 1, 2, 4, …, N | 1 and N | .NET 11 CoreCLR on attached devices, workers with OS scheduling |

Smoke runs three one-second windows after warmup. Soak runs 60 thirty-second windows per cell after a 15-second warmup. The scheduled workflow runs desktop soak weekly. GitHub-hosted validation builds the Android ARM64 app. The device workflow builds and runs both apps on provisioned runners. The iOS runner supplies the Xcode version required by its .NET 11 workload. [Apple workload release notes](https://github.com/dotnet/macios/wiki/.NET-11-release-notes)

```powershell
./benchmarks/run-runtime-matrix.ps1 -Profile Smoke -Output artifacts/matrix-smoke
./benchmarks/run-runtime-matrix.ps1 -Profile Soak -HostLabel lab-windows-01 -Output artifacts/matrix-candidate
./benchmarks/compare-runtime-matrix.ps1 -Baseline artifacts/matrix-baseline -Candidate artifacts/matrix-candidate
```

Use a fresh output directory per run. For a regression comparison run both revisions on the same machine or device, with matching host label, options, affinity, .NET, OS, GC settings and power configuration. The comparator checks the recorded profiles, reports peak owned storage and last-three-window median RSS, and fails on owned growth above the configured tolerance. RSS gating is available with `-ResidentToleranceBytes` when you have a stable host. It is optional because process RSS includes the runner, runtime, app UI and unrelated memory activity.

Each JSON report includes the CPU affinity where available, runtime and GC configuration, throughput, process-wide allocated bytes per operation, generation collection counts, sampled p50/p95/p99/p99.9 and max latency, managed bytes, process working set when available, and runtime-owned bytes by subsystem. Samples measure from before renting the selected task until its result is read. A bounded histogram merges samples across workers within a window. Use the recorded sample count when interpreting p99.9. Process-wide allocations include benchmark synchronization. Storage is sampled when all batches are drained. The soak checks for leaked slots, cache budget violations and growth relative to the warmed high-water mark. The final trim must release all tracked storage. A partial JSON file preserves completed windows if a run stops early.

## Devices

Use PowerShell 7 and the pinned .NET SDK. Run `dotnet workload restore` with the mobile project to provision its workload. For Android, install the Android SDK and JDK required by the workload, then make `adb` available. For iOS, use a Mac with matching Xcode, a development signing identity and a provisioned device supported by `devicectl`. Set `LUMINTASK_IOS_SIGNING_KEY` and `LUMINTASK_IOS_PROVISION` as needed. Pass the bundle identifier covered by the profile. Keep the device unlocked and the application in the foreground. [Android workload](https://learn.microsoft.com/dotnet/android/getting-started/installation/net-android) · [Xcode device tooling](https://developer.apple.com/documentation/xcode/xcode-command-line-tool-reference)

```powershell
./benchmarks/run-device-matrix.ps1 -Platform Android -Device $serial -HostLabel pixel-lab-01 -MaxWorkers 8 -Profile Soak -Output artifacts/matrix-android
./benchmarks/run-device-matrix.ps1 -Platform iOS -Device $device -HostLabel iphone-lab-01 -MaxWorkers 6 -Profile Soak -BundleId $bundle -Output artifacts/matrix-ios
```

The self-hosted runner labels are `lumin-bench-android` and `lumin-bench-ios`. Configure the `runtime-benchmark-devices` environment with `ANDROID_BENCH_DEVICE`, `ANDROID_BENCH_HOST`, `ANDROID_BENCH_WORKERS` and their `IOS_BENCH_*` equivalents. iOS also reads the optional `IOS_BENCH_SIGNING_KEY`, `IOS_BENCH_PROVISION` and `IOS_BENCH_BUNDLE_ID` variables.

## Paired revisions

Dispatch `runtime-matrix-paired.yml` with a baseline branch, tag or commit. The workflow builds both runtimes for `net11.0` and uses the candidate fixture binary for both. The baseline must provide the current storage statistics API. Each runner alternates baseline-first and candidate-first rounds in FullOpts and TieredPGO and records the revision and binary hashes. Use the raw JSON windows for dispersion. The summary reports medians of within-round throughput and tail ratios, plus allocation and peak-owned deltas. The peak-owned delta gate is configurable. Pairing a dedicated machine or device gives more reliable timings than separate hosted runs.

```powershell
./benchmarks/run-paired-runtime-matrix.ps1 -BaselineRoot ../baseline -Jit TieredPGO -Output artifacts/paired-pgo
```
