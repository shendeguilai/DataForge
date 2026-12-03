$ErrorActionPreference = 'Stop'
$root = (Resolve-Path (Join-Path $PSScriptRoot '..\..\..')).Path
$client = Join-Path $root 'windows\classroom'
$compiler = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
$program = Join-Path ([IO.Path]::GetTempPath()) ('DataForge-policy-test-' + [Guid]::NewGuid().ToString('N') + '.exe')

try {
    $tokens = $null
    $errors = $null
    [void][System.Management.Automation.Language.Parser]::ParseFile((Join-Path $client 'ClassroomAppLocker.ps1'), [ref]$tokens, [ref]$errors)
    if ($errors.Count) { throw ($errors | Out-String) }
    $source = (Get-ChildItem -LiteralPath $client -Filter 'PolicyEngine*.cs').FullName
    & $compiler /nologo /langversion:5 /target:exe /platform:x64 /debug:pdbonly /codepage:65001 "/out:$program" $source (Join-Path $PSScriptRoot 'PolicyEngineTests.cs')
    if ($LASTEXITCODE) { throw 'Policy engine test compilation failed.' }
    & $program
    if ($LASTEXITCODE) { throw 'Policy engine tests failed.' }
    & (Join-Path $PSScriptRoot 'test-adapter.ps1') (Join-Path $client 'ClassroomAppLocker.ps1')
} finally {
    Remove-Item -LiteralPath $program, ([IO.Path]::ChangeExtension($program, '.pdb')) -ErrorAction SilentlyContinue
}
