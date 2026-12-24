$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
if ($env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted') { throw 'This test only runs on GitHub-hosted runners.' }
New-Item -ItemType Directory -Force startup-logs | Out-Null
$binary = (Resolve-Path publish/buildpane.exe).Path
$binaryDirectory = 'C:\Users\Public\BuildPaneStartup'
New-Item -ItemType Directory -Force $binaryDirectory | Out-Null
Copy-Item $binary "$binaryDirectory\buildpane.exe" -Force
$binary = "$binaryDirectory\buildpane.exe"
$username = 'bpstartup'
$probeHome = 'C:\Users\Public\bp-startup-home'
$credential = $null
$client = $null
$created = $false
$script:logonReadyAt = $null
$original = Get-ItemProperty 'HKLM:\SYSTEM\CurrentControlSet\Control\Terminal Server' -Name fDenyTSConnections
$rdp = Get-Service TermService
$firewall = Get-NetFirewallRule -DisplayGroup 'Remote Desktop' -ErrorAction SilentlyContinue | Where-Object Enabled -eq 'True'
$password = [Convert]::ToBase64String([Security.Cryptography.RandomNumberGenerator]::GetBytes(24)) + 'aA1!'
Write-Output "::add-mask::$password"
function Log($message) { Add-Content startup-logs/windows.log $message }
function Passed($message) { Log $message; Write-Output $message }
function Run($file, [string[]] $arguments) {
    $start = New-Object System.Diagnostics.ProcessStartInfo
    $start.FileName = $file
    $start.UseShellExecute = $false
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    $start.CreateNoWindow = $true
    foreach ($argument in $arguments) { $start.ArgumentList.Add($argument) }
    $process = [Diagnostics.Process]::Start($start)
    $output = $process.StandardOutput.ReadToEndAsync()
    $error = $process.StandardError.ReadToEndAsync()
    if (!$process.WaitForExit(30000)) { $process.Kill($true); throw "Timed out: $file" }
    return [pscustomobject]@{ ExitCode=$process.ExitCode; Output=$output.GetAwaiter().GetResult(); Error=$error.GetAwaiter().GetResult() }
}
function UserRun([string[]] $arguments) {
    $start = New-Object System.Diagnostics.ProcessStartInfo
    $start.FileName = $binary
    $start.UseShellExecute = $false
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    $start.LoadUserProfile = $true
    $start.UserName = $username
    $start.Domain = $env:COMPUTERNAME
    $start.Password = $credential.Password
    $start.Environment['BUILDPANE_HOME'] = $probeHome
    $start.Environment['TEMP'] = $probeHome
    $start.Environment['TMP'] = $probeHome
    foreach ($argument in $arguments) { $start.ArgumentList.Add($argument) }
    $process = [Diagnostics.Process]::Start($start)
    $output = $process.StandardOutput.ReadToEndAsync()
    $error = $process.StandardError.ReadToEndAsync()
    if (!$process.WaitForExit(30000)) { $process.Kill($true); throw 'Timed out running BuildPane as temporary user' }
    $result = [pscustomobject]@{ ExitCode=$process.ExitCode; Output=$output.GetAwaiter().GetResult(); Error=$error.GetAwaiter().GetResult() }
    if ($result.ExitCode -ne 0) { throw "User command failed ($($result.ExitCode)): $($result.Error)" }
    return $result.Output
}
function Wait-Condition($name, [scriptblock] $condition, $seconds = 90) {
    $limit = (Get-Date).AddSeconds($seconds)
    do {
        try { if (& $condition) { return } } catch { Log $_.ToString() }
        Start-Sleep -Seconds 2
    } while ((Get-Date) -lt $limit)
    throw "Timed out: $name"
}
function Sessions {
    $result = Run 'query.exe' @('user')
    $result.Output -split "`n" | Where-Object { $_ -match $username }
}
function Connect-Logon {
    $clientPath = Join-Path $env:RUNNER_TEMP 'buildpane-freerdp'
    $clientBinary = Join-Path $clientPath 'tools\wfreerdp.exe'
    $package = Join-Path $clientPath 'freerdp.zip'
    New-Item -ItemType Directory -Force $clientPath | Out-Null
    if (!(Test-Path $package)) {
        Invoke-WebRequest 'https://community.chocolatey.org/api/v2/package/freerdp.portable/3.28.0' -OutFile $package
    }
    if ((Get-FileHash $package -Algorithm SHA256).Hash -ne 'A5784A49798B76AF86B28180F20E8A9276347376E177AC18613EC36272AD8EFF') {
        throw 'FreeRDP package checksum mismatch.'
    }
    if (!(Test-Path $clientBinary)) { Expand-Archive -LiteralPath $package -DestinationPath $clientPath -Force }
    if ((Get-FileHash $clientBinary -Algorithm SHA256).Hash -ne 'F7E0890EEB407E2347867970D9A451D7C0E1B38C5000390D01C6B9279E2CDA97') {
        throw 'FreeRDP binary checksum mismatch.'
    }
    $output = (Resolve-Path startup-logs).Path
    $script:client = Start-Process $clientBinary -ArgumentList @('/v:127.0.0.1', "/d:$env:COMPUTERNAME", "/u:$username", "/p:$password", '/cert:ignore', '/sec:nla', '/log-level:ERROR') -PassThru -RedirectStandardOutput "$output\rdp-out.log" -RedirectStandardError "$output\rdp-error.log"
    Wait-Condition 'loopback RDP logon' { (Sessions) -match 'Active' } 45
    Wait-Condition 'RDP user shell' { Explorer } 60
    $script:logonReadyAt = Get-Date
    Passed 'RDP logon and Explorer session ready.'
}
function SessionId {
    foreach ($line in Sessions) { if ($line -match '\s+(\d+)\s+(Active|Disc)') { return [int]$Matches[1] } }
    return -1
}
function Explorer {
    $session = SessionId
    if ($session -lt 0) { return $false }
    foreach ($process in Get-CimInstance Win32_Process | Where-Object { $_.Name -eq 'explorer.exe' -and $_.SessionId -eq $session }) {
        $owner = Invoke-CimMethod -InputObject $process -MethodName GetOwner
        if ($owner.User -eq $username) { return $true }
    }
    return $false
}
function Disconnect-Logon {
    $sessions = Sessions
    foreach ($line in $sessions) {
        if ($line -match '\s+(\d+)\s+(Active|Disc)') {
            $id = $Matches[1]
            $result = Run 'logoff.exe' @($id)
            if ($result.ExitCode -ne 0) { Log "logoff: $($result.Error)" }
        }
    }
    if ($script:client -and !$script:client.HasExited) { $script:client.Kill(); $script:client.WaitForExit(5000) | Out-Null }
    $script:client = $null
    Wait-Condition 'temporary user logoff' { !(Sessions) } 30
}
function Daemon {
    try {
        $value = UserRun @('status', '--json') | ConvertFrom-Json
        if (!$value.daemonRunning) { return $false }
        $session = SessionId
        $daemon = Get-CimInstance Win32_Process | Where-Object { $_.ProcessId -eq $value.snapshot.processId -and $_.SessionId -eq $session }
        return $null -ne $daemon
    } catch { return $false }
}
function Dashboard {
    $session = SessionId
    $processes = Get-CimInstance Win32_Process | Where-Object { $_.Name -eq 'buildpane.exe' -and $_.SessionId -eq $session -and $_.CommandLine -match 'start.*--watch|watch' }
    foreach ($process in $processes) {
        $owner = Invoke-CimMethod -InputObject $process -MethodName GetOwner
        if ($owner.User -eq $username) { return $process }
    }
    return $false
}
function Assert-NoUserBuildPane {
    foreach ($process in Get-CimInstance Win32_Process | Where-Object { $_.Name -eq 'buildpane.exe' }) {
        $owner = Invoke-CimMethod -InputObject $process -MethodName GetOwner
        if ($owner.User -eq $username) { throw "Disabled startup left a BuildPane process running: $($process.ProcessId)" }
    }
}
function Assert-StartupDisabled {
    $value = UserRun @('startup', 'status', '--json') | ConvertFrom-Json
    if ($value.isEnabled -ne $false) { throw 'Startup status did not report isEnabled: false.' }
}
function Assert-Disabled($startSeconds) {
    $window = [Math]::Max(45, [Math]::Ceiling(3 * $startSeconds))
    $deadline = $script:logonReadyAt.AddSeconds($window)
    Log "Watching for disabled startup for $window seconds (enabled start: $([Math]::Round($startSeconds, 1)) seconds)."
    do {
        Assert-NoUserBuildPane
        $remaining = ($deadline - (Get-Date)).TotalSeconds
        if ($remaining -le 0) { break }
        Start-Sleep -Milliseconds ([Math]::Min(500, [Math]::Ceiling($remaining * 1000)))
    } while ($true)
    $value = UserRun @('status', '--json') | ConvertFrom-Json
    if ($value.daemonRunning) { throw 'Disabled startup left a daemon running.' }
}
function Elapsed-Start { return [Math]::Max(0, ((Get-Date) - $script:logonReadyAt).TotalSeconds) }
function Assert-DashboardSurvives($id) {
    $deadline = (Get-Date).AddSeconds(3)
    do {
        $process = Dashboard
        if (!$process -or $process.ProcessId -ne $id) { throw "Interactive dashboard $id did not survive in the RDP session." }
        $remaining = ($deadline - (Get-Date)).TotalSeconds
        if ($remaining -le 0) { break }
        Start-Sleep -Milliseconds ([Math]::Min(500, [Math]::Ceiling($remaining * 1000)))
    } while ($true)
}
function Stop-Probe {
    foreach ($process in Get-CimInstance Win32_Process | Where-Object { $_.Name -eq 'buildpane.exe' }) {
        $owner = Invoke-CimMethod -InputObject $process -MethodName GetOwner
        if ($owner.User -eq $username) { Stop-Process -Id $process.ProcessId -Force -ErrorAction SilentlyContinue }
    }
}
try {
    $credential = [pscredential]::new($username, (ConvertTo-SecureString $password -AsPlainText -Force))
    $null = New-LocalUser -Name $username -Password $credential.Password -PasswordNeverExpires -AccountNeverExpires
    $created = $true
    Add-LocalGroupMember -Group 'Remote Desktop Users' -Member $username
    New-Item -ItemType Directory -Force $probeHome | Out-Null
    $acl = Get-Acl $probeHome
    $rule = New-Object System.Security.AccessControl.FileSystemAccessRule("$env:COMPUTERNAME\$username",'Modify','ContainerInherit,ObjectInherit','None','Allow')
    $acl.AddAccessRule($rule)
    Set-Acl $probeHome $acl
    $binaryAcl = Get-Acl (Split-Path $binary)
    $read = New-Object System.Security.AccessControl.FileSystemAccessRule("$env:COMPUTERNAME\$username",'ReadAndExecute','ContainerInherit,ObjectInherit','None','Allow')
    $binaryAcl.AddAccessRule($read)
    Set-Acl (Split-Path $binary) $binaryAcl
    Set-ItemProperty 'HKLM:\SYSTEM\CurrentControlSet\Control\Terminal Server' -Name fDenyTSConnections -Value 0
    if (@($firewall).Count -eq 0) {
        Enable-NetFirewallRule -DisplayGroup 'Remote Desktop'
    }
    if ($rdp.Status -ne 'Running') { Start-Service TermService }
    Log 'RDP availability and temporary local user configured.'
    UserRun @('startup', 'enable', '--mode', 'background') | Out-Null
    $registration = UserRun @('startup', 'status', '--json') | ConvertFrom-Json
    if (!$registration.isEnabled -or !$registration.isHealthy) { throw 'Background startup registration is unhealthy.' }
    Connect-Logon
    Wait-Condition 'background daemon from real logon' { Daemon }
    $backgroundStart = Elapsed-Start
    Passed 'Background daemon started in the real RDP session.'
    Disconnect-Logon
    Stop-Probe
    UserRun @('startup', 'disable') | Out-Null
    Assert-StartupDisabled
    Connect-Logon
    Assert-Disabled $backgroundStart
    Passed 'Disabled background startup did not start on the next logon.'
    Disconnect-Logon
    UserRun @('startup', 'enable', '--mode', 'interactive') | Out-Null
    $registration = UserRun @('startup', 'status', '--json') | ConvertFrom-Json
    if (!$registration.isEnabled -or $registration.mode -ne 'Interactive') { throw 'Interactive startup registration is unhealthy.' }
    Connect-Logon
    Wait-Condition 'interactive dashboard from real logon' { Dashboard }
    $dashboardStart = Elapsed-Start
    $dashboard = Dashboard
    Assert-DashboardSurvives $dashboard.ProcessId
    Passed 'Interactive dashboard started in the real RDP session.'
    Disconnect-Logon
    Stop-Probe
    UserRun @('startup', 'disable') | Out-Null
    Assert-StartupDisabled
    Connect-Logon
    Assert-Disabled $dashboardStart
    Passed 'Disabled interactive startup did not start on the next logon.'
    Disconnect-Logon
    Passed 'Windows real logon checks passed for background and interactive startup and disable.'
} catch {
    Log $_.ToString()
    try { Get-Service TermService | Out-String | Add-Content startup-logs/windows.log } catch {}
    try { (Run 'query.exe' @('user')).Output | Add-Content startup-logs/windows.log } catch {}
    try { Get-NetTCPConnection -LocalPort 3389 -State Listen -ErrorAction SilentlyContinue | Out-String | Add-Content startup-logs/windows.log } catch {}
    try { Get-WinEvent -LogName 'Microsoft-Windows-TerminalServices-LocalSessionManager/Operational' -MaxEvents 15 -ErrorAction SilentlyContinue | ForEach-Object { $_.Message } | Add-Content startup-logs/windows.log } catch {}
    if ($script:client) { try { Log "RDP client exited: $($script:client.HasExited); exit: $(if ($script:client.HasExited) { $script:client.ExitCode } else { 'running' })" } catch {} }
    throw
} finally {
    try { Disconnect-Logon } catch {}
    try { Stop-Probe } catch {}
    try { UserRun @('startup', 'disable') | Out-Null } catch {}
    if ($created) {
        try { Remove-LocalGroupMember -Group 'Remote Desktop Users' -Member $username -ErrorAction SilentlyContinue } catch {}
        try { Remove-LocalUser -Name $username -ErrorAction SilentlyContinue } catch {}
    }
    if ($original.fDenyTSConnections -eq 1) { Set-ItemProperty 'HKLM:\SYSTEM\CurrentControlSet\Control\Terminal Server' -Name fDenyTSConnections -Value 1 }
    if ($rdp.Status -ne 'Running') { Stop-Service TermService -ErrorAction SilentlyContinue }
    if (@($firewall).Count -eq 0) { Disable-NetFirewallRule -DisplayGroup 'Remote Desktop' -ErrorAction SilentlyContinue }
    if (Test-Path $probeHome) { Remove-Item $probeHome -Recurse -Force }
    if (Test-Path $binaryDirectory) { Remove-Item $binaryDirectory -Recurse -Force }
}
