$ErrorActionPreference = 'Stop'
if ($env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted' -or
    $env:RUNNER_OS -ne 'Windows' -or -not $env:RUNNER_TEMP -or $PSVersionTable.PSEdition -ne 'Desktop') {
    throw 'Use a disposable GitHub-hosted Windows runner and Windows PowerShell.'
}
$principal = [Security.Principal.WindowsPrincipal]::new([Security.Principal.WindowsIdentity]::GetCurrent())
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw 'The disposable VM must run the test as an elevated administrator.'
}

$tag = [Guid]::NewGuid().ToString('N').Substring(0, 10)
$lab = Join-Path $env:RUNNER_TEMP "classroom-$tag"
$install = Join-Path $env:ProgramFiles 'DataForge Classroom'
$studentOutput = Join-Path $env:ProgramData "DataForge-Classroom-QA-$tag"
$appDir = Join-Path $env:ProgramFiles "DataForge-Classroom-QA-$tag"
$alpha = Join-Path $appDir 'DFQA Alpha.exe'
$beta = Join-Path $appDir 'DFQA Beta.exe'
$student = "dfqa-$tag"
$ps = Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
$productKey = 'HKLM:\SOFTWARE\DataForge\Classroom'
$services = @('DataForgeClassroom', 'DataForgeClassroomPolicy')
$registry = @()
$site = $null
$holder = $null
$certificate = $null
$credential = $null
$createdStudent = $false
$attemptedInstall = $false
$complete = $false

