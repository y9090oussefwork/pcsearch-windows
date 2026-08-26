[CmdletBinding()]
param([string]$OutputDirectory)

. (Join-Path $PSScriptRoot 'common.ps1')
$repositoryRoot = Get-PCSearchRepositoryRoot
$dotnet = Get-PCSearchDotNet
if ([string]::IsNullOrWhiteSpace($OutputDirectory)) {
    $OutputDirectory = Join-Path $repositoryRoot 'artifacts\publish\win-x64'
}

$resolvedOutput = [System.IO.Path]::GetFullPath($OutputDirectory)
$artifactRoot = [System.IO.Path]::GetFullPath((Join-Path $repositoryRoot 'artifacts'))
if (-not $resolvedOutput.StartsWith($artifactRoot, [System.StringComparison]::OrdinalIgnoreCase)) {
    throw 'Publish output must remain inside the repository artifacts directory.'
}

if (Test-Path -LiteralPath $resolvedOutput) {
    Remove-Item -LiteralPath $resolvedOutput -Recurse -Force
}

function Reset-PCSearchPublishChild([string]$Path) {
    $resolvedChild = [System.IO.Path]::GetFullPath($Path)
    $prefix = $resolvedOutput.TrimEnd([System.IO.Path]::DirectorySeparatorChar) + [System.IO.Path]::DirectorySeparatorChar
    if (-not $resolvedChild.StartsWith($prefix, [System.StringComparison]::OrdinalIgnoreCase)) {
        throw "Refusing to reset publish path outside the selected artifact: $resolvedChild"
    }

    if (Test-Path -LiteralPath $resolvedChild) {
        Remove-Item -LiteralPath $resolvedChild -Recurse -Force
    }
}

& $dotnet publish (Join-Path $repositoryRoot 'src\PCSearch.App\PCSearch.App.csproj') `
    -c Release -r win-x64 --self-contained true -o $resolvedOutput `
    -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:EnableCompressionInSingleFile=true -p:DebugType=None -p:DebugSymbols=false
if ($LASTEXITCODE -ne 0) { throw 'Publish failed.' }

$contentWorkerOutput = Join-Path $resolvedOutput 'ContentWorker'
Reset-PCSearchPublishChild $contentWorkerOutput
& $dotnet publish (Join-Path $repositoryRoot 'src\PCSearch.ContentWorker\PCSearch.ContentWorker.csproj') `
    -c Release -r win-x64 --self-contained true -o $contentWorkerOutput `
    -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:EnableCompressionInSingleFile=true -p:DebugType=None -p:DebugSymbols=false
if ($LASTEXITCODE -ne 0) { throw 'Content worker publish failed.' }

$duplicateWorkerOutput = Join-Path $resolvedOutput 'DuplicateWorker'
Reset-PCSearchPublishChild $duplicateWorkerOutput
& $dotnet publish (Join-Path $repositoryRoot 'src\PCSearch.DuplicateWorker\PCSearch.DuplicateWorker.csproj') `
    -c Release -r win-x64 --self-contained true -o $duplicateWorkerOutput `
    -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:EnableCompressionInSingleFile=true -p:DebugType=None -p:DebugSymbols=false
if ($LASTEXITCODE -ne 0) { throw 'Duplicate worker publish failed.' }

$ocrWorkerOutput = Join-Path $resolvedOutput 'OcrWorker'
Reset-PCSearchPublishChild $ocrWorkerOutput
& $dotnet publish (Join-Path $repositoryRoot 'src\PCSearch.OcrWorker\PCSearch.OcrWorker.csproj') `
    -c Release -r win-x64 --self-contained true -o $ocrWorkerOutput `
    -p:DebugType=None -p:DebugSymbols=false
if ($LASTEXITCODE -ne 0) { throw 'OCR worker publish failed.' }

# The worker is x64-only. NuGet also supplies unused x86 binaries and a very
# large native debug-symbol file; neither belongs in the offline release.
Reset-PCSearchPublishChild (Join-Path $ocrWorkerOutput 'x86')
Reset-PCSearchPublishChild (Join-Path $ocrWorkerOutput 'libSkiaSharp.pdb')

