[CmdletBinding()]
param([ValidateSet('Debug', 'Release')][string]$Configuration = 'Release')

. (Join-Path $PSScriptRoot 'common.ps1')
$repositoryRoot = Get-PCSearchRepositoryRoot
$dotnet = Get-PCSearchDotNet
# Model acceptance assemblies load several independent native graphs. Run the
# project graph serially so the test runner does not create an artificial
# multi-gigabyte peak that the production idle-exit policy explicitly avoids.
& $dotnet test (Join-Path $repositoryRoot 'PCSearch.sln') -c $Configuration -m:1 --logger 'console;verbosity=minimal'
if ($LASTEXITCODE -ne 0) { throw 'Tests failed.' }
