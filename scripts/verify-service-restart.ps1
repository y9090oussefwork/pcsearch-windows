#Requires -RunAsAdministrator

[CmdletBinding()]
param(
    [int]$InitialFileCount = 500
)

. (Join-Path $PSScriptRoot 'common.ps1')
$repositoryRoot = Get-PCSearchRepositoryRoot
$diagnosticLog = Join-Path $repositoryRoot 'artifacts\service-restart-elevated.log'
Start-Transcript -LiteralPath $diagnosticLog -Force | Out-Null
try {
$dotnet = Get-PCSearchDotNet
$testDataRoot = [System.IO.Path]::GetFullPath((Join-Path $repositoryRoot 'test-data'))
$artifactRoot = [System.IO.Path]::GetFullPath((Join-Path $repositoryRoot 'artifacts'))
$testRoot = [System.IO.Path]::GetFullPath((Join-Path $testDataRoot 'service-restart'))
$evidenceRoot = [System.IO.Path]::GetFullPath((Join-Path $artifactRoot 'service-restart'))
$dataRoot = Join-Path $evidenceRoot 'data'
$resultPath = Join-Path $evidenceRoot 'result.json'

function Clear-AcceptanceDirectory([string]$Path, [string]$AllowedParent) {
    if (-not $Path.StartsWith($AllowedParent + [System.IO.Path]::DirectorySeparatorChar, [System.StringComparison]::OrdinalIgnoreCase)) {
        throw "Acceptance directory escaped its allowed parent: $Path"
    }
    if (Test-Path -LiteralPath $Path) {
        $resolved = (Resolve-Path -LiteralPath $Path).Path
        if (-not [string]::Equals($resolved, $Path, [System.StringComparison]::OrdinalIgnoreCase)) {
            throw "Refusing to clear an unexpected acceptance directory: $resolved"
        }
        Remove-Item -LiteralPath $resolved -Recurse -Force
    }
}

$service = Get-Service -Name 'PCSearchJournal' -ErrorAction SilentlyContinue
if ($null -eq $service) { throw 'PCSearchJournal is not installed.' }
if ($service.Status -ne 'Running') { Start-Service -Name 'PCSearchJournal' }

Clear-AcceptanceDirectory $testRoot $testDataRoot
Clear-AcceptanceDirectory $evidenceRoot $artifactRoot
New-Item -ItemType Directory -Path $testRoot,$dataRoot -Force | Out-Null
for ($index = 0; $index -lt $InitialFileCount; $index++) {
    [System.IO.File]::WriteAllText((Join-Path $testRoot ('restart-base-{0:D4}.txt' -f $index)), $index.ToString())
}
$unicodeStem = -join ([char[]]@(
    0x0642, 0x0628, 0x0644, 0x002D,
    0x0625, 0x0639, 0x0627, 0x062F, 0x0629, 0x002D,
    0x0627, 0x0644, 0x062A, 0x0634, 0x063A, 0x064A, 0x0644, 0x002D
))
$unicodeFileName = $unicodeStem + [char]::ConvertFromUtf32(0x1F4C1) + '.txt'
[System.IO.File]::WriteAllText((Join-Path $testRoot $unicodeFileName), 'unicode checkpoint')

& $dotnet build (Join-Path $repositoryRoot 'tests\PCSearch.AcceptanceHarness\PCSearch.AcceptanceHarness.csproj') -c Release --no-restore
if ($LASTEXITCODE -ne 0) { throw 'Acceptance harness build failed.' }
$harness = Join-Path $repositoryRoot 'tests\PCSearch.AcceptanceHarness\bin\Release\net10.0-windows\PCSearch.AcceptanceHarness.dll'
$initialText = & $dotnet $harness --root $testRoot --data-dir $dataRoot
if ($LASTEXITCODE -ne 0) { throw "Initial checkpoint failed: $initialText" }
$initial = $initialText | ConvertFrom-Json

Stop-Service -Name 'PCSearchJournal' -Force
$service.WaitForStatus([System.ServiceProcess.ServiceControllerStatus]::Stopped, [TimeSpan]::FromSeconds(30))
[System.IO.File]::WriteAllText((Join-Path $testRoot 'created-while-service-stopped.txt'), 'offline journal catch-up')
[System.IO.File]::Move(
    (Join-Path $testRoot 'restart-base-0001.txt'),
    (Join-Path $testRoot 'renamed-while-service-stopped.txt'))
[System.IO.File]::Delete((Join-Path $testRoot 'restart-base-0002.txt'))
Start-Service -Name 'PCSearchJournal'
$service.WaitForStatus([System.ServiceProcess.ServiceControllerStatus]::Running, [TimeSpan]::FromSeconds(30))

$recoveryText = & $dotnet $harness --root $testRoot --data-dir $dataRoot --require-incremental
if ($LASTEXITCODE -ne 0) { throw "Post-restart incremental recovery failed: $recoveryText" }
$recovery = $recoveryText | ConvertFrom-Json
$installedService = Get-CimInstance Win32_Service -Filter "Name='PCSearchJournal'"
$passed = $installedService.State -eq 'Running' -and
    $installedService.StartMode -eq 'Auto' -and
    $installedService.StartName -eq 'LocalSystem' -and
    $recovery.incrementalAvailable -and
    $recovery.consistent -and
    $recovery.fullScansAfter -eq $recovery.fullScansBefore -and
    $recovery.missing -eq 0 -and $recovery.extra -eq 0 -and $recovery.wrongMetadata -eq 0
$report = [ordered]@{
    Passed = $passed
    Service = [ordered]@{
        State = $installedService.State
        StartMode = $installedService.StartMode
        Account = $installedService.StartName
    }
    Initial = $initial
    Recovery = $recovery
}
$json = $report | ConvertTo-Json -Depth 8
[System.IO.File]::WriteAllText($resultPath, $json)
Write-Output $resultPath
if (-not $passed) { throw "Service restart acceptance failed. See $resultPath" }
}
finally {
    Stop-Transcript -ErrorAction SilentlyContinue | Out-Null
}
