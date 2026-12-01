# ✨ LuminTask

**Lightweight async/await for Unity games and .NET**

*Zero allocations on warmed success paths · One managed task source · Bounded idle cache*

[![NuGet](https://img.shields.io/nuget/v/LuminTask.svg?style=flat-square&logo=nuget&label=NuGet)](https://www.nuget.org/packages/LuminTask)
[![Downloads](https://img.shields.io/nuget/dt/LuminTask.svg?style=flat-square&logo=nuget&label=Downloads)](https://www.nuget.org/packages/LuminTask)
[![CI](https://github.com/TheLight-233/LuminTask/actions/workflows/ci.yml/badge.svg)](https://github.com/TheLight-233/LuminTask/actions/workflows/ci.yml)
[![License](https://img.shields.io/github/license/TheLight-233/LuminTask?style=flat-square&label=License)](https://github.com/TheLight-233/LuminTask/blob/refactor/LICENSE)

![.NET](https://img.shields.io/badge/.NET-8%20%7C%209%20%7C%2010%20%7C%2011-512BD4?style=flat-square&logo=dotnet&logoColor=white)
![.NET Standard](https://img.shields.io/badge/.NET%20Standard-2.1-512BD4?style=flat-square&logo=dotnet&logoColor=white)
![Unity](https://img.shields.io/badge/Unity-Mono%20%7C%20IL2CPP-000000?style=flat-square&logo=unity&logoColor=white)

**English** · [简体中文](https://github.com/TheLight-233/LuminTask/blob/refactor/docs/README.cn.md)

[Installation](https://github.com/TheLight-233/LuminTask/blob/refactor/README.md#-installation) ·
[Quick Start](https://github.com/TheLight-233/LuminTask/blob/refactor/README.md#-quick-start) ·
[Features](https://github.com/TheLight-233/LuminTask/blob/refactor/README.md#-features) ·
[Task Monitor](https://github.com/TheLight-233/LuminTask/blob/refactor/README.md#-unity-task-monitor) ·
[Documentation](https://github.com/TheLight-233/LuminTask/blob/refactor/README.md#-documentation) ·
[Benchmarks](https://github.com/TheLight-233/LuminTask/blob/refactor/README.md#-benchmarks) ·
[Platform Packages](https://github.com/TheLight-233/LuminTask/blob/refactor/README.md#-platform-packages)

---

**LuminTask** is an async runtime for games with tight frame, download and memory budgets. Write ordinary C# `async` methods returning `LuminTask` or `LuminTask<T>`. Synchronous success stays in the task value. Pending work uses generation-checked slots in one managed source.

| Environment | Start here | Included |
| --- | --- | --- |
| Unity | [Unity quick start](https://github.com/TheLight-233/LuminTask/blob/refactor/README.md#unity) | PlayerLoop waits, engine adapters and an Editor task monitor |
| .NET | [.NET quick start](https://github.com/TheLight-233/LuminTask/blob/refactor/README.md#net) | Managed scheduling, Task and ValueTask bridges, and Roslyn ownership checks |
| Async coordination | [AsyncEx guide](https://github.com/TheLight-233/LuminTask/blob/refactor/docs/usage.md#unity-and-asyncex) | Async locks, semaphores, channels and lazy initialization |

## 🌟 Features

### ⚡ Warm success paths
Synchronous results stay inline. After warmup, a successful suspended operation can reuse its slot and runner when the working set fits the cache budget.

### 🧩 A task value, builder and awaiter
`LuminTask` and `LuminTask<T>` implement all three roles. A typed runner preserves the generated state machine while it is suspended.

### ♻️ One shared idle budget
Typed runners and pooled result cells share a cache with a 64 KiB default budget. Storage statistics expose the cache, task pages and scheduler buffers separately.

### 🛡️ Generation-checked ownership
Pending handles identify a slot generation. The bundled Roslyn analyzer reports common ownership errors such as abandoned tasks and double consumption.

### 🎮 Unity frame scheduling
Wait for a frame, elapsed time or a typed predicate. Unity adapters connect engine operations and events. The Editor monitor shows which task slots are still leased.

### 🔗 Composition and interop
Compose work with `WhenAll`, `WhenAny` and `WhenEach`. Bridge pending operations to `Task` or `ValueTask` at API boundaries.

### 🪶 Managed, AOT-friendly storage
One slot protocol is shared across result types. Small values stay inline, and managed references keep their normal GC tracking.

### 🧰 Async coordination
The separate AsyncEx assembly provides async locks, semaphores, lazy initialization, channels and other coordination primitives.

## 📦 Installation

> This README covers 2.0. The [migration guide](https://github.com/TheLight-233/LuminTask/blob/refactor/docs/migration.md) explains the changes from 1.x.

Download the 2.0 candidate assets from [GitHub Releases](https://github.com/TheLight-233/LuminTask/releases) when available, or build them locally with PowerShell 7 and the .NET 11 SDK.

```powershell
pwsh ./eng/release.ps1 -Output artifacts/local-candidate
```

For **Unity**, unpack `LuminTask.Unity.<version>.zip`, copy `Assets/LuminTask` into your project, and select .NET Standard 2.1 in Player Settings. [Unity installation and optional adapters](https://github.com/TheLight-233/LuminTask/blob/refactor/eng/Unity-Installation.md)

For **.NET**, install `LuminTask` from the candidate's `packages` directory or reference the source project. The NuGet package includes Core, AsyncEx, the analyzer and IDE fixes. It targets .NET Standard 2.1 and .NET 8, 9, 10 and 11. [CI and releases](https://github.com/TheLight-233/LuminTask/blob/refactor/docs/ci.md)

```xml
<ItemGroup>
  <ProjectReference Include="path/to/LuminTask/src/LuminTask/LuminTask.csproj" />
</ItemGroup>
```

## 🚀 Quick Start

### Unity

Attach `ReadyMessage` to a GameObject. After two seconds it logs on the Unity Update loop. Destroying the GameObject cancels the wait.

```csharp
using LuminThread;
using LuminThread.Unity;
using UnityEngine;

public sealed class ReadyMessage : MonoBehaviour
{
    private void Start() => ShowReadyAsync().Forget();

    private async LuminTask ShowReadyAsync()
    {
        var token = this.GetOnDestroyCancellationToken();
        bool canceled = await LuminTask.Delay(2000, PlayerLoopTiming.Update, token)
            .SuppressCancellationThrow();
        if (!canceled) Debug.Log("Ready");
    }
}
```

### .NET

```csharp
using System;
using System.Threading;
using LuminThread;

using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(1));
Console.WriteLine(await LoadScoreAsync(cancellation.Token));

static async LuminTask<int> LoadScoreAsync(CancellationToken cancellationToken)
{
    await LuminTask.Delay(25, cancellationToken: cancellationToken);
    return 42;
}
```

Consume each pending task once by awaiting it, transferring it to a combinator or calling `Forget()`. Copies of the same pending task share its ownership. [API guide](https://github.com/TheLight-233/LuminTask/blob/refactor/docs/usage.md)

## 🔎 Unity Task Monitor

In Unity 2022.2 or later, open **Window → LuminTask → Task Monitor** while reproducing a stalled wait. The window shows live slot generations, task status, consumer registration, and time since first observed. Turn off **Auto Refresh** to hold a snapshot while reading it.

Select **Completed without consumer** to look for tasks that finished and are still holding a slot. A short-lived entry can be normal when a caller will consume the task later. A persistent entry is a good place to check for a missing `await`, ownership transfer, or `Forget()`. [Task Monitor and snapshot API](https://github.com/TheLight-233/LuminTask/blob/refactor/docs/diagnostics.md#unity-task-monitor)

## 🧭 A Quick Tour

### 🎮 Wait on the Unity PlayerLoop

```csharp
await LuminTask.DelayFrame(3, PlayerLoopTiming.Update, cancellationToken);
await LuminTask.WaitUntil(state, static s => s.Ready, PlayerLoopTiming.Update, cancellationToken);
```

A static typed predicate lets repeated waits reuse an existing delegate. Choose a Unity timing when the continuation needs the Unity thread. [Scheduling guide](https://github.com/TheLight-233/LuminTask/blob/refactor/docs/usage.md#wait-and-compose)

### 🔗 Start work in parallel

```csharp
var inventory = LoadInventory();
var profile = LoadProfile();
var (items, player) = await LuminTask.WhenAll(inventory, profile);
```

The combinator takes ownership of both pending inputs. Use `AsTask()` to share a result with multiple standard .NET consumers. [Ownership and interop](https://github.com/TheLight-233/LuminTask/blob/refactor/docs/usage.md#ownership-and-interop)

### ♻️ Observe scene storage

```csharp
var storage = LuminTaskSource.GetStorageStatistics();
Console.WriteLine(storage.IdleObjectBytes + storage.IdleIndexBytes);
```

Slot pages and scheduler buffers are reported separately. In Unity, sustained reductions in demand let the player loop release unused slot pages and keep a warm reserve. Call `LuminTaskSource.Trim()` at an explicit scene or memory-pressure boundary to release idle storage across the runtime. [Storage architecture](https://github.com/TheLight-233/LuminTask/blob/refactor/docs/architecture.md)

## 📊 Benchmarks

The three fixtures compare the same business operations across libraries. The charts use the checked-in [result snapshot](https://github.com/TheLight-233/LuminTask/blob/refactor/docs/assets/benchmarks/summary.json). Measurements ran on an Intel Core i7-13650HX with Windows 11 x64. Each chart labels its measurement unit and scope.

### 🖥️ CoreCLR backend

BenchmarkDotNet on .NET 11 compares LuminTask, built-in Task with Runtime Async enabled, and UniTask. The workloads cover a four-level order pipeline, a mix of synchronous cache hits and three suspended stages, and two parallel branches that complete in reverse order. Each result measures a batch of 1 or 32 in-flight orders.

![CoreCLR backend benchmarks, with mean time and allocated bytes per batch](https://raw.githubusercontent.com/TheLight-233/LuminTask/refactor/docs/assets/benchmarks/coreclr-light.svg)

LuminTask allocates **0 B per batch in all six cases**. With one order in flight, the Order means were **264 ns** for LuminTask and **243 ns** for Runtime Async, whose measurements varied across iterations. At 32 orders the means were **8.55 µs** and **6.86 µs**. LuminTask is faster in both Mixed and FanOut widths.

### 🎮 Unity game workload

GameBusiness runs resource preparation, typed parallel joins, cooldowns, input readiness, animation, scoring and recycling. It uses `Delay`, `DelayFrame` and `WaitUntil` and refreshes the shared campaign every 16 waves. The fixture contains about 65.5 KiB of shared gameplay and campaign source. The campaign checks 176 actual resumptions per refresh.

![Win64 IL2CPP game wave wall time, active time and actual frame counts](https://raw.githubusercontent.com/TheLight-233/LuminTask/refactor/docs/assets/benchmarks/unity-game-light.svg)

Unity 6000.0.43f1 Win64, Release IL2CPP. Active time covers Update, PostLateUpdate and wave start and consumption. PostLateUpdate includes deferred runner returns. At 32 actors LuminTask uses **4.312 ms wall time and 2.408 ms active time** per wave, compared with **4.305 ms and 1.913 ms** for UniTask. Real-time delays result in about **436 and 300 frames** per wave. The measured Update time per frame is **3.00 µs** for both. In the fixed three-frame `GameWave` case at this width, active time is about **152 µs and 149 µs** respectively.

### ♻️ Continuous Unity residency

Two fresh Win64 Players per library and width each keep their scene, actor pool and caches alive through 137 warmup waves and five consecutive 137-wave windows. CDB captures each Player after the final wave returns its tasks to the pools. The game uses its default GC and normal runtime maintenance.

![Win64 IL2CPP dump measurements for LuminTask 1.0.7, LuminTask 2.0 and UniTask](https://raw.githubusercontent.com/TheLight-233/LuminTask/refactor/docs/assets/benchmarks/unity-residency-light.svg)

At 32 actors, LuminTask 2.0 retains **90,696 B** across idle nodes and their delegates, pool indexes, slot storage and schedulers. This is **7.9% less than 1.0.7** and **55.7% less than UniTask**. At one actor, 2.0 retains **57,968 B**, down **13.1%** from 1.0.7 and **57.2%** from UniTask. The dump includes IL2CPP object and array headers. Both runs agree for each library and actor count. [Dump method and reproduction](https://github.com/TheLight-233/LuminTask/blob/refactor/benchmarks/README.md#按库归因的进程-dump)

In the paced 32 → 1 → 32 actor scenario, slot capacity follows demand from **224 to 64 and back to 224 slots** during normal gameplay. [Phased residency fixture](https://github.com/TheLight-233/LuminTask/blob/refactor/benchmarks/README.md#持续运行驻留)

### 📦 WebGL async code size

The Size fixture builds the same gameplay and campaign as separate WebGL Players on Unity 2022.3.48f1c1 with Release IL2CPP, High stripping and OptimizeSize. Every stripped campaign assembly retains **227 methods and 69 async state machine definitions**.

![WebGL async function body sizes for the runtime and game methods compared with UniTask](https://raw.githubusercontent.com/TheLight-233/LuminTask/refactor/docs/assets/benchmarks/unity-size-light.svg)

**LuminTask uses 22.2% less linked async code than UniTask** in this workload. The deduplicated runtime and game async functions total **363,474 B** and **467,296 B**. The linked Wasm attribution follows IL2CPP registrations into final function bodies, including the Unity integration, shared generic implementations and adjustor thunks. The same fixture with LuminTask 1.0.7 yielded **372,970 B**. [Measurement snapshot](https://github.com/TheLight-233/LuminTask/blob/refactor/docs/assets/benchmarks/summary.json)

Run the [benchmark fixtures](https://github.com/TheLight-233/LuminTask/blob/refactor/benchmarks/README.md) locally to collect timing, residency and build receipts for your hardware.

## 📚 Documentation

| | Guide | You'll learn |
| :---: | --- | --- |
| 🚀 | [API guide](https://github.com/TheLight-233/LuminTask/blob/refactor/docs/usage.md) | Scheduling, cancellation, composition and Task interop |
| 🧱 | [Architecture](https://github.com/TheLight-233/LuminTask/blob/refactor/docs/architecture.md) · [中文](https://github.com/TheLight-233/LuminTask/blob/refactor/docs/architecture.cn.md) | Task slots, generation checks and memory ownership |
| 🛡️ | [Diagnostics](https://github.com/TheLight-233/LuminTask/blob/refactor/docs/diagnostics.md) | Unity Task Monitor, analyzer rules and single-consumption errors |
| 🎮 | [Unity installation](https://github.com/TheLight-233/LuminTask/blob/refactor/eng/Unity-Installation.md) | IL2CPP setup and optional adapters |
| 🔄 | [Migration from 1.x](https://github.com/TheLight-233/LuminTask/blob/refactor/docs/migration.md) | Source handles, result storage and migration paths |
| 📊 | [Benchmarks](https://github.com/TheLight-233/LuminTask/blob/refactor/benchmarks/README.md) | CoreCLR timing, Unity performance and residency, build size |
| 🧪 | [CI and releases](https://github.com/TheLight-233/LuminTask/blob/refactor/docs/ci.md) · [Fuzzing](https://github.com/TheLight-233/LuminTask/blob/refactor/docs/fuzzing.md) | Build checks, reproducible failures and candidate packaging |

## 🧩 Platform Packages

| Component | Adds support for |
| --- | --- |
| 📦 [LuminTask](https://github.com/TheLight-233/LuminTask/blob/refactor/src/LuminTask/README.md) | Task values, the managed source, scheduling and combinators |
| 🎮 [Unity adapter](https://github.com/TheLight-233/LuminTask/blob/refactor/eng/Unity-Installation.md) | PlayerLoop integration, engine operations, coroutines and UI. Includes optional Addressables, TMP, DOTween and YooAsset adapters |
| 🧰 [AsyncEx](https://github.com/TheLight-233/LuminTask/blob/refactor/docs/usage.md#unity-and-asyncex) | Async locks, semaphores, lazy initialization and channels |
| 🛡️ [Roslyn analyzer](https://github.com/TheLight-233/LuminTask/blob/refactor/docs/diagnostics.md) | Compile-time task ownership checks, bundled with the NuGet package |

## 🤖 AI Skill

The [LuminTask skill](https://github.com/TheLight-233/LuminTask/blob/refactor/skills/lumintask/SKILL.md) documents ownership, combinators, cancellation and Unity usage for coding assistants.

## 🤝 Contributing

Read the [contributing guide](https://github.com/TheLight-233/LuminTask/blob/refactor/CONTRIBUTING.md) for build, test and benchmark commands and [AGENTS.md](https://github.com/TheLight-233/LuminTask/blob/refactor/AGENTS.md) for repository instructions.

## 💖 Acknowledgements

LuminTask learned from [UniTask](https://github.com/Cysharp/UniTask) and [AsyncEx](https://github.com/StephenCleary/AsyncEx).

## 📄 License

[MIT License](https://github.com/TheLight-233/LuminTask/blob/refactor/LICENSE)
