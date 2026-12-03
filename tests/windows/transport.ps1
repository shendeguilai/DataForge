param([string]$Config = (Join-Path $PSScriptRoot '..\..\windows\classroom\Station.exe.config'))

$ErrorActionPreference = 'Stop'
$compiler = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
$directory = Join-Path ([IO.Path]::GetTempPath()) ('dataforge-tls-' + [Guid]::NewGuid().ToString('N'))
$program = Join-Path $directory 'VerifyTransport.exe'
$sourceFile = Join-Path $directory 'VerifyTransport.cs'
$source = @'
using System;
using System.Net;

internal static class VerifyTransport {
    private static int Main() {
        CheckSwitch("Switch.System.Net.DontEnableSystemDefaultTlsVersions");
        CheckSwitch("Switch.System.Net.DontEnableSchUseStrongCrypto");
        if (ServicePointManager.SecurityProtocol != SecurityProtocolType.SystemDefault)
            throw new InvalidOperationException("HTTPS must use the negotiated Windows TLS settings.");
        Console.WriteLine("PASS standalone .NET Framework executable uses Windows TLS and strong cryptography.");
        return 0;
    }

    private static void CheckSwitch(string name) {
        bool value;
        if (!AppContext.TryGetSwitch(name, out value) || value)
            throw new InvalidOperationException("Insecure or legacy compatibility switch: " + name);
    }
}
'@

try {
    New-Item -ItemType Directory -Path $directory | Out-Null
    [IO.File]::WriteAllText($sourceFile, $source)
    & $compiler /nologo /platform:x64 "/out:$program" $sourceFile
    if ($LASTEXITCODE) { throw 'Transport probe compilation failed.' }
    Copy-Item -LiteralPath $Config -Destination "$program.config"
    & $program
    if ($LASTEXITCODE) { throw 'Windows TLS defaults test failed.' }
} finally {
    Remove-Item -LiteralPath $sourceFile, $program, "$program.config" -ErrorAction SilentlyContinue
    Remove-Item -LiteralPath $directory -ErrorAction SilentlyContinue
}
