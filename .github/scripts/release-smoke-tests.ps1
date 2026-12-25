$ErrorActionPreference = 'Stop'
$root = Join-Path ([IO.Path]::GetTempPath()) ('buildpane-smoke-tests-' + [guid]::NewGuid().ToString('N'))
$script = Join-Path $PSScriptRoot 'release-smoke.ps1'
$version = '0.0.0-rehearsal.1'

try {
    New-Item -ItemType Directory -Path $root | Out-Null
    $binary = Join-Path $root $(if ($IsWindows) { 'buildpane.cmd' } else { 'buildpane' })
    if ($IsWindows) {
        @'
@echo off
if "%1"=="--version" (echo 0.0.0-rehearsal.1& exit /b 0)
if "%1"=="history" exit /b 0
if "%1"=="start" (
  mkdir "%BUILDPANE_HOME%\logs" >nul 2>&1
  echo daemon fixture: startup failure >"%BUILDPANE_HOME%\logs\daemon.log"
  echo start fixture failed 1>&2
  exit /b 42
)
exit /b 99
'@ | Set-Content -LiteralPath $binary
    } else {
        @'
#!/usr/bin/env bash
case "$1" in
  --version) echo 0.0.0-rehearsal.1 ;;
  history) exit 0 ;;
  start)
    mkdir -p "$BUILDPANE_HOME/logs"
    echo 'daemon fixture: startup failure' > "$BUILDPANE_HOME/logs/daemon.log"
    echo 'start fixture failed' >&2
    exit 42 ;;
  *) exit 99 ;;
esac
'@ | Set-Content -LiteralPath $binary
        & chmod 755 $binary
        if ($LASTEXITCODE -ne 0) { throw "chmod exited $LASTEXITCODE" }
    }
    $pwsh = (Get-Process -Id $PID).Path
    $output = @(& $pwsh -NoProfile -File $script -Binary $binary -Version $version 2>&1) -join "`n"
    if ($LASTEXITCODE -eq 0) { throw "Expected smoke failure, got: $output" }
    if ($output -notlike '*buildpane start exited with 42*' -or $output -notlike '*daemon fixture: startup failure*' -or
        $output -notlike '*start fixture failed*') { throw "Smoke failure did not print daemon diagnostics: $output" }
} finally {
    if (Test-Path -LiteralPath $root) { Remove-Item -LiteralPath $root -Recurse -Force }
}
exit 0
