[CmdletBinding()]
param(
    [string] $Binary,
    [string] $Version
)

$ErrorActionPreference = 'Stop'

function Assert-BuildPaneVersion {
    param([string] $Expected, [string] $Actual)

    function Get-Version([string] $Value) {
        $normalized = $Value.Trim()
        if ($normalized.StartsWith('v')) { $normalized = $normalized.Substring(1) }
        $separator = $normalized.IndexOf('+')
        if ($separator -ge 0) {
            if ($normalized.Substring($separator) -cnotmatch '^\+[0-9A-Za-z-]+(\.[0-9A-Za-z-]+)*$') {
                throw "Invalid version metadata: $Value"
            }
            $normalized = $normalized.Substring(0, $separator)
        }
        if ($normalized.Length -eq 0) { throw "Version is empty: $Value" }
        return $normalized
    }

    $expectedVersion = Get-Version $Expected
    $actualVersion = Get-Version $Actual
    if ($actualVersion -cne $expectedVersion) {
        throw "Release version mismatch: expected '$expectedVersion', binary reported '$Actual'."
    }
}

if ($MyInvocation.InvocationName -ne '.') {
    $output = @(& $Binary --version)
    if ($LASTEXITCODE -ne 0) { throw "Binary --version exited with $LASTEXITCODE." }
    if ($output.Count -ne 1) { throw "Binary --version must output exactly one version line." }
    $reported = [string] $output[0]
    Assert-BuildPaneVersion -Expected $Version -Actual $reported
    Write-Host "Binary version matches $Version ($reported)."
}
