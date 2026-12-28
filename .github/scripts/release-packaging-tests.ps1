$ErrorActionPreference = 'Stop'
$script = Join-Path $PSScriptRoot 'release-packaging.ps1'
$published = Join-Path $PSScriptRoot 'fixtures/release-sha256sums.txt'
$root = Join-Path ([IO.Path]::GetTempPath()) ('buildpane-packaging-tests-' + [guid]::NewGuid().ToString('N'))
$version = '0.1.0-rc.1'
$rids = @('win-x64', 'win-arm64', 'linux-x64', 'linux-arm64', 'osx-arm64', 'osx-x64')

function Read-Output([string]$Name) { Get-Content -LiteralPath (Join-Path $root $Name) -Raw }

function Assert-Failure([string]$Message) {
    $failed = $false
    try { & $script -Version $version -Checksums (Join-Path $root 'SHA256SUMS') -OutputDirectory (Join-Path $root 'output') }
    catch {
        $failed = $true
        if ($_.Exception.Message -notlike "*$Message*") { throw "Wrong failure: $($_.Exception.Message); expected '$Message'" }
    }
    if (-not $failed) { throw "Expected failure: '$Message'" }
}

function Assert-Content([string]$Content, [string]$Expected) {
    if (-not $Content.Contains($Expected, [StringComparison]::Ordinal)) { throw "Missing '$Expected'." }
}

try {
    New-Item -ItemType Directory -Path $root | Out-Null
    $fixture = @(Get-Content -LiteralPath $published)
    $manifest = Join-Path $root 'SHA256SUMS'
    Set-Content -LiteralPath $manifest -Value $fixture
    & $script -Version $version -Checksums $manifest -OutputDirectory (Join-Path $root 'output')
    $installer = Read-Output 'output/winget/Swigerb.BuildPane.installer.yaml'
    $formula = Read-Output 'output/homebrew/buildpane.rb'
    Assert-Content $installer 'InstallerType: zip'
    Assert-Content $installer 'NestedInstallerType: portable'
    Assert-Content $installer 'RelativeFilePath: buildpane.exe'
    Assert-Content $installer 'PortableCommandAlias: buildpane'
    Assert-Content $formula 'class Buildpane < Formula'
    Assert-Content $formula '  version "0.1.0-rc.1"'
    Assert-Content $formula 'bin.install "buildpane"'
    Assert-Content $formula 'prefix.install "LICENSE", "THIRD-PARTY-NOTICES.txt"'
    Assert-Content $formula 'assert_match version.to_s'
    foreach ($rid in $rids) {
        $name = if ($rid.StartsWith('win-')) { "buildpane-$version-$rid.zip" } else { "buildpane-$version-$rid.tar.gz" }
        $line = $fixture | Where-Object { $_.EndsWith("  $name") }
        if (-not $line) { throw "Missing fixture checksum: $name" }
        $hash = $line.Substring(0, 64)
        $url = "https://github.com/swigerb/BuildPane/releases/download/v$version/$name"
        $target = if ($rid.StartsWith('win-')) { $installer } else { $formula }
        Assert-Content $target $url
        $expected = if ($rid.StartsWith('win-')) { $hash.ToUpperInvariant() } else { $hash.ToLowerInvariant() }
        Assert-Content $target $expected
    }
    foreach ($file in @('Swigerb.BuildPane.yaml', 'Swigerb.BuildPane.locale.en-US.yaml', 'Swigerb.BuildPane.installer.yaml')) {
        $content = Read-Output "output/winget/$file"
        Assert-Content $content "PackageVersion: `"$version`""
        if ($content -match '@[A-Z0-9_]+@') { throw "Unfilled template in '$file'." }
    }

    $without = @($fixture | Where-Object { -not $_.EndsWith('  buildpane-0.1.0-rc.1-osx-arm64.tar.gz') })
    Set-Content -LiteralPath $manifest -Value $without
    Assert-Failure "missing 'buildpane-0.1.0-rc.1-osx-arm64.tar.gz'"
    Set-Content -LiteralPath $manifest -Value @($fixture + $fixture[0])
    Assert-Failure 'Duplicate SHA256SUMS entry'
    Set-Content -LiteralPath $manifest -Value @($fixture | ForEach-Object { $_ -replace '^27020f', 'bad' })
    Assert-Failure 'Malformed SHA256SUMS entry'
    Set-Content -LiteralPath $manifest -Value @($fixture | ForEach-Object { $_ -replace '27020f', '27020F' })
    & $script -Version $version -Checksums $manifest -OutputDirectory (Join-Path $root 'output')
    Assert-Content (Read-Output 'output/homebrew/buildpane.rb') '27020f61a715bef5f0c5e0eca05dea51dda027b7ceecb9503d928ddcb78c5328'
    Set-Content -LiteralPath $manifest -Value @($fixture | ForEach-Object { $_ -replace '0.1.0-rc.1', '0.1.0-rc.2' })
    Assert-Failure "missing 'buildpane-0.1.0-rc.1-win-x64.zip'"
    Set-Content -LiteralPath $manifest -Value @($fixture + 'invalid')
    Assert-Failure 'Malformed SHA256SUMS entry'
    Set-Content -LiteralPath $manifest -Value @($fixture + "$('a' * 64)  ../escape")
    Assert-Failure 'Malformed SHA256SUMS entry'
    $rehearsal = '0.0.0-rehearsal.123'
    Set-Content -LiteralPath $manifest -Value @($fixture | ForEach-Object { $_ -replace '0.1.0-rc.1', $rehearsal })
    & $script -Version $rehearsal -Checksums $manifest -OutputDirectory (Join-Path $root 'output')
    $formula = Read-Output 'output/homebrew/buildpane.rb'
    Assert-Content $formula "/releases/download/v$rehearsal/buildpane-$rehearsal-osx-arm64.tar.gz"
    Assert-Content $formula '  version "0.0.0-rehearsal.123"'
    $failed = $false
    try { & $script -Version '1.2.3+metadata' -Checksums $manifest -OutputDirectory (Join-Path $root 'output') }
    catch { $failed = $true; if ($_.Exception.Message -notlike '*Invalid release version*') { throw } }
    if (-not $failed) { throw 'Expected invalid version to fail.' }
} finally {
    if (Test-Path -LiteralPath $root) { Remove-Item -LiteralPath $root -Recurse -Force }
}
