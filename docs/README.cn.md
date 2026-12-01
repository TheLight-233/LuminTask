<div align="center">

# ✨ LuminTask

**为 Unity 小游戏与 .NET 设计的轻量异步运行库**

*预热后成功热路径零分配 · 全局单一托管任务源 · 有预算的空闲缓存*

[![NuGet](https://img.shields.io/nuget/v/LuminTask.svg?style=flat-square&logo=nuget&label=NuGet)](https://www.nuget.org/packages/LuminTask)
[![Downloads](https://img.shields.io/nuget/dt/LuminTask.svg?style=flat-square&logo=nuget&label=Downloads)](https://www.nuget.org/packages/LuminTask)
[![CI](https://github.com/TheLight-233/LuminTask/actions/workflows/ci.yml/badge.svg)](https://github.com/TheLight-233/LuminTask/actions/workflows/ci.yml)
[![License](https://img.shields.io/github/license/TheLight-233/LuminTask?style=flat-square&label=License)](../LICENSE)

![.NET](https://img.shields.io/badge/.NET-8%20%7C%209%20%7C%2010%20%7C%2011-512BD4?style=flat-square&logo=dotnet&logoColor=white)
![.NET Standard](https://img.shields.io/badge/.NET%20Standard-2.1-512BD4?style=flat-square&logo=dotnet&logoColor=white)
![Unity](https://img.shields.io/badge/Unity-Mono%20%7C%20IL2CPP-000000?style=flat-square&logo=unity&logoColor=white)

[English](../README.md) · **简体中文**

[安装](#-安装) ·
[快速开始](#-快速开始) ·
[特性](#-特性) ·
[任务监控](#-unity-任务监控) ·
[文档](#-文档) ·
[基准测试](#-基准测试) ·
[平台组件](#-平台组件)

</div>

---

**LuminTask** 面向对帧耗时、下载体积和内存驻留敏感的游戏。用普通 C# `async` 方法返回 `LuminTask` 或 `LuminTask<T>`。同步成功直接保存在任务值中。挂起的操作通过全局托管任务源中的代际句柄访问槽位。

| 使用场景 | 快速入口 | 提供的功能 |
| --- | --- | --- |
| Unity | [Unity 示例](#unity) | PlayerLoop 等待、引擎适配和编辑器任务监控 |
| .NET | [.NET 示例](#net) | 托管调度、Task 和 ValueTask 互操作、Roslyn 所有权诊断 |
| 异步协调 | [AsyncEx 指南](usage.md#unity-and-asyncex) | 异步锁、信号量、通道和延迟初始化 |

## 🌟 特性

<table>
<tr>
<td width="50%" valign="top">

### ⚡ 可复用的成功热路径
同步结果保存在任务值中。工作集落在缓存预算内时，预热后的真实挂起可以复用槽位和 Runner。

</td>
<td width="50%" valign="top">

### 🧩 任务值、Builder 和 Awaiter
`LuminTask` 和 `LuminTask<T>` 分别在同一个类型上实现这三项职责。挂起时由强类型 Runner 保存编译器生成的状态机。

</td>
</tr>
<tr>
<td valign="top">

### ♻️ 一个共享空闲预算
Runner 和池化结果载体使用同一份空闲缓存，默认预算 64 KiB。统计接口分开报告缓存、任务槽页和调度缓冲区。

</td>
<td valign="top">

### 🛡️ 代际校验与所有权
挂起句柄携带槽位代际，随包提供的 Roslyn 分析器检查漏消费、重复消费等常见错误。

</td>
</tr>
<tr>
<td valign="top">

### 🎮 Unity 帧调度
支持等待帧、时间和强类型条件。可选适配连接引擎异步操作和事件。编辑器窗口可以查看仍被占用的任务槽。

</td>
<td valign="top">

### 🔗 组合与互操作
使用 `WhenAll`、`WhenAny` 和 `WhenEach` 组合任务。在 API 边界桥接 `Task` 和 `ValueTask`。

</td>
</tr>
<tr>
<td valign="top">

### 🪶 适合 AOT 的托管存储
不同结果类型共用槽协议。小值使用内联存储，托管引用由 GC 正常跟踪。

</td>
<td valign="top">

### 🧰 异步协调组件
独立的 AsyncEx 程序集提供异步锁、信号量、延迟初始化、通道等同步原语。

</td>
</tr>
</table>

## 📦 安装

> [!IMPORTANT]
> 本文档对应 2.0。1.x 的 API 差异见[迁移说明](migration.md)。

可从 [GitHub Releases](https://github.com/TheLight-233/LuminTask/releases) 下载已发布的 2.0 候选包，也可用 PowerShell 7 和 .NET 11 SDK 本地构建。

```powershell
pwsh ./eng/release.ps1 -Output artifacts/local-candidate
```

**Unity** 项目解压 `LuminTask.Unity.<version>.zip`，将 `Assets/LuminTask` 复制到项目，并在 Player Settings 中选择 .NET Standard 2.1。[Unity 安装步骤与可选适配](../eng/Unity-Installation.md)

**.NET** 项目可以从候选包的 `packages` 目录安装 `LuminTask`，也可以引用源码。NuGet 包包含 Core、AsyncEx、分析器和 IDE 快速修复，面向 .NET Standard 2.1 与 .NET 8、9、10、11。[工程与发布](ci.md)

```xml
<ItemGroup>
  <ProjectReference Include="path/to/LuminTask/src/LuminTask/LuminTask.csproj" />
</ItemGroup>
```

## 🚀 快速开始

### Unity

将 `ReadyMessage` 挂到 GameObject 上。两秒后，代码在 Unity 的 Update 阶段输出日志。销毁 GameObject 会取消等待。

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

每个挂起任务消费一次。通过 `await` 消费，交由组合子接管，或调用 `Forget()`。同一个挂起句柄的副本共享消费权。[API 指南](usage.md)

## 🔎 Unity 任务监控

在 Unity 2022.2 或更新版本中打开 **Window → LuminTask → Task Monitor**，然后复现卡住的等待。窗口会显示当前占用的槽位、代际、任务状态、消费者注册情况和首次被观察后的时长。关闭 **Auto Refresh** 可固定当前快照。

选择 **Completed without consumer**，可看到已完成、尚未注册消费者且仍占用槽位的任务。任务在等待调用方消费时也会短暂出现在这里。若同一代际的条目持续存在，可以顺着调用方检查是否遗漏了 `await`、所有权转移或 `Forget()`。[监控窗口与快照 API](diagnostics.md#unity-task-monitor)

## 🧭 功能速览

<details>
<summary><b>🎮 在 Unity PlayerLoop 等待</b></summary>

```csharp
await LuminTask.DelayFrame(3, PlayerLoopTiming.Update, cancellationToken);
await LuminTask.WaitUntil(state, static s => s.Ready, PlayerLoopTiming.Update, cancellationToken);
```

静态强类型谓词可以在重复等待时复用委托。续体需要在 Unity 线程执行时，选择对应的 PlayerLoop 阶段。[等待和组合](usage.md#wait-and-compose)

</details>

<details>
<summary><b>🔗 并行启动和汇合</b></summary>

```csharp
var inventory = LoadInventory();
var profile = LoadProfile();
var (items, player) = await LuminTask.WhenAll(inventory, profile);
```

组合子接管两个挂起输入。需要在标准 .NET 中让多个调用方共享结果时，可使用 `AsTask()`。[所有权和互操作](usage.md#ownership-and-interop)

</details>

<details>
<summary><b>♻️ 查看场景存储</b></summary>

```csharp
var storage = LuminTaskSource.GetStorageStatistics();
Console.WriteLine(storage.IdleObjectBytes + storage.IdleIndexBytes);
```

槽页和调度缓冲区分别统计。在 Unity 中，需求持续回落后 PlayerLoop 会释放长期空闲的槽页并保留预热容量。可以在场景切换或内存压力边界主动调用 `LuminTaskSource.Trim()` 释放运行时的空闲存储。[存储架构](architecture.cn.md)

</details>

## 📊 基准测试

三套夹具使用同样的业务操作比较各库。图表来自仓库内的[测量快照](assets/benchmarks/summary.json)。实测机器为 Intel Core i7-13650HX、Windows 11 x64。图中标注各自的统计口径和单位。

### 🖥️ CoreCLR 后端

在 .NET 11 下用 BenchmarkDotNet 对照 LuminTask、开启 Runtime Async 的原生 Task 和 UniTask。业务包括四层订单、同步缓存命中与三次真挂起混合，以及按反序完成的双分支扇出汇合。每个用例以 1 单或 32 单在途为一批。

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="assets/benchmarks/coreclr-dark.svg">
  <img alt="CoreCLR 后端业务每批平均耗时和分配" src="assets/benchmarks/coreclr-light.svg" width="100%">
</picture>

LuminTask 六组用例均为 **0 B/批**。1 单在途时，LuminTask 和 Runtime Async 的 Order 均值分别为 **264 ns 和 243 ns**，其中 Runtime Async 的轮次波动较大。32 单在途时，均值分别为 **8.55 µs 和 6.86 µs**。两档 Mixed 和 FanOut 的 LuminTask 耗时均更低。

### 🎮 Unity 小游戏业务

GameBusiness 模拟资源准备、强类型并行汇合、生成冷却、输入就绪、动画、计分和回收。业务实际调用 `Delay`、`DelayFrame` 和 `WaitUntil`，每 16 轮刷新一次共用的关卡流水线。游戏和关卡源码约 **65.5 KiB**，每次关卡刷新校验 176 次真实续体恢复。

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="assets/benchmarks/unity-game-dark.svg">
  <img alt="Win64 IL2CPP 游戏每轮墙钟、活跃耗时和实际帧数" src="assets/benchmarks/unity-game-light.svg" width="100%">
</picture>

使用 Unity 6000.0.43f1 Win64 Release IL2CPP。活跃耗时包含 Update、PostLateUpdate 以及每轮启动和消费，覆盖帧末延迟归还。32 角色时 LuminTask 每轮 **4.312 ms 墙钟 / 2.408 ms 活跃时间**，UniTask 为 **4.305 ms / 1.913 ms**。真实定时使两库每轮分别推进约 **436 帧和 300 帧**，每帧 Update 均为 **3.00 µs**。同一并发度下，固定三帧 `GameWave` 的活跃耗时分别约 **152 µs 和 149 µs**。

### ♻️ Unity 持续运行驻留

每种库和并发度各启动 2 个 Win64 Player。每个 Player 持续复用同一场景、角色池和任务缓存，先预热 137 轮，再跑 5 个连续窗口，每窗 137 轮。自然 GC 和运行时维护照常进行。最后一轮的任务归还后，CDB 抓取进程 dump。

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="assets/benchmarks/unity-residency-dark.svg">
  <img alt="Win64 IL2CPP 进程 dump 实测的 LuminTask 1.0.7、LuminTask 2.0 和 UniTask 驻留对比" src="assets/benchmarks/unity-residency-light.svg" width="100%">
</picture>

空闲节点及委托、池索引、槽页和调度器合计，32 角色时 LuminTask 2.0 驻留 **90,696 B**，比 1.0.7 少 **7.9%**，比 UniTask 少 **55.7%**。1 角色时 2.0 驻留 **57,968 B**，比 1.0.7 少 **13.1%**，比 UniTask 少 **57.2%**。统计读取 dump 中的 IL2CPP 实例大小，计入对象和数组头。同一库和并发度的两次结果一致。[测量方法及复现步骤](../benchmarks/README.md#按库归因的进程-dump)

在按固定节奏运行的 32 → 1 → 32 角色场景中，槽容量随负载从 **224 降到 64，再回到 224 槽**，游戏和自然 GC 持续运行。[阶段驻留夹具](../benchmarks/README.md#持续运行驻留)

### 📦 WebGL 异步代码体积

Size 用 Unity 2022.3.48f1c1 为同一关卡和玩法分别构建三库的独立 WebGL Player。使用 Release IL2CPP、High stripping 和 OptimizeSize。各臂裁剪后的关卡程序集都保留 **227 个方法和 69 个 async 状态机定义**。

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="assets/benchmarks/unity-size-dark.svg">
  <img alt="LuminTask 相比 UniTask 的 WebGL 库运行时和业务异步函数体降幅" src="assets/benchmarks/unity-size-light.svg" width="100%">
</picture>

**这套业务中，LuminTask 的最终 WebGL 异步代码比 UniTask 少 22.2%。** 运行时和业务 async 生成代码按函数去重后合计 **363,474 B** 和 **467,296 B**。异步代码从 IL2CPP 注册表追到最终 Wasm 函数体，计入 Unity 适配、共享泛型实现和调整桩。LuminTask 1.0.7 在同一夹具中合计 **372,970 B**。[测量快照](assets/benchmarks/summary.json)

在本机运行[三套基准夹具](../benchmarks/README.md)，可生成计时、驻留和包体报告。

## 📚 文档

| | 指南 | 内容 |
| :---: | --- | --- |
| 🚀 | [API 指南](usage.md) | 调度、取消、组合与 Task 互操作 |
| 🧱 | [架构约束](architecture.cn.md) | 槽位、代际校验和内存所有权 |
| 🛡️ | [诊断](diagnostics.md) | Unity 任务监控、分析器规则和单次消费错误 |
| 🎮 | [Unity 安装](../eng/Unity-Installation.md) | IL2CPP 配置和可选适配 |
| 🔄 | [从 1.x 迁移](migration.md) | 任务源、结果存储和迁移路径 |
| 📊 | [基准测试](../benchmarks/README.md) | CoreCLR、Unity 性能、驻留和包体 |
| 🧪 | [工程与发布](ci.md) · [模糊测试](fuzzing.md) | 构建检查、失败复现和候选包 |

## 🧩 平台组件

| 组件 | 支持内容 |
| --- | --- |
| 📦 [LuminTask](../src/LuminTask/README.md) | 任务值、托管任务源、调度与组合 |
| 🎮 [Unity 适配](../eng/Unity-Installation.md) | PlayerLoop、引擎操作、协程和 UI，以及可选的 Addressables、TMP、DOTween 和 YooAsset 适配 |
| 🧰 [AsyncEx](usage.md#unity-and-asyncex) | 异步锁、信号量、延迟初始化与通道 |
| 🛡️ [Roslyn 分析器](diagnostics.md) | 随 NuGet 包提供的编译期任务所有权检查 |

## 🤖 AI Skill

[LuminTask 使用技能](../skills/lumintask/SKILL.md) 为编码助手提供所有权、组合、取消与 Unity 用法。

## 🤝 参与贡献

参见[参与贡献](../CONTRIBUTING.md)与[仓库约定](../AGENTS.md)，了解构建、测试和基准命令。

## 💖 致谢

LuminTask 的设计参考了 [UniTask](https://github.com/Cysharp/UniTask) 和 [AsyncEx](https://github.com/StephenCleary/AsyncEx)。

## 📄 许可证

[MIT 许可证](../LICENSE)
