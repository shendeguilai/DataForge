[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidateSet('Read', 'Hashes', 'Verify', 'Replace', 'Refresh')][string]$Operation,
    [Parameter(Mandatory)][string]$Request,
    [Parameter(Mandatory)][string]$Response
)

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$env:PSModulePath = Join-Path $PSHOME 'Modules'

function Read-XmlText([string]$text) {
    $settings = New-Object System.Xml.XmlReaderSettings
    $settings.DtdProcessing = [System.Xml.DtdProcessing]::Prohibit
    $settings.XmlResolver = $null
    $settings.IgnoreWhitespace = $true
    $settings.IgnoreComments = $true
    $settings.MaxCharactersInDocument = 8388608
    $inputText = New-Object System.IO.StringReader($text)
    $reader = [System.Xml.XmlReader]::Create($inputText, $settings)
    try {
        $document = New-Object System.Xml.XmlDocument
        $document.XmlResolver = $null
        $document.Load($reader)
        return ,$document
    } finally {
        $reader.Dispose()
        $inputText.Dispose()
    }
}

function Policy-Token([System.Xml.XmlElement]$node) {
    $attributes = @($node.Attributes | ForEach-Object { $_.OuterXml } | Sort-Object -CaseSensitive)
    $children = @($node.ChildNodes | Where-Object {
        $_.NodeType -eq [System.Xml.XmlNodeType]::Element -and
        ($_.Name -ne 'RuleCollection' -or $_.HasChildNodes -or
            ($_.HasAttribute('EnforcementMode') -and $_.GetAttribute('EnforcementMode') -ne 'NotConfigured') -or
            @($_.Attributes | Where-Object { $_.Name -notin @('Type', 'EnforcementMode') }).Count -gt 0)
    } | ForEach-Object { Policy-Token $_ } | Sort-Object -CaseSensitive)
    return '<' + $node.Name + ' ' + ($attributes -join ' ') + '>' + ($children -join '') + '</' + $node.Name + '>'
}

function Get-ExternalManagement {
    # Domain GPO rules merge additively. The AppLocker cmdlets cannot see CSP policies.
    try {
        if ((Get-CimInstance -ClassName Win32_ComputerSystem -Property PartOfDomain -OperationTimeoutSec 5).PartOfDomain) {
            return $true
        }
        $mdm = Join-Path ([Environment]::SystemDirectory) 'AppLocker\MDM'
        if ((Test-Path -LiteralPath $mdm) -and @(Get-ChildItem -LiteralPath $mdm -Recurse -File -Force).Count -gt 0) {
            return $true
        }
        $enrollments = 'HKLM:\SOFTWARE\Microsoft\Enrollments'
        if (Test-Path -LiteralPath $enrollments) {
            foreach ($enrollment in (Get-ChildItem -LiteralPath $enrollments)) {
                $values = Get-ItemProperty -LiteralPath $enrollment.PSPath
                if ($values.EnrollmentState -eq 1 -and $values.ProviderID -eq 'MS DM Server') { return $true }
            }
        }
        return $false
    } catch {
        return $true
    }
}

function Test-CompatibleVersion {
    $version = Get-ItemProperty -LiteralPath 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion'
    $build = [int]$version.CurrentBuildNumber
    $revision = [int]$version.UBR
    if ($version.InstallationType -ne 'Client') { return $build -ge 14393 }
    if ($build -ge 22622) { return $true }
    if ($build -eq 22621) { return $revision -ge 608 }
    if ($build -eq 22000) { return $revision -ge 1165 }
    if ($build -ge 19041 -and $build -le 19045) { return $revision -ge 2193 }
    return $build -ge 14393 -and $version.EditionID -match '^(Enterprise|Education|IoTEnterprise)'
}

function Add-ResponseNode([System.Xml.XmlDocument]$document, [string]$name, [System.Xml.XmlNode]$content) {
    $wrapper = $document.CreateElement($name)
    [void]$document.DocumentElement.AppendChild($wrapper)
    [void]$wrapper.AppendChild($document.ImportNode($content, $true))
}

function User-Name([string]$sid) {
    $id = New-Object System.Security.Principal.SecurityIdentifier($sid)
    return $id.Translate([System.Security.Principal.NTAccount]).Value
}

function Test-Matches([string]$file, [string[]]$paths, [string]$user, [bool]$allowed) {
    if ($paths.Count -eq 0) { return $true }
    $decisions = @(Test-AppLockerPolicy -XmlPolicy $file -Path $paths -User $user)
    if ($decisions.Count -ne $paths.Count) { return $false }
    foreach ($decision in $decisions) {
        if ($allowed -and [string]$decision.PolicyDecision -notin @('Allowed', 'AllowedByDefault')) { return $false }
        if ((-not $allowed) -and [string]$decision.PolicyDecision -ne 'Denied') { return $false }
    }
    return $true
}

