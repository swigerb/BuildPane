param(
    [Parameter(Mandatory)][string]$Directory,
    [Parameter(Mandatory)][string]$Version,
    [string]$Rid,
    [switch]$ChecksumsOnly
)

$ErrorActionPreference = 'Stop'

function Get-ArchiveName([string]$Runtime) {
    $extension = if ($Runtime.StartsWith('win-')) { 'zip' } else { 'tar.gz' }
    "buildpane-$Version-$Runtime.$extension"
}

$assets = (Resolve-Path -LiteralPath $Directory).Path
$manifest = Join-Path $assets 'SHA256SUMS'
if (-not (Test-Path -LiteralPath $manifest -PathType Leaf)) { throw 'Missing SHA256SUMS.' }
$expected = @('win-x64', 'win-arm64', 'linux-x64', 'linux-arm64', 'osx-arm64', 'osx-x64') | ForEach-Object { Get-ArchiveName $_ }
$expected += "BuildPane.$Version.nupkg"
$downloaded = @{}
Get-ChildItem -LiteralPath $assets -File | ForEach-Object { $downloaded[$_.Name] = $_.FullName }
$downloaded.Remove('SHA256SUMS')
$listed = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)

foreach ($line in Get-Content -LiteralPath $manifest) {
    if ($line -cnotmatch '\A([0-9A-Fa-f]{64}) [ *](.+)\z') { throw "Malformed SHA256SUMS entry: '$line'" }
    $hash, $name = $Matches[1], $Matches[2]
    if ($name -ceq 'SHA256SUMS' -or [IO.Path]::GetFileName($name) -cne $name) { throw "Invalid SHA256SUMS filename: '$name'" }
    if (-not $listed.Add($name)) { throw "Duplicate SHA256SUMS entry: '$name'" }
    if ($expected -cnotcontains $name) { throw "SHA256SUMS lists an unexpected release asset: '$name'" }
    if (-not $downloaded.ContainsKey($name)) { throw "SHA256SUMS lists a missing downloaded file: '$name'" }
    $actual = (Get-FileHash -LiteralPath $downloaded[$name] -Algorithm SHA256).Hash
    if ($actual -ine $hash) { throw "SHA-256 mismatch for '$name': expected '$hash', got '$actual'." }
}

foreach ($name in $downloaded.Keys) {
    if (-not $listed.Contains($name)) { throw "SHA256SUMS omits a downloaded file: '$name'" }
}
foreach ($name in $expected) {
    if (-not $listed.Contains($name)) { throw "SHA256SUMS omits a required release asset: '$name'" }
}

if ($ChecksumsOnly) { return }
if (-not $Rid) { throw 'A runtime identifier is required to smoke test a release asset.' }
$archiveName = Get-ArchiveName $Rid
if (-not $expected.Contains($archiveName)) { throw "Unknown runtime identifier: '$Rid'" }
$destination = Join-Path ([IO.Path]::GetTempPath()) ('buildpane-release-' + [guid]::NewGuid().ToString('N'))
try {
    New-Item -ItemType Directory -Path $destination | Out-Null
    $archive = $downloaded[$archiveName]
    if ($Rid.StartsWith('win-')) {
        Expand-Archive -LiteralPath $archive -DestinationPath $destination
        $executable = 'buildpane.exe'
    } else {
        tar -xzf $archive -C $destination
        if ($LASTEXITCODE -ne 0) { throw "Could not extract '$archiveName' (exit $LASTEXITCODE)." }
        $executable = 'buildpane'
    }
    $binary = Join-Path $destination $executable
    $license = Join-Path $destination 'LICENSE'
    if (-not (Test-Path -LiteralPath $binary -PathType Leaf)) { throw "Missing root executable '$executable' in '$archiveName'." }
    if (-not (Test-Path -LiteralPath $license -PathType Leaf) -or -not (Get-Content -LiteralPath $license -Raw).Contains('MIT License')) { throw "Missing MIT LICENSE in '$archiveName'." }
    $notices = Join-Path $destination 'THIRD-PARTY-NOTICES.txt'
    if (-not (Test-Path -LiteralPath $notices -PathType Leaf) -or -not (Get-Content -LiteralPath $notices -Raw).Contains('.NET Runtime')) { throw "Missing THIRD-PARTY-NOTICES.txt in '$archiveName'." }
    if (-not $IsWindows -and (([IO.File]::GetUnixFileMode($binary) -band [IO.UnixFileMode]::UserExecute) -eq 0)) { throw "Executable permission missing in '$archiveName'." }
    if (@(Get-ChildItem -LiteralPath $destination -File -Recurse).Count -ne 3) { throw "Unexpected nested or extra files in '$archiveName'." }
    & (Join-Path $PSScriptRoot 'release-smoke.ps1') -Binary $binary -Version $Version -Rid $Rid
} finally {
    if (Test-Path -LiteralPath $destination) { Remove-Item -LiteralPath $destination -Recurse -Force }
}
