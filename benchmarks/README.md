# LuminTask 基准测试

三套业务夹具分别测后端业务、小游戏异步流程和小游戏包体。每套使用相同业务逻辑对照 LuminTask、原生 Task 和 UniTask。保留原始样本、运行环境及构建参数，按场景判断耗时、分配和驻留。

[2026-12-15 全项目性能与包体审计](audit-2026-12-15.md)记录两版候选包的配对耗时、分配、槽存储与播放器体积。单独测量组合、枚举、取消注册、续体、结果单元和双端队列可运行 `dotnet run --project benchmarks/LuminTask.HotPaths -c Release`。

[小游戏包体与分配复测](mini-audit-2026-12-15.md)以实际 WebGL 的元数据、Wasm 和交付文件为准。

[最终一轮小游戏与 32 位复测](wasm32-2026-12-15.md)记录 IL2CPP 定义表字节数、WebGL 产物、首次重入分配与帧调度驻留。

## CoreCLR 后端

`LuminTask.BusinessWorkloads` 保存后端业务代码、输入、完成顺序和预期校验和。每种业务以 1 单和 32 单在途运行。业务数组在预热前分配，计时包含台架驱动、完成源、真实挂起、恢复及消费。

| 业务 | 工作负载 |
| --- | --- |
| Order | 四层 async 订单，库存和支付分开完成，两处真实挂起 |
| Mixed | 每四单有一单走三次真实挂起，其余同步完成 |
| FanOut | 并行启动两个分支，先完成右分支，再完成左分支并汇合 |

固定两次外部等待的 1、2、4、8 层订单、跨线程发布、定时等待和 ValueTask 转换有独立的分段基准。[运行方法与测量结果](suspension.md)

CoreCLR 默认 .NET 11，比较启用 Runtime Async 的原生 Task、LuminTask 和 UniTask。业务在当前线程按设定的响应顺序显式发布输入完成。自检也用传统 Task 编译同一份源码，校验编译模式、挂起边界、结果、0 B 分配和活动槽。可用 `-BenchmarkFilter '*ManagedLoopBenchmark*'` 或 `-Mode Compare -CaseFilter Frame` 单独测托管 PlayerLoop。此诊断等待 1+2 或 2+1 帧，在第三次 tick 消费。原生 Task 和 UniTask 由固定缓冲区驱动，同样在指定 tick 发布。

```powershell
# PowerShell 7，从仓库根目录执行。默认生成自检、配对对照和完整 BenchmarkDotNet 报告。
./benchmarks/run-business.ps1
# 使用同一份业务程序集交错对照两个 Core DLL。1.15 是此命令选定的验收比值。
./benchmarks/run-business.ps1 -Mode Compare -PreviousCore ./artifacts/baseline/LuminTask.dll -MaximumRatio 1.15
# 只跑 BenchmarkDotNet；用 -BenchmarkFilter 选择方法或参数。
./benchmarks/run-business.ps1 -Mode BenchmarkDotNet
```

配对对照默认预热 6 个窗口，再轮换顺序测 12 个窗口，每窗 160,000 单。每一行测试独立的场景与在途数，倍数取同轮耗时比的中位数。对照保存每窗样本、GC 各代计数、DLL 哈希和预热后的池、槽页及调度缓冲区大小。显式设置 `-MaximumRatio` 时，每个选定场景都需要达到阈值。预热后有托管线程分配即验收失败。默认结果保存在 `artifacts/business`，业务项目及运行入口均在仓库内。

## IL2CPP 小游戏业务

`Unity/Business/Game` 的 GameBusiness 场景覆盖资源准备、并行汇合、生成冷却、输入就绪、移动、动画、计分和回收。它使用真实 `Delay`、`DelayFrame` 和 `WaitUntil`，首轮及此后每 16 轮刷新关卡数据。每次刷新跑过 `Campaign` 中的泛型扇出、集合结果和多层异步方法，校验 176 次实际续体恢复，并把结果计入波次分数。三库共用一份关卡源码和结果校验。原生 Task 在 Win64 使用系统定时器，在 WebGL 以帧内时钟检查截止时间。Task 的帧等待和条件等待由同一场景的 Update 驱动。

