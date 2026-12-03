$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
if ($env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted' -or
    $env:RUNNER_OS -ne 'Windows' -or -not $env:RUNNER_TEMP) {
    throw 'Run only on a disposable GitHub-hosted Windows VM.'
}
$install = Join-Path $env:ProgramFiles 'DataForge Classroom'
$services = @('DataForgeClassroom','DataForgeClassroomPolicy')
if ((Test-Path -LiteralPath $install) -or (Get-Service -Name $services -ErrorAction SilentlyContinue)) {
    throw 'DataForge is already installed in this environment.'
}
$lab = Join-Path $env:RUNNER_TEMP ('dataforge-transport-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $lab | Out-Null
New-Item -ItemType File -Path (Join-Path $lab 'http-only.flag') | Out-Null
'{"revision":"3dd13cac-cb0e-4f95-91dd-fb71f22055a1","scanRequested":false,"policy":{"apps":{"mode":"OFF","entries":[]},"web":{"mode":"OFF","entries":[]}}}' |
    Set-Content -LiteralPath (Join-Path $lab 'desired.json') -Encoding ASCII
$python = (Get-Command python.exe).Source
$launch = @{
    FilePath = $python
    ArgumentList = @(('"' + (Join-Path $PSScriptRoot 'station_site.py') + '"'), ('"' + $lab + '"'))
    RedirectStandardOutput = Join-Path $lab 'site.out'
    RedirectStandardError = Join-Path $lab 'site.err'
    WindowStyle = 'Hidden'
    PassThru = $true
}
$fixture = Start-Process @launch
$null = $fixture.Handle

function Wait-For([string]$message, [int]$seconds, [scriptblock]$condition) {
    $deadline = [DateTime]::UtcNow.AddSeconds($seconds)
    do {
        if (& $condition) { return }
        Start-Sleep -Seconds 2
    } while ([DateTime]::UtcNow -lt $deadline)
    throw "Timed out waiting for $message."
}

function Test-Heartbeat([string]$version) {
    $path = Join-Path $lab 'heartbeat.json'
    (Test-Path -LiteralPath $path) -and ((Get-Content -Raw -LiteralPath $path | ConvertFrom-Json).version -eq $version)
}

function Start-Installer([string]$operation, [string]$msi, [string]$description) {
    $log = Join-Path $lab "$description.log"
    $installer = @{
        FilePath = Join-Path $env:WINDIR 'System32\msiexec.exe'
        ArgumentList = @($operation, ('"' + $msi + '"'), '/qn', '/norestart', '/l*v', ('"' + $log + '"'))
        WindowStyle = 'Hidden'
        PassThru = $true
    }
    $process = Start-Process @installer
    $null = $process.Handle
    if (-not $process.WaitForExit(120000)) { throw "MSI $description timed out." }
    if ($process.ExitCode -ne 0) {
        Get-Content -LiteralPath $log -Tail 55 | Write-Host
        throw "MSI $description failed ($($process.ExitCode))."
    }
}

try {
    $testSite = 'http://127.0.0.1:18500'
    Wait-For 'the loopback fixture' 20 {
        if ($fixture.HasExited) { throw (Get-Content -Raw -LiteralPath (Join-Path $lab 'site.err')) }
        try { (Invoke-WebRequest -Uri $testSite -UseBasicParsing -TimeoutSec 2).StatusCode -eq 200 }
        catch { $false }
    }
    $baseline = Join-Path $lab 'baseline.msi'
    $candidate = (Resolve-Path (Join-Path $PSScriptRoot '..\..\src\main\resources\classroom-client\DataForge-Classroom-x64.msi')).Path
    & $python -c "import pathlib, subprocess, sys; pathlib.Path(sys.argv[1]).write_bytes(subprocess.check_output(['git','show','97cc44c:src/main/resources/classroom-client/DataForge-Classroom-x64.msi']))" $baseline
    if ($LASTEXITCODE) { throw 'Could not extract the previously published MSI.' }
    Start-Installer '/i' $baseline 'baseline'
    $windowsPowerShell = Join-Path $env:WINDIR 'System32\WindowsPowerShell\v1.0\powershell.exe'
    & $windowsPowerShell -NoProfile -NonInteractive -File (Join-Path $PSScriptRoot 'ui-adapter.ps1') -Action Pair -Install $install -Site $testSite
    if ($LASTEXITCODE) { throw 'Baseline fixture pairing failed.' }
    Wait-For 'an authenticated 1.1.0 heartbeat' 65 { Test-Heartbeat '1.1.0' }
    Start-Installer '/i' $candidate 'upgrade'
    Wait-For 'an authenticated 1.1.1 heartbeat with the original credentials' 65 { Test-Heartbeat '1.1.1' }
    $app = Get-Item -LiteralPath (Join-Path $install 'Station.exe')
    if ($app.VersionInfo.FileVersion -ne '1.1.1.0') { throw 'Upgrade left the wrong executable version.' }
    $config = Get-Content -Raw -LiteralPath (Join-Path $install 'Station.exe.config')
    if ($config -notmatch 'DontEnableSystemDefaultTlsVersions=false') { throw 'Upgrade left the old TLS configuration.' }
    Write-Host 'PASS Windows MSI 1.1.0 to 1.1.1, replacement TLS configuration and binding preserved.'
    Start-Installer '/x' '{A8276164-644B-4C6A-9E6C-BBCFDD9A018F}' 'uninstall'
    if (Get-Service -Name $services -ErrorAction SilentlyContinue) { throw 'Services still exist after uninstall.' }
} finally {
    if (-not $fixture.HasExited) { $fixture.Kill(); $null = $fixture.WaitForExit(5000) }
}
