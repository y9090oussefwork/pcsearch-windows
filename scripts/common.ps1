Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

function Get-PCSearchRepositoryRoot {
    return (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
}

function Get-PCSearchDotNet {
    $repositoryRoot = Get-PCSearchRepositoryRoot
    $localDotNet = Join-Path $repositoryRoot '.tools\dotnet\dotnet.exe'
    if (Test-Path -LiteralPath $localDotNet) {
        return $localDotNet
    }

    $systemDotNet = Get-Command dotnet -ErrorAction SilentlyContinue
    if ($null -ne $systemDotNet -and (& $systemDotNet.Source --list-sdks | Select-String '^10\.')) {
        return $systemDotNet.Source
    }

    & (Join-Path $PSScriptRoot 'bootstrap-dotnet.ps1')
    if (-not (Test-Path -LiteralPath $localDotNet)) {
        throw 'The local .NET SDK installation did not complete.'
    }

    return $localDotNet
}
