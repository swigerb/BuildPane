$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'test-release-version.ps1')

function Assert-Mismatch {
    param([string] $Expected, [string] $Actual)
    $failed = $false
    try { Assert-BuildPaneVersion -Expected $Expected -Actual $Actual }
    catch { $failed = $true }
    if (-not $failed) { throw "Expected '$Actual' not to match '$Expected'." }
}

Assert-BuildPaneVersion -Expected 'v1.2.3' -Actual '1.2.3'
Assert-BuildPaneVersion -Expected '1.2.3' -Actual '1.2.3+abcdef123456'
Assert-BuildPaneVersion -Expected '1.2.3+build.42' -Actual '1.2.3+abcdef123456'
Assert-BuildPaneVersion -Expected 'v1.2.3-rc.1' -Actual '1.2.3-rc.1'
Assert-BuildPaneVersion -Expected 'v1.2.3-rc.1+build.42' -Actual '1.2.3-rc.1+abcdef123456'
Assert-BuildPaneVersion -Expected '1.2.3-preview.2' -Actual 'v1.2.3-preview.2'
Assert-Mismatch -Expected 'v1.2.3' -Actual '1.2.4'
Assert-Mismatch -Expected 'v1.2.3' -Actual '1.2.3-rc.1'
Assert-Mismatch -Expected 'v1.2.3-rc.1' -Actual '1.2.3'
Assert-Mismatch -Expected 'v1.2.3-rc.1' -Actual '1.2.3-rc.2+abcdef'
Assert-Mismatch -Expected 'v1.2.3-RC.1' -Actual '1.2.3-rc.1'
Assert-Mismatch -Expected 'v1.2.3' -Actual '1.2.3+'
Assert-Mismatch -Expected 'v1.2.3' -Actual ''
