[CmdletBinding()]
param()

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$repositoryRoot = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$toolDirectory = Join-Path $repositoryRoot '.tools'
$installScript = Join-Path $toolDirectory 'dotnet-install.ps1'
$installDirectory = Join-Path $toolDirectory 'dotnet'
New-Item -ItemType Directory -Path $toolDirectory -Force | Out-Null

if (-not (Test-Path -LiteralPath $installScript)) {
    Invoke-WebRequest -Uri 'https://dot.net/v1/dotnet-install.ps1' -OutFile $installScript
}

& $installScript -Channel '10.0' -InstallDir $installDirectory -Architecture x64 -NoPath
