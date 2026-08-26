#Requires -RunAsAdministrator

[CmdletBinding()]
param()

. (Join-Path $PSScriptRoot 'common.ps1')

$repositoryRoot = Get-PCSearchRepositoryRoot
$serviceAcceptance = Join-Path $PSScriptRoot 'verify-service-restart.ps1'
$installerAcceptance = Join-Path $PSScriptRoot 'verify-installer-lifecycle.ps1'
$resultPath = Join-Path $repositoryRoot 'artifacts\v1-admin-acceptance.json'

$startedUtc = [DateTime]::UtcNow
$servicePassed = $false
$installerPassed = $false

try {
    & $serviceAcceptance
    $servicePassed = $true

    & $installerAcceptance
    $installerPassed = $true

    $result = [ordered]@{
        passed = $true
        startedUtc = $startedUtc.ToString('o')
        completedUtc = [DateTime]::UtcNow.ToString('o')
        serviceRestartEvidence = Join-Path $repositoryRoot 'artifacts\service-restart\result.json'
        installerLifecycleEvidence = Join-Path $repositoryRoot 'artifacts\installer-lifecycle\result.json'
    }
    $result | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $resultPath -Encoding utf8
    Write-Output $resultPath
}
catch {
    $failure = [ordered]@{
        passed = $false
        startedUtc = $startedUtc.ToString('o')
        failedUtc = [DateTime]::UtcNow.ToString('o')
        serviceRestartPassed = $servicePassed
        installerLifecyclePassed = $installerPassed
        message = $_.Exception.Message
        scriptStackTrace = $_.ScriptStackTrace
    }
    $failure | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $resultPath -Encoding utf8
    throw
}