GameWave 保留固定三帧的调度诊断。报告分别记录整轮墙钟时间、实际帧数、启动和消费耗时，以及 Update 和 PostLateUpdate 子树耗时。PostLateUpdate 包含相应库的帧末回收。共享的订单、缓存混合与扇出工作负载另测回调吞吐。

```powershell
$winUnity = 'C:/Program Files/Unity/Hub/Editor/6000.0.43f1/Editor/Unity.exe'
./benchmarks/Unity/Business/run.ps1 -Fixture Game -UnityEditor $winUnity -Output artifacts/unity-business
# 重跑已有的三个 Player，按正反顺序运行。
./benchmarks/Unity/Business/run.ps1 -Fixture Game -Mode Run -Output artifacts/unity-business
```

输出每个 Player 的构建输入、日志、完整样本和中位数。可用 `-Mode Build` 仅构建，用 `-CoreAssembly` 指定 netstandard2.1 Core。

`-TraceLoop` 额外统计各库实际注入的 Update 和 PostLateUpdate 回调。采样包含逐回调计时的开销，单独保留诊断结果。可用 `-TargetFrameRate 120` 重跑同一份完整业务，在实际波次帧数一致时比较每波工作量。实时冷却和业务校验沿用默认场景。

```powershell
./benchmarks/Unity/Business/run.ps1 -Fixture Game -Mode Run -TraceLoop -TargetFrameRate 120 -FrameBatches 12 -Output artifacts/unity-business
```

### 持续运行驻留

用同一批 Win64 Game Player 单独跑驻留。每次启动只测一个场景和在途数，场景对象和任务缓存贯穿预热及所有窗口。Player 保持默认 GC 策略，自然收集照常推进。采样在每组工作或每轮游戏结束时执行，记录场景就绪后的基线、各窗末值和窗内观测最大值。

```powershell
./benchmarks/Unity/Business/run.ps1 -Fixture Game -Mode Run -Residency -Output artifacts/unity-business
# 仅跑完整小游戏业务
./benchmarks/Unity/Business/run.ps1 -Fixture Game -Mode Run -Residency -ResidencyScenario GameBusiness -AttributeIdleCache -ResidencyWaves 137 -Windows 5 -Output artifacts/unity-business
```

默认每种库、场景和在途数以正反顺序各跑一次。GameWave 预热 500 轮，再测 5 窗，每窗 500 轮，每轮经过 3 个真实 Update 帧。手动场景每窗 32,000 单，可用 `-ResidencyOrders` 调整。输出 `residency-samples.csv` 和 `residency-summary.csv`，分开记录托管堆占用、托管堆保留、Unity 保留内存、Windows 工作集和私有提交量，以及 LuminTask 的空闲池、槽页、目录和调度缓冲区。托管堆占用包含等待自然 GC 回收的对象，工作集覆盖整个 Player。驻留流程不主动收集或裁剪。

驻留汇总同时保留窗口末占用中位数、所有批次或波次检查点的加权占用均值，以及检测到自然 GC 后首个检查点的均值。原始样本记录各组的样本数、占用字节总和及实际帧数。检查点均值覆盖整个工作窗口，收集后样本显示自然 GC 周期对窗口末读数的影响。

`-AttributeIdleCache` 使用 Python 3.10 或更新版本及 Unity 自带的 Mono.Cecil，读取两个库的 Win64 IL2CPP 对象布局和实测缓存计数。`cached-object-bounds.csv` 比较空闲节点和其独占委托，另外的明细表记录 LuminTask 槽页、索引和调度数组的计费上界。[驻留归因方法](Unity/Business/Game/CacheLayout/README.md)

