[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$BaselineRoot,
    [ValidatePattern('^[a-f0-9]{40}$')][string]$BaselineRevision,
    [ValidateSet('FullOpts', 'TieredPGO')][string]$Jit = 'FullOpts',
    [ValidateRange(3, 9)][int]$Rounds = 3,
    [ValidateRange(0, [long]::MaxValue)][long]$OwnedToleranceBytes = 65536,
    [ValidateSet('X64', 'Arm64')][string]$ExpectedArchitecture,
    [int[]]$Workers,
    [ValidateSet('burst', 'handoff')][string[]]$Workloads = @('burst', 'handoff'),
    [string]$Output = 'artifacts/runtime-matrix-paired'
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
$root = Split-Path -Parent $PSScriptRoot
$baseline = (Resolve-Path -LiteralPath $BaselineRoot).Path
$outputRoot = (New-Item -ItemType Directory -Force $Output).FullName
if (!$BaselineRevision) {
    $BaselineRevision = git -C $baseline rev-parse HEAD
    if ($LASTEXITCODE -or $BaselineRevision -cnotmatch '^[a-f0-9]{40}$') { throw 'Pass the full revision for this baseline snapshot.' }
}
$revision = git -C $root rev-parse HEAD
if ($LASTEXITCODE -or $revision -cnotmatch '^[a-f0-9]{40}$') { throw 'Could not resolve the candidate revision.' }
$dirty = [bool](git -C $root status --porcelain)
if ($LASTEXITCODE) { throw 'Could not read candidate checkout status.' }

function Build([string]$Project, [string]$Destination) {
    dotnet build $Project -c Release -f net11.0 --artifacts-path "$Destination-artifacts" -o $Destination
    if ($LASTEXITCODE) { throw "Could not build $Project for .NET 11." }
}

Push-Location $root
try {
    $binaries = (New-Item -ItemType Directory -Force (Join-Path $outputRoot 'binaries')).FullName
    $currentApp = Join-Path $binaries 'candidate'
    $baselineApp = (New-Item -ItemType Directory -Force (Join-Path $binaries 'baseline')).FullName
    $assemblyName = 'LuminTask.RuntimeMatrix.dll'
    $snapshot = Join-Path $binaries 'baseline-source.zip'
    git -C $baseline archive --format=zip --output=$snapshot $BaselineRevision
    if ($LASTEXITCODE) { throw "Could not export $BaselineRevision from $baseline." }
    $staged = Join-Path $binaries 'baseline-source'
    Expand-Archive -LiteralPath $snapshot -DestinationPath $staged
    $baselineProject = Join-Path $staged 'src/LuminTask/LuminTask.csproj'
    $projectXml = [xml](Get-Content -LiteralPath $baselineProject -Raw)
    $frameworks = $projectXml.SelectSingleNode('/Project/PropertyGroup/TargetFrameworks')
    if (!$frameworks) { throw 'The baseline runtime project does not declare its target frameworks.' }
    # Retarget only the staged runtime. Its analyzer references retain their own framework.
    $frameworks.InnerText = 'net11.0'
    $projectXml.Save($baselineProject)
    Build (Join-Path $PSScriptRoot 'LuminTask.RuntimeMatrix/LuminTask.RuntimeMatrix.csproj') $currentApp
    Build $baselineProject (Join-Path $binaries 'runtime')
    Copy-Item (Join-Path $currentApp '*') $baselineApp -Recurse
    Copy-Item -LiteralPath (Join-Path $binaries 'runtime/LuminTask.dll') -Destination $baselineApp -Force
    [ordered]@{
        candidate = $revision
        candidateDirty = $dirty
        baseline = $BaselineRevision
        jit = $Jit
        harnessSha256 = (Get-FileHash -LiteralPath (Join-Path $currentApp $assemblyName)).Hash
        candidateRuntimeSha256 = (Get-FileHash -LiteralPath (Join-Path $currentApp 'LuminTask.dll')).Hash
        baselineRuntimeSha256 = (Get-FileHash -LiteralPath (Join-Path $baselineApp 'LuminTask.dll')).Hash
    } | ConvertTo-Json | Set-Content (Join-Path $outputRoot 'revisions.json')

    $all = foreach ($round in 1..$Rounds) {
        $roundRoot = Join-Path $outputRoot "round-$round"
        $variants = if ($round % 2) { 'baseline', 'candidate' } else { 'candidate', 'baseline' }
        foreach ($variant in $variants) {
            $parameters = @{
                Output = (Join-Path $roundRoot $variant)
                Jit = $Jit
                Workloads = $Workloads
                MatrixAssembly = (Join-Path $binaries "$variant/$assemblyName")
            }
            if ($ExpectedArchitecture) { $parameters.ExpectedArchitecture = $ExpectedArchitecture }
            if ($Workers) { $parameters.Workers = $Workers }
            & (Join-Path $PSScriptRoot 'run-runtime-matrix.ps1') @parameters | Out-Host
        }
        & (Join-Path $PSScriptRoot 'compare-runtime-matrix.ps1') -Candidate (Join-Path $roundRoot 'candidate') -Baseline (Join-Path $roundRoot 'baseline') -OwnedToleranceBytes ([long]::MaxValue) -AsObjects
    }
    $all | ConvertTo-Json -Depth 5 | Set-Content (Join-Path $outputRoot 'pairs.json')

    function Median([double[]]$Values) {
        $ordered = @($Values | Sort-Object)
        return ($ordered[[int][Math]::Floor(($ordered.Count - 1) / 2)] + $ordered[[int][Math]::Floor($ordered.Count / 2)]) / 2
    }
    $failed = @()
    $summary = @(
        '| Cell | Throughput ratio | p99.9 latency ratio | Allocation delta B/op | Peak owned delta B |'
        '| --- | ---: | ---: | ---: | ---: |'
        foreach ($cell in ($all | Group-Object Cell)) {
            $ops = Median @($cell.Group | ForEach-Object { $_.Candidate.Throughput / $_.Baseline.Throughput })
            $tail = Median @($cell.Group | ForEach-Object { $_.Candidate.Tail / $_.Baseline.Tail })
            $allocation = Median @($cell.Group | ForEach-Object { $_.Candidate.Allocation - $_.Baseline.Allocation })
            $owned = Median @($cell.Group | ForEach-Object { $_.Candidate.Owned - $_.Baseline.Owned })
            if ($owned -gt $OwnedToleranceBytes) { $failed += "$($cell.Name) grew by $owned B" }
            ('| {0} | {1:F3} | {2:F3} | {3:F3} | {4:F0} |' -f $cell.Name, $ops, $tail, $allocation, $owned)
        }
    )
    $summary | Set-Content (Join-Path $outputRoot 'report.md')
    $summary
    if ($failed) { throw ($failed -join [Environment]::NewLine) }
}
finally { Pop-Location }
