[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
$toolRoot = Split-Path -Parent $MyInvocation.MyCommand.Path
$outputDirectory = Join-Path $toolRoot 'bin'
$outputPath = Join-Path $outputDirectory 'CanMcp.exe'
$versionedPath = Join-Path $outputDirectory 'CanMcp-0.2.0.exe'

if (-not (Test-Path -LiteralPath $outputDirectory)) {
    New-Item -ItemType Directory -Path $outputDirectory | Out-Null
}
foreach ($path in @($outputPath, $versionedPath)) {
    if (Test-Path -LiteralPath $path) { Remove-Item -LiteralPath $path -Force }
}

$frameworkDirectory = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
$compilerPath = Join-Path $frameworkDirectory 'csc.exe'
$webExtensionsPath = Join-Path $frameworkDirectory 'System.Web.Extensions.dll'
$pcanBasicSource = Join-Path $toolRoot 'src\PCANBasic.cs'
$mainSource = Join-Path $toolRoot 'src\Program.cs'

if (-not (Test-Path -LiteralPath $compilerPath)) {
    throw "64-bit .NET Framework C# compiler not found: $compilerPath"
}

& $compilerPath `
    /nologo `
    /target:exe `
    /platform:x64 `
    /optimize+ `
    "/reference:$webExtensionsPath" `
    "/out:$outputPath" `
    $pcanBasicSource `
    $mainSource

if ($LASTEXITCODE -ne 0) {
    throw "C# compiler failed with exit code $LASTEXITCODE"
}

Copy-Item -LiteralPath $outputPath -Destination $versionedPath
Write-Output $outputPath