function Get-RuntimePolicyEvent([DateTime]$started) {
    # Event 8001 confirms AppID converted and applied the requested policy. Event 8000 reports conversion failure.
    $channels = @('Microsoft-Windows-AppLocker/EXE and DLL', 'Microsoft-Windows-AppLocker/MSI and Script')
    $events = foreach ($channel in $channels) {
        Get-WinEvent -FilterHashtable @{ LogName = $channel; Id = 8000, 8001; StartTime = $started } -MaxEvents 10 -ErrorAction SilentlyContinue
    }
    $latest = $events | Sort-Object TimeCreated -Descending | Select-Object -First 1
    if ($latest.Id -eq 8000) { return 'rejected' }
    if ($latest.Id -eq 8001) { return 'loaded' }
    return 'waiting'
}

function Update-ComputerPolicy {
    $gpupdate = Join-Path ([Environment]::SystemDirectory) 'gpupdate.exe'
    & $gpupdate /target:computer /force /wait:12 | Out-Null
    return $LASTEXITCODE -eq 0
}

function Get-PolicyRuleIds([System.Xml.XmlElement]$policy, [string]$kind) {
    if ($null -eq $policy) { return }
    foreach ($rule in $policy.SelectNodes("RuleCollection[@Type='$kind']/*[@Id]")) {
        ([Guid]$rule.GetAttribute('Id')).ToString('D')
    }
}

function Test-PublishedRules([System.Xml.XmlElement]$expected, [System.Xml.XmlElement]$displaced) {
    foreach ($kind in @('Exe', 'Appx')) {
        $wanted = @(Get-PolicyRuleIds $expected $kind)
        $removed = @(Get-PolicyRuleIds $displaced $kind | Where-Object { $_ -notin $wanted })
        if ($wanted.Count -eq 0 -and $removed.Count -eq 0) { continue }
        $path = 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\SrpV2\' + $kind
        $published = @()
        if (Test-Path -LiteralPath $path) {
            $published = @(Get-ChildItem -LiteralPath $path | ForEach-Object {
                $id = [Guid]::Empty
                if ([Guid]::TryParse($_.PSChildName, [ref]$id)) { $id.ToString('D') }
            })
        }
        if (@($wanted | Where-Object { $_ -notin $published }).Count -gt 0 -or
            @($removed | Where-Object { $_ -in $published }).Count -gt 0) { return $false }
    }
    return $true
}

$inputXml = Read-XmlText ([IO.File]::ReadAllText($Request))
$moduleFile = Join-Path $PSHOME 'Modules\AppLocker\AppLocker.psd1'
$supported = (Test-Path -LiteralPath $moduleFile -PathType Leaf) -and (Test-CompatibleVersion)
if ($supported) { Import-Module -Name $moduleFile }
if (-not $supported -and $Operation -ne 'Read') { throw 'AppLocker is unavailable.' }