function Assert($condition, [string]$message) {
    if (-not $condition) { throw $message }
}
function Wait-Until([string]$description, [int]$seconds, [scriptblock]$condition) {
    $deadline = [DateTime]::UtcNow.AddSeconds($seconds)
    do {
        if (& $condition) { return }
        Start-Sleep -Seconds 2
    } while ([DateTime]::UtcNow -lt $deadline)
    throw "Timed out waiting for $description"
}
function Read-Fixture([string]$name) {
    $path = Join-Path $lab $name
    if (Test-Path -LiteralPath $path) { Get-Content -Raw -LiteralPath $path | ConvertFrom-Json }
}
function Start-Fixture {
    $launch = @{
        FilePath = $python
        ArgumentList = @(('"' + (Join-Path $PSScriptRoot 'station_site.py') + '"'), ('"' + $lab + '"'))
        WorkingDirectory = $lab
        RedirectStandardOutput = Join-Path $lab 'site.out'
        RedirectStandardError = Join-Path $lab 'site.err'
        WindowStyle = 'Hidden'; PassThru = $true
    }
    $script:site = Start-Process @launch
    Wait-Until 'the trusted loopback HTTPS fixture' 25 {
        if ($site.HasExited) { throw (Get-Content -Raw -LiteralPath (Join-Path $lab 'site.err')) }
        try { (Invoke-WebRequest -Uri 'https://127.0.0.1:18499/' -UseBasicParsing -TimeoutSec 3).StatusCode -eq 200 }
        catch { $false }
    }
}
function Stop-Fixture {
    if ($site -and -not $site.HasExited) {
        Stop-Process -Id $site.Id -ErrorAction Stop
        Assert ($site.WaitForExit(5000)) 'The loopback fixture did not shut down.'
    }
}
function Invoke-Installer([string]$action, [string]$target, [string]$label) {
    $log = Join-Path $lab "$label.log"
    $launch = @{
        FilePath = Join-Path $env:SystemRoot 'System32\msiexec.exe'
        ArgumentList = @($action, ('"' + $target + '"'), '/qn', '/norestart', '/l*v', ('"' + $log + '"'))
        WindowStyle = 'Hidden'; PassThru = $true
    }
    $msi = Start-Process @launch
    $null = $msi.Handle
    Assert ($msi.WaitForExit(150000)) "MSI $label exceeded its time limit."
    if ($msi.ExitCode -ne 0) {
        if (Test-Path -LiteralPath $log) { Get-Content -LiteralPath $log -Tail 85 | Write-Host }
        $restore = Join-Path $install 'Policy State\last-restore.txt'
        if (Test-Path -LiteralPath $restore) { Get-Content -LiteralPath $restore | Write-Host }
        throw "MSI $label failed ($($msi.ExitCode))."
    }
}
function Invoke-Adapter([string]$action) {
    & $ps -NoProfile -NonInteractive -File (Join-Path $PSScriptRoot 'ui-adapter.ps1') -Action $action -Student $student -Install $install
    Assert ($LASTEXITCODE -eq 0) "The product's local $action command failed."
}
function Set-Desired([string]$appsMode, [string[]]$ids, [string]$webMode, [string[]]$domains, [bool]$scan = $false) {
    $revision = [Guid]::NewGuid().ToString('D')
    $desired = @{
        revision=$revision; scanRequested=$scan
        policy=@{apps=@{mode=$appsMode;entries=$ids};web=@{mode=$webMode;entries=$domains}}
    } | ConvertTo-Json -Depth 5 -Compress
    $final = Join-Path $lab 'desired.json'
    $next = Join-Path $lab 'desired.next'
    [IO.File]::WriteAllText($next, $desired)
    if ([IO.File]::Exists($final)) { [IO.File]::Replace($next, $final, [NullString]::Value) } else { [IO.File]::Move($next, $final) }
    return $revision
}
function Wait-Report([string]$revision, [string[]]$apps, [string[]]$web) {
    try {
        Wait-Until "report $revision ($($apps -join '/') / $($web -join '/'))" 140 {
            $observed = (Read-Fixture 'snapshot.json').report
            $observed.revision -eq $revision -and $observed.appsStatus -in $apps -and $observed.webStatus -in $web
        }
    } catch {
        (Read-Fixture 'snapshot.json').report | ConvertTo-Json -Compress | Write-Host
        $state = Get-ItemProperty -LiteralPath "$productKey\Policy\State" -Name LocalStatus -ErrorAction SilentlyContinue
        if ($state) { Write-Host $state.LocalStatus }
        throw
    }
}
function Start-Student([string]$program, [switch]$ScriptFile) {
    $arguments = if ($ScriptFile) {
        '-NoProfile -NonInteractive -File "' + $program + '"'
    } else {
        '-NoProfile -NonInteractive -EncodedCommand ' + [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($program))
    }
    # CreateProcessWithLogonW has a 1,024-character command line limit.
    Assert ($arguments.Length + $ps.Length + 4 -lt 1024) 'The standard-user process command line is too long.'
    $launch = [Diagnostics.ProcessStartInfo]::new($ps, $arguments)
    $launch.UseShellExecute = $false
    $launch.CreateNoWindow = $true
    $launch.WorkingDirectory = $env:SystemRoot
    $launch.UserName = $student
    $launch.Domain = $env:COMPUTERNAME
    $launch.Password = $credential.Password
    $launch.LoadUserProfile = $true
    [Diagnostics.Process]::Start($launch)
}
function Invoke-Student([string]$program) {
    $diagnostics = Join-Path $studentOutput ('probe-error-' + [Guid]::NewGuid().ToString('N') + '.txt')
    $probeScript = Join-Path $appDir ('probe-' + [Guid]::NewGuid().ToString('N') + '.ps1')
    $wrapper = @'
try {
__PROGRAM__
    exit 0
} catch {
    (($_ | Out-String) + $_.ScriptStackTrace) | Set-Content -LiteralPath '__DIAGNOSTICS__' -Encoding UTF8
    exit 1
}
'@
    [IO.File]::WriteAllText($probeScript, $wrapper.Replace('__PROGRAM__', $program).Replace('__DIAGNOSTICS__', $diagnostics),
        [Text.UTF8Encoding]::new($true))
    $child = Start-Student $probeScript -ScriptFile
    try {
        if (-not $child.WaitForExit(75000)) {
            try { $child.Kill() } catch { Write-Warning "Probe cleanup: $_" }
            throw 'The real standard-user probe timed out.'
        }
        if ($child.ExitCode -ne 0) {
            $details = if (Test-Path -LiteralPath $diagnostics) { Get-Content -LiteralPath $diagnostics -Raw }
            throw ("The standard-user probe failed ({0}). {1}" -f $child.ExitCode,$details)
        }
    } finally {
        $child.Dispose()
    }
}
function Invoke-Apps([int]$alphaResult, [int]$betaResult, [switch]$Admin) {
    Write-Host "Native process probe (administrator=$($Admin.IsPresent), expected $alphaResult/$betaResult)."
    $probeLog = Join-Path $studentOutput ('apps-' + [Guid]::NewGuid().ToString('N') + '.json')
    $code = @'
$ErrorActionPreference = 'Stop'
function Run-App([string]$path) {
    $info = [Diagnostics.ProcessStartInfo]::new($path)
    $info.UseShellExecute = $false
    $info.CreateNoWindow = $true
    try {
        $process = [Diagnostics.Process]::Start($info)
        if (-not $process.WaitForExit(10000)) { $process.Kill(); throw 'Application timed out' }
        $process.ExitCode
    } catch {
        $cause = $_.Exception.GetBaseException()
        if ($cause -is [ComponentModel.Win32Exception]) { -$cause.NativeErrorCode } else { throw }
    }
}
@{
    sid=[Security.Principal.WindowsIdentity]::GetCurrent().User.Value
    alpha=(Run-App '__ALPHA__')
    beta=(Run-App '__BETA__')
} | ConvertTo-Json -Compress | Set-Content -LiteralPath '__LOG__' -Encoding ASCII
'@
    $code = $code.Replace('__ALPHA__', $alpha).Replace('__BETA__', $beta).Replace('__LOG__', $probeLog)
    if ($Admin) { & ([scriptblock]::Create($code)) } else { Invoke-Student $code }
    $actual = Get-Content -LiteralPath $probeLog -Raw | ConvertFrom-Json
    $expectedSid = if ($Admin) { [Security.Principal.WindowsIdentity]::GetCurrent().User.Value } else { $studentSid }
    Assert ($actual.sid -eq $expectedSid -and $actual.alpha -eq $alphaResult -and $actual.beta -eq $betaResult) (
        "Native app results for SID $($actual.sid) were $($actual.alpha), $($actual.beta). Expected $alphaResult, $betaResult.")
}
function Invoke-Browser([string]$browser, [string]$hostname, [bool]$blocked) {
    Write-Host "$browser browser probe for $hostname (blocked=$blocked)."
    $exe = $browsers[$browser]
    $stem = Join-Path $studentOutput ([Guid]::NewGuid().ToString('N'))
    $nonce = [Guid]::NewGuid().ToString('N')
    $url = 'http://' + $hostname + ':18500/?probe=' + $nonce
    $code = @'
$ErrorActionPreference = 'Stop'
$launch = @{
    FilePath = '__EXE__'
    ArgumentList = @('--headless=new','--disable-gpu','--no-first-run','--no-default-browser-check',
        '--disable-background-networking','--disable-component-update','--disable-sync','--no-proxy-server',
        '--host-resolver-rules="MAP learn.qa.test 127.0.0.1, MAP games.qa.test 127.0.0.1"',
        '--user-data-dir="__STEM__"','--dump-dom','__URL__')
    WindowStyle = 'Hidden'; PassThru = $true
    RedirectStandardOutput = '__STEM__.html'; RedirectStandardError = '__STEM__.err'
}
$browser = Start-Process @launch
if (-not $browser.WaitForExit(45000)) { Stop-Process -Id $browser.Id; throw 'Browser navigation timed out' }
[Security.Principal.WindowsIdentity]::GetCurrent().User.Value | Set-Content -LiteralPath '__STEM__.status' -Encoding ASCII
'@
    Invoke-Student ($code.Replace('__EXE__', $exe).Replace('__STEM__', $stem).Replace('__URL__', $url))
    Assert ((Get-Content -LiteralPath "$stem.status").Trim() -eq $studentSid) 'The browser probe ran under the wrong SID.'
    $dom = [string](Get-Content -LiteralPath "$stem.html" -Raw)
    $errors = [string](Get-Content -LiteralPath "$stem.err" -Raw)
    $seen = $dom + [Environment]::NewLine + $errors
    $marker = [regex]::Escape("DataForge-QA:$hostname/$nonce")
    $excerpt = $seen.Substring(0,[Math]::Min($seen.Length,500))
    if ($blocked) {
        Assert ($seen -match 'ERR_BLOCKED_BY_ADMINISTRATOR' -and $dom -notmatch $marker) (
            "$browser did not report ERR_BLOCKED_BY_ADMINISTRATOR for $hostname. Browser output: $excerpt")
    } else {
        Assert ($dom -match $marker -and $seen -notmatch 'ERR_BLOCKED_BY_ADMINISTRATOR') (
            "$browser did not render the loopback fixture for $hostname. Browser output: $excerpt")
    }
}
function Test-Browsers([bool]$gamesBlocked) {
    foreach ($browser in @('Edge','Chrome')) {
        Invoke-Browser $browser 'learn.qa.test' $false
        Invoke-Browser $browser 'games.qa.test' $gamesBlocked
    }
}

