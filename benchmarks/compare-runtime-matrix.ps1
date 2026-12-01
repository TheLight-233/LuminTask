[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Candidate,
    [string]$Baseline,
    [ValidateRange(0, [long]::MaxValue)][long]$OwnedToleranceBytes = 0,
    [long]$ResidentToleranceBytes = -1,
    [switch]$AsObjects
)

$ErrorActionPreference = 'Stop'
function Read-Matrix([string]$path) {
    $report = Get-Content -Raw -LiteralPath $path | ConvertFrom-Json -AsHashtable
    if ($report.Version -ne 1 -or !$report.Trimmed -or $report.Samples.Count -ne $report.Options.Windows -or $report.Violations.Count) {
        throw "Invalid or failed matrix report $path."
    }
    $report
}

function Measure-Matrix($report) {
    $samples = @($report.Samples | Select-Object -Last 3)
    $resident = @($samples | ForEach-Object { $_.Storage.ResidentBytes } | Where-Object { $null -ne $_ } | Sort-Object)
    @{
        Owned = ($report.Samples | ForEach-Object { $_.Storage.OwnedBytes } | Measure-Object -Maximum).Maximum
        Resident = if ($resident.Count -eq 3) { $resident[1] } else { $null }
        Tail = ($samples.P999Ns | Sort-Object)[1]
        Throughput = ($report.Samples.OperationsPerSecond | Measure-Object -Average).Average
        Allocation = ($report.Samples.AllocatedBytesPerOperation | Measure-Object -Average).Average
    }
}

$files = @(Get-ChildItem -LiteralPath $Candidate -Filter '*.json' -File | Sort-Object Name)
if (!$files) { throw "No completed reports in $Candidate." }
if ($Baseline) {
    $expected = @(Get-ChildItem -LiteralPath $Baseline -Filter '*.json' -File | Select-Object -ExpandProperty Name | Sort-Object)
    if (Compare-Object @($files.Name) $expected -CaseSensitive) { throw 'Candidate and baseline cells differ.' }
}
$failures = @()
if (!$AsObjects) {
    '| Cell | Ops/s (mean of windows) | p99.9 ns (median of last 3 windows) | Peak owned B | Owned delta B | RSS delta B |'
    '| --- | ---: | ---: | ---: | ---: | ---: |'
}
foreach ($file in $files) {
    $current = Read-Matrix $file.FullName
    $actual = Measure-Matrix $current
    $ownedDelta = '—'
    $residentDelta = '—'
    $previous = $null
    if ($Baseline) {
        $reference = Read-Matrix (Join-Path $Baseline $file.Name)
        foreach ($section in 'Runtime', 'Options') {
            if (($current[$section] | ConvertTo-Json -Compress) -cne ($reference[$section] | ConvertTo-Json -Compress)) {
                throw "Baseline $section differs for $($file.Name)."
            }
        }
        $previous = Measure-Matrix $reference
        $ownedDelta = $actual.Owned - $previous.Owned
        if ($ownedDelta -gt $OwnedToleranceBytes) { $failures += "$($file.Name) owned delta $ownedDelta B" }
        if ($null -ne $actual.Resident -and $null -ne $previous.Resident) {
            $residentDelta = $actual.Resident - $previous.Resident
            if ($ResidentToleranceBytes -ge 0 -and $residentDelta -gt $ResidentToleranceBytes) {
                $failures += "$($file.Name) RSS delta $residentDelta B"
            }
        }
        elseif ($ResidentToleranceBytes -ge 0) { $failures += "$($file.Name) has insufficient RSS samples" }
    }
    if ($AsObjects) {
        [pscustomobject]@{ Cell = $file.BaseName; Candidate = $actual; Baseline = $previous }
    }
    else {
        "| $($file.BaseName) | $([Math]::Round($actual.Throughput)) | $([Math]::Round($actual.Tail)) | $($actual.Owned) | $ownedDelta | $residentDelta |"
    }
}
if ($failures) { throw ($failures -join [Environment]::NewLine) }
