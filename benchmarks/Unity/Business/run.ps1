#Requires -Version 7.0
[CmdletBinding()]
param(
    [string]$UnityEditor,
    [string]$Output = 'artifacts/unity-business',
    [ValidateSet('Game', 'Size')][string]$Fixture = 'Game',
    [ValidateSet('Win64', 'WebGL')][string]$Target,
    [ValidateSet('All', 'Build', 'Run', 'Report')][string]$Mode = 'All',
    [ValidateSet('Task', 'LuminTask', 'UniTask')][string[]]$Library = @('Task', 'LuminTask', 'UniTask'),
    [string]$CoreAssembly,
    [string]$UnsafeAssembly,
    [string]$UnityAdapterSource,
    [switch]$TraceLoop,
    [ValidateRange(1, 1000)][int]$TargetFrameRate,
    [switch]$AttributeWasm,
    [switch]$AttributeIdleCache,
    [switch]$DumpOwnedMemory,
    [switch]$LegacyLumin,
    [long]$BuildAffinityMask,
    [ValidateRange(32, 32000000)][int]$Orders = 160000,
    [ValidateRange(32, 3200000)][int]$WarmupOrders = 32000,
    [ValidateRange(1, 100)][int]$Windows = 5,
    [ValidateRange(1, 1000)][int]$FrameBatches = 24,
    [ValidateRange(1, 1000)][int]$WarmupFrameBatches = 4,
    [switch]$Residency,
    [ValidateSet('Order', 'Mixed', 'FanOut', 'GameWave', 'GameBusiness', 'PhasedGameBusiness')][string[]]$ResidencyScenario = @('GameBusiness', 'GameWave', 'Order', 'Mixed', 'FanOut'),
    [ValidateRange(32, 3200000)][int]$ResidencyOrders = 32000,
    [ValidateRange(1, 10000)][int]$ResidencyWaves = 500
)

$ErrorActionPreference = 'Stop'
if (!$PSBoundParameters.ContainsKey('Target')) {
    $Target = if ($Fixture -eq 'Size') { 'WebGL' } else { 'Win64' }
}
if ($AttributeWasm -and ($Fixture -ne 'Size' -or $Target -ne 'WebGL')) {
    throw '-AttributeWasm requires the WebGL Size fixture.'
}
if ($AttributeIdleCache -and ($Fixture -ne 'Game' -or $Target -ne 'Win64' -or !$Residency -or
    $Mode -in 'Build', 'Report' -or 'GameBusiness' -notin $ResidencyScenario -or
    'LuminTask' -notin $Library -or 'UniTask' -notin $Library)) {
    throw '-AttributeIdleCache requires GameBusiness residency runs for both LuminTask and UniTask.'
}
$repo = (Resolve-Path (Join-Path $PSScriptRoot '../../..')).Path
$shared = Join-Path $repo 'benchmarks/LuminTask.BusinessWorkloads'
$campaign = Join-Path $PSScriptRoot 'Campaign'
$outputRoot = [IO.Path]::GetFullPath($Output)
$uniTaskCommit = '7c0f199fe0d3fc528024488ccd671e6c7b27745b' # 2.5.10
$comparableLibraries = @('Task', 'LuminTask', 'UniTask')

if (!$IsWindows) { throw 'Run this fixture on Windows with the corresponding Unity IL2CPP build module.' }
if ($DumpOwnedMemory -and ($Fixture -ne 'Game' -or $Target -ne 'Win64' -or $Mode -ne 'Build' -or 'Task' -in $Library)) {
    throw '-DumpOwnedMemory builds the diagnostic Win64 Game fixture for LuminTask or UniTask.'
}
if ($LegacyLumin -and (!$DumpOwnedMemory -or $Library.Count -ne 1 -or $Library[0] -ne 'LuminTask' -or !$CoreAssembly -or !$UnityAdapterSource)) {
    throw '-LegacyLumin requires a dump build with the 1.0.7 Core assembly and Unity adapter.'
}
if (($TraceLoop -or $TargetFrameRate) -and ($Fixture -ne 'Game' -or $Target -ne 'Win64' -or $Residency -or $Mode -eq 'Build')) {
    throw '-TraceLoop and -TargetFrameRate require a Win64 Game timing run.'
}
if ($Orders % 32 -ne 0 -or $WarmupOrders % 32 -ne 0) { throw 'Order counts must be multiples of 32.' }
if (@($Library | Select-Object -Unique).Count -ne $Library.Count) { throw 'Choose each library once.' }
if ($Residency -and ($Fixture -ne 'Game' -or $Target -ne 'Win64')) {
    throw 'The residency pass uses the Win64 Game fixture.'
}
if ($Residency -and $ResidencyOrders % 32 -ne 0) { throw 'Residency order counts must be multiples of 32.' }
if ($Fixture -eq 'Size') {
    if ($Mode -eq 'Run') { throw 'Size is a build-only fixture.' }
    if ($Mode -eq 'All') { $Mode = 'Build' }
}
elseif ($Mode -eq 'Report') {
    throw 'Report uses the Size fixture.'
}
if ($Mode -notin 'Build', 'Report' -and $Target -eq 'WebGL') {
    throw 'Use -Mode Build for WebGL. Open each built player through an HTTP server and capture UNITY_BUSINESS_REPORT from the browser console.'
}

