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
$pathComparer = if ($IsWindows) { [StringComparer]::OrdinalIgnoreCase } else { [StringComparer]::Ordinal }

function Invoke-BuildPane([string[]]$Arguments) {
    & $executable @Arguments
    if ($LASTEXITCODE -ne 0) { throw "buildpane $($Arguments -join ' ') exited with $LASTEXITCODE" }
}

function Get-ToolAssembly() {
    $store = Join-Path (Split-Path $executable) '.store/buildpane'
    if (-not (Test-Path -LiteralPath $store -PathType Container)) { return }
    $assemblies = @(Get-ChildItem -LiteralPath $store -Filter 'buildpane.dll' -Recurse -File)
    if ($assemblies.Count -eq 0) { throw "Could not find buildpane.dll in the .NET tool store '$store'." }
    $assemblies.FullName
}

function Test-ExecutablePath([string]$Actual, [string]$Expected) {
    $pathComparer.Equals($Actual, $Expected)
}

function Get-DaemonProcesses() {
    $assemblies = @(Get-ToolAssembly)
    $processes = @(Get-Process)
    foreach ($process in $processes) {
        try {
            if (Test-ExecutablePath $process.Path $executable) { $process; continue }
        } catch [InvalidOperationException] { }
        catch [ComponentModel.Win32Exception] { }
        # The .NET tool shim can also be hosted by dotnet instead of running as its own executable.
        if ($assemblies.Count -eq 0 -or $process.ProcessName -ine 'dotnet') {
            continue
        }
        if ($IsWindows) {
            $info = Get-CimInstance Win32_Process -Filter "ProcessId = $($process.Id)" -ErrorAction SilentlyContinue
            $arguments = $info.CommandLine
        } else {
            $arguments = & ps -p $process.Id -o args= 2>$null
            if ($LASTEXITCODE -ne 0) { continue }
            $arguments = "$arguments"
        }
        foreach ($assembly in $assemblies) {
            $options = if ($IsWindows) { [Text.RegularExpressions.RegexOptions]::IgnoreCase } else { [Text.RegularExpressions.RegexOptions]::None }
            $pattern = '(^|[\s"])' + [regex]::Escape($assembly) + '([\s"]|$)'
            if ($arguments -and [regex]::IsMatch($arguments, $pattern, $options)) { $process; break }
        }
    }
}

function Stop-BuildPane() {
    $daemons = @(Get-DaemonProcesses)
    if ($IsWindows -and $daemons.Count -eq 0) { throw "Could not find the daemon process for '$executable' before stopping it." }
    try { Invoke-BuildPane @('stop') }
    finally {
        foreach ($daemon in $daemons) {
            if (-not $daemon.WaitForExit(30000)) { throw "Daemon process $($daemon.Id) did not exit within 30 seconds after stopping '$executable'." }
        }
    }
}

function Write-DaemonLog() {
    $log = Join-Path $smokeHome 'logs/daemon.log'
    if (Test-Path -LiteralPath $log -PathType Leaf) {
        Write-Host "Daemon log ($log):"
        Get-Content -LiteralPath $log -Tail 50 | ForEach-Object { Write-Host $_ }
    }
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
} catch {
    Write-DaemonLog
    throw
} finally {
    try {
        if ($started) { Stop-BuildPane }
    } finally {
        $env:BUILDPANE_HOME = $previousHome
        if (Test-Path $smokeHome) { Remove-Item $smokeHome -Recurse -Force }
    }
}
