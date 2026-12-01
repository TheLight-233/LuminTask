[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidateSet('Android', 'iOS')][string]$Platform,
    [Parameter(Mandatory)][string]$Device,
    [Parameter(Mandatory)][string]$HostLabel,
    [Parameter(Mandatory)][ValidateRange(1, 64)][int]$MaxWorkers,
    [ValidateSet('Smoke', 'Soak')][string]$Profile = 'Smoke',
    [string]$Output = 'artifacts/device-matrix',
    [string]$BundleId = 'org.luminthread.runtimebench'
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
$projectRoot = Join-Path $PSScriptRoot "RuntimeMatrix.Mobile/$Platform"
$outputRoot = (New-Item -Force -ItemType Directory -Path $Output).FullName
function Invoke-Checked([string]$Executable, [string[]]$Arguments) {
    & $Executable @Arguments
    if ($LASTEXITCODE -ne 0) { throw "$Executable $($Arguments[0]) failed ($LASTEXITCODE)." }
}

$build = @('build', $projectRoot, '-c', 'Release', "-p:ApplicationId=$BundleId")
if ($Platform -eq 'Android') {
    $abi = (& adb -s $Device shell getprop ro.product.cpu.abi).Trim()
    if ($LASTEXITCODE -ne 0 -or $abi -ne 'arm64-v8a') { throw 'An attached Android ARM64 device is required.' }
    Invoke-Checked dotnet ($build + '-t:SignAndroidPackage')
    $apk = Get-ChildItem -Path (Join-Path $projectRoot 'bin/Release/net11.0-android') -Filter "$BundleId-Signed.apk" -File -Recurse |
        Sort-Object LastWriteTimeUtc -Descending | Select-Object -First 1
    if (!$apk) { throw "The signed APK for $BundleId was not found." }
    Invoke-Checked adb @('-s', $Device, 'install', '-r', $apk.FullName)
    $external = (& adb -s $Device shell printenv EXTERNAL_STORAGE).Trim()
    if (!$external -or $LASTEXITCODE) { throw 'External storage is unavailable on the device.' }
    $androidFiles = "$external/Android/data/$BundleId/files"
}
else {
    if (!$IsMacOS) { throw 'Build and deploy the iOS app on a Mac with Xcode.' }
    if ($env:LUMINTASK_IOS_SIGNING_KEY) { $build += "-p:CodesignKey=$env:LUMINTASK_IOS_SIGNING_KEY" }
    if ($env:LUMINTASK_IOS_PROVISION) { $build += "-p:CodesignProvision=$env:LUMINTASK_IOS_PROVISION" }
    Invoke-Checked dotnet $build
    $app = Get-Item (Join-Path $projectRoot 'bin/Release/net11.0-ios/ios-arm64/LuminTask.RuntimeMatrix.iOS.app')
    Invoke-Checked xcrun @('devicectl', 'device', 'install', 'app', '--device', $Device, $app.FullName)
}
dotnet --info | Set-Content (Join-Path $outputRoot 'build-host-dotnet-info.txt')

function Copy-DeviceFile([string]$Name, [string]$Destination) {
    if ($Platform -eq 'Android') {
        & adb -s $Device pull "$androidFiles/$Name" $Destination *> $null
    }
    else {
        $arguments = @('devicectl', 'device', 'copy', 'from', '--device', $Device, '--domain-type', 'appDataContainer',
            '--domain-identifier', $BundleId, '--source', "Documents/$Name", '--destination', $Destination)
        & xcrun @arguments *> $null
    }
    $LASTEXITCODE -eq 0 -and (Test-Path -LiteralPath $Destination -PathType Leaf)
}

$warmup, $window, $windows = if ($Profile -eq 'Soak') { 15, 30, 60 } else { 2, 1, 3 }
$workers = @(1, $MaxWorkers)
if ($Profile -eq 'Smoke') {
    for ($count = 2; $count -lt $MaxWorkers; $count *= 2) { $workers += $count }
}
$hostField = [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($HostLabel))
foreach ($count in ($workers | Sort-Object -Unique)) {
    foreach ($workload in 'burst', 'handoff') {
        $id = [Guid]::NewGuid().ToString('N')
        $configuration = @($id, $hostField, $workload, $count, $warmup, $window, $windows, 32, 4, 65536) -join ','
        $file = Join-Path $outputRoot "$($Profile.ToLowerInvariant())-$workload-$count.json"
        if ($Platform -eq 'Android') {
            Invoke-Checked adb @('-s', $Device, 'shell', 'am', 'start', '-S', '-W', '-n',
                "$BundleId/org.luminthread.runtimebench.MatrixActivity", '--es', 'matrix', $configuration)
        }
        else {
            Invoke-Checked xcrun @('devicectl', 'device', 'process', 'launch', '--device', $Device,
                '--terminate-existing', $BundleId, '--', '--matrix', $configuration)
        }
        $clock = [Diagnostics.Stopwatch]::StartNew()
        $deadline = $warmup + ($window * $windows) + 120
        $completed = $false
        while ($clock.Elapsed.TotalSeconds -lt $deadline) {
            if (Copy-DeviceFile "$id.json" "$file.download") {
                Move-Item -Force -LiteralPath "$file.download" -Destination $file
                $completed = $true
                break
            }
            if (Copy-DeviceFile "$id.json.error" "$file.error") { throw (Get-Content -Raw -LiteralPath "$file.error") }
            Start-Sleep -Seconds 3
        }
        if (!$completed) {
            $null = Copy-DeviceFile "$id.json.partial" "$file.partial"
            throw "Timed out collecting $workload/$count from $Platform."
        }
        $report = Get-Content -Raw -LiteralPath $file | ConvertFrom-Json -AsHashtable
        if ($report.Runtime.Architecture -ne 'Arm64' -or $report.Options.Workers -ne $count -or
            $count -gt $report.Runtime.AvailableProcessors -or $report.Runtime.Host -cne $HostLabel -or
            $report.Options.Workload -ne $workload -or $report.Samples.Count -ne $windows -or $report.Violations.Count) {
            throw "Invalid $Platform result in $file."
        }
    }
}
& (Join-Path $PSScriptRoot 'compare-runtime-matrix.ps1') -Candidate $outputRoot