$tessdataSource = Join-Path $repositoryRoot 'models\ocr\tessdata'
$expectedModels = @{
    'ara.traineddata' = 'E3206D3DC87FD50C24A0FB9F01838615911D25168F4E64415244B67D2BB3E729'
    'eng.traineddata' = '7D4322BD2A7749724879683FC3912CB542F19906C83BCC1A52132556427170B2'
}
$tessdataOutput = Join-Path $ocrWorkerOutput 'tessdata'
New-Item -ItemType Directory -Path $tessdataOutput -Force | Out-Null
foreach ($model in $expectedModels.GetEnumerator()) {
    $source = Join-Path $tessdataSource $model.Key
    if (-not (Test-Path -LiteralPath $source)) {
        throw "Bundled OCR model is missing: $source"
    }

    $actualHash = (Get-FileHash -LiteralPath $source -Algorithm SHA256).Hash
    if (-not [string]::Equals($actualHash, $model.Value, [System.StringComparison]::OrdinalIgnoreCase)) {
        throw "Bundled OCR model hash mismatch: $($model.Key)"
    }

    Copy-Item -LiteralPath $source -Destination (Join-Path $tessdataOutput $model.Key) -Force
}

$semanticWorkerOutput = Join-Path $resolvedOutput 'SemanticWorker'
Reset-PCSearchPublishChild $semanticWorkerOutput
& $dotnet publish (Join-Path $repositoryRoot 'src\PCSearch.SemanticWorker\PCSearch.SemanticWorker.csproj') `
    -c Release -r win-x64 --self-contained true -o $semanticWorkerOutput `
    -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:EnableCompressionInSingleFile=true -p:DebugType=None -p:DebugSymbols=false
if ($LASTEXITCODE -ne 0) { throw 'Semantic worker publish failed.' }

# NuGet includes link-time import libraries that the self-contained executable
# never loads at runtime. Keep only the executable/native runtime payload.
Reset-PCSearchPublishChild (Join-Path $semanticWorkerOutput 'onnxruntime.lib')
Reset-PCSearchPublishChild (Join-Path $semanticWorkerOutput 'onnxruntime_providers_shared.lib')

$semanticModelSource = Join-Path $repositoryRoot 'models\semantic\multilingual-e5-small'
$expectedSemanticAssets = [ordered]@{
    'model_qint8_avx512_vnni.onnx' = 'DD476DD0C2514E9B9BE83AEB3853FAC0763E0BDF4A71645407587D77C48A2D88'
    'sentencepiece.bpe.model' = 'CFC8146ABE2A0488E9E2A0C56DE7952F7C11AB059ECA145A0A727AFCE0DB2865'
    'config.json' = 'BBB7C1333FC4B3E27FBC9CD5D2070AABCC1D4DFB99917C3633E772F97545A6B6'
    'tokenizer_config.json' = 'A1D6BC8734A6F635DC158508BEF000F8E2E5A759C7D92F984B2C86E5FF53425B'
    'special_tokens_map.json' = 'D05497F1DA52C5E09554C0CD874037A083E1DC1B9CFD48034D1C717F1AFC07A7'
}
foreach ($asset in $expectedSemanticAssets.GetEnumerator()) {
    $source = Join-Path $semanticModelSource $asset.Key
    if (-not (Test-Path -LiteralPath $source)) {
        throw "Bundled semantic model asset is missing: $source"
    }

    $actualHash = (Get-FileHash -LiteralPath $source -Algorithm SHA256).Hash
    if (-not [string]::Equals($actualHash, $asset.Value, [System.StringComparison]::OrdinalIgnoreCase)) {
        throw "Bundled semantic model hash mismatch: $($asset.Key)"
    }

    Copy-Item -LiteralPath $source -Destination (Join-Path $semanticWorkerOutput $asset.Key) -Force
}

$visualWorkerOutput = Join-Path $resolvedOutput 'VisualWorker'
Reset-PCSearchPublishChild $visualWorkerOutput
& $dotnet publish (Join-Path $repositoryRoot 'src\PCSearch.VisualWorker\PCSearch.VisualWorker.csproj') `
    -c Release -r win-x64 --self-contained true -o $visualWorkerOutput `
    -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:EnableCompressionInSingleFile=true -p:DebugType=None -p:DebugSymbols=false
