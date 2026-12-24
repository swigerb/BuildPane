$ErrorActionPreference = 'Stop'
$script = Join-Path $PSScriptRoot 'release-version.ps1'
$output = [IO.Path]::GetTempFileName()
$previousOutput = $env:GITHUB_OUTPUT
$env:GITHUB_OUTPUT = $output

function Assert-Version($tag, $event, $runNumber, $expectedVersion, $expectedTag, $ref = '') {
    Set-Content $output -Value '' -NoNewline
    & $script -Tag $tag -Event $event -Ref $ref -RunNumber $runNumber
    $actual = Get-Content $output | Where-Object { $_ }
    $expected = @("version=$expectedVersion", "package-version=$expectedVersion", "tag=$expectedTag")
    if (($actual -join '|') -cne ($expected -join '|')) { throw "Unexpected output for '$tag': $($actual -join ',')" }
}

function Assert-Invalid($tag, $event, $runNumber, $ref = '') {
    $failed = $false
    try { & $script -Tag $tag -Event $event -Ref $ref -RunNumber $runNumber }
    catch { $failed = $true }
    if (-not $failed) { throw "Expected invalid version: '$tag' ($event, $runNumber)" }
}

try {
    Assert-Version 'v1.2.3' 'push' '' '1.2.3' 'v1.2.3'
    Assert-Version 'v0.0.0-rc.1' 'push' '' '0.0.0-rc.1' 'v0.0.0-rc.1'
    Assert-Version 'v2.3.4-alpha.1-2' 'push' '' '2.3.4-alpha.1-2' 'v2.3.4-alpha.1-2'
    Assert-Version 'v1.2.3' 'push' '42' '1.2.3' 'v1.2.3' 'refs/tags/v1.2.3'
    Assert-Version 'main' 'push' '42' '0.0.0-rehearsal.42' '' 'refs/heads/main'
    Assert-Version 'main' 'push' '42' '0.0.0-rehearsal.42' ''
    Assert-Version 'branch-name' 'pull_request' '42' '0.0.0-rehearsal.42' ''
    Assert-Version 'main' 'workflow_dispatch' '1' '0.0.0-rehearsal.1' ''
    foreach ($tag in @('1.2.3', 'v01.2.3', 'v1.02.3', 'v1.2.03', 'v1.2.3-', 'v1.2.3-01', 'v1.2.3-rc.01', 'v1.2.3+metadata', 'v1.2.3-rc.1+metadata', 'v1.2.3/extra', 'v1.2.3 ')) {
        Assert-Invalid $tag 'push' ''
    }
    Assert-Invalid 'v1.2.3' 'unknown' '1'
    Assert-Invalid 'main' 'workflow_dispatch' '01'
    Assert-Invalid 'main' 'pull_request' '0'
    Assert-Invalid 'main' 'pull_request' '1;echo unsafe'
    Assert-Invalid 'main' 'push' '0' 'refs/heads/main'
    Assert-Invalid 'v1.2.3' 'push' '1' 'refs/heads/feature'
    Assert-Invalid 'bad-tag' 'push' '1' 'refs/tags/bad-tag'
} finally {
    $env:GITHUB_OUTPUT = $previousOutput
    Remove-Item $output
}
