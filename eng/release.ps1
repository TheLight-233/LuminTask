[CmdletBinding()]
param(
    [string]$Version,
    [string]$Output = 'artifacts/release',
    [switch]$NativeAot,
    [switch]$Trimmed,
    [string]$ApiBaselineVersion,
    [string]$ApiBaselineSource,
    [switch]$Tag
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
$root = Split-Path -Parent $PSScriptRoot
$outputRoot = [IO.Path]::GetFullPath($Output)
Push-Location $root
try {
    $versions = ([xml](Get-Content -Raw eng/Versions.props)).Project.PropertyGroup
    $declared = $versions.LuminTaskVersion
    if (!$Version) { $Version = $declared }
    if ($Version -cnotmatch '^([1-9]\d*|0)\.([1-9]\d*|0)\.([1-9]\d*|0)(-[0-9a-z-]+(\.[0-9a-z-]+)*)?$') {
        throw 'Expected a normalized NuGet version such as 2.0.0 or 2.0.0-rc.1.'
    }
    if ($Tag -and $Version -cne $declared) {
        throw "Tagged release must match LuminTaskVersion ($declared)."
    }
    $revision = & git rev-parse HEAD
    if ($LASTEXITCODE -or $revision -cnotmatch '^[a-f0-9]{40}$') { throw 'Could not resolve the source revision.' }
    $dirty = [bool](& git status --porcelain)
    if ($LASTEXITCODE) { throw 'Could not read checkout status.' }
    if ($Tag -and $dirty) { throw 'A tagged release requires a clean checkout.' }
    if (Test-Path $outputRoot) {
        if (Get-ChildItem -LiteralPath $outputRoot -Force | Select-Object -First 1) {
            throw "Choose an empty candidate directory ($outputRoot)."
        }
    }

    function Invoke-DotNet {
        & dotnet @args
        if ($LASTEXITCODE -ne 0) { throw "dotnet $($args[0]) failed ($LASTEXITCODE)." }
    }

    $packages = New-Item -ItemType Directory -Force -Path (Join-Path $outputRoot 'packages')
    $checks = New-Item -ItemType Directory -Force -Path (Join-Path $outputRoot 'checks')
    & (Join-Path $PSScriptRoot 'sync-readme.ps1') -Check
    $packageReadme = Join-Path $root 'src/LuminTask/README.md'
    if ($Tag) {
        $packageReadme = Join-Path $checks 'README.md'
        & (Join-Path $PSScriptRoot 'sync-readme.ps1') -Revision "v$Version" -Output $packageReadme
    }
    $versionArg = "-p:LuminTaskVersion=$Version"
    $buildArgs = @($versionArg, '-p:ContinuousIntegrationBuild=true')
    if ($ApiBaselineVersion) {
        $buildArgs += "-p:PackageValidationBaselineVersion=$ApiBaselineVersion"
        if ($ApiBaselineSource) { $buildArgs += "-p:RestoreAdditionalProjectSources=$ApiBaselineSource" }
    }
    elseif ($ApiBaselineSource) { throw 'A baseline source requires a baseline version.' }
    Invoke-DotNet build src/LuminTask.AsyncEx -c Release @buildArgs
    Invoke-DotNet pack src/LuminTask -c Release --no-build @buildArgs "-p:LuminTaskPackageReadme=$packageReadme" -o $packages.FullName

    $package = Join-Path $packages "LuminTask.$Version.nupkg"
    $symbols = Join-Path $packages "LuminTask.$Version.snupkg"
    $tfms = $versions.LuminTaskRuntimeFrameworks.Split(';')
    function Assert-Archive($file, $entries, $expectedReadme) {
        $archive = [IO.Compression.ZipFile]::OpenRead($file)
        try {
            foreach ($name in $entries) {
                if (!$archive.GetEntry($name)) { throw "$file is missing $name." }
            }
            if ($expectedReadme) {
                $reader = [IO.StreamReader]::new($archive.GetEntry('README.md').Open())
                try {
                    if ($reader.ReadToEnd() -cne [IO.File]::ReadAllText($expectedReadme)) {
                        throw "$file contains a different README than the release input."
                    }
                }
                finally { $reader.Dispose() }
            }
        }
        finally { $archive.Dispose() }
    }
    $runtimeEntries = foreach ($tfm in $tfms) { "lib/$tfm/LuminTask.dll"; "lib/$tfm/LuminTask.AsyncEx.dll" }
    $symbolEntries = $runtimeEntries -replace '\.dll$', '.pdb'
    Assert-Archive $package ($runtimeEntries + 'analyzers/dotnet/cs/LuminTask.Analyzer.dll' + 'analyzers/dotnet/cs/LuminTask.CodeFixes.dll' + 'README.md') $packageReadme
    Assert-Archive $symbols $symbolEntries
    Invoke-DotNet run --project tools/LuminTask.RepositoryChecks -c Release -- . Release $package $symbols $revision

    $candidateArgs = @{ Package = $package; Output = $checks.FullName; NativeAot = $NativeAot; Trimmed = $Trimmed }
    & (Join-Path $PSScriptRoot 'test-candidate.ps1') @candidateArgs

    $unity = Join-Path $checks 'unity'
    $runtime = New-Item -ItemType Directory -Force -Path (Join-Path $unity 'Assets/LuminTask')
    $optional = New-Item -ItemType Directory -Force -Path (Join-Path $unity 'Optional')
    Copy-Item src/LuminTask.Unity/*.cs, src/LuminTask.Unity/*.cs.meta $runtime
    Get-ChildItem src/LuminTask.Unity -Directory | ForEach-Object {
        Copy-Item -LiteralPath $_.FullName -Destination $optional -Recurse
        $meta = "$($_.FullName).meta"
        if (Test-Path $meta) { Copy-Item -LiteralPath $meta -Destination $optional }
    }
    $archive = [IO.Compression.ZipFile]::OpenRead($package)
    try {
        foreach ($entry in $runtimeEntries | Where-Object { $_ -like 'lib/netstandard2.1/*' }) {
            [IO.Compression.ZipFileExtensions]::ExtractToFile($archive.GetEntry($entry), (Join-Path $runtime (Split-Path -Leaf $entry)))
        }
        [IO.Compression.ZipFileExtensions]::ExtractToFile($archive.GetEntry('analyzers/dotnet/cs/LuminTask.Analyzer.dll'), (Join-Path $optional 'LuminTask.Analyzer.dll'))
    }
    finally { $archive.Dispose() }
    $assets = Get-Content -Raw src/LuminTask/obj/project.assets.json | ConvertFrom-Json -AsHashtable
    $unsafe = foreach ($folder in $assets.packageFolders.Keys) {
        $path = Join-Path $folder "system.runtime.compilerservices.unsafe/$($versions.UnsafeVersion)/lib/netstandard2.0/System.Runtime.CompilerServices.Unsafe.dll"
        if (Test-Path -LiteralPath $path) { $path; break }
    }
    if (!$unsafe) { throw 'The restored netstandard Unsafe assembly was not found.' }
    Copy-Item -LiteralPath $unsafe -Destination $runtime
    Copy-Item LICENSE, eng/Unity-Installation.md, eng/licenses/Unsafe-LICENSE.txt $unity
    $zip = Join-Path $packages "LuminTask.Unity.$Version.zip"
    [IO.Compression.ZipFile]::CreateFromDirectory($unity, $zip, [IO.Compression.CompressionLevel]::SmallestSize, $false)

    [ordered]@{
        version = $Version
        revision = $revision
        dirty = $dirty
        sdk = (dotnet --version)
        targetFrameworks = $tfms
        apiBaseline = $ApiBaselineVersion
        assets = @(Get-ChildItem -LiteralPath $packages -File | Sort-Object Name | ForEach-Object {
            [ordered]@{ name = $_.Name; bytes = $_.Length; sha256 = (Get-FileHash -LiteralPath $_.FullName).Hash.ToLowerInvariant() }
        })
    } | ConvertTo-Json -Depth 5 | Set-Content -Encoding utf8 (Join-Path $packages 'BUILDINFO.json')
    Get-ChildItem -LiteralPath $packages -File | Sort-Object Name | ForEach-Object {
        "$((Get-FileHash $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant())  $($_.Name)"
    } | Set-Content -Encoding ascii (Join-Path $packages 'SHA256SUMS')
    Copy-Item CHANGELOG.md $outputRoot
    Write-Host "Validated LuminTask $Version at $outputRoot"
}
finally { Pop-Location }
