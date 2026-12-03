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
$started = Get-Date
$script:acceptanceFailures = @()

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
    Assert ($msi.WaitForExit(240000)) "MSI $label exceeded its time limit."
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
function Show-PolicyReport {
    (Read-Fixture 'snapshot.json').report | ConvertTo-Json -Compress | Write-Host
    foreach ($path in @("$productKey\Policy", "$productKey\Policy\State")) {
        $localStatus = Get-ItemProperty -LiteralPath $path -Name LocalStatus -ErrorAction SilentlyContinue
        if ($localStatus) { Write-Host $localStatus.LocalStatus }
    }
}
function Wait-Report([string]$revision, [string[]]$apps, [string[]]$web) {
    try {
        Wait-Until "report $revision ($($apps -join '/') / $($web -join '/'))" 240 {
            $observed = (Read-Fixture 'snapshot.json').report
            $observed.revision -eq $revision -and $observed.appsStatus -in $apps -and $observed.webStatus -in $web
        }
        Write-Host "Site acknowledged revision $revision."
        Show-PolicyReport
    } catch {
        Show-PolicyReport
        throw
    }
}
function Show-AppLockerDiagnostics([string]$phase) {
    Write-Host "Read-only AppLocker diagnostics ($phase)."
    try { Show-PolicyReport } catch { Write-Warning "Report diagnostics: $_" }
    foreach ($name in @('AppIDSvc','AppID')) {
        try { & (Join-Path $env:SystemRoot 'System32\sc.exe') query $name | Write-Host }
        catch { Write-Warning "Service diagnostics ($name): $_" }
    }
    try {
        $task = Get-ScheduledTask -TaskPath '\Microsoft\Windows\AppID\' -TaskName 'PolicyConverter' -ErrorAction SilentlyContinue
        if ($task) {
            $taskInfo = $task | Get-ScheduledTaskInfo
            Write-Host "PolicyConverter state=$($task.State) lastRun=$($taskInfo.LastRunTime) lastResult=$($taskInfo.LastTaskResult)"
        } else { Write-Host 'No built-in AppID PolicyConverter task was found.' }
        $filter = @{LogName='Microsoft-Windows-TaskScheduler/Operational';Id=@(100,101,102,103,106,140,200,201,202,203);StartTime=$started}
        Get-WinEvent -FilterHashtable $filter -MaxEvents 150 -ErrorAction SilentlyContinue |
            Where-Object { $_.Message -match 'AppID\\PolicyConverter' } | Select-Object -First 10 | ForEach-Object {
                $message = $_.Message -replace '\s+', ' '
                Write-Host "PolicyConverter event=$($_.Id) $message"
            }
    } catch { Write-Warning "PolicyConverter diagnostics: $_" }
    foreach ($scope in @('Local','Effective')) {
        try {
            $xml = if ($scope -eq 'Local') { Get-AppLockerPolicy -Local -Xml } else { Get-AppLockerPolicy -Effective -Xml }
            $rules = ([xml]$xml).SelectNodes('/AppLockerPolicy/RuleCollection')
            if ($rules.Count -eq 0) { Write-Host "$scope has no rule collections." }
            foreach ($collection in $rules) {
                $selected = @($collection.ChildNodes | Where-Object { $_.UserOrGroupSid -eq $studentSid })
                $synthetic = @($selected | Where-Object { $_.OuterXml.Contains($appDir) })
                Write-Host "$scope $($collection.Type) enforcement=$($collection.EnforcementMode) rules=$($collection.ChildNodes.Count) studentRules=$($selected.Count) syntheticPathRules=$($synthetic.Count)"
                foreach ($rule in $synthetic) {
                    Write-Host "Synthetic rule $($rule.Id) action=$($rule.Action) studentSid=$($rule.UserOrGroupSid)"
                }
            }
        } catch { Write-Warning "Rule diagnostics ($scope): $_" }
    }
    try {
        $simulated = Get-AppLockerPolicy -Effective | Test-AppLockerPolicy -Path @($alpha,$beta) -User "$env:COMPUTERNAME\$student"
        foreach ($decision in $simulated) {
            $file = if ($decision.FilePath) { $decision.FilePath } else { $decision.Path }
            Write-Host "Test-AppLockerPolicy $([IO.Path]::GetFileName($file)) decision=$($decision.PolicyDecision)"
        }
    } catch { Write-Warning "Effective-policy simulation: $_" }
    try {
        $srp = 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\SrpV2\Exe'
        $value = Get-ItemProperty -LiteralPath $srp -Name EnforcementMode -ErrorAction SilentlyContinue
        $children = @(Get-ChildItem -LiteralPath $srp -ErrorAction SilentlyContinue)
        Write-Host "SrpV2 EXE EnforcementMode=$($value.EnforcementMode) ruleKeys=$($children.Count)"
    } catch { Write-Warning "Registry diagnostics: $_" }
    foreach ($channel in @('EXE and DLL','MSI and Script')) {
        try {
            $ids = if ($channel -eq 'EXE and DLL') { @(8000,8001,8002,8003,8004) } else { @(8000,8001) }
            $filter = @{LogName="Microsoft-Windows-AppLocker/$channel";Id=$ids;StartTime=$started}
            $events = @(Get-WinEvent -FilterHashtable $filter -MaxEvents 70 -ErrorAction SilentlyContinue)
            $relevant = @($events | Where-Object {
                $_.Id -in @(8000,8001) -or $_.Message -match 'DFQA (Alpha|Beta)\.exe' -or
                    ($_.Id -in @(8003,8004) -and $_.Message -match '(?i)\\(Edge|EdgeWebView|Google\\Chrome)\\|msedge|edgewebview|chrome')
            } | Select-Object -First 25)
            if ($relevant.Count -eq 0) { Write-Host "No relevant AppLocker events in $channel." }
            foreach ($event in $relevant) {
                $message = $event.Message -replace '\s+', ' '
                if ($message.Length -gt 500) { $message = $message.Substring(0,500) }
                Write-Host "$channel $($event.TimeCreated.ToString('o')) event=$($event.Id) $message"
                if ($event.Id -in @(8003,8004)) {
                    foreach ($field in ([xml]$event.ToXml()).Event.EventData.Data) {
                        if ($field.Name -match '^(TargetUser|FilePath|Path|RuleId|RuleName)$') {
                            Write-Host "  $($field.Name)=$($field.InnerText)"
                        }
                    }
                }
            }
        } catch { Write-Warning "Event diagnostics ($channel): $_" }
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
function Start-StudentProbe([string]$program) {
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
    @{process=(Start-Student $probeScript -ScriptFile); diagnostics=$diagnostics}
}
function Wait-StudentProbe($probe) {
    $child = $probe.process
    try {
        if (-not $child.WaitForExit(75000)) {
            try { $child.Kill() } catch { Write-Warning "Probe cleanup: $_" }
            throw 'The real standard-user probe timed out.'
        }
        if ($child.ExitCode -ne 0) {
            $details = if (Test-Path -LiteralPath $probe.diagnostics) { Get-Content -LiteralPath $probe.diagnostics -Raw }
            throw ("The standard-user probe failed ({0}). {1}" -f $child.ExitCode,$details)
        }
    } finally {
        $child.Dispose()
    }
}
function Invoke-Student([string]$program) {
    Wait-StudentProbe (Start-StudentProbe $program)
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
    administrator=([Security.Principal.WindowsPrincipal]::new([Security.Principal.WindowsIdentity]::GetCurrent())).IsInRole(
        [Security.Principal.WindowsBuiltInRole]::Administrator)
    alpha=(Run-App '__ALPHA__')
    beta=(Run-App '__BETA__')
    groups=((& "$env:SystemRoot\System32\whoami.exe" /groups /fo csv) -join [Environment]::NewLine)
} | ConvertTo-Json -Compress | Set-Content -LiteralPath '__LOG__' -Encoding ASCII
'@
    $code = $code.Replace('__ALPHA__', $alpha).Replace('__BETA__', $beta).Replace('__LOG__', $probeLog)
    if ($Admin) { & ([scriptblock]::Create($code)) } else { Invoke-Student $code }
    $actual = Get-Content -LiteralPath $probeLog -Raw | ConvertFrom-Json
    $expectedSid = if ($Admin) { [Security.Principal.WindowsIdentity]::GetCurrent().User.Value } else { $studentSid }
    if ($actual.sid -ne $expectedSid -or $actual.administrator -ne $Admin.IsPresent -or
        $actual.alpha -ne $alphaResult -or $actual.beta -ne $betaResult) {
        Write-Host "Probe token administrator=$($actual.administrator). Effective groups:"
        Write-Host $actual.groups
    }
    Assert ($actual.sid -eq $expectedSid -and $actual.administrator -eq $Admin.IsPresent -and
        $actual.alpha -eq $alphaResult -and $actual.beta -eq $betaResult) (
        "Native app results for SID $($actual.sid) were $($actual.alpha), $($actual.beta). Expected $alphaResult, $betaResult.")
}
function Invoke-Browser([string]$browser, [string]$hostname, [bool]$blocked, [switch]$SiteOrigin) {
    Write-Host "$browser browser probe for $hostname (blocked=$blocked)."
    $exe = $browsers[$browser]
    $stem = Join-Path $studentOutput ([Guid]::NewGuid().ToString('N'))
    $nonce = [Guid]::NewGuid().ToString('N')
    $origin = if ($SiteOrigin) { 'https://127.0.0.1:18499' } else { 'http://' + $hostname + ':18500' }
    $url = $origin + '/?probe=' + $nonce
    $code = @'
$ErrorActionPreference = 'Stop'
$launch = @{
    FilePath = '__EXE__'
    ArgumentList = @('--headless=new','--disable-gpu','--no-first-run','--no-default-browser-check',
        '--disable-background-networking','--disable-component-update','--disable-sync','--no-proxy-server',
        '--host-resolver-rules="MAP learn.qa.test 127.0.0.1, MAP games.qa.test 127.0.0.1"',
        '--remote-debugging-address=127.0.0.1','--remote-debugging-port=0','--user-data-dir="__STEM__"','about:blank')
    WindowStyle = 'Hidden'; PassThru = $true
    RedirectStandardOutput = '__STEM__.html'; RedirectStandardError = '__STEM__.err'
}
$browser = Start-Process @launch
$null = $browser.Handle
[Security.Principal.WindowsIdentity]::GetCurrent().User.Value | Set-Content -LiteralPath '__STEM__.status' -Encoding ASCII
$deadline = [DateTime]::UtcNow.AddSeconds(55)
try {
    while (-not $browser.HasExited -and [DateTime]::UtcNow -lt $deadline -and -not (Test-Path -LiteralPath '__STEM__.stop')) {
        Start-Sleep -Milliseconds 250
    }
    if ($browser.HasExited) {
        $browser.ExitCode | Set-Content -LiteralPath '__STEM__.exit' -Encoding ASCII
    }
} finally {
    if (-not $browser.HasExited) { $browser.Kill(); $null = $browser.WaitForExit(5000) }
    $browser.Dispose()
}
'@
    $probe = Start-StudentProbe ($code.Replace('__EXE__', $exe).Replace('__STEM__', $stem))
    try {
        Wait-Until "$browser DevTools startup" 24 {
            if ($probe.process.HasExited -or (Test-Path -LiteralPath "$stem.exit")) {
                throw 'The student browser exited before opening DevTools.'
            }
            (Test-Path -LiteralPath "$stem\DevToolsActivePort") -and (Test-Path -LiteralPath "$stem.status")
        }
        Assert ((Get-Content -LiteralPath "$stem.status").Trim() -eq $studentSid) 'The browser probe ran under the wrong SID.'
        $request = ConvertTo-Json -Compress -InputObject @{
            portFile="$stem\DevToolsActivePort"; url=$url; marker="DataForge-QA:$hostname/$nonce"; blocked=$blocked
        }
        $launch = @{
            FilePath=$node; ArgumentList=@('--experimental-websocket', ('"' + $cdpScript + '"'), ('"' + "$stem.json" + '"'))
            WindowStyle='Hidden'; PassThru=$true
            RedirectStandardOutput="$stem.cdp.out"; RedirectStandardError="$stem.cdp.err"
        }
        [IO.File]::WriteAllText("$stem.json", $request)
        $driver = Start-Process @launch
        try {
            $null = $driver.Handle
            if (-not $driver.WaitForExit(26000)) { $driver.Kill(); throw 'DevTools driver timed out.' }
            Get-Content -LiteralPath "$stem.cdp.out" | Write-Host
            if ($driver.ExitCode -ne 0) { throw (Get-Content -LiteralPath "$stem.cdp.err" -Raw) }
        } finally { $driver.Dispose() }
    } catch {
        foreach ($suffix in @('exit','err')) {
            if (Test-Path -LiteralPath "$stem.$suffix") {
                $content = [string](Get-Content -LiteralPath "$stem.$suffix" -Raw)
                Write-Host "$browser $suffix output: $($content.Substring(0,[Math]::Min($content.Length,1500)))"
            }
        }
        throw
    } finally {
        try {
            New-Item -ItemType File -Path "$stem.stop" -Force | Out-Null
            Wait-StudentProbe $probe
        } catch { Write-Warning "Browser child cleanup: $_" }
    }
    Write-Host "$browser checked $hostname successfully (blocked=$blocked)."
}
function Test-Browsers([bool]$gamesBlocked) {
    $failures = @()
    foreach ($browser in @('Edge','Chrome')) {
        foreach ($hostname in @('learn.qa.test','games.qa.test')) {
            try { Invoke-Browser $browser $hostname ($hostname -eq 'games.qa.test' -and $gamesBlocked) }
            catch { $failures += "$_"; Write-Host "Browser probe failed: $_" }
        }
    }
    Assert ($failures.Count -eq 0) ('Browser checks failed. ' + ($failures -join ' | '))
}
function Test-BrowserPhase([string]$phase, [bool]$gamesBlocked) {
    try { Test-Browsers $gamesBlocked }
    catch {
        $script:acceptanceFailures += "$phase browser checks: $_"
        Write-Host "Independent browser check failed during $($phase): $_"
        Show-AppLockerDiagnostics "$phase after browser failures"
    }
}
function Test-RequiredSite {
    foreach ($browser in @('Edge','Chrome')) {
        try { Invoke-Browser $browser '127.0.0.1' $false -SiteOrigin }
        catch {
            $script:acceptanceFailures += "Classroom HTTPS origin in $($browser): $_"
            Write-Host "Classroom HTTPS origin check failed in $($browser): $_"
        }
    }
}
function Test-RestoredApps([string]$phase) {
    try { Invoke-Apps 37 41; return $true }
    catch {
        $script:acceptanceFailures += "$phase native app recovery: $_"
        Write-Host "The apps were still restricted after $($phase): $_"
        Show-AppLockerDiagnostics "$phase after initial recovery failure"
        return $false
    }
}
function Check-DelayedRestoration([string]$phase) {
    Start-Sleep -Seconds 8
    try { Invoke-Apps 37 41; Write-Host "App access eventually returned after $phase." }
    catch { Write-Host "App access remained restricted after $($phase): $_" }
    Show-AppLockerDiagnostics "$phase delayed observation"
}
function Test-Restrictions([string]$phase, [string]$revision, [int]$alphaExitCode, [int]$betaExitCode) {
    $failures = @()
    try { Wait-Report $revision @('APPLIED') @('CONFIGURED') }
    catch { $failures += "$_"; Write-Host "Report check failed: $_" }
    Show-AppLockerDiagnostics "$phase before native probes"
    try { Invoke-Apps $alphaExitCode $betaExitCode }
    catch {
        $failures += "$_"
        Write-Host "Student app check failed: $_"
        Show-AppLockerDiagnostics "$phase after native probe failure"
    }
    try { Invoke-Apps 37 41 -Admin }
    catch { $failures += "$_"; Write-Host "Administrator app check failed: $_" }
    Test-BrowserPhase $phase $true
    Assert ($failures.Count -eq 0) ("$phase failed. " + ($failures -join ' | '))
}

$cdpSource = @'
const fs = require("node:fs");
const config = JSON.parse(fs.readFileSync(process.argv[2], "utf8"));
const wait = ms => new Promise(resolve => setTimeout(resolve, ms));
const blockedCode = "ERR_BLOCKED_BY_ADMINISTRATOR";
const deadline = setTimeout(() => {
  console.error("DevTools did not obtain a browser navigation result.");
  process.exit(1);
}, 22000);

async function browserPage() {
  const [port] = fs.readFileSync(config.portFile, "utf8").split(/\r?\n/);
  if (!/^[0-9]{1,5}$/.test(port) || Number(port) < 1 || Number(port) > 65535) {
    throw new Error("The local browser supplied an invalid DevTools port.");
  }
  const response = await fetch("http://127.0.0.1:" + port + "/json/list", {
    signal: AbortSignal.timeout(4000), redirect: "error",
  });
  if (!response.ok) throw new Error("DevTools target list returned " + response.status);
  const targets = await response.json();
  const target = targets.find(candidate => candidate.type === "page" && candidate.url === "about:blank");
  if (!target) throw new Error("The freshly launched browser supplied no test tab.");
  const debuggerUrl = new URL(target.webSocketDebuggerUrl);
  if (debuggerUrl.protocol !== "ws:" || debuggerUrl.hostname !== "127.0.0.1" || debuggerUrl.port !== port) {
    throw new Error("The browser supplied a non-loopback DevTools address.");
  }
  const ws = new WebSocket(debuggerUrl);
  await new Promise((resolve, reject) => {
    ws.addEventListener("open", resolve, {once:true});
    ws.addEventListener("error", () => reject(new Error("Opening the browser debugger failed.")), {once:true});
  });
  return ws;
}

async function verify() {
  const ws = await browserPage();
  let sequence = 0;
  let exactRequest;
  let navigationError;
  const pending = new Map();
  ws.addEventListener("message", event => {
    const reply = JSON.parse(event.data);
    if (reply.id) {
      const call = pending.get(reply.id);
      pending.delete(reply.id);
      if (call) {
        if (reply.error) call.reject(new Error(reply.error.message));
        else call.resolve(reply.result);
      }
    } else if (reply.method === "Network.requestWillBeSent" && reply.params.type === "Document" &&
               reply.params.request.url === config.url) {
      exactRequest = reply.params.requestId;
    } else if (reply.method === "Network.loadingFailed" && reply.params.requestId === exactRequest) {
      navigationError = reply.params.errorText;
    }
  });
  ws.addEventListener("close", () => {
    for (const call of pending.values()) call.reject(new Error("The browser debugger disconnected."));
  });
  const call = (method, params = {}) => new Promise((resolve, reject) => {
    const id = ++sequence;
    pending.set(id, {resolve, reject});
    ws.send(JSON.stringify({id, method, params}));
  });
  try {
    await call("Network.enable");
    const navigation = await call("Page.navigate", {url: config.url});
    if (navigation.errorText) navigationError = navigation.errorText;
    for (let attempt = 0; attempt < 35; attempt++) {
      if (navigationError) {
        if (config.blocked && navigationError.includes(blockedCode)) {
          console.log("DevTools navigation confirmed " + blockedCode + " for " + config.url);
          return;
        }
        throw new Error("Unexpected browser navigation error: " + navigationError);
      }
      try {
        const evaluation = await call("Runtime.evaluate", {
          expression: "({url: location.href, text: document.body?.innerText || ''})", returnByValue: true,
        });
        const page = evaluation.result.value;
        if (page && page.url === config.url && page.text.includes(config.marker)) {
          if (config.blocked) throw new Error("The browser loaded the blocked fixture page.");
          console.log("Browser rendered the expected fixture page for " + config.url);
          return;
        }
      } catch (error) {
        if (!/execution context was destroyed|cannot find context/i.test(error.message)) throw error;
      }
      await wait(400);
    }
    throw new Error("The page furnished neither the expected DOM nonce nor a policy rejection.");
  } finally { ws.close(); }
}

verify().catch(error => {
  console.error(error.message);
  process.exitCode = 1;
}).finally(() => clearTimeout(deadline));
'@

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
    $node = (Get-Command node.exe).Source
    & $node --experimental-websocket -e "if (typeof WebSocket !== 'function') process.exit(1)"
    Assert ($LASTEXITCODE -eq 0) 'A GitHub runner Node.js version with a native WebSocket client is required.'
    $cdpScript = Join-Path $appDir 'browser-cdp.cjs'
    [IO.File]::WriteAllText($cdpScript, $cdpSource)
    $programFilesX86 = [Environment]::GetFolderPath('ProgramFilesX86')
    foreach ($browser in @('Edge','Chrome')) {
        $relative = if ($browser -eq 'Edge') { 'Microsoft\Edge\Application\msedge.exe' } else { 'Google\Chrome\Application\chrome.exe' }
        $browsers[$browser] = @(@($env:ProgramFiles,$programFilesX86) | ForEach-Object { Join-Path $_ $relative } |
            Where-Object { Test-Path $_ } | Select-Object -First 1)[0]
        Assert ($browsers[$browser]) "The GitHub runner lacks a real machine-installed $browser."
    }
    Write-Host 'Checking the default unrestricted state under the real standard user.'
    Invoke-Apps 37 41
    Test-BrowserPhase 'Default' $false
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
    Test-Restrictions 'BLOCK' $block -1260 41

    Write-Host 'Applying an allow list and restarting both services without losing binding or policy.'
    $allow = Set-Desired 'ALLOW' @($alphaId) 'ALLOW' @('learn.qa.test')
    Test-Restrictions 'ALLOW' $allow 37 -1260
    Test-RequiredSite
    $beforeRestart = (Read-Fixture 'heartbeat.json').time
    Restart-Service -Name $services
    Wait-Until 'the authenticated device after service restart' 55 { (Read-Fixture 'heartbeat.json').time -gt $beforeRestart }
    Invoke-Apps 37 -1260
    Test-BrowserPhase 'Service restart' $true

    if (@($script:acceptanceFailures | Where-Object { $_ -like 'ALLOW browser checks:*' }).Count -gt 0) {
        Write-Host 'Isolating the browser allow list with software restrictions disabled.'
        $webOnly = Set-Desired 'OFF' @() 'ALLOW' @('learn.qa.test')
        Wait-Report $webOnly @('APPLIED','UNMANAGED') @('CONFIGURED')
        Invoke-Apps 37 41
        Test-BrowserPhase 'Web-only allow list' $true
    }

    Write-Host 'Withdrawing the remote policy and verifying restored application and browser access.'
    $off = Set-Desired 'OFF' @() 'OFF' @()
    try {
        Wait-Report $off @('APPLIED','UNMANAGED') @('APPLIED','UNMANAGED')
        Show-AppLockerDiagnostics 'Remote withdrawal reported'
    } catch {
        $script:acceptanceFailures += "Remote withdrawal report: $_"
        Write-Host "Remote withdrawal report failed: $_"
        Show-AppLockerDiagnostics 'Remote withdrawal report failure'
    }
    $withdrawn = Test-RestoredApps 'Remote withdrawal'
    Test-BrowserPhase 'Remote withdrawal' $false
    if (-not $withdrawn) { Check-DelayedRestoration 'Remote withdrawal' }

    Write-Host 'Recovering locally while the HTTPS fixture is stopped.'
    $block = Set-Desired 'BLOCK' @($alphaId) 'BLOCK' @('games.qa.test')
    Wait-Report $block @('APPLIED') @('CONFIGURED')
    Invoke-Apps -1260 41
    $offlineRestored = $false
    Stop-Fixture
    try {
        Wait-Until 'local recovery while the site is offline' 120 {
            try { Invoke-Adapter 'Recover'; $true }
            catch { Write-Warning $_; $false }
        }
        Show-AppLockerDiagnostics 'Offline recovery reported'
        $offlineRestored = Test-RestoredApps 'Offline recovery'
        if (-not $offlineRestored) { Check-DelayedRestoration 'Offline recovery' }
    } catch {
        $script:acceptanceFailures += "Offline recovery: $_"
        Write-Host "Offline recovery failed: $_"
        Show-AppLockerDiagnostics 'Offline recovery command failure'
    } finally {
        Start-Fixture
    }
    try { Wait-Report $block @('UNMANAGED') @('UNMANAGED') }
    catch {
        $script:acceptanceFailures += "Offline recovery report: $_"
        Write-Host "Offline recovery report failed: $_"
        Show-AppLockerDiagnostics 'Offline recovery report failure'
    }
    Test-BrowserPhase 'Offline recovery' $false

    Write-Host 'Uninstalling with the policy applied and the original student hive loaded.'
    Invoke-Adapter 'Authorize'
    Wait-Report $block @('APPLIED') @('CONFIGURED')
    Invoke-Apps -1260 41
    try { Invoke-Installer '/x' '{112C1F83-9387-4BD0-B972-5A28D45F3976}' 'uninstall-11' }
    catch {
        Show-AppLockerDiagnostics 'Uninstall failure'
        $null = Test-RestoredApps 'Failed uninstall'
        Test-BrowserPhase 'Failed uninstall' $false
        throw
    }
    Assert (-not (Get-Service -Name $services -ErrorAction SilentlyContinue) -and
        -not (Test-Path $productKey) -and -not (Test-Path -LiteralPath (Join-Path $install 'Station.exe'))) (
        'The uninstall did not remove the services, identity and client.')
    $uninstallRestored = Test-RestoredApps 'Uninstall'
    Test-BrowserPhase 'Uninstall' $false
    if (-not $uninstallRestored) { Check-DelayedRestoration 'Uninstall' }
    $complete = $true
    Assert ($script:acceptanceFailures.Count -eq 0) ($script:acceptanceFailures -join ' | ')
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