switch ($Operation) {
    'Read' {
        $result = Read-XmlText '<AppLockerSnapshot supported="false" identityRunning="false" externalManagement="false"/>'
        if ($supported) {
            $result.DocumentElement.SetAttribute('supported', 'true')
            if ((Get-Service -Name AppIDSvc -ErrorAction SilentlyContinue).Status -eq 'Running') {
                $result.DocumentElement.SetAttribute('identityRunning', 'true')
            }
            if (Get-ExternalManagement) { $result.DocumentElement.SetAttribute('externalManagement', 'true') }
            $local = Read-XmlText (Get-AppLockerPolicy -Local -Xml)
            $effective = Read-XmlText (Get-AppLockerPolicy -Effective -Xml)
            Add-ResponseNode $result 'Local' $local.DocumentElement
            Add-ResponseNode $result 'Effective' $effective.DocumentElement
        }
    }
    'Hashes' {
        $paths = @($inputXml.SelectNodes('/Paths/Path') | ForEach-Object { $_.InnerText })
        if ($paths.Count -lt 1 -or $paths.Count -gt 256) { throw 'Unexpected number of executable files.' }
        $information = @(Get-AppLockerFileInformation -Path $paths)
        if ($information.Count -eq 0) { throw 'No AppLocker file information.' }
        $generated = Read-XmlText ($information | New-AppLockerPolicy -RuleType Hash -User (User-Name 'S-1-1-0') -Xml)
        $result = Read-XmlText '<Hashes/>'
        foreach ($condition in $generated.SelectNodes('/AppLockerPolicy/RuleCollection[@Type="Exe"]/FileHashRule/Conditions/FileHashCondition')) {
            [void]$result.DocumentElement.AppendChild($result.ImportNode($condition, $true))
        }
    }
    'Verify' {
        $result = Read-XmlText '<Result ok="false"/>'
        $temporary = $Request + '.verification.xml'
        try {
            $inputXml.SelectSingleNode('/Verification/Policy/AppLockerPolicy').WriteTo(
                ($writer = [System.Xml.XmlWriter]::Create($temporary)))
            $writer.Dispose()
            $allowed = @($inputXml.SelectNodes('/Verification/Allowed/Path') | ForEach-Object { $_.InnerText } | Select-Object -Unique)
            $denied = @($inputXml.SelectNodes('/Verification/Denied/Path') | ForEach-Object { $_.InnerText } | Select-Object -Unique)
            $maintenance = $inputXml.DocumentElement.GetAttribute('maintenanceProbe')
            if ($maintenance -and (Test-Matches $temporary $allowed (User-Name $inputXml.DocumentElement.GetAttribute('sid')) $true) -and
                (Test-Matches $temporary $denied (User-Name $inputXml.DocumentElement.GetAttribute('sid')) $false) -and
                (Test-Matches $temporary @($maintenance) (User-Name 'S-1-5-18') $true)) {
                $result.DocumentElement.SetAttribute('ok', 'true')
            }
        } finally {
            if ($null -ne $writer) { $writer.Dispose() }
            [IO.File]::Delete($temporary)
        }
    }
    'Replace' {
        $result = Read-XmlText '<Result ok="false"/>'
        $expected = Policy-Token ($inputXml.SelectSingleNode('/Replacement/Expected/AppLockerPolicy'))
        $activation = $inputXml.DocumentElement.GetAttribute('activation') -eq 'true'
        if (-not $activation -or ((-not (Get-ExternalManagement)) -and (Get-Service -Name AppIDSvc).Status -eq 'Running')) {
            $local = Read-XmlText (Get-AppLockerPolicy -Local -Xml)
            $effective = if ($activation) { Read-XmlText (Get-AppLockerPolicy -Effective -Xml) }
            if ((Policy-Token $local.DocumentElement) -ceq $expected -and
                (-not $activation -or (Policy-Token $effective.DocumentElement) -ceq $expected)) {
                $temporary = $Request + '.replacement.xml'
                try {
                    $next = $inputXml.SelectSingleNode('/Replacement/Next/AppLockerPolicy')
                    [IO.File]::WriteAllText($temporary, $next.OuterXml, (New-Object System.Text.UTF8Encoding($false)))
                    Set-AppLockerPolicy -XmlPolicy $temporary -Confirm:$false
                    $result.DocumentElement.SetAttribute('ok', 'true')
                } finally { [IO.File]::Delete($temporary) }
            }
        }
    }
    'Refresh' {
        $result = Read-XmlText '<Result runtime="waiting"/>'
        $policy = $inputXml.SelectSingleNode('/Refresh/Expected/AppLockerPolicy')
        $displaced = $inputXml.SelectSingleNode('/Refresh/Displaced/AppLockerPolicy')
        $expected = Policy-Token $policy
        $activation = $inputXml.DocumentElement.GetAttribute('activation') -eq 'true'
        $local = Read-XmlText (Get-AppLockerPolicy -Local -Xml)
        if ((Policy-Token $local.DocumentElement) -ceq $expected -and
            (-not $activation -or -not (Get-ExternalManagement)) -and (Get-Service -Name AppIDSvc).Status -eq 'Running') {
            $started = [System.Xml.XmlConvert]::ToDateTime($inputXml.DocumentElement.GetAttribute('since'), [System.Xml.XmlDateTimeSerializationMode]::Local)
            if (Update-ComputerPolicy) {
                $deadline = [DateTime]::Now.AddSeconds(7)
                do {
                    $runtime = Get-RuntimePolicyEvent $started
                    if ($runtime -eq 'rejected' -or ($runtime -eq 'loaded' -and (Test-PublishedRules $policy $displaced))) { break }
                    $runtime = 'waiting'
                    Start-Sleep -Milliseconds 400
                } while ([DateTime]::Now -lt $deadline)
                $effective = Read-XmlText (Get-AppLockerPolicy -Effective -Xml)
                if (-not $activation -or $runtime -eq 'rejected' -or (Policy-Token $effective.DocumentElement) -ceq $expected) {
                    $result.DocumentElement.SetAttribute('runtime', $runtime)
                }
            }
        }
    }
}

$result.Save($Response)
