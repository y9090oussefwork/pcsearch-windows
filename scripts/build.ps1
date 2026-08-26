[CmdletBinding()]
param([ValidateSet('Debug', 'Release')][string]$Configuration = 'Release')

. (Join-Path $PSScriptRoot 'common.ps1')
$repositoryRoot = Get-PCSearchRepositoryRoot
$dotnet = Get-PCSearchDotNet
& $dotnet build (Join-Path $repositoryRoot 'PCSearch.sln') -c $Configuration
if ($LASTEXITCODE -ne 0) { throw 'Build failed.' }
