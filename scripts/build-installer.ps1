[CmdletBinding()]
param()

. (Join-Path $PSScriptRoot 'common.ps1')
$repositoryRoot = Get-PCSearchRepositoryRoot
$redist = Join-Path $repositoryRoot 'installer\redist\vc_redist.x64.exe'
$expectedRedistHash = 'CC0FF0EB1DC3F5188AE6300FAEF32BF5BEEBA4BDD6E8E445A9184072096B713B'
if (-not (Test-Path -LiteralPath $redist)) {
    throw 'The offline Microsoft Visual C++ x64 redistributable is missing.'
}

$redistHash = (Get-FileHash -LiteralPath $redist -Algorithm SHA256).Hash
if (-not [string]::Equals($redistHash, $expectedRedistHash, [System.StringComparison]::OrdinalIgnoreCase)) {
    throw 'The offline Microsoft Visual C++ x64 redistributable hash does not match the approved artifact.'
}

$signature = Get-AuthenticodeSignature -LiteralPath $redist
if ($signature.Status -ne [System.Management.Automation.SignatureStatus]::Valid -or
    $signature.SignerCertificate.Subject -notlike '*Microsoft Corporation*') {
    throw 'The offline Microsoft Visual C++ x64 redistributable does not have the expected valid Microsoft signature.'
}

& (Join-Path $PSScriptRoot 'publish.ps1') | Out-Host

$compilerCandidates = @(
    (Join-Path $repositoryRoot '.tools\innosetup\ISCC.exe'),
    (Join-Path ${env:ProgramFiles(x86)} 'Inno Setup 6\ISCC.exe'),
    (Join-Path $env:ProgramFiles 'Inno Setup 6\ISCC.exe')
)
$compiler = $compilerCandidates | Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1
if ([string]::IsNullOrEmpty($compiler)) {
    throw 'Inno Setup 6 compiler was not found. See INSTALLER.md for the development-only setup step.'
}

& $compiler (Join-Path $repositoryRoot 'installer\PCSearch.iss')
if ($LASTEXITCODE -ne 0) { throw 'Installer build failed.' }
