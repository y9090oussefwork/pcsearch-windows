[CmdletBinding()]
param(
    [int]$InitialFileCount = 10000,
    [int]$CreateCount = 1000,
    [int]$OperationCount = 200
)

. (Join-Path $PSScriptRoot 'common.ps1')
$repositoryRoot = Get-PCSearchRepositoryRoot
$dotnet = Get-PCSearchDotNet
$testRoot = [System.IO.Path]::GetFullPath((Join-Path $repositoryRoot 'test-data\usn-integration'))
$allowedRoot = [System.IO.Path]::GetFullPath((Join-Path $repositoryRoot 'test-data'))
if (-not $testRoot.StartsWith($allowedRoot + [System.IO.Path]::DirectorySeparatorChar, [System.StringComparison]::OrdinalIgnoreCase)) {
    throw 'The USN acceptance directory escaped the repository test-data directory.'
}

$service = Get-Service -Name 'PCSearchJournal' -ErrorAction SilentlyContinue
if ($null -eq $service -or $service.Status -ne 'Running') {
    throw 'PCSearchJournal must be installed and running before the real USN acceptance test.'
}

if (Test-Path -LiteralPath $testRoot) {
    $resolvedExisting = (Resolve-Path -LiteralPath $testRoot).Path
    if (-not [string]::Equals($resolvedExisting, $testRoot, [System.StringComparison]::OrdinalIgnoreCase)) {
        throw 'Refusing to clear an unexpected USN acceptance directory.'
    }
    Remove-Item -LiteralPath $resolvedExisting -Recurse -Force
}

$dataRoot = [System.IO.Path]::GetFullPath((Join-Path $repositoryRoot 'artifacts\usn-acceptance\data'))
if (Test-Path -LiteralPath $dataRoot) {
    $artifactRoot = [System.IO.Path]::GetFullPath((Join-Path $repositoryRoot 'artifacts'))
    if (-not $dataRoot.StartsWith($artifactRoot + [System.IO.Path]::DirectorySeparatorChar, [System.StringComparison]::OrdinalIgnoreCase)) {
        throw 'Refusing to clear an acceptance data directory outside artifacts.'
    }
    Remove-Item -LiteralPath $dataRoot -Recurse -Force
}

New-Item -ItemType Directory -Path $testRoot -Force | Out-Null
New-Item -ItemType Directory -Path $dataRoot -Force | Out-Null
for ($index = 0; $index -lt $InitialFileCount; $index++) {
    [System.IO.File]::WriteAllText((Join-Path $testRoot ('initial-{0:D5}.txt' -f $index)), $index.ToString())
}
$unicodeFileName = -join ([char[]]@(
    0x062A, 0x0642, 0x0631, 0x064A, 0x0631, 0x0020,
    0x0623, 0x063A, 0x0633, 0x0637, 0x0633, 0x0020,
    0xD83D, 0xDE00, 0x002E, 0x0074, 0x0078, 0x0074
))
[System.IO.File]::WriteAllText((Join-Path $testRoot $unicodeFileName), 'unicode')

& $dotnet build (Join-Path $repositoryRoot 'tests\PCSearch.AcceptanceHarness\PCSearch.AcceptanceHarness.csproj') -c Release
if ($LASTEXITCODE -ne 0) { throw 'Acceptance harness build failed.' }
$harness = Join-Path $repositoryRoot 'tests\PCSearch.AcceptanceHarness\bin\Release\net10.0-windows\PCSearch.AcceptanceHarness.dll'
$initialJson = & $dotnet $harness --root $testRoot --data-dir $dataRoot
if ($LASTEXITCODE -ne 0) { throw "Initial USN checkpoint failed: $initialJson" }

for ($index = 0; $index -lt $CreateCount; $index++) {
    [System.IO.File]::WriteAllText((Join-Path $testRoot ('created-{0:D5}.txt' -f $index)), 'created')
}
for ($index = 0; $index -lt $OperationCount; $index++) {
    [System.IO.File]::AppendAllText((Join-Path $testRoot ('initial-{0:D5}.txt' -f $index)), ' modified')
    [System.IO.File]::Move(
        (Join-Path $testRoot ('initial-{0:D5}.txt' -f ($index + $OperationCount))),
        (Join-Path $testRoot ('renamed-{0:D5}.txt' -f $index)))
}
$moveTarget = Join-Path $testRoot 'moved\nested'
New-Item -ItemType Directory -Path $moveTarget -Force | Out-Null
for ($index = 0; $index -lt $OperationCount; $index++) {
    [System.IO.File]::Move(
        (Join-Path $testRoot ('initial-{0:D5}.txt' -f ($index + (2 * $OperationCount)))),
        (Join-Path $moveTarget ('moved-{0:D5}.txt' -f $index)))
    [System.IO.File]::Delete((Join-Path $testRoot ('initial-{0:D5}.txt' -f ($index + (3 * $OperationCount)))))
}
$directoryOld = Join-Path $testRoot 'directory-old'
New-Item -ItemType Directory -Path $directoryOld -Force | Out-Null
for ($index = 0; $index -lt $OperationCount; $index++) {
    [System.IO.File]::WriteAllText((Join-Path $directoryOld ('child-{0:D5}.txt' -f $index)), 'tree')
}
[System.IO.Directory]::Move($directoryOld, (Join-Path $testRoot 'directory-renamed'))

$recoveryJson = & $dotnet $harness --root $testRoot --data-dir $dataRoot --require-incremental
if ($LASTEXITCODE -ne 0) { throw "USN recovery acceptance failed with exit $LASTEXITCODE`: $recoveryJson" }
$resultPath = Join-Path $repositoryRoot 'artifacts\usn-acceptance\result.json'
[System.IO.File]::WriteAllText($resultPath, "{`"initial`":$initialJson,`"recovery`":$recoveryJson}")
Write-Output $resultPath