function Invoke-HiddenProcess([string]$Executable, [string[]]$Arguments, [int]$TimeoutSeconds, [string]$Log, [long]$AffinityMask = 0) {
    $info = [Diagnostics.ProcessStartInfo]::new($Executable)
    $info.UseShellExecute = $false
    $info.CreateNoWindow = $true
    foreach ($argument in $Arguments) { $info.ArgumentList.Add($argument) }
    $process = [Diagnostics.Process]::Start($info)
    try {
        if ($AffinityMask -ne 0) {
            try { $process.ProcessorAffinity = [IntPtr]$AffinityMask }
            catch {
                $process.Kill($true)
                throw
            }
        }
        if (!$process.WaitForExit($TimeoutSeconds * 1000)) {
            $process.Kill($true)
            throw "Process timed out. See $Log"
        }
        if ($process.ExitCode -ne 0) { throw "Process exited with code $($process.ExitCode). See $Log" }
    }
    finally { $process.Dispose() }
}

function Measure-PeCode([string]$Path) {
    $reader = [IO.BinaryReader]::new([IO.File]::OpenRead($Path))
    try {
        $reader.BaseStream.Position = 0x3c
        $header = $reader.ReadUInt32()
        $reader.BaseStream.Position = $header
        if ($reader.ReadUInt32() -ne 0x4550) { throw "Unexpected PE header in $Path" }
        $reader.BaseStream.Position = $header + 6
        $sectionCount = $reader.ReadUInt16()
        $reader.BaseStream.Position = $header + 20
        $start = $header + 24 + $reader.ReadUInt16()
        $sections = @{}
        for ($i = 0; $i -lt $sectionCount; $i++) {
            $reader.BaseStream.Position = $start + 40 * $i
            $name = [Text.Encoding]::ASCII.GetString($reader.ReadBytes(8)).TrimEnd([char]0)
            $sections[$name] = $reader.ReadUInt32()
        }
        if (!$sections.ContainsKey('il2cpp') -or !$sections.ContainsKey('.text')) { throw "Missing code sections in $Path" }
        return $sections
    }
    finally { $reader.Dispose() }
}

function Read-Gzip([IO.FileInfo]$File) {
    $compressed = $File.OpenRead()
    $stream = [IO.Compression.GZipStream]::new($compressed, [IO.Compression.CompressionMode]::Decompress)
    $destination = [IO.MemoryStream]::new()
    try {
        $stream.CopyTo($destination)
        return ,$destination.ToArray()
    }
    finally { $destination.Dispose(); $stream.Dispose() }
}

function Measure-WebMetadata([byte[]]$Data) {
    if ([Text.Encoding]::ASCII.GetString($Data, 0, 16) -ne "UnityWebData1.0`0") {
        throw 'Unexpected Unity WebGL data archive header.'
    }
    $end = [BitConverter]::ToUInt32($Data, 16)
    $position = 20
    while ($position -lt $end) {
        $length = [BitConverter]::ToUInt32($Data, $position + 4)
        $nameLength = [BitConverter]::ToUInt32($Data, $position + 8)
        $name = [Text.Encoding]::UTF8.GetString($Data, $position + 12, $nameLength)
        if ($name.EndsWith('global-metadata.dat')) {
            return @{ Offset = [BitConverter]::ToUInt32($Data, $position); Length = $length }
        }
        $position += 12 + $nameLength
    }
    throw 'Missing global-metadata.dat in the Unity WebGL data archive.'
}

function Measure-WasmCode([byte[]]$Bytes) {
    if ([BitConverter]::ToUInt32($Bytes, 0) -ne 0x6d736100) { throw 'Unexpected WASM header.' }
    $position = 8
    while ($position -lt $Bytes.Length) {
        $section = $Bytes[$position++]
        $length = 0
        $shift = 0
        do {
            $digit = $Bytes[$position++]
            $length = $length -bor (($digit -band 127) -shl $shift)
            $shift += 7
        } while (($digit -band 128) -ne 0)
        if ($section -eq 10) { return $length }
        $position += $length
    }
    throw 'Missing WASM code section.'
}