`PhasedGameBusiness` 使用同一业务先运行 512 波 32 角色，再运行 640 波 1 角色，最后回到 32 角色运行 64 波。前两段每 25 ms 启动一波，两组场景对象贯穿整个过程。`residency-phases.csv` 每 32 波记录一次整堆占用、自然 GC 次数和 LuminTask 槽页容量，用于观察需求回落后保留的容量和再次升载时的增长。

```powershell
./benchmarks/Unity/Business/run.ps1 -Fixture Game -Mode Run -Residency -ResidencyScenario PhasedGameBusiness -Output artifacts/unity-business
```

#### 按库归因的进程 dump

使用 WinDbg 同套的 x64 CDB、Python 3.10 或更新版本和 Unity 6000.0.43f1 的 Win64 IL2CPP 模块。三个 Player 使用 Release、High stripping 和 OptimizeSize。实测环境为 Windows 11 x64、Intel Core i7-13650HX、40,579 MiB 内存。每个进程预热 137 波，持续跑 5 个窗口，每窗 137 波。默认 GC 和运行时维护照常运行。最后一波完成并归还任务后，CDB 执行 `.dump /ma`。

诊断夹具在抓取之后遍历空闲池、索引、槽存储和 PlayerLoop 的独占对象。1.0.7 枚举已实例化的泛型池，其中状态机池读取 GameBusiness 所在主线程。CDB 记录实际对象地址，读取工具使用匹配的 GameAssembly.pdb 解析 IL2CPP 对象头、实例大小和数组长度及步长。每个地址只计一次。统计范围为对象和数组实例字节，包含对象头。业务对象、Unity 的 PlayerLoop 树、运行时类型元数据和分配器保留空间在此范围之外。