if ($LASTEXITCODE -ne 0) { throw 'Visual worker publish failed.' }

Reset-PCSearchPublishChild (Join-Path $visualWorkerOutput 'onnxruntime.lib')
Reset-PCSearchPublishChild (Join-Path $visualWorkerOutput 'onnxruntime_providers_shared.lib')

$visualModelSource = Join-Path $repositoryRoot 'models\visual\siglip2-base-patch32-256'
$expectedVisualAssets = [ordered]@{
    'text_model_int8.onnx' = 'A65F51BA64196B88B58566DE1AC8DCC09437701C02094606DA70FAD27723FBB7'
    'vision_model_int8.onnx' = '2E0AA5748E1A018696F6E088753DBDA1C5E596687D9B4193D18E32CB9E08B518'
    'tokenizer.model' = '61A7B147390C64585D6C3543DD6FC636906C9AF3865A5548F27F31AEE1D4C8E2'
    'config.json' = '9B84493FCC18F5EA0BB6B763EE0E740EA77E4323C431072834A1A8F80A1A21A4'
    'preprocessor_config.json' = 'D14BA2EE3FD816F3DE8ABADDC31953565128EAF37C73AD4BED32101A98465AFF'
    'tokenizer_config.json' = '7C3A247599E741BCEBA1A3FE0285AEA88D1044DC1FAD2CAA1E48CDD9FD25F630'
    'special_tokens_map.json' = 'BAEC30EA10906F16ADB8C18AF7A34023002C1746542612B8B41C9F09E1351351'
    'UPSTREAM-README.md' = '3C53F1E6F0DF87B04A705B39B683A520313FBADAA6BFD2F527EE29EBF1C53819'
}
foreach ($asset in $expectedVisualAssets.GetEnumerator()) {
    $source = Join-Path $visualModelSource $asset.Key
    if (-not (Test-Path -LiteralPath $source)) {
        throw "Bundled visual model asset is missing: $source"
    }

    $actualHash = (Get-FileHash -LiteralPath $source -Algorithm SHA256).Hash
    if (-not [string]::Equals($actualHash, $asset.Value, [System.StringComparison]::OrdinalIgnoreCase)) {
        throw "Bundled visual model hash mismatch: $($asset.Key)"
    }

    Copy-Item -LiteralPath $source -Destination (Join-Path $visualWorkerOutput $asset.Key) -Force
}

$faceWorkerOutput = Join-Path $resolvedOutput 'FaceWorker'
Reset-PCSearchPublishChild $faceWorkerOutput
& $dotnet publish (Join-Path $repositoryRoot 'src\PCSearch.FaceWorker\PCSearch.FaceWorker.csproj') `
    -c Release -r win-x64 --self-contained true -o $faceWorkerOutput `
    -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:EnableCompressionInSingleFile=true -p:DebugType=None -p:DebugSymbols=false
if ($LASTEXITCODE -ne 0) { throw 'Face worker publish failed.' }

$expectedFaceAssets = [ordered]@{
    'face_detection_yunet_2023mar.onnx' = @{
        Path = 'models\face\yunet\face_detection_yunet_2023mar.onnx'
        Hash = '8F2383E4DD3CFBB4553EA8718107FC0423210DC964F9F4280604804ED2552FA4'
    }
    'face-reidentification-retail-0095.onnx' = @{
        Path = 'models\face\face-reidentification-retail-0095\face-reidentification-retail-0095.onnx'
        Hash = 'FD81418F780D45D7AF042C9DE400CC49EE0225D277CD4604AC5593C2FEFEA5BE'
    }
}
foreach ($asset in $expectedFaceAssets.GetEnumerator()) {
    $source = Join-Path $repositoryRoot $asset.Value.Path
    if (-not (Test-Path -LiteralPath $source)) {
        throw "Bundled face model is missing: $source"
    }

    $actualHash = (Get-FileHash -LiteralPath $source -Algorithm SHA256).Hash
    if (-not [string]::Equals($actualHash, $asset.Value.Hash, [System.StringComparison]::OrdinalIgnoreCase)) {
        throw "Bundled face model hash mismatch: $($asset.Key)"
    }

    Copy-Item -LiteralPath $source -Destination (Join-Path $faceWorkerOutput $asset.Key) -Force
}