function Measure-PlayerSize([string]$Path, [string]$Name) {
    $deliverables = @(Get-ChildItem -LiteralPath $Path -Recurse -File | Where-Object {
        $relative = [IO.Path]::GetRelativePath($Path, $_.FullName)
        $relative -notmatch '(?i)dontship|donotship' -and $_.Extension -ne '.pdb'
    })
    $row = [ordered]@{
        library = $Name
        target = $Target
        metadata_bytes = $null
        code_section_bytes = $null
        il2cpp_section_bytes = $null
        native_or_wasm_bytes = $null
        compressed_wasm_bytes = $null
        shipped_bytes = [long]($deliverables | Measure-Object -Property Length -Sum).Sum
    }
    if ($Target -eq 'Win64') {
        $assembly = Get-Item -LiteralPath (Join-Path $Path 'GameAssembly.dll')
        $metadata = Get-Item -LiteralPath (Join-Path $Path 'Benchmark_Data/il2cpp_data/Metadata/global-metadata.dat')
        $sections = Measure-PeCode $assembly.FullName
        $row.metadata_bytes = $metadata.Length
        $metadataNames = [Text.Encoding]::ASCII.GetString([IO.File]::ReadAllBytes($metadata.FullName))
        $row.code_section_bytes = $sections['.text'] + $sections['il2cpp']
        $row.il2cpp_section_bytes = $sections['il2cpp']
        $row.native_or_wasm_bytes = $assembly.Length
    }
    else {
        $dataFile = Get-Item -LiteralPath (Join-Path $Path 'Build/Benchmark.data.gz')
        $wasmFile = Get-Item -LiteralPath (Join-Path $Path 'Build/Benchmark.wasm.gz')
        $data = Read-Gzip $dataFile
        $wasm = Read-Gzip $wasmFile
        $metadata = Measure-WebMetadata $data
        $row.metadata_bytes = $metadata.Length
        $metadataNames = [Text.Encoding]::ASCII.GetString($data, $metadata.Offset, $metadata.Length)
        $row.code_section_bytes = Measure-WasmCode $wasm
        $row.native_or_wasm_bytes = $wasm.Length
        $row.compressed_wasm_bytes = $wasmFile.Length
    }
    if (($Name -eq 'LuminTask') -ne $metadataNames.Contains("LuminTask.dll`0") -or
        ($Name -eq 'UniTask') -ne $metadataNames.Contains("UniTask.dll`0")) {
        throw "IL2CPP metadata does not match the isolated $Name player."
    }
    [pscustomobject]$row
}

function Measure-Median($Values) {
    $sorted = @($Values | ForEach-Object {
        [double]::Parse($_, [Globalization.CultureInfo]::InvariantCulture)
    } | Sort-Object)
    $middle = [int][Math]::Floor($sorted.Count / 2)
    if (($sorted.Count % 2) -ne 0) { return $sorted[$middle] }
    ($sorted[$middle - 1] + $sorted[$middle]) * 0.5
}

