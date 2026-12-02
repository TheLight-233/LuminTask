#Requires -Version 7.0
param(
    [Parameter(Mandatory)][string]$UnityEditor,
    [Parameter(Mandatory)][string]$CoreAssembly,
    [Parameter(Mandatory)][string]$Output,
    [ValidateSet('Mono', 'IL2CPP')][string[]]$Backend = @('Mono', 'IL2CPP')
)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$outputPath = [IO.Path]::GetFullPath($Output)
if (Test-Path -LiteralPath $outputPath) { throw "Choose a fresh output directory: $outputPath" }
$version = (Get-Item -LiteralPath $UnityEditor).VersionInfo.ProductVersion.Split('_')[0]
$project = Join-Path $outputPath 'project'
$assets = Join-Path $project 'Assets'
foreach ($dir in 'Assets/Plugins','Assets/Editor','Packages','ProjectSettings') {
    New-Item -ItemType Directory -Path (Join-Path $project $dir) -Force | Out-Null
}
"m_EditorVersion: $version" | Set-Content "$project/ProjectSettings/ProjectVersion.txt"
'{"dependencies":{}}' | Set-Content "$project/Packages/manifest.json"
'-define:BUSINESS_LUMIN' | Set-Content "$assets/csc.rsp"
$packages = ((dotnet nuget locals global-packages --list) -replace '^global-packages:\s*', '').Trim()
$unsafeVersion = ([xml](Get-Content -Raw "$root/eng/Versions.props")).Project.PropertyGroup.UnsafeVersion
Copy-Item -LiteralPath "$packages/system.runtime.compilerservices.unsafe/$unsafeVersion/lib/netstandard2.0/System.Runtime.CompilerServices.Unsafe.dll" "$assets/Plugins"
Copy-Item -LiteralPath $CoreAssembly "$assets/Plugins/LuminTask.dll"
Copy-Item -LiteralPath "$PSScriptRoot/LuminTask.BusinessWorkloads/BusinessFlows.cs","$PSScriptRoot/LuminTask.BusinessWorkloads/BusinessWorkload.cs",
    "$PSScriptRoot/LuminTask.Suspension/OrderDepth.cs","$PSScriptRoot/LuminTask.Suspension/BenchEntry.cs","$root/src/LuminTask.Unity/UnityPlayerLoop.cs" -Destination $assets
Copy-Item -LiteralPath "$PSScriptRoot/Unity/Business/Editor/BenchBuild.cs" "$assets/Editor"

function Invoke-Fixture([string]$file, [string[]]$arguments, [int]$timeoutSeconds) {
    $info = [Diagnostics.ProcessStartInfo]::new($file)
    $info.UseShellExecute = $false
    $info.CreateNoWindow = $true
    foreach ($argument in $arguments) { $info.ArgumentList.Add($argument) }
    $process = [Diagnostics.Process]::Start($info)
    try {
        if (!$process.WaitForExit($timeoutSeconds * 1000)) { $process.Kill($true); throw "Timed out running $file" }
        if ($process.ExitCode) { throw "$file exited with code $($process.ExitCode). Logs: $outputPath" }
    }
    finally { $process.Dispose() }
}

foreach ($kind in $Backend) {
    $exe = "$outputPath/$kind/Bench.exe"
    $arguments = @('-batchmode','-nographics','-quit','-projectPath',$project,'-buildTarget','StandaloneWindows64',
        '-executeMethod','BenchBuild.Run','-benchBuildOut',$exe,'-logFile',"$outputPath/$kind-build.log")
    if ($kind -eq 'Mono') { $arguments += '-benchMono' }
    Invoke-Fixture $UnityEditor $arguments 1200
    $log = "$outputPath/$kind-run.log"
    Invoke-Fixture $exe @('-batchmode','-nographics','-logFile',$log) 120
    if (!(Select-String -Quiet -LiteralPath $log -SimpleMatch 'DEPTH_PASS')) { throw "Incomplete fixture: $log" }
}