```powershell
$root = 'artifacts/game-owned-memory'
$unity = 'C:/Program Files/Unity/Hub/Editor/6000.0.43f1/Editor/Unity.exe'
$cdb = Join-Path (Get-AppxPackage '*WinDbg*').InstallLocation 'amd64/cdb.exe'
./benchmarks/Unity/Business/run.ps1 -Fixture Game -Mode Build -DumpOwnedMemory -Library LuminTask,UniTask -UnityEditor $unity -Output $root

$legacy = "$root/source-1.0.7"
git archive --format=zip --output="$root/source-1.0.7.zip" d888c8cee0ea38c90c8627944bc67594d2f80336
Expand-Archive "$root/source-1.0.7.zip" $legacy
dotnet build "$legacy/src/LuminTask" -c Release -f netstandard2.1
./benchmarks/Unity/Business/run.ps1 -Fixture Game -Mode Build -DumpOwnedMemory -LegacyLumin -Library LuminTask `
    -UnityEditor $unity -CoreAssembly "$legacy/src/LuminTask/bin/Release/netstandard2.1/LuminTask.dll" `
    -UnityAdapterSource "$legacy/Unity/UnityPlayerLoop.cs" -Output "$root/legacy"

$arms = @{
    'LuminTask' = "$root/Game-Win64-LuminTask"
    'LuminTask-1.0.7' = "$root/legacy/Game-Win64-LuminTask"
    'UniTask' = "$root/Game-Win64-UniTask"
}
foreach ($prefix in '', 'repeat-') {
    $order = if ($prefix) { 'UniTask', 'LuminTask-1.0.7', 'LuminTask' } else { 'LuminTask', 'LuminTask-1.0.7', 'UniTask' }
    foreach ($library in $order) {
        foreach ($width in 1, 32) {
            python benchmarks/Unity/Business/Game/dump-owned-memory.py --cdb $cdb --arm $arms[$library] `
                --width $width --output "$root/$prefix$library-$width"
        }
    }
}
python benchmarks/make-charts.py --owned-memory $root
```

每次抓取保存 `owned.dmp`、CDB 日志、逐地址的 `objects.csv` 和分类汇总 `summary.csv`。保留现有输出时，请为新测量选用新的输出目录。可仅传 `--output` 从已有 dump 和日志重算。图表取 2.0 的较大总量样本和两组参考库的较小总量样本。已发布数据的两次抓取在各分类上完全一致。

## IL2CPP 小游戏包体

`Unity/Business/Size` 默认构建独立 WebGL 小场景，运行与 GameBusiness 相同的波次和关卡刷新。测量工具和 GameWave 诊断只进入 Game Player。各库分开生成 Release IL2CPP、High stripping、OptimizeSize Player。UniTask 固定到 2.5.10 的 UPM commit。脚本检查裁剪后的库隔离，并按实际交付文件计数，单列 Wasm 代码段、元数据和发布文件。

```powershell
$webUnity = 'C:/Program Files/Unity/Hub/Editor/2022.3.48f1c1/Editor/Unity.exe'
./benchmarks/Unity/Business/run.ps1 -Fixture Size -UnityEditor $webUnity -AttributeWasm -Output artifacts/unity-business
```

报告为 `WebGL-size.csv`，同时保存每个 Player 的构建输入和原始文件。WebGL 使用对应 Editor 的 WebGL 构建模块。历史对照可显式指定 `-Target Win64`。

原生 Task Player 提供同场景的发布基线。脚本同时输出 `*-size-vs-task.csv`，记录 LuminTask 和 UniTask 相对基线的元数据、代码段和交付文件净增量。净增量包含替换 async 实现后引起的业务程序集、BCL、裁剪和链接变化。`*-campaign.csv` 从裁剪后的业务程序集直接统计 async 启动方法和状态机的方法体，单列 IL 指令、含方法头及异常表的字节数，以及整个业务程序集的 CLI 元数据。用 `-Fixture Size -Mode Report` 可从已有构建记录重新生成报表。做版本对照时，将各版本的 Core 和 Unity 适配源码一起替换，并使用不同输出目录。

`-AttributeWasm` 还生成 `WebGL-async-code.csv`。归因工具读取原始构建目录中的 IL2CPP 注册表、元数据和最终 Wasm，计入调整桩及保留下来的泛型实现，并按函数索引去重。LuminTask 的运行时也计入编入 Unity 项目的适配器。报告同时列出裁剪后的全局与库内类型数、方法数及库泛型方法注册项。类型数包含 `<Module>`，多个注册项可能共用一份 Wasm 函数体。`library_definition_table_bytes` 统计库在类型、方法、字段、参数、属性和事件六张定长表中的总字节，未计入共享字符串、泛型及其他索引。安装 Python 3 后，也可以对已有完整构建用 `-Fixture Size -Mode Report -AttributeWasm` 重算。

1.0.7 的历史 Win64 README 使用包含更多 API 的业务，整包差额也包含当时 UniTask 引入的 UGUI、TextMeshPro 等模块。它另列的库元数据归属和生成 C/C++ 文本各有独立口径。跟踪重构回归时，应在同一 API 调用图、Unity 版本和构建配置下重建两个版本。[1.0.7 README](https://github.com/TheLight-233/LuminTask/blob/d888c8cee0ea38c90c8627944bc67594d2f80336/README.md#benchmark)

## README 图表

`python benchmarks/make-charts.py` 从仓库内的[测量快照](../docs/assets/benchmarks/summary.json) 重生成浅色和深色 SVG。更新数据时，为脚本传入 `--coreclr`、`--game`、`--residency` 和 `--size` 对应的实测报表。`--async-code` 读取 Wasm 函数归因，`--owned-memory` 读取进程 dump 的分项汇总。快照记录输入文件路径和 SHA-256。

代码体积图比较同一关卡的库运行时和业务 async 最终 Wasm 函数体。各集合按函数索引去重，合计取两个集合的并集。`WebGL-size.csv` 保留完整构建的工程收据。驻留图比较 LuminTask 1.0.7、2.0 和 UniTask 的库独占实例字节。整堆报表保留逐波检查点均值、窗口末采样、整进程工作集、峰值和自然 GC 计数。
## 多平台与长时基准矩阵

矩阵包含桌面与移动 ARM64、从 1 到 N 的工作线程、长时 soak、尾延迟与驻留回归。[运行方式与报告口径](runtime-matrix.md)
