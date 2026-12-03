[CmdletBinding()]
param([string]$WixBin, [switch]$Bundle)
$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
$outDir = Join-Path $repo 'target\classroom-build'
New-Item -ItemType Directory -Force -Path $outDir | Out-Null
if (-not $WixBin) {
    $WixBin = Join-Path $outDir 'wix314'
    if (-not (Test-Path -LiteralPath (Join-Path $WixBin 'candle.exe'))) {
        $archive = Join-Path $outDir 'wix314-binaries.zip'
        Invoke-WebRequest 'https://github.com/wixtoolset/wix3/releases/download/wix3141rtm/wix314-binaries.zip' -OutFile $archive
        if ((Get-FileHash -Algorithm SHA256 -LiteralPath $archive).Hash -ne '6AC824E1642D6F7277D0ED7EA09411A508F6116BA6FAE0AA5F2C7DAA2FF43D31') {
            throw 'WiX archive checksum mismatch'
        }
        Expand-Archive -LiteralPath $archive -DestinationPath $WixBin -Force
    }
}
$csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
$source = Get-ChildItem -LiteralPath $PSScriptRoot -Filter '*.cs' | ForEach-Object FullName
$compilerOptions = @('/nologo', '/target:winexe', '/platform:x64', '/optimize+', '/codepage:65001',
    '/reference:System.ServiceProcess.dll,System.Web.Extensions.dll,System.Windows.Forms.dll,System.Drawing.dll,System.Management.dll,System.Xml.dll,System.Xml.Linq.dll')
foreach ($entry in @('Station', 'StationSetup')) {
    & $csc @compilerOptions "/main:DataForge.Classroom.$entry" "/out:$outDir\$entry.exe" $source
    if ($LASTEXITCODE) { throw "Windows $entry compilation failed" }
}
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'Station.exe.config') -Destination $outDir -Force
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'ClassroomAppLocker.ps1') -Destination $outDir -Force
& (Join-Path $WixBin 'candle.exe') -nologo "-dSource=$outDir" -out "$outDir\Product.wixobj" (Join-Path $PSScriptRoot 'Product.wxs')
if ($LASTEXITCODE) { throw 'WiX compilation failed' }
$msi = Join-Path $outDir 'DataForge-Classroom-x64.msi'
& (Join-Path $WixBin 'light.exe') -nologo -sice:ICE38 -sice:ICE43 -sice:ICE57 -out $msi "$outDir\Product.wixobj"
if ($LASTEXITCODE) { throw 'Windows Installer packaging failed' }
if ($Bundle) {
    $assets = Join-Path $repo 'src\main\resources\classroom-client'
    New-Item -ItemType Directory -Path $assets -Force | Out-Null
    Copy-Item -LiteralPath $msi -Destination $assets -Force
}
Get-Item -LiteralPath $msi | Select-Object FullName,Length