Assert (-not (Test-Path $productKey) -and -not (Test-Path -LiteralPath $install) -and
    -not (Get-Service -Name $services -ErrorAction SilentlyContinue)) 'Conflict: a DataForge installation is already present.'
Assert (-not (Get-CimInstance Win32_ComputerSystem).PartOfDomain) 'Conflict: the Windows runner is domain managed.'
Import-Module AppLocker
foreach ($policy in @((Get-AppLockerPolicy -Local -Xml), (Get-AppLockerPolicy -Effective -Xml))) {
    [xml]$rules = $policy
    $existing = @($rules.AppLockerPolicy.RuleCollection | Where-Object {
        $_ -and ($_.ChildNodes.Count -gt 0 -or $_.EnforcementMode -notin @($null,'','NotConfigured'))
    })
    Assert ($existing.Count -eq 0) 'Conflict: pre-existing local or effective AppLocker policy.'
}
foreach ($view in @([Microsoft.Win32.RegistryView]::Registry64,[Microsoft.Win32.RegistryView]::Registry32)) {
    $base = [Microsoft.Win32.RegistryKey]::OpenBaseKey([Microsoft.Win32.RegistryHive]::LocalMachine,$view)
    foreach ($browserKey in @('Software\Policies\Microsoft\Edge','Software\Policies\Google\Chrome')) {
        $key = $base.OpenSubKey($browserKey)
        if ($key) {
            $urls = @($key.GetSubKeyNames() + $key.GetValueNames() | Where-Object { $_ -match '^URL(Allowlist|Blocklist|Whitelist|Blacklist)$' })
            $key.Dispose()
            Assert ($urls.Count -eq 0) "Conflict: existing browser URL policy in $browserKey ($view)."
        }
    }
    $base.Dispose()
}

