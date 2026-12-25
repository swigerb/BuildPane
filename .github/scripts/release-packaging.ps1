param(
    [Parameter(Mandatory)][string]$Version,
    [Parameter(Mandatory)][string]$Checksums,
    [Parameter(Mandatory)][string]$OutputDirectory
)

$ErrorActionPreference = 'Stop'
$semver = '\A(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)(-((0|[1-9][0-9]*|[0-9]*[A-Za-z-][0-9A-Za-z-]*)(\.(0|[1-9][0-9]*|[0-9]*[A-Za-z-][0-9A-Za-z-]*))*))?\z'
if ($Version -cnotmatch $semver) { throw "Invalid release version: '$Version'" }
if (-not (Test-Path -LiteralPath $Checksums -PathType Leaf)) { throw "Missing SHA256SUMS: '$Checksums'" }

$rids = @('win-x64', 'win-arm64', 'linux-x64', 'linux-arm64', 'osx-arm64', 'osx-x64')
$names = @{}
foreach ($rid in $rids) {
    $extension = if ($rid.StartsWith('win-')) { 'zip' } else { 'tar.gz' }
    $names[$rid] = "buildpane-$Version-$rid.$extension"
}
$hashes = @{}
foreach ($line in Get-Content -LiteralPath $Checksums) {
    if ($line -cnotmatch '\A([0-9A-Fa-f]{64}) [ *]([A-Za-z0-9][A-Za-z0-9._+-]*)\z') { throw "Malformed SHA256SUMS entry: '$line'" }
    $hash, $name = $Matches[1].ToUpperInvariant(), $Matches[2]
    if ($hashes.ContainsKey($name)) { throw "Duplicate SHA256SUMS entry: '$name'" }
    $hashes[$name] = $hash
}
foreach ($rid in $rids) {
    $name = $names[$rid]
    if (-not $hashes.ContainsKey($name)) { throw "SHA256SUMS is missing '$name'." }
}

$values = @{ '@VERSION@' = $Version }
foreach ($rid in $rids) {
    $key = $rid.ToUpperInvariant().Replace('-', '_')
    $values["@$($key)_URL@"] = "https://github.com/swigerb/BuildPane/releases/download/v$Version/$($names[$rid])"
    $values["@$($key)_SHA256@"] = $hashes[$names[$rid]]
    $values["@$($key)_SHA256_LOWER@"] = $hashes[$names[$rid]].ToLowerInvariant()
}
$templates = Join-Path (Split-Path $PSScriptRoot) 'packaging'
foreach ($kind in @('winget', 'homebrew')) {
    $destination = Join-Path $OutputDirectory $kind
    New-Item -ItemType Directory -Path $destination -Force | Out-Null
    foreach ($template in Get-ChildItem -LiteralPath (Join-Path $templates $kind) -File) {
        $content = Get-Content -LiteralPath $template.FullName -Raw
        foreach ($key in $values.Keys) { $content = $content.Replace($key, $values[$key]) }
        if ($content -match '@[A-Z0-9_]+@') { throw "Unfilled packaging template key: '$($Matches[0])' in '$($template.Name)'." }
        [IO.File]::WriteAllText((Join-Path $destination $template.Name), $content, [Text.UTF8Encoding]::new($false))
    }
}
