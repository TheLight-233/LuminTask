#Requires -Version 7.0
[CmdletBinding()]
param(
    [switch]$Check,
    [string]$Revision = 'refactor',
    [string]$Output = (Join-Path $PSScriptRoot '../src/LuminTask/README.md')
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$source = Join-Path $root 'README.md'
$repository = 'TheLight-233/LuminTask'
$revisionPart = [Uri]::EscapeDataString($Revision)
$blob = "https://github.com/$repository/blob/$revisionPart"
$raw = "https://raw.githubusercontent.com/$repository/$revisionPart"
$body = [IO.File]::ReadAllText($source).Replace("`r`n", "`n")

# NuGet renders CommonMark images and tables. Keep the benchmark figures, with
# the light variants hosted on its allowed raw.githubusercontent.com domain.
$body = [regex]::Replace($body,
    '(?ms)^<picture>\n.*?^\s*<img alt="(?<alt>[^"]+)" src="(?<path>[^"]+)"[^>]*>\n</picture>',
    { param($match) "![$($match.Groups['alt'].Value)]($raw/$($match.Groups['path'].Value))" })
$body = [regex]::Replace($body, '(?m)^<summary><b>(?<title>.+)</b></summary>', '### ${title}')
$body = [regex]::Replace($body, '(?m)^</?(?:div|table|tr|td|details)(?: [^>]*)?>\n', '')
$body = [regex]::Replace($body, '(?m)^> \[!IMPORTANT\]\n', '')
$body = [regex]::Replace($body, '\]\((?<path>(?:#|[\w./])[^\s():]*)\)', {
    param($match)
    $path = $match.Groups['path'].Value
    if ($path.StartsWith('#')) { return "]($blob/README.md$path)" }
    return "]($blob/$path)"
})
$body = [regex]::Replace($body, '\n{3,}', "`n`n").Trim() + "`n"

$path = [IO.Path]::GetFullPath($Output)
if ($Check) {
    if (!(Test-Path -LiteralPath $path) -or [IO.File]::ReadAllText($path).Replace("`r`n", "`n") -cne $body) {
        throw 'The package README is out of sync. Run ./eng/sync-readme.ps1.'
    }
}
else {
    [IO.File]::WriteAllText($path, $body)
}