New-Item -ItemType Directory -Path $lab,$studentOutput,$appDir | Out-Null
try {
    $python = (Get-Command python.exe).Source
    $openssl = Join-Path $env:ProgramFiles 'Git\usr\bin\openssl.exe'
    if (-not (Test-Path $openssl)) { $openssl = (Get-Command openssl.exe).Source }
    $keyPem = Join-Path $lab 'key.pem'
    $certPem = Join-Path $lab 'test.pem'
    $requestArgs = @($openssl,'req','-newkey','rsa:2048','-nodes','-x509','-sha256','-days','1','-subj','/CN=DataForge Classroom QA',
        '-addext','subjectAltName=IP:127.0.0.1','-addext','basicConstraints=critical,CA:TRUE',
        '-addext','extendedKeyUsage=serverAuth','-keyout',$keyPem,'-out',$certPem)
    & $python -c "import subprocess, sys; p = subprocess.run(sys.argv[1:], capture_output=True, timeout=25); print(p.stderr.decode(errors='replace') if p.returncode else '', end=''); sys.exit(p.returncode)" @requestArgs
    Assert ($LASTEXITCODE -eq 0 -and (Test-Path -LiteralPath $keyPem) -and (Test-Path -LiteralPath $certPem)) (
        'Could not generate the disposable HTTPS fixture certificate.')
    & $openssl x509 -in (Join-Path $lab 'test.pem') -outform DER -out (Join-Path $lab 'test.cer')
    Assert ($LASTEXITCODE -eq 0) 'The fixture certificate could not be exported.'
    $certificate = Import-Certificate -FilePath (Join-Path $lab 'test.cer') -CertStoreLocation 'Cert:\LocalMachine\Root'
    $null = Set-Desired 'OFF' @() 'OFF' @() $true
    New-Item -ItemType File -Path (Join-Path $lab 'legacy.flag') | Out-Null
    Start-Fixture
    $v10 = Join-Path $lab 'classroom-10.msi'
    $v11 = (Resolve-Path (Join-Path $PSScriptRoot '..\..\src\main\resources\classroom-client\DataForge-Classroom-x64.msi')).Path
    & $python -c "import pathlib, subprocess, sys; pathlib.Path(sys.argv[1]).write_bytes(subprocess.check_output(['git','show','3ee0653:src/main/resources/classroom-client/DataForge-Classroom-x64.msi']))" $v10
    Assert ($LASTEXITCODE -eq 0) 'The historical 1.0 package could not be extracted.'

    Write-Host 'Installing and pairing 1.0.0 against the legacy fixture.'
    $attemptedInstall = $true
    Invoke-Installer '/i' $v10 'install-10'
    Assert ((Get-Item -LiteralPath (Join-Path $install 'Station.exe')).VersionInfo.FileVersion -eq '1.0.0.0') 'Wrong baseline version.'
    Invoke-Adapter 'Pair'
    Wait-Until 'authenticated 1.0 heartbeat' 65 { (Read-Fixture 'heartbeat.json').version -eq '1.0.0' }

    Write-Host 'Upgrading across the same binding and checking legacy-site compatibility.'
    Invoke-Installer '/i' $v11 'upgrade-11'
    Assert ((Get-Item -LiteralPath (Join-Path $install 'Station.exe')).VersionInfo.FileVersion -eq '1.1.0.0') 'Wrong upgraded version.'
    foreach ($serviceId in $services) {
        $service = Get-CimInstance Win32_Service -Filter "Name='$serviceId'"
        Assert ($service.StartMode -eq 'Auto' -and $service.State -eq 'Running') "$serviceId did not start automatically."
        $expected = if ($serviceId -eq 'DataForgeClassroom') { 'NT AUTHORITY\LocalService' } else { 'LocalSystem' }
        Assert ($service.StartName -eq $expected) "$serviceId has the wrong service identity."
    }
    Wait-Until 'authenticated 1.1 heartbeat without re-pairing' 65 { (Read-Fixture 'heartbeat.json').version -eq '1.1.0' }
    Wait-Until 'the 1.1 client encountering a legacy 404' 45 { $null -ne (Read-Fixture 'legacy-hit.json') }
    $legacySeen = (Read-Fixture 'heartbeat.json').time
    Wait-Until 'another heartbeat after the policy route returned 404' 50 { (Read-Fixture 'heartbeat.json').time -gt $legacySeen }
    Remove-Item -LiteralPath (Join-Path $lab 'legacy.flag')
    Restart-Service -Name 'DataForgeClassroom'

    $password = ConvertTo-SecureString ("Qa!" + [Guid]::NewGuid().ToString('N')) -AsPlainText -Force
    $local = New-LocalUser -Name $student -Password $password -Description 'Disposable DataForge classroom test account'
    $createdStudent = $true
    $studentSid = $local.SID.Value
    $users = Get-LocalGroup -SID 'S-1-5-32-545'
    if (-not (Get-LocalGroupMember -Group $users | Where-Object { $_.SID.Value -eq $studentSid })) {
        Add-LocalGroupMember -Group $users -Member $local
    }
    $credential = [Management.Automation.PSCredential]::new("$env:COMPUTERNAME\$student",$password)
    $outputAcl = Get-Acl -LiteralPath $studentOutput
    $outputAcl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($local.SID,'Modify','ContainerInherit,ObjectInherit','None','Allow'))
    Set-Acl -LiteralPath $studentOutput -AclObject $outputAcl
    $holder = Start-Student 'Start-Sleep -Seconds 1740'
    Wait-Until 'the selected standard user profile and HKU hive' 55 { Test-Path "Registry::HKEY_USERS\$studentSid" }

    $admins = [Security.Principal.SecurityIdentifier]::new('S-1-5-32-544')
    $appAcl = Get-Acl -LiteralPath $appDir
    $appAcl.SetOwner($admins)
    Set-Acl -LiteralPath $appDir -AclObject $appAcl
    $csc = Join-Path $env:SystemRoot 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
    $source = Join-Path $lab 'QaApp.cs'
    foreach ($app in @(@{name='DFQA Alpha';exe=$alpha;code=37},@{name='DFQA Beta';exe=$beta;code=41})) {
        "public static class QaApp { public static int Main() { return $($app.code); } }" | Set-Content -LiteralPath $source -Encoding ASCII
        & $csc /nologo /target:winexe "/out:$($app.exe)" $source
        Assert ($LASTEXITCODE -eq 0) "Could not compile $($app.name)."
        $acl = Get-Acl -LiteralPath $app.exe
        $acl.SetOwner($admins)
        Set-Acl -LiteralPath $app.exe -AclObject $acl
        $entry = "HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\DataForge-QA-$tag-$($app.code)"
        $registry += $entry
        New-Item -Path $entry | Out-Null
        New-ItemProperty -Path $entry -Name DisplayName -Value $app.name | Out-Null
        New-ItemProperty -Path $entry -Name Publisher -Value 'DataForge QA Fixture' | Out-Null
        New-ItemProperty -Path $entry -Name DisplayVersion -Value '1' | Out-Null
        New-ItemProperty -Path $entry -Name DisplayIcon -Value ('"' + $app.exe + '",0') | Out-Null
    }

    $browsers = @{}
    $programFilesX86 = [Environment]::GetFolderPath('ProgramFilesX86')
    foreach ($browser in @('Edge','Chrome')) {
        $relative = if ($browser -eq 'Edge') { 'Microsoft\Edge\Application\msedge.exe' } else { 'Google\Chrome\Application\chrome.exe' }
        $browsers[$browser] = @(@($env:ProgramFiles,$programFilesX86) | ForEach-Object { Join-Path $_ $relative } |
            Where-Object { Test-Path $_ } | Select-Object -First 1)[0]
        Assert ($browsers[$browser]) "The GitHub runner lacks a real machine-installed $browser."
    }
    Write-Host 'Checking the default unrestricted state under the real standard user.'
    Invoke-Apps 37 41
    Test-Browsers $false
    Invoke-Adapter 'Authorize'
    Wait-Until 'both protected test programs in the actual device inventory' 80 {
        $entries = (Read-Fixture 'snapshot.json').inventory
        @($entries | Where-Object { $_.name -in @('DFQA Alpha','DFQA Beta') -and $_.controllable }).Count -eq 2
    }
    $alphaId = ((Read-Fixture 'snapshot.json').inventory | Where-Object { $_.name -eq 'DFQA Alpha' }).id
    Assert ($alphaId -match '^[a-f0-9]{64}$') 'The software policy needs the actual inventory ID.'
    $inventoryJson = (Read-Fixture 'snapshot.json').inventory | ConvertTo-Json -Depth 4 -Compress
    Assert (-not $inventoryJson.Contains($appDir.Replace('\','\\'))) 'A local program path appeared in the inventory.'

    Write-Host 'Applying a deny list and verifying native policy errors and both browsers.'
    $block = Set-Desired 'BLOCK' @($alphaId) 'BLOCK' @('games.qa.test')
    Wait-Report $block @('APPLIED') @('CONFIGURED')
    Invoke-Apps -1260 41
    Invoke-Apps 37 41 -Admin
    Test-Browsers $true

    Write-Host 'Applying an allow list and restarting both services without losing binding or policy.'
    $allow = Set-Desired 'ALLOW' @($alphaId) 'ALLOW' @('learn.qa.test')
    Wait-Report $allow @('APPLIED') @('CONFIGURED')
    Invoke-Apps 37 -1260
    Invoke-Apps 37 41 -Admin
    $beforeRestart = (Read-Fixture 'heartbeat.json').time
    Restart-Service -Name $services
    Wait-Until 'the authenticated device after service restart' 55 { (Read-Fixture 'heartbeat.json').time -gt $beforeRestart }
    Invoke-Apps 37 -1260
    Test-Browsers $true

    Write-Host 'Withdrawing the remote policy and verifying restored application and browser access.'
    $off = Set-Desired 'OFF' @() 'OFF' @()
    Wait-Report $off @('APPLIED','UNMANAGED') @('APPLIED','UNMANAGED')
    Invoke-Apps 37 41
    Test-Browsers $false

    Write-Host 'Recovering locally while the HTTPS fixture is stopped.'
    $block = Set-Desired 'BLOCK' @($alphaId) 'BLOCK' @('games.qa.test')
    Wait-Report $block @('APPLIED') @('CONFIGURED')
    Invoke-Apps -1260 41
    Stop-Fixture
    Wait-Until 'local recovery while the site is offline' 90 {
        try { Invoke-Adapter 'Recover'; $true }
        catch { Write-Warning $_; $false }
    }
    Invoke-Apps 37 41
    Start-Fixture
    Wait-Report $block @('UNMANAGED') @('UNMANAGED')
    Test-Browsers $false

    Write-Host 'Uninstalling with the policy applied and the original student hive loaded.'
    Invoke-Adapter 'Authorize'
    Wait-Report $block @('APPLIED') @('CONFIGURED')
    Invoke-Apps -1260 41
    Invoke-Installer '/x' '{112C1F83-9387-4BD0-B972-5A28D45F3976}' 'uninstall-11'
    Assert (-not (Get-Service -Name $services -ErrorAction SilentlyContinue) -and
        -not (Test-Path $productKey) -and -not (Test-Path -LiteralPath (Join-Path $install 'Station.exe'))) (
        'The uninstall did not remove the services, identity and client.')
    Invoke-Apps 37 41
    Test-Browsers $false
    $complete = $true
    Write-Host 'Windows installation, policy and both browser acceptance checks passed.'
} catch {
    Write-Host "Acceptance failure: $_"
    Write-Host $_.ScriptStackTrace
    throw
} finally {
    if ($attemptedInstall -and -not $complete) {
        if (Test-Path -LiteralPath (Join-Path $install 'StationSetup.exe')) {
            try { Invoke-Adapter 'Recover' } catch { Write-Warning $_ }
            try { Invoke-Installer '/x' '{112C1F83-9387-4BD0-B972-5A28D45F3976}' 'cleanup-11' } catch { Write-Warning $_ }
        }
        if (Test-Path -LiteralPath (Join-Path $install 'Station.exe')) {
            try { Invoke-Installer '/x' '{7110AD47-2954-40AA-BDE9-B46725FC7A2D}' 'cleanup-10' } catch { Write-Warning $_ }
        }
    }
    try { Stop-Fixture } catch { Write-Warning "Site cleanup: $_" }
    if ($holder) {
        try {
            if (-not $holder.HasExited) { $holder.Kill(); $null = $holder.WaitForExit(5000) }
        } catch { Write-Warning "Student profile process cleanup: $_" }
        finally { $holder.Dispose() }
    }
    if ($createdStudent) {
        try { Remove-LocalUser -Name $student } catch { Write-Warning "Student account cleanup: $_" }
    }
    foreach ($entry in $registry) {
        try { Remove-Item -LiteralPath $entry } catch { Write-Warning "Synthetic app inventory cleanup: $_" }
    }
    if ($certificate) {
        try { Remove-Item -LiteralPath "Cert:\LocalMachine\Root\$($certificate.Thumbprint)" }
        catch { Write-Warning "Synthetic certificate cleanup: $_" }
    }
}
