param(
    [string]$Tag,
    [string]$Event,
    [string]$Ref,
    [string]$RunNumber
)

$ErrorActionPreference = 'Stop'

if ($Event -eq 'push' -and ($Ref.StartsWith('refs/tags/', [StringComparison]::Ordinal) -or (!$Ref -and $Tag -cne 'main'))) {
    $pattern = '\Av(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)(-((0|[1-9][0-9]*|[0-9]*[A-Za-z-][0-9A-Za-z-]*)(\.(0|[1-9][0-9]*|[0-9]*[A-Za-z-][0-9A-Za-z-]*))*))?\z'
    if ($Tag -cnotmatch $pattern) {
        throw "Tag must be v<SemVer>, for example v1.2.3 or v1.2.3-rc.1: '$Tag'"
    }
    $version = $Tag.Substring(1)
} elseif ($Event -in @('pull_request', 'workflow_dispatch') -or ($Event -eq 'push' -and ($Ref -ceq 'refs/heads/main' -or (!$Ref -and $Tag -ceq 'main')))) {
    if ($RunNumber -notmatch '\A[1-9][0-9]*\z') { throw "Invalid rehearsal run number: '$RunNumber'" }
    $version = "0.0.0-rehearsal.$RunNumber"
    $Tag = ''
} else {
    throw "Unsupported release event or ref: '$Event' '$Ref'"
}

$packageVersion = ($version -split '\+', 2)[0]
if ($env:GITHUB_OUTPUT) {
    "version=$version" >> $env:GITHUB_OUTPUT
    "package-version=$packageVersion" >> $env:GITHUB_OUTPUT
    "tag=$Tag" >> $env:GITHUB_OUTPUT
}