if ($Mode -in 'All', 'Build') {
    if (!$UnityEditor) { throw '-UnityEditor is required when building.' }
    $UnityEditor = (Resolve-Path -LiteralPath $UnityEditor).Path
    $product = (Get-Item -LiteralPath $UnityEditor).VersionInfo.ProductVersion
    if ($product -notmatch '^([^_]+)_([a-f0-9]+)$') { throw "Could not read the Unity editor version from $UnityEditor" }
    $version = $Matches[1]
    $revision = $Matches[2]
    foreach ($name in $Library) {
        if (Test-Path -LiteralPath (Join-Path $outputRoot "$Fixture-$Target-$name")) {
            throw "Choose a new output directory. $Fixture-$Target-$name already exists under $outputRoot"
        }
    }
    if ('LuminTask' -in $Library) {
        if (!$CoreAssembly) {
            $coreProject = Join-Path $repo 'src/LuminTask/LuminTask.csproj'
            dotnet build $coreProject -c Release -f netstandard2.1
            if ($LASTEXITCODE -ne 0) { throw 'Building the LuminTask Core assembly failed.' }
            $CoreAssembly = Join-Path $repo 'src/LuminTask/bin/Release/netstandard2.1/LuminTask.dll'
        }
        if (!$UnsafeAssembly) {
            $unsafeNuget = dotnet nuget locals global-packages --list
            if ($LASTEXITCODE -ne 0) { throw 'Could not resolve the global NuGet package directory.' }
            $packages = ($unsafeNuget -replace '^global-packages:\s*', '').Trim()
            $versions = ([xml](Get-Content -Raw -LiteralPath (Join-Path $repo 'eng/Versions.props'))).Project.PropertyGroup
            $UnsafeAssembly = Join-Path $packages "system.runtime.compilerservices.unsafe/$($versions.UnsafeVersion)/lib/netstandard2.0/System.Runtime.CompilerServices.Unsafe.dll"
        }
        $CoreAssembly = (Resolve-Path -LiteralPath $CoreAssembly).Path
        $UnsafeAssembly = (Resolve-Path -LiteralPath $UnsafeAssembly).Path
        if (!$UnityAdapterSource) { $UnityAdapterSource = Join-Path $repo 'src/LuminTask.Unity/UnityPlayerLoop.cs' }
        $UnityAdapterSource = (Resolve-Path -LiteralPath $UnityAdapterSource).Path
    }

    foreach ($name in $Library) {
        $arm = Join-Path $outputRoot "$Fixture-$Target-$name"
        $project = Join-Path $arm 'project'
        $assets = Join-Path $project 'Assets'
        New-Item -ItemType Directory -Path (Join-Path $assets 'Editor'), (Join-Path $project 'Packages'), (Join-Path $project 'ProjectSettings') -Force | Out-Null
        $settings = Join-Path $project 'ProjectSettings/ProjectVersion.txt'
        @("m_EditorVersion: $version", "m_EditorVersionWithRevision: $version ($revision)") | Set-Content -LiteralPath $settings
        Copy-Item (Join-Path $PSScriptRoot "$Fixture/*.cs"), (Join-Path $PSScriptRoot 'Gameplay.cs') -Destination $assets
        $campaignTemplate = Join-Path $campaign 'Workload.cs.in'
        $campaignAssets = (New-Item -ItemType Directory -Path (Join-Path $assets 'Campaign')).FullName
        $taskType, $taskNamespace = switch ($name) {
            'Task' { 'Task'; 'System.Threading.Tasks' }
            'LuminTask' { 'LuminTask'; 'LuminThread' }
            'UniTask' { 'UniTask'; 'Cysharp.Threading.Tasks' }
        }
        $campaignSource = (Get-Content -Raw -LiteralPath $campaignTemplate).Replace('// TASK_USING', "using $taskNamespace;")
        $campaignSource -replace '\bCampaignTask\b', $taskType |
            Set-Content -LiteralPath (Join-Path $campaignAssets 'CampaignWorkload.cs')
        Copy-Item -LiteralPath (Join-Path $campaign 'CampaignTypes.cs') -Destination $campaignAssets
        $campaignReferences = if ($name -eq 'UniTask') { 'UniTask' }
        @{ name = 'LuminBenchmark.Campaign'; references = @($campaignReferences | Where-Object { $_ }) } |
            ConvertTo-Json | Set-Content -LiteralPath (Join-Path $campaignAssets 'Campaign.asmdef')
        if ($Fixture -eq 'Game') {
            Copy-Item (Join-Path $PSScriptRoot 'MiniGame.cs'), (Join-Path $shared '*.cs') -Destination $assets
        }
        Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'Editor/BenchBuild.cs') -Destination (Join-Path $assets 'Editor')
        $manifest = @{ dependencies = @{ 'com.unity.modules.physics' = '1.0.0' } }
        if ($name -eq 'UniTask') {
            $manifest.dependencies['com.cysharp.unitask'] = "https://github.com/Cysharp/UniTask.git?path=src/UniTask/Assets/Plugins/UniTask#$uniTaskCommit"
            Set-Content -LiteralPath (Join-Path $assets 'csc.rsp') '-define:BUSINESS_UNI'
        }
        elseif ($name -eq 'LuminTask') {
            Set-Content -LiteralPath (Join-Path $assets 'csc.rsp') '-define:BUSINESS_LUMIN'
            $plugins = New-Item -ItemType Directory -Path (Join-Path $assets 'Plugins')
            Copy-Item -LiteralPath $CoreAssembly -Destination (Join-Path $plugins 'LuminTask.dll')
            Copy-Item -LiteralPath $UnsafeAssembly -Destination (Join-Path $plugins 'System.Runtime.CompilerServices.Unsafe.dll')
            Copy-Item -LiteralPath $UnityAdapterSource -Destination (Join-Path $assets 'UnityPlayerLoop.cs')
        }
        if ($DumpOwnedMemory) {
            Add-Content -LiteralPath (Join-Path $assets 'csc.rsp') '-define:BUSINESS_OWNED_MEMORY_DUMP'
        }
        if ($LegacyLumin) {
            Add-Content -LiteralPath (Join-Path $assets 'csc.rsp') '-define:BUSINESS_LUMIN_1'
        }
        $manifest | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath (Join-Path $project 'Packages/manifest.json')
        $inputs = [ordered]@{
            fixture = $Fixture
            unity = $version
            unity_revision = $revision
            backend = 'IL2CPP'
            compiler_configuration = 'Release'
            code_generation = 'OptimizeSize'
            stripping = 'High'
            owned_memory_dump = [bool]$DumpOwnedMemory
            legacy_lumin = [bool]$LegacyLumin
            unitask_commit = if ($name -eq 'UniTask') { $uniTaskCommit }
            core_sha256 = if ($name -eq 'LuminTask') { (Get-FileHash -LiteralPath $CoreAssembly).Hash }
            unsafe_sha256 = if ($name -eq 'LuminTask') { (Get-FileHash -LiteralPath $UnsafeAssembly).Hash }
            campaign_template_sha256 = (Get-FileHash -LiteralPath $campaignTemplate).Hash
            source_sha256 = @{}
        }
        Get-ChildItem -LiteralPath $assets -Recurse -Filter '*.cs' | ForEach-Object {
            $inputs.source_sha256[$_.Name] = (Get-FileHash -LiteralPath $_.FullName).Hash
        }
        $inputs | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath (Join-Path $arm 'build-inputs.json')
        $editorTarget = if ($Target -eq 'WebGL') { 'WebGL' } else { 'StandaloneWindows64' }
        $logPath = Join-Path $arm 'build.log'
        $playerDirectory = Join-Path $arm 'output'
        $destination = if ($Target -eq 'WebGL') { Join-Path $playerDirectory 'Benchmark' } else { Join-Path $playerDirectory 'Benchmark.exe' }
        $arguments = @('-batchmode', '-nographics', '-quit', '-projectPath', $project,
            '-buildTarget', $editorTarget, '-executeMethod', 'BenchBuild.Run',
            '-benchBuildOut', $destination, '-benchPlayable', '-logFile', $logPath)
        if ($Target -eq 'WebGL') { $arguments += '-benchWebGL' }
        Write-Host "Building $Fixture for $Target with $name. See $logPath"
        Invoke-HiddenProcess $UnityEditor $arguments 1800 $logPath $BuildAffinityMask
        # BuildReport records internal artifacts as well as shipped files.
        Move-Item -LiteralPath "$destination.build.txt" -Destination (Join-Path $arm 'build.txt')
        if ($Fixture -eq 'Size') {
            if ($Target -eq 'WebGL') { $playerDirectory = $destination }
            $sizes = Measure-PlayerSize $playerDirectory $name
            $sizes | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $arm 'size.json')
            $sizes | Format-List | Out-Host
        }
    }
}

