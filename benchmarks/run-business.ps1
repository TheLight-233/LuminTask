#Requires -Version 7.0
[CmdletBinding()]
param(
    [string]$Output = 'artifacts/business',
    [ValidateSet('All', 'Verify', 'Compare', 'BenchmarkDotNet')][string]$Mode = 'All',
    [string]$PreviousCore,
    [string]$CaseFilter = '',
    [string]$BenchmarkFilter = '*BusinessBenchmark*',
    [ValidateRange(3, 100)][int]$Windows = 12,
    [ValidateRange(32, 32000000)][int]$Orders = 160000,
    [ValidateRange(0, 100)][double]$MaximumRatio = 0,
    [ValidateRange(-1, 63)][int]$MeasureCpu = -1
)

$ErrorActionPreference = 'Stop'
$source = Join-Path $PSScriptRoot 'LuminTask.BusinessBenchmarks'
$outputRoot = [IO.Path]::GetFullPath($Output)
$previous = if ($PreviousCore) { (Resolve-Path -LiteralPath $PreviousCore).Path } else { '-' }
$ratio = if ($MaximumRatio -gt 0) { $MaximumRatio.ToString([cultureinfo]::InvariantCulture) } else { '-' }
$cpu = if ($MeasureCpu -ge 0) { $MeasureCpu.ToString() } else { '-' }
New-Item -ItemType Directory -Force -Path $outputRoot | Out-Null

function Invoke-Dotnet([string[]]$Arguments) {
    & dotnet @Arguments
    if ($LASTEXITCODE -ne 0) { throw "dotnet returned $LASTEXITCODE for $($Arguments -join ' ')" }
}

Push-Location $source
try {
    $acceptanceFailed = $false
    Invoke-Dotnet @('--info') | Set-Content -LiteralPath (Join-Path $outputRoot 'dotnet-info.txt')
    if ($IsWindows) {
        Get-CimInstance Win32_Processor | Select-Object Name, NumberOfCores, NumberOfLogicalProcessors |
            Format-List | Out-String | Set-Content -LiteralPath (Join-Path $outputRoot 'cpu.txt')
    }
    Get-ChildItem Env: | Where-Object Name -Match '^(DOTNET|COMPlus)_(TieredCompilation|TieredPGO|TC_QuickJit|TC_QuickJitForLoops|ReadyToRun|gcServer|gcConcurrent|GCHeapCount|ROLL_FORWARD|PROCESSOR_COUNT)$' |
        Sort-Object Name | Format-Table -AutoSize | Out-String |
        Set-Content -LiteralPath (Join-Path $outputRoot 'runtime-environment.txt')
    Invoke-Dotnet @('build', '-c', 'Release')
    $fixture = Join-Path $source 'bin/Release/net11.0/LuminTask.BusinessBenchmarks.dll'
    if ($Mode -in 'All', 'Verify', 'Compare') {
        Invoke-Dotnet @($fixture, '--verify') | Tee-Object -FilePath (Join-Path $outputRoot 'verification.txt')
    }
    if ($Mode -in 'All', 'Compare') {
        $project = Join-Path $PSScriptRoot 'LuminTask.BusinessComparison/LuminTask.BusinessComparison.csproj'
        Invoke-Dotnet @('build', $project, '-c', 'Release')
        $comparison = Join-Path $PSScriptRoot 'LuminTask.BusinessComparison/bin/Release/net11.0/LuminTask.BusinessComparison.dll'
        & dotnet $comparison $fixture (Join-Path $outputRoot 'paired') $previous $CaseFilter $Windows $Orders $ratio - $cpu
        $acceptanceFailed = $LASTEXITCODE -eq 2
        if ($LASTEXITCODE -ne 0 -and !$acceptanceFailed) { throw "Paired comparison returned $LASTEXITCODE" }
    }
    if ($Mode -in 'All', 'BenchmarkDotNet') {
        Invoke-Dotnet @($fixture, '--filter', $BenchmarkFilter, '--job', 'medium', '--iterationCount', '8',
            '--warmupCount', '5', '--launchCount', '2', '--artifacts', (Join-Path $outputRoot 'bdn'))
    }
    if ($acceptanceFailed) { throw "Acceptance failed. See $outputRoot/paired/comparison.md" }
}
finally { Pop-Location }
