[CmdletBinding()]
param(
    [ValidateSet('Smoke', 'Soak')][string]$Profile = 'Smoke',
    [string]$Output = 'artifacts/runtime-matrix',
    [string]$HostLabel,
    [ValidateSet('X64', 'Arm64')][string]$ExpectedArchitecture,
    [int[]]$Workers,
    [ValidateSet('burst', 'handoff')][string[]]$Workloads = @('burst', 'handoff'),
    [ValidateSet('FullOpts', 'TieredPGO')][string]$Jit = 'FullOpts',
    [string]$MatrixAssembly,
    [ValidateRange(1, 3600)][int]$SoakWindowSeconds = 30,
    [ValidateRange(3, 720)][int]$SoakWindows = 60
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
$architecture = [Runtime.InteropServices.RuntimeInformation]::OSArchitecture.ToString()
if ($ExpectedArchitecture -and $architecture -ne $ExpectedArchitecture) {
    throw "The runner is $architecture, expected $ExpectedArchitecture."
}
$linuxCpu = if ($IsLinux) { @(lscpu) } else { @() }
$machine = switch ($true) {
    $IsWindows { Get-ItemPropertyValue -LiteralPath 'HKLM:\HARDWARE\DESCRIPTION\System\CentralProcessor\0' -Name ProcessorNameString -ErrorAction SilentlyContinue }
    $IsLinux { ($linuxCpu | Where-Object { $_ -match '^Model name:' } | Select-Object -First 1) -replace '^Model name:\s*', '' }
    $IsMacOS { (sysctl -n machdep.cpu.brand_string) }
}
if (!$HostLabel) { $HostLabel = if ($machine) { $machine } else { [Runtime.InteropServices.RuntimeInformation]::OSDescription } }

$outputRoot = (New-Item -Force -ItemType Directory -Path $Output).FullName
$dll = if ($MatrixAssembly) { (Resolve-Path -LiteralPath $MatrixAssembly).Path } else {
    $project = Join-Path $PSScriptRoot 'LuminTask.RuntimeMatrix/LuminTask.RuntimeMatrix.csproj'
    $app = Join-Path $outputRoot 'app'
    dotnet build $project -c Release --artifacts-path (Join-Path $outputRoot 'build') -o $app | Out-Host
    if ($LASTEXITCODE) { throw 'Could not build the matrix benchmark.' }
    Join-Path $app 'LuminTask.RuntimeMatrix.dll'
}
dotnet --info | Set-Content (Join-Path $outputRoot 'dotnet-info.txt')
if ($IsLinux) { $linuxCpu | Set-Content (Join-Path $outputRoot 'cpu.txt') }
else { $machine | Set-Content (Join-Path $outputRoot 'cpu.txt') }

$cpuIds = @()
if ($IsLinux) {
    $list = (Get-Content /proc/self/status | Select-String '^Cpus_allowed_list:').ToString().Split(':')[1].Trim()
    $cpuIds = @($list.Split(',') | ForEach-Object {
        if ($_ -match '^(\d+)-(\d+)$') { [int]$Matches[1]..[int]$Matches[2] }
        else { [int]$_ }
    })
}
$maximum = [Math]::Min([Environment]::ProcessorCount, 256)
if ($IsLinux) { $maximum = [Math]::Min($maximum, $cpuIds.Count) }
if ($IsWindows) {
    $affinity = [Diagnostics.Process]::GetCurrentProcess()
    try {
        $mask = [BitConverter]::ToUInt64([BitConverter]::GetBytes($affinity.ProcessorAffinity.ToInt64()), 0)
        $maximum = [Math]::Min($maximum, [Numerics.BitOperations]::PopCount($mask))
    }
    finally { $affinity.Dispose() }
}
if (!$Workers) {
    $Workers = @(1, $maximum)
    if ($Profile -eq 'Smoke') {
        for ($count = 2; $count -lt $maximum; $count *= 2) { $Workers += $count }
    }
}
if ($Workers | Where-Object { $_ -lt 1 -or $_ -gt $maximum }) { throw "Worker count must be in 1..$maximum." }

$warmup, $window, $windows = if ($Profile -eq 'Soak') { 15, $SoakWindowSeconds, $SoakWindows } else { 2, 1, 3 }
$oldPin = $env:LUMINTASK_MATRIX_PIN
$oldPinning = $env:LUMINTASK_MATRIX_PINNING
$oldProcessors = $env:DOTNET_PROCESSOR_COUNT
$oldTiering = $env:DOTNET_TieredCompilation
$oldPgo = $env:DOTNET_TieredPGO
$failures = @()
try {
    $env:DOTNET_TieredCompilation = $env:DOTNET_TieredPGO = if ($Jit -eq 'TieredPGO') { '1' } else { '0' }
    foreach ($count in ($Workers | Sort-Object -Unique)) {
        foreach ($workload in $Workloads) {
            $file = Join-Path $outputRoot "$($Profile.ToLowerInvariant())-$workload-$count.json"
            $arguments = @($dll, $file, $HostLabel, $workload, $count, $warmup, $window, $windows, 32, 4, 65536)
            $env:LUMINTASK_MATRIX_PIN = $null
            $env:LUMINTASK_MATRIX_PINNING = if ($IsLinux -or $IsWindows) { 'process-affinity' } else { 'worker-scaling' }
            $env:DOTNET_PROCESSOR_COUNT = if ($IsWindows -or $IsLinux) { "$count" } else { $null }
            if ($IsLinux) {
                $cpus = $cpuIds[0..($count - 1)] -join ','
                taskset -c $cpus dotnet @arguments
            }
            else {
                if ($IsWindows) { $env:LUMINTASK_MATRIX_PIN = "$count" }
                dotnet @arguments
            }
            if ($LASTEXITCODE) { $failures += "$workload/$count ($LASTEXITCODE)" }
            elseif ($ExpectedArchitecture) {
                $report = Get-Content -Raw -LiteralPath $file | ConvertFrom-Json -AsHashtable
                if ($report.Runtime.Architecture -ne $ExpectedArchitecture) {
                    $failures += "$workload/$count used $($report.Runtime.Architecture) instead of $ExpectedArchitecture"
                }
            }
        }
    }
}
finally {
    $env:LUMINTASK_MATRIX_PIN = $oldPin
    $env:LUMINTASK_MATRIX_PINNING = $oldPinning
    $env:DOTNET_PROCESSOR_COUNT = $oldProcessors
    $env:DOTNET_TieredCompilation = $oldTiering
    $env:DOTNET_TieredPGO = $oldPgo
}
if ($failures) { throw "Benchmark failures $($failures -join ', ')." }