if ($Fixture -eq 'Size') {
    $receipts = @{}
    $sizes = @($comparableLibraries | ForEach-Object {
        $arm = Join-Path $outputRoot "Size-$Target-$_"
        $path = Join-Path $arm 'size.json'
        if (Test-Path -LiteralPath $path) {
            $receipts[$_] = Get-Content -Raw -LiteralPath (Join-Path $arm 'build-inputs.json') | ConvertFrom-Json
            Get-Content -Raw -LiteralPath $path | ConvertFrom-Json
        }
    })
    if ($sizes.Count -eq 0) { throw "No $Target Size receipts under $outputRoot." }
    $sizes | Export-Csv -NoTypeInformation -LiteralPath (Join-Path $outputRoot "$Target-size.csv")
    $coverage = foreach ($size in $sizes) {
        $buildArtifacts = Join-Path $outputRoot "Size-$Target-$($size.library)/project/Library/Bee/artifacts"
        if (!(Test-Path -LiteralPath $buildArtifacts)) { continue }
        $assembly = Get-ChildItem -LiteralPath $buildArtifacts -Filter 'LuminBenchmark.Campaign.dll' -File -Recurse |
            Where-Object { $_.Directory.Name -eq 'ManagedStripped' } | Select-Object -First 1
        if (!$assembly) { continue }
        $pe = [System.Reflection.PortableExecutable.PEReader]::new([IO.File]::OpenRead($assembly.FullName))
        try {
            $metadata = [System.Reflection.Metadata.PEReaderExtensions]::GetMetadataReader($pe)
            $machines = 0
            $stateFields = 0
            $bodies = [Collections.Generic.HashSet[System.Reflection.Metadata.MethodDefinitionHandle]]::new()
            $kickoffs = @{}
            foreach ($handle in $metadata.TypeDefinitions) {
                $type = $metadata.GetTypeDefinition($handle)
                $name = $metadata.GetString($type.Name)
                if ($name -cnotmatch '^<(.+)>d__\d+(?:`\d+)?$') { continue }
                $parent = $type.GetDeclaringType()
                $methodName = $Matches[1]
                if (!$kickoffs.ContainsKey($parent)) { $kickoffs[$parent] = [Collections.Generic.Dictionary[string,int]]::new([StringComparer]::Ordinal) }
                $names = $kickoffs[$parent]
                if (!$names.ContainsKey($methodName)) { $names.Add($methodName, 0) }
                $names[$methodName]++
                $machines++
                $stateFields += $type.GetFields().Count
                foreach ($method in $type.GetMethods()) { $null = $bodies.Add($method) }
            }

            # Use the containing type to distinguish equal method names in different classes.
            # Fail for an ambiguous overload rather than charging its synchronous body to async.
            foreach ($parent in $kickoffs.Keys) {
                $names = $kickoffs[$parent]
                $methods = $metadata.GetTypeDefinition($parent).GetMethods()
                foreach ($method in $methods) {
                    $name = $metadata.GetString($metadata.GetMethodDefinition($method).Name)
                    if (!$names.ContainsKey($name)) { continue }
                    $names[$name]--
                    $null = $bodies.Add($method)
                }
                if ($names.Values | Where-Object { $_ -ne 0 }) { throw "Ambiguous async method in $($assembly.FullName)" }
            }

            $count = 0
            $codeBytes = 0L
            $bodyBytes = 0L
            foreach ($method in $bodies) {
                $rva = $metadata.GetMethodDefinition($method).RelativeVirtualAddress
                if (!$rva) { continue }
                $body = [System.Reflection.Metadata.PEReaderExtensions]::GetMethodBody($pe, $rva)
                $count++
                $codeBytes += $body.GetILBytes().Length
                $bodyBytes += $body.Size
            }
            [pscustomobject]@{
                library = $size.library
                target = $Target
                type_definitions = $metadata.TypeDefinitions.Count
                method_definitions = $metadata.MethodDefinitions.Count
                async_state_machine_definitions = $machines
                async_state_machine_fields = $stateFields
                async_method_bodies = $count
                async_il_bytes = $codeBytes
                async_il_and_method_headers_bytes = $bodyBytes
                campaign_cli_metadata_bytes = $pe.PEHeaders.CorHeader.MetadataDirectory.Size
            }
        }
        finally { $pe.Dispose() }
    }
    if ($coverage) {
        $coverage | Export-Csv -NoTypeInformation -LiteralPath (Join-Path $outputRoot "$Target-campaign.csv")
    }
    $baseline = $sizes | Where-Object library -EQ 'Task'
    if ($baseline) {
        $taskInputs = $receipts['Task']
        $metrics = @('metadata_bytes', 'code_section_bytes', 'il2cpp_section_bytes',
            'native_or_wasm_bytes', 'compressed_wasm_bytes', 'shipped_bytes')
        $overhead = foreach ($arm in $sizes | Where-Object library -NE 'Task') {
            $inputs = $receipts[$arm.library]
            $matches = $true
            foreach ($setting in 'fixture', 'unity', 'unity_revision', 'backend', 'compiler_configuration', 'code_generation', 'stripping') {
                $matches = $matches -and $inputs.$setting -eq $taskInputs.$setting
            }
            $sceneFiles = if ($taskInputs.source_sha256.'Gameplay.cs') { 'Gameplay.cs', 'CampaignTypes.cs' } else { 'MiniGame.cs' }
            foreach ($sourceFile in @($sceneFiles) + @('BenchEntry.cs', 'BenchBuild.cs')) {
                $matches = $matches -and $inputs.source_sha256.$sourceFile -and
                    $inputs.source_sha256.$sourceFile -eq $taskInputs.source_sha256.$sourceFile
            }
            $matches = $matches -and $inputs.campaign_template_sha256 -eq $taskInputs.campaign_template_sha256
            if (!$matches) {
                Write-Warning "$($arm.library) and Task build receipts differ. See their absolute sizes and build inputs."
            }
            $delta = [ordered]@{ library = $arm.library; target = $Target; matched_inputs = $matches }
            foreach ($metric in $metrics) {
                $delta["delta_$metric"] = if ($matches -and $null -ne $arm.$metric -and $null -ne $baseline.$metric) {
                    [long]$arm.$metric - [long]$baseline.$metric
                }
            }
            [pscustomobject]$delta
        }
        if ($overhead) {
            $overhead | Export-Csv -NoTypeInformation -LiteralPath (Join-Path $outputRoot "$Target-size-vs-task.csv")
        }
    }
    if ($AttributeWasm) {
        $script = Join-Path $PSScriptRoot 'Size/measure-wasm-code.py'
        $report = Join-Path $outputRoot 'WebGL-async-code.csv'
        python -B $script $outputRoot --output $report
        if ($LASTEXITCODE -ne 0) { throw "Wasm function attribution failed for $outputRoot." }
    }
    return
}

