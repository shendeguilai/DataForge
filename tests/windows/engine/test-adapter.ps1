param([Parameter(Mandatory)][string]$AdapterPath)

$ErrorActionPreference = 'Stop'
$folder = New-Item -ItemType Directory -Path (Join-Path ([IO.Path]::GetTempPath()) ('DataForge-adapter-test-' + [Guid]::NewGuid().ToString('N')))
$beforeModulePath = $env:PSModulePath
try {
    $env:DataForgeTestAppLockerModule = Join-Path $folder.FullName 'DataForgeTestAppLocker.psm1'
    $env:DataForgeTestAppLockerPolicy = Join-Path $folder.FullName 'policy.xml'
    @'
function Get-AppLockerPolicy([switch]$Local, [switch]$Effective, [switch]$Xml) {
    [IO.File]::ReadAllText($env:DataForgeTestAppLockerPolicy)
}
function Set-AppLockerPolicy([string]$XmlPolicy, [switch]$Confirm) {
    [IO.File]::Copy($XmlPolicy, $env:DataForgeTestAppLockerPolicy, $true)
}
function Get-AppLockerFileInformation([string[]]$Path) { $Path }
function New-AppLockerPolicy {
    param([Parameter(ValueFromPipeline)][string]$Name, [string]$RuleType, [string]$User, [switch]$Xml)
    process { '<AppLockerPolicy Version="1"><RuleCollection Type="Exe"><FileHashRule><Conditions><FileHashCondition><FileHash Type="SHA256" Data="0x123"/></FileHashCondition></Conditions></FileHashRule></RuleCollection></AppLockerPolicy>' }
}
function Test-AppLockerPolicy([string]$XmlPolicy, [string[]]$Path, [string]$User) {
    if (-not (Test-Path -LiteralPath $XmlPolicy -PathType Leaf)) { throw 'Missing planned policy' }
    foreach ($file in $Path) {
        [pscustomobject]@{ PolicyDecision = if ($file -like '*blocked.exe') { 'Denied' } else { 'Allowed' } }
    }
}
'@ | Set-Content -LiteralPath $env:DataForgeTestAppLockerModule -Encoding UTF8

    $source = [IO.File]::ReadAllText($AdapterPath)
    $source = $source.Replace('$moduleFile = Join-Path $PSHOME ''Modules\AppLocker\AppLocker.psd1''', '$moduleFile = $env:DataForgeTestAppLockerModule')
    $source = $source.Replace('(Test-Path -LiteralPath $moduleFile -PathType Leaf) -and (Test-CompatibleVersion)', '$true')
    $source = $source.Replace('& $gpupdate /target:computer /force /wait:12 | Out-Null', 'return $true')
    if ($source -notmatch '\$moduleFile = \$env:DataForgeTestAppLockerModule' -or $source -match '& \$gpupdate') {
        throw 'Fakes were not connected to the AppLocker adapter'
    }
    $adapter = [scriptblock]::Create($source)
    function Get-CimInstance { [pscustomobject]@{ PartOfDomain = $false } }
    function Get-Service { [pscustomobject]@{ Status = 'Running' } }
    function Get-WinEvent {
        [CmdletBinding()]
        param($FilterHashtable, $MaxEvents)
        if ($FilterHashtable.LogName -eq 'Microsoft-Windows-AppLocker/EXE and DLL') {
            [pscustomobject]@{ Id = $script:eventId; TimeCreated = [DateTime]::Now }
        }
    }
    function Invoke-TestAdapter([string]$Operation, [string]$Xml) {
        $request = Join-Path $folder.FullName 'request.xml'
        $response = Join-Path $folder.FullName 'response.xml'
        [IO.File]::WriteAllText($request, $Xml)
        & $adapter -Operation $Operation -Request $request -Response $response
        [xml][IO.File]::ReadAllText($response)
    }

    $empty = '<AppLockerPolicy Version="1"/>'
    [IO.File]::WriteAllText($env:DataForgeTestAppLockerPolicy, $empty)
    $snapshot = Invoke-TestAdapter 'Read' '<Read/>'
    if ($snapshot.AppLockerSnapshot.supported -ne 'true' -or $snapshot.AppLockerSnapshot.identityRunning -ne 'true' -or
        $snapshot.AppLockerSnapshot.Local.AppLockerPolicy.Version -ne '1') { throw 'Unexpected read result' }
    $hashes = Invoke-TestAdapter 'Hashes' '<Paths><Path>C:\test\approved.exe</Path></Paths>'
    if ($hashes.Hashes.FileHashCondition.FileHash.Type -ne 'SHA256') { throw 'Missing expected file hash' }
    $sid = [System.Security.Principal.WindowsIdentity]::GetCurrent().User.Value
    $verify = Invoke-TestAdapter 'Verify' ('<Verification sid="' + $sid + '" maintenanceProbe="C:\test\approved.exe"><Policy>' + $empty +
        '</Policy><Allowed><Path>C:\test\approved.exe</Path></Allowed><Denied><Path>C:\test\blocked.exe</Path></Denied></Verification>')
    if ($verify.Result.ok -ne 'true') { throw 'Unexpected policy verification result' }
    $next = '<AppLockerPolicy Version="1"><RuleCollection Type="Exe" EnforcementMode="Enabled"/></AppLockerPolicy>'
    $replace = Invoke-TestAdapter 'Replace' ('<Replacement activation="false"><Expected>' + $empty + '</Expected><Next>' + $next + '</Next></Replacement>')
    if ($replace.Result.ok -ne 'true') { throw 'Expected fake replacement result' }
    $changed = Invoke-TestAdapter 'Replace' ('<Replacement activation="false"><Expected>' + $empty + '</Expected><Next>' + $empty + '</Next></Replacement>')
    if ($changed.Result.ok -ne 'false') { throw 'AppLocker adapter overwrote a concurrent edit' }
    $since = [System.Xml.XmlConvert]::ToString([DateTime]::UtcNow, [System.Xml.XmlDateTimeSerializationMode]::Utc)
    $refresh = '<Refresh activation="false" since="' + $since + '"><Expected>' + $next + '</Expected></Refresh>'
    $script:eventId = 8001
    if ((Invoke-TestAdapter 'Refresh' $refresh).Result.runtime -ne 'loaded') { throw 'Expected fake runtime confirmation' }
    $script:eventId = 8000
    if ((Invoke-TestAdapter 'Refresh' $refresh).Result.runtime -ne 'rejected') { throw 'Expected fake runtime rejection' }
    'PASS AppLocker adapter read, hashes, verification, guarded replacement and runtime refresh using a fake module'
} finally {
    Remove-Module -Name DataForgeTestAppLocker -ErrorAction SilentlyContinue
    $env:PSModulePath = $beforeModulePath
    Remove-Item Env:DataForgeTestAppLockerModule, Env:DataForgeTestAppLockerPolicy -ErrorAction SilentlyContinue
    Get-ChildItem -LiteralPath $folder.FullName -File | Remove-Item
    Remove-Item -LiteralPath $folder.FullName
}
