[CmdletBinding()]
param(
    [switch]$Test
)

$ErrorActionPreference = 'Stop'
$framework = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
if (-not (Test-Path -LiteralPath (Join-Path $framework 'csc.exe'))) {
    $framework = Join-Path $env:WINDIR 'Microsoft.NET\Framework\v4.0.30319'
}
$compiler = Join-Path $framework 'csc.exe'
if (-not (Test-Path -LiteralPath $compiler)) {
    throw 'The Windows .NET Framework 4.x compiler (csc.exe) was not found.'
}

$dist = Join-Path $PSScriptRoot 'dist'
New-Item -Path $dist -ItemType Directory -Force | Out-Null
$executable = Join-Path $dist 'docker-startup.exe'
$sources = @(Get-ChildItem -LiteralPath (Join-Path $PSScriptRoot 'src') -Filter '*.cs' -File | ForEach-Object FullName)
& $compiler /nologo /target:exe /langversion:5 /platform:anycpu /optimize+ /reference:System.Web.Extensions.dll "/out:$executable" @sources
if ($LASTEXITCODE -ne 0) {
    throw "Build failed ($LASTEXITCODE)."
}
Write-Output "Built $executable"

if ($Test) {
    & (Join-Path $PSScriptRoot 'tests\run.ps1') -Executable $executable -Compiler $compiler
}