Copy-Item -LiteralPath (Join-Path $repositoryRoot 'models\face\MANIFEST.md') `
    -Destination (Join-Path $faceWorkerOutput 'MODEL-MANIFEST.md') -Force

$mediaWorkerOutput = Join-Path $resolvedOutput 'MediaWorker'
Reset-PCSearchPublishChild $mediaWorkerOutput
& $dotnet publish (Join-Path $repositoryRoot 'src\PCSearch.MediaWorker\PCSearch.MediaWorker.csproj') `
    -c Release -r win-x64 --self-contained true -o $mediaWorkerOutput `
    -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:EnableCompressionInSingleFile=true -p:DebugType=None -p:DebugSymbols=false
if ($LASTEXITCODE -ne 0) { throw 'Media worker publish failed.' }

# Whisper.net's runtime packages are multi-platform. The release is x64-only,
# but retains both optimized and NoAVX x64 CPU backends for older processors.
$mediaBuildRuntimes = Join-Path $repositoryRoot 'src\PCSearch.MediaWorker\bin\Release\net10.0-windows\win-x64\runtimes'
$publishedRuntimeRoot = Join-Path $mediaWorkerOutput 'runtimes'
New-Item -ItemType Directory -Path $publishedRuntimeRoot -Force | Out-Null
Copy-Item -LiteralPath (Join-Path $mediaBuildRuntimes 'win-x64') `
    -Destination $publishedRuntimeRoot -Recurse -Force
$publishedNoAvxRoot = Join-Path $publishedRuntimeRoot 'noavx'
New-Item -ItemType Directory -Path $publishedNoAvxRoot -Force | Out-Null
Copy-Item -LiteralPath (Join-Path $mediaBuildRuntimes 'noavx\win-x64') `
    -Destination $publishedNoAvxRoot -Recurse -Force
Reset-PCSearchPublishChild (Join-Path $mediaWorkerOutput 'runtimes\win-arm64')
Reset-PCSearchPublishChild (Join-Path $mediaWorkerOutput 'runtimes\win-x86')
Reset-PCSearchPublishChild (Join-Path $mediaWorkerOutput 'runtimes\noavx\linux-x64')
Reset-PCSearchPublishChild (Join-Path $mediaWorkerOutput 'runtimes\noavx\win-x86')

$mediaModelSource = Join-Path $repositoryRoot 'models\media\whisper-tiny-q5_1\ggml-tiny-q5_1.bin'
$expectedMediaModelHash = '818710568DA3CA15689E31A743197B520007872FF9576237BDA97BD1B469C3D7'
if (-not (Test-Path -LiteralPath $mediaModelSource)) {
    throw "Bundled media model is missing: $mediaModelSource"
}
$actualMediaModelHash = (Get-FileHash -LiteralPath $mediaModelSource -Algorithm SHA256).Hash
if (-not [string]::Equals($actualMediaModelHash, $expectedMediaModelHash, [System.StringComparison]::OrdinalIgnoreCase)) {
    throw 'Bundled media model hash mismatch.'
}
Copy-Item -LiteralPath $mediaModelSource -Destination (Join-Path $mediaWorkerOutput 'ggml-tiny-q5_1.bin') -Force

$serviceOutput = Join-Path $resolvedOutput 'JournalService'
Reset-PCSearchPublishChild $serviceOutput
& $dotnet publish (Join-Path $repositoryRoot 'src\PCSearch.JournalService\PCSearch.JournalService.csproj') `
    -c Release -r win-x64 --self-contained true -o $serviceOutput `
    -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:EnableCompressionInSingleFile=true -p:DebugType=None -p:DebugSymbols=false
if ($LASTEXITCODE -ne 0) { throw 'Journal service publish failed.' }

Copy-Item -LiteralPath (Join-Path $repositoryRoot 'THIRD-PARTY-NOTICES.txt') `
    -Destination (Join-Path $resolvedOutput 'THIRD-PARTY-NOTICES.txt') -Force
Copy-Item -LiteralPath (Join-Path $repositoryRoot 'licenses') `
    -Destination (Join-Path $resolvedOutput 'Licenses') -Recurse -Force

Write-Output $resolvedOutput
