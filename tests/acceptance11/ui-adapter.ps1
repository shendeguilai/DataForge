param([ValidateSet('Pair','Authorize','Recover')][string]$Action, [string]$Student, [string]$Install,
    [string]$Site = 'https://127.0.0.1:18499')
$ErrorActionPreference = 'Stop'
if ($env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted' -or $env:RUNNER_OS -ne 'Windows') {
    throw 'This adapter only runs on the disposable GitHub-hosted Windows runner.'
}
$assembly = [Reflection.Assembly]::LoadFrom((Join-Path $Install 'Station.exe'))
function Call-FormMethod($type, $name, [object[]]$values) {
    $m = $assembly.GetType("DataForge.Classroom.$type",$true).GetMethod($name,[Reflection.BindingFlags]'Static,NonPublic')
    if (-not $m) { throw "Missing form handler $type.$name" }
    try { return $m.Invoke($null,$values) } catch { throw $_.Exception.GetBaseException() }
}
if ($Action -eq 'Pair') {
    $null=Call-FormMethod 'Station' 'Pair' @($Site,'testcode01234567')
} elseif ($Action -eq 'Authorize') {
    $sid=Call-FormMethod 'StudentAccount' 'Resolve' @($Student)
    $none=[Array]::CreateInstance($assembly.GetType('DataForge.Classroom.PortableApp',$true),0)
    $parameters = New-Object object[] 3
    $parameters[0] = $sid
    $parameters[1] = $true
    $parameters[2] = $none
    $null=Call-FormMethod 'PolicyHost' 'SaveSettings' $parameters
} else {
    $null=Call-FormMethod 'PolicyHost' 'ClearAuthorization' @($false)
}
