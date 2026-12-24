$ErrorActionPreference = 'Stop'
$script = Join-Path $PSScriptRoot 'release-assets.ps1'
$root = Join-Path ([IO.Path]::GetTempPath()) ('buildpane-assets-tests-' + [guid]::NewGuid().ToString('N'))
$version = '0.0.0-rehearsal.1'
$names = @('buildpane-0.0.0-rehearsal.1-win-x64.zip', 'buildpane-0.0.0-rehearsal.1-win-arm64.zip',
    'buildpane-0.0.0-rehearsal.1-linux-x64.tar.gz', 'buildpane-0.0.0-rehearsal.1-linux-arm64.tar.gz',
    'buildpane-0.0.0-rehearsal.1-osx-arm64.tar.gz', 'buildpane-0.0.0-rehearsal.1-osx-x64.tar.gz',
    'BuildPane.0.0.0-rehearsal.1.nupkg')

function Write-Manifest([string[]]$Names) {
    $lines = foreach ($name in $Names) {
        $hash = (Get-FileHash -LiteralPath (Join-Path $root $name) -Algorithm SHA256).Hash.ToLowerInvariant()
        "$hash  $name"
    }
    Set-Content -LiteralPath (Join-Path $root 'SHA256SUMS') -Value $lines
}

function Assert-Failure([string]$Message) {
    $failed = $false
    try { & $script -Directory $root -Version $version -ChecksumsOnly }
    catch {
        $failed = $true
        if ($_.Exception.Message -notlike "*$Message*") { throw "Wrong failure: $($_.Exception.Message); expected '$Message'" }
    }
    if (-not $failed) { throw "Expected failure: '$Message'" }
}

try {
    New-Item -ItemType Directory -Path $root | Out-Null
    foreach ($name in $names) { Set-Content -LiteralPath (Join-Path $root $name) -Value $name }
    Write-Manifest $names
    & $script -Directory $root -Version $version -ChecksumsOnly

    Set-Content -LiteralPath (Join-Path $root 'extra.txt') -Value 'extra'
    Assert-Failure 'omits a downloaded file'
    Remove-Item -LiteralPath (Join-Path $root 'extra.txt')
    Write-Manifest $names[0..($names.Length - 2)]
    Assert-Failure 'omits a downloaded file'
    Write-Manifest $names
    Remove-Item -LiteralPath (Join-Path $root $names[0])
    Assert-Failure 'lists a missing downloaded file'
    Set-Content -LiteralPath (Join-Path $root $names[0]) -Value 'changed'
    Assert-Failure 'SHA-256 mismatch'
    Set-Content -LiteralPath (Join-Path $root $names[0]) -Value $names[0]
    Write-Manifest ($names + $names[0])
    Assert-Failure 'Duplicate SHA256SUMS entry'
    Set-Content -LiteralPath (Join-Path $root 'SHA256SUMS') -Value 'invalid'
    Assert-Failure 'Malformed SHA256SUMS entry'
} finally {
    if (Test-Path -LiteralPath $root) { Remove-Item -LiteralPath $root -Recurse -Force }
}
