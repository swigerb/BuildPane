param(
    [Parameter(Mandatory)][string]$Binary,
    [Parameter(Mandatory)][string]$Version,
    [string]$Rid
)

$ErrorActionPreference = 'Stop'
$executable = (Resolve-Path $Binary).Path
$temporary = if ($env:RUNNER_TEMP) { $env:RUNNER_TEMP } elseif ($IsMacOS) { '/tmp' } else { [IO.Path]::GetTempPath() }
$smokeHome = Join-Path $temporary ('bp-smoke-' + [guid]::NewGuid().ToString('N').Substring(0, 12))
$previousHome = $env:BUILDPANE_HOME
$env:BUILDPANE_HOME = $smokeHome
$started = $false

function Invoke-BuildPane([string[]]$Arguments) {
    & $executable @Arguments
    if ($LASTEXITCODE -ne 0) { throw "buildpane $($Arguments -join ' ') exited with $LASTEXITCODE" }
}

try {
    if ($Rid) {
        $platform, $architecture = $Rid -split '-'
        $expectedPlatform = switch ($platform) { 'win' { $IsWindows } 'linux' { $IsLinux } 'osx' { $IsMacOS } default { throw "Unknown RID: '$Rid'" } }
        if (-not $expectedPlatform) { throw "Expected $platform for $Rid" }
        $actualArchitecture = [System.Runtime.InteropServices.RuntimeInformation]::OSArchitecture.ToString()
        if ($actualArchitecture -ine $architecture) { throw "Expected $architecture for $Rid, runner architecture is $actualArchitecture" }
    }
    $reported = & $executable --version
    if ($LASTEXITCODE -ne 0) { throw "buildpane --version exited with $LASTEXITCODE" }
    $reported = "$reported".Trim()
    $reportedVersion = ($reported -split '\+', 2)[0]
    if ($reportedVersion -cne $Version) { throw "Version mismatch: expected '$Version', binary reported '$reported'." }
    Invoke-BuildPane @('history')
    Invoke-BuildPane @('start')
    $started = $true
    Invoke-BuildPane @('status')
} finally {
    try {
        if ($started) { Invoke-BuildPane @('stop') }
    } finally {
        $env:BUILDPANE_HOME = $previousHome
        if (Test-Path $smokeHome) { Remove-Item $smokeHome -Recurse -Force }
    }
}
