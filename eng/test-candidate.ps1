[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Package,
    [string]$Output = 'artifacts/candidate-checks',
    [string]$Rid = [Runtime.InteropServices.RuntimeInformation]::RuntimeIdentifier,
    [switch]$Trimmed,
    [switch]$NativeAot,
    [switch]$SkipCodeFix
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
$root = Split-Path -Parent $PSScriptRoot
$packageFile = Get-Item -LiteralPath $Package
if ($packageFile.Name -cnotmatch '^LuminTask\.((?:0|[1-9]\d*)\.(?:0|[1-9]\d*)\.(?:0|[1-9]\d*)(?:-[0-9a-z-]+(?:\.[0-9a-z-]+)*)?)\.nupkg$') {
    throw 'Expected a LuminTask release package with a normalized version.'
}
$version = $Matches[1]
$checks = (New-Item -Path $Output -ItemType Directory -Force).FullName

function Invoke-DotNet {
    & dotnet @args
    if ($LASTEXITCODE -ne 0) { throw "dotnet $($args[0]) failed ($LASTEXITCODE)." }
}

Push-Location $root
try {
    $consumer = (New-Item -ItemType Directory -Force (Join-Path $checks 'LuminTask.Tests.Package')).FullName
    Copy-Item tests/LuminTask.Tests.Package/*.cs, tests/LuminTask.Tests.Package/*.csproj $consumer
    $config = [xml]@'
<configuration>
  <packageSources>
    <clear />
    <add key="candidate" value="" />
    <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
  </packageSources>
  <packageSourceMapping>
    <packageSource key="candidate"><package pattern="LuminTask" /></packageSource>
    <packageSource key="nuget.org"><package pattern="*" /></packageSource>
  </packageSourceMapping>
</configuration>
'@
    $config.configuration.packageSources.add[0].SetAttribute('value', $packageFile.DirectoryName)
    $configPath = Join-Path $checks 'NuGet.Config'
    $config.Save($configPath)
    $versionArg = "-p:LuminTaskVersion=$version"
    $packagesPath = Join-Path $checks 'nuget'
    $restoreArgs = @('--configfile', $configPath, '--packages', $packagesPath, $versionArg, '-warnaserror:NU1903,NU1904')
    Invoke-DotNet restore $consumer @restoreArgs
    $installed = Join-Path $packagesPath "lumintask/$version/lumintask.$version.nupkg"
    if ((Get-FileHash -LiteralPath $installed).Hash -cne (Get-FileHash -LiteralPath $packageFile.FullName).Hash) {
        throw 'The restored package differs from the requested candidate. Choose a fresh check directory.'
    }
    $restored = Get-Content -Raw (Join-Path $consumer 'obj/project.assets.json') | ConvertFrom-Json -AsHashtable
    $packageName = "LuminTask/$version"
    foreach ($asset in 'analyzers/dotnet/cs/LuminTask.Analyzer.dll', 'analyzers/dotnet/cs/LuminTask.CodeFixes.dll') {
        if ($asset -cnotin $restored.libraries[$packageName].files) {
            throw "The single-package consumer did not restore $asset."
        }
    }
    foreach ($assembly in 'LuminTask.dll', 'LuminTask.AsyncEx.dll') {
        $asset = "lib/net11.0/$assembly"
        $target = $restored.targets['net11.0'][$packageName]
        if ($asset -cnotin $target.compile.Keys -or $asset -cnotin $target.runtime.Keys) {
            throw "The .NET 11 consumer did not select $asset for compile and runtime."
        }
    }
    if ($restored.libraries.Keys | Where-Object { $_ -like 'LuminTask.*/*' -or $_ -like 'Microsoft.CodeAnalysis.*/*' }) {
        throw 'The consumer restored separate LuminTask or Roslyn packages.'
    }
    Invoke-DotNet run --project $consumer -c Release --no-restore $versionArg

    $invalid = & dotnet build $consumer -c Release --no-restore $versionArg '-p:DefineConstants=INVALID_CONSUMPTION' 2>&1
    $invalidExitCode = $LASTEXITCODE
    $invalid | Set-Content (Join-Path $checks 'analyzer.log')
    if ($invalidExitCode -eq 0 -or ($invalid -join "`n") -notmatch 'error LUM1001') {
        throw 'The installed analyzer did not reject an abandoned task with LUM1001.'
    }
    if (!$SkipCodeFix) {
        $provider = Join-Path $packagesPath "lumintask/$version/analyzers/dotnet/cs/LuminTask.CodeFixes.dll"
        Invoke-DotNet run --project tests/LuminTask.Tests.Analyzer -c Release -- $provider
    }

    $modes = @()
    if ($Trimmed) { $modes += 'trim' }
    if ($NativeAot) { $modes += 'aot' }
    if ($modes.Count -ne 0) {
        $project = (New-Item -ItemType Directory -Force (Join-Path $checks 'LuminTask.Tests.Aot')).FullName
        Copy-Item tests/LuminTask.Tests.Aot/*.csproj $project
    }
    foreach ($mode in $modes) {
        $publishArgs = @("-p:CandidatePublish=$mode", '-r', $Rid, '-p:SelfContained=true')
        Invoke-DotNet restore $project @restoreArgs @publishArgs
        $destination = Join-Path $checks "$mode/app"
        Invoke-DotNet publish $project -c Release --no-restore $versionArg @publishArgs -o $destination
        $executable = Join-Path $destination ('LuminTask.Tests.Aot' + $(if ($IsWindows) { '.exe' }))
        & $executable $mode ($Rid.Split('-')[-1])
        if ($LASTEXITCODE -ne 0) { throw "The $mode package consumer failed ($LASTEXITCODE)." }
        [ordered]@{
            mode = $mode
            rid = $Rid
            version = $version
            executableBytes = (Get-Item -LiteralPath $executable).Length
            publishedBytes = (Get-ChildItem -LiteralPath $destination -File -Recurse | Measure-Object Length -Sum).Sum
        } | ConvertTo-Json | Set-Content (Join-Path $checks "$mode.json")
    }
    $global:LASTEXITCODE = 0
}
finally { Pop-Location }