if ($Mode -ne 'Build' -and $Residency) {
    $sequence = @($Library)
    for ($i = $Library.Count - 1; $i -ge 0; $i--) { $sequence += $Library[$i] }
    $runRoot = Join-Path $outputRoot ('Game-Win64-residency-' + (Get-Date -Format 'yyyyMMdd-HHmmss-fff'))
    New-Item -ItemType Directory -Path $runRoot | Out-Null
    $phasedSamples = [Collections.Generic.List[object]]::new()
    $samples = foreach ($scenario in $ResidencyScenario) {
        $phased = $scenario -eq 'PhasedGameBusiness'
        $widths = if ($phased) { 32 } else { 1, 32 }
        foreach ($width in $widths) {
            for ($index = 0; $index -lt $sequence.Count; $index++) {
                $name = $sequence[$index]
                $player = Join-Path $outputRoot "Game-Win64-$name/output/Benchmark.exe"
                $result = Join-Path $runRoot ('{0}-{1}-{2:D2}-{3}.txt' -f $scenario, $width, ($index + 1), $name)
                $logPath = [IO.Path]::ChangeExtension($result, '.log')
                Write-Host "Sampling Win64 $name $scenario width $width"
                Invoke-HiddenProcess $player @('-batchmode','-nographics','-logFile',$logPath,'-benchOut',$result,
                    '-benchResidencyScenario',$scenario,'-benchResidencyWidth',$width,'-benchWindows',$Windows,
                    '-benchWarmupOrders',$ResidencyOrders,'-benchFrameBatches',$ResidencyWaves) 300 $logPath
                $lines = Get-Content -LiteralPath $result
                if ('status=passed' -notin $lines -or 'backend=IL2CPP' -notin $lines -or
                    'residency_gc=default' -notin $lines -or "library=$name" -notin $lines) {
                    throw "Missing expected residency markers in $result"
                }
                $pattern = if ($phased) { '^(phase,|scene,|busy,|quiet,|return,)' } else {
                    '^(residency_scenario,|\w+,\d+,(baseline|warmup|steady),)'
                }
                $rows = @($lines | Where-Object { $_ -match $pattern } | ConvertFrom-Csv)
                $expectedRows = if ($phased) { 39 } else { $Windows + 2 }
                if ($rows.Count -ne $expectedRows) { throw "Incomplete residency samples in $result" }
                foreach ($row in $rows) {
                    $row | Add-Member -NotePropertyName 'library' -NotePropertyValue $name
                    $row | Add-Member -NotePropertyName 'player_run' -NotePropertyValue ($index + 1)
                    if ($phased) { $phasedSamples.Add($row) } else { $row }
                }
            }
        }
    }
    if ($phasedSamples.Count) {
        $phasedSamples | Export-Csv -NoTypeInformation -LiteralPath (Join-Path $runRoot 'residency-phases.csv')
    }
    if (!$samples) {
        Write-Host "Residency samples: $runRoot"
        return
    }
    $samples | Export-Csv -NoTypeInformation -LiteralPath (Join-Path $runRoot 'residency-samples.csv')
    $residencyMetrics = @('managed_used_bytes', 'managed_reserved_bytes', 'unity_reserved_bytes', 'working_set_bytes', 'private_bytes')
    $residencySummary = foreach ($group in ($samples | Group-Object library, residency_scenario, width)) {
        $rows = $group.Group
        $steady = @($rows | Where-Object phase -EQ 'steady')
        $baseline = @($rows | Where-Object phase -EQ 'baseline')
        $row = [ordered]@{
            library = $rows[0].library
            scenario = $rows[0].residency_scenario
            width = $rows[0].width
            player_runs = $baseline.Count
            steady_windows = $steady.Count
            steady_collections = ($steady.collections | Measure-Object -Sum).Sum
        }
        foreach ($metric in $residencyMetrics) {
            $row["baseline_median_$metric"] = Measure-Median $baseline.$metric
            $row["steady_median_$metric"] = Measure-Median $steady.$metric
            $row["observed_peak_$metric"] = ($steady."peak_$metric" | ForEach-Object { [long]$_ } | Measure-Object -Maximum).Maximum
        }
        if ($steady[0].PSObject.Properties['managed_checkpoint_samples']) {
            foreach ($kind in 'checkpoint', 'after_gc') {
                $count = ($steady."managed_${kind}_samples" | Measure-Object -Sum).Sum
                $bytes = ($steady."managed_${kind}_sum_bytes" | Measure-Object -Sum).Sum
                $row["steady_managed_${kind}_samples"] = $count
                $row["steady_mean_managed_${kind}_bytes"] = if ($count) { [Math]::Round($bytes / $count) }
            }
        }
        [pscustomobject]$row
    }
    $residencySummary | Export-Csv -NoTypeInformation -LiteralPath (Join-Path $runRoot 'residency-summary.csv')
    if ($AttributeIdleCache) {
        $script = Join-Path $PSScriptRoot 'Game/measure-cached-objects.py'
        $arguments = @('-B', $script, '--build-root', $outputRoot, '--residency', $runRoot, '--details')
        if ($UnityEditor) { $arguments += @('--unity-editor', $UnityEditor) }
        python @arguments
        if ($LASTEXITCODE -ne 0) { throw "Cached object attribution failed for $runRoot." }
    }
    Write-Host "Residency samples: $runRoot"
}
elseif ($Mode -ne 'Build') {
    $sequence = @($Library)
    for ($i = $Library.Count - 1; $i -ge 0; $i--) { $sequence += $Library[$i] }
    $runRoot = Join-Path $outputRoot ('Game-Win64-run-' + (Get-Date -Format 'yyyyMMdd-HHmmss-fff'))
    New-Item -ItemType Directory -Path $runRoot | Out-Null
    $measurements = foreach ($index in 0..($sequence.Count - 1)) {
        $name = $sequence[$index]
        $player = Join-Path $outputRoot "Game-Win64-$name/output/Benchmark.exe"
        $result = Join-Path $runRoot ('{0:D2}-{1}.txt' -f ($index + 1), $name)
        $logPath = [IO.Path]::ChangeExtension($result, '.log')
        Write-Host "Running Win64 $name. See $result"
        $arguments = @('-batchmode','-nographics','-logFile',$logPath,'-benchOut',$result,
            '-benchOrders',$Orders,'-benchWarmupOrders',$WarmupOrders,'-benchWindows',$Windows,
            '-benchFrameBatches',$FrameBatches,'-benchWarmupFrameBatches',$WarmupFrameBatches)
        if ($TraceLoop) { $arguments += '-benchLoopTrace' }
        if ($TargetFrameRate) { $arguments += @('-benchTargetFrameRate', $TargetFrameRate) }
        Invoke-HiddenProcess $player $arguments 300 $logPath
        $lines = Get-Content -LiteralPath $result
        if ('status=passed' -notin $lines -or 'backend=IL2CPP' -notin $lines -or "library=$name" -notin $lines) {
            throw "Missing expected success markers in $result"
        }
        if ($name -eq 'LuminTask' -and 'live=0' -notin $lines) { throw "Active LuminTask slots in $result" }
        if ($TraceLoop -and -not ($lines -match '^library_loop_callbacks_per_frame=')) { throw "Missing loop trace in $result" }
        $rows = @($lines | Where-Object { $_ -match '^(scenario,|\w+,\d+,)' } | ConvertFrom-Csv)
        $receipts = Get-Content -Raw -LiteralPath (Join-Path $outputRoot "Game-Win64-$name/build-inputs.json") | ConvertFrom-Json
        $timingCases = if ($receipts.source_sha256.'Gameplay.cs') { 10 } else { 8 }
        if ($rows.Count -ne $timingCases * $Windows + 6) { throw "Incomplete measurements in $result" }
        foreach ($row in $rows) {
            $row | Add-Member -NotePropertyName 'library' -NotePropertyValue $name -PassThru |
                Add-Member -NotePropertyName 'player_run' -NotePropertyValue ($index + 1) -PassThru
        }
    }
    $measurements | Export-Csv -NoTypeInformation -LiteralPath (Join-Path $runRoot 'samples.csv')
    $groups = $measurements | Where-Object { $_.window -ne '0' } | Group-Object -Property library, scenario, width
    $summary = foreach ($group in $groups) {
        $sample = $group.Group[0]
        [pscustomobject]@{
            library = $sample.library
            scenario = $sample.scenario
            width = $sample.width
            samples = $group.Count
            median_ns_per_batch = [Math]::Round((Measure-Median $group.Group.ns_per_batch), 2)
            median_active_ns_per_wave = if ($sample.active_ns_per_wave) {
                [Math]::Round((Measure-Median $group.Group.active_ns_per_wave), 2)
            }
            median_frames_per_wave = if ($sample.active_ns_per_wave) {
                [Math]::Round((Measure-Median @($group.Group | ForEach-Object { [double]$_.frames / [double]$_.batches })), 2)
            }
            median_update_ns_per_wave = if ($sample.update_ns_per_wave) {
                [Math]::Round((Measure-Median $group.Group.update_ns_per_wave), 2)
            }
            median_post_late_update_ns_per_wave = if ($sample.post_late_update_ns_per_wave) {
                [Math]::Round((Measure-Median $group.Group.post_late_update_ns_per_wave), 2)
            }
            median_start_consume_ns_per_wave = if ($sample.start_consume_ns_per_wave) {
                [Math]::Round((Measure-Median $group.Group.start_consume_ns_per_wave), 2)
            }
            median_library_update_ns_per_wave = if ($sample.library_update_ns_per_wave) {
                [Math]::Round((Measure-Median $group.Group.library_update_ns_per_wave), 2)
            }
            median_library_tail_ns_per_wave = if ($sample.library_tail_ns_per_wave) {
                [Math]::Round((Measure-Median $group.Group.library_tail_ns_per_wave), 2)
            }
        }
    }
    $summary | Export-Csv -NoTypeInformation -LiteralPath (Join-Path $runRoot 'medians.csv')
    $summary | Format-Table -AutoSize
}
