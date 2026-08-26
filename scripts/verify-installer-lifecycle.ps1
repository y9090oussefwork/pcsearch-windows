#Requires -RunAsAdministrator

[CmdletBinding()]
param()

. (Join-Path $PSScriptRoot 'common.ps1')

$repositoryRoot = Get-PCSearchRepositoryRoot
$installer = Join-Path $repositoryRoot 'artifacts\installer\PCSearch-Setup.exe'
$evidenceDirectory = Join-Path $repositoryRoot 'artifacts\installer-lifecycle'
$installedDirectory = Join-Path ([Environment]::GetFolderPath([Environment+SpecialFolder]::ProgramFiles)) 'PCSearch'
$installedApp = Join-Path $installedDirectory 'PCSearch.exe'
$installedService = Join-Path $installedDirectory 'JournalService\PCSearch.JournalService.exe'
$installedContentWorker = Join-Path $installedDirectory 'ContentWorker\PCSearch.ContentWorker.exe'
$installedOcrWorker = Join-Path $installedDirectory 'OcrWorker\PCSearch.OcrWorker.exe'
$installedSemanticWorker = Join-Path $installedDirectory 'SemanticWorker\PCSearch.SemanticWorker.exe'
$installedDuplicateWorker = Join-Path $installedDirectory 'DuplicateWorker\PCSearch.DuplicateWorker.exe'
$installedVisualWorker = Join-Path $installedDirectory 'VisualWorker\PCSearch.VisualWorker.exe'
$installedFaceWorker = Join-Path $installedDirectory 'FaceWorker\PCSearch.FaceWorker.exe'
$installedMediaWorker = Join-Path $installedDirectory 'MediaWorker\PCSearch.MediaWorker.exe'
$installedArabicModel = Join-Path $installedDirectory 'OcrWorker\tessdata\ara.traineddata'
$installedEnglishModel = Join-Path $installedDirectory 'OcrWorker\tessdata\eng.traineddata'
$installedSemanticModel = Join-Path $installedDirectory 'SemanticWorker\model_qint8_avx512_vnni.onnx'
$installedSemanticTokenizer = Join-Path $installedDirectory 'SemanticWorker\sentencepiece.bpe.model'
$installedVisualTextModel = Join-Path $installedDirectory 'VisualWorker\text_model_int8.onnx'
$installedVisualVisionModel = Join-Path $installedDirectory 'VisualWorker\vision_model_int8.onnx'
$installedVisualTokenizer = Join-Path $installedDirectory 'VisualWorker\tokenizer.model'
$installedFaceDetector = Join-Path $installedDirectory 'FaceWorker\face_detection_yunet_2023mar.onnx'
$installedFaceRecognizer = Join-Path $installedDirectory 'FaceWorker\face-reidentification-retail-0095.onnx'
$installedFaceManifest = Join-Path $installedDirectory 'FaceWorker\MODEL-MANIFEST.md'
$installedMediaModel = Join-Path $installedDirectory 'MediaWorker\ggml-tiny-q5_1.bin'
$installedMediaRuntime = Join-Path $installedDirectory 'MediaWorker\runtimes\win-x64\whisper.dll'
$installedMediaNoAvxRuntime = Join-Path $installedDirectory 'MediaWorker\runtimes\noavx\win-x64\whisper.dll'
$installedNotices = Join-Path $installedDirectory 'THIRD-PARTY-NOTICES.txt'
$installedLicenses = Join-Path $installedDirectory 'Licenses\Apache-2.0.txt'
$installedMediaLicense = Join-Path $installedDirectory 'Licenses\Whisper-MIT-NOTICE.txt'
$uninstaller = Join-Path $installedDirectory 'unins000.exe'
$userData = Join-Path ([Environment]::GetFolderPath([Environment+SpecialFolder]::LocalApplicationData)) 'PCSearch'
$sentinel = Join-Path $userData ("installer-preservation-{0}.txt" -f (Get-Date -Format 'yyyyMMdd-HHmmss'))
$smokeData = Join-Path $evidenceDirectory 'smoke-data'
$failureResultPath = Join-Path $evidenceDirectory 'result-failure.json'

if (-not (Test-Path -LiteralPath $installer)) {
    throw "Installer not found: $installer"
}

if (Get-Process -Name PCSearch -ErrorAction SilentlyContinue) {
    throw 'Close every running PCSearch window, then rerun this script.'
}

New-Item -ItemType Directory -Path $evidenceDirectory,$userData,$smokeData -Force | Out-Null
[System.IO.File]::WriteAllText($sentinel, "PCSearch installer preservation acceptance`r`n")

function Invoke-Setup([string]$Label) {
    $logPath = Join-Path $evidenceDirectory ("{0}.log" -f $Label)
    $arguments = @('/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART', ('/LOG="' + $logPath + '"'))
    $process = Start-Process -FilePath $installer -ArgumentList $arguments -Wait -PassThru
    if ($process.ExitCode -ne 0) {
        throw "$Label failed with exit code $($process.ExitCode). See $logPath"
    }
}

function Get-InstalledState {
    $service = Get-CimInstance Win32_Service -Filter "Name='PCSearchJournal'" -ErrorAction SilentlyContinue
    $delayedParameters = @{
        LiteralPath = 'Registry::HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Services\PCSearchJournal'
        Name = 'DelayedAutostart'
        ErrorAction = 'SilentlyContinue'
    }
    $delayed = Get-ItemPropertyValue @delayedParameters
    return [pscustomobject]@{
        AppExists = Test-Path -LiteralPath $installedApp
        AppVersion = if (Test-Path -LiteralPath $installedApp) { (Get-Item -LiteralPath $installedApp).VersionInfo.ProductVersion.Trim() } else { $null }
        ServiceBinaryExists = Test-Path -LiteralPath $installedService
        ServiceVersion = if (Test-Path -LiteralPath $installedService) { (Get-Item -LiteralPath $installedService).VersionInfo.ProductVersion.Trim() } else { $null }
        ContentWorkerExists = Test-Path -LiteralPath $installedContentWorker
        ContentWorkerVersion = if (Test-Path -LiteralPath $installedContentWorker) { (Get-Item -LiteralPath $installedContentWorker).VersionInfo.ProductVersion.Trim() } else { $null }
        OcrWorkerExists = Test-Path -LiteralPath $installedOcrWorker
        OcrWorkerVersion = if (Test-Path -LiteralPath $installedOcrWorker) { (Get-Item -LiteralPath $installedOcrWorker).VersionInfo.ProductVersion.Trim() } else { $null }
        SemanticWorkerExists = Test-Path -LiteralPath $installedSemanticWorker
        SemanticWorkerVersion = if (Test-Path -LiteralPath $installedSemanticWorker) { (Get-Item -LiteralPath $installedSemanticWorker).VersionInfo.ProductVersion.Trim() } else { $null }
        DuplicateWorkerExists = Test-Path -LiteralPath $installedDuplicateWorker
        DuplicateWorkerVersion = if (Test-Path -LiteralPath $installedDuplicateWorker) { (Get-Item -LiteralPath $installedDuplicateWorker).VersionInfo.ProductVersion.Trim() } else { $null }
        VisualWorkerExists = Test-Path -LiteralPath $installedVisualWorker
        VisualWorkerVersion = if (Test-Path -LiteralPath $installedVisualWorker) { (Get-Item -LiteralPath $installedVisualWorker).VersionInfo.ProductVersion.Trim() } else { $null }
        FaceWorkerExists = Test-Path -LiteralPath $installedFaceWorker
        FaceWorkerVersion = if (Test-Path -LiteralPath $installedFaceWorker) { (Get-Item -LiteralPath $installedFaceWorker).VersionInfo.ProductVersion.Trim() } else { $null }
        MediaWorkerExists = Test-Path -LiteralPath $installedMediaWorker
        MediaWorkerVersion = if (Test-Path -LiteralPath $installedMediaWorker) { (Get-Item -LiteralPath $installedMediaWorker).VersionInfo.ProductVersion.Trim() } else { $null }
        ArabicModelSha256 = if (Test-Path -LiteralPath $installedArabicModel) { (Get-FileHash -LiteralPath $installedArabicModel -Algorithm SHA256).Hash } else { $null }
        EnglishModelSha256 = if (Test-Path -LiteralPath $installedEnglishModel) { (Get-FileHash -LiteralPath $installedEnglishModel -Algorithm SHA256).Hash } else { $null }
        SemanticModelSha256 = if (Test-Path -LiteralPath $installedSemanticModel) { (Get-FileHash -LiteralPath $installedSemanticModel -Algorithm SHA256).Hash } else { $null }
        SemanticTokenizerSha256 = if (Test-Path -LiteralPath $installedSemanticTokenizer) { (Get-FileHash -LiteralPath $installedSemanticTokenizer -Algorithm SHA256).Hash } else { $null }
        VisualTextModelSha256 = if (Test-Path -LiteralPath $installedVisualTextModel) { (Get-FileHash -LiteralPath $installedVisualTextModel -Algorithm SHA256).Hash } else { $null }
        VisualVisionModelSha256 = if (Test-Path -LiteralPath $installedVisualVisionModel) { (Get-FileHash -LiteralPath $installedVisualVisionModel -Algorithm SHA256).Hash } else { $null }
        VisualTokenizerSha256 = if (Test-Path -LiteralPath $installedVisualTokenizer) { (Get-FileHash -LiteralPath $installedVisualTokenizer -Algorithm SHA256).Hash } else { $null }
        FaceDetectorSha256 = if (Test-Path -LiteralPath $installedFaceDetector) { (Get-FileHash -LiteralPath $installedFaceDetector -Algorithm SHA256).Hash } else { $null }
        FaceRecognizerSha256 = if (Test-Path -LiteralPath $installedFaceRecognizer) { (Get-FileHash -LiteralPath $installedFaceRecognizer -Algorithm SHA256).Hash } else { $null }
        FaceManifestExists = Test-Path -LiteralPath $installedFaceManifest
        MediaModelSha256 = if (Test-Path -LiteralPath $installedMediaModel) { (Get-FileHash -LiteralPath $installedMediaModel -Algorithm SHA256).Hash } else { $null }
        MediaRuntimeExists = Test-Path -LiteralPath $installedMediaRuntime
        MediaNoAvxRuntimeExists = Test-Path -LiteralPath $installedMediaNoAvxRuntime
        ThirdPartyNoticesExist = Test-Path -LiteralPath $installedNotices
        LicenseFilesExist = Test-Path -LiteralPath $installedLicenses
        MediaLicenseExists = Test-Path -LiteralPath $installedMediaLicense
        ServiceState = $service.State
        ServiceStartMode = $service.StartMode
        ServiceAccount = $service.StartName
        DelayedAutomaticStart = $delayed -eq 1
    }
}

function Assert-InstalledState([object]$State) {
    if (-not $State.AppExists -or
        -not $State.ServiceBinaryExists -or
        $State.AppVersion -notlike '1.3.0*' -or
        $State.ServiceVersion -notlike '1.3.0*' -or
        -not $State.ContentWorkerExists -or
        $State.ContentWorkerVersion -notlike '1.3.0*' -or
        -not $State.OcrWorkerExists -or
        $State.OcrWorkerVersion -notlike '1.3.0*' -or
        -not $State.SemanticWorkerExists -or
        $State.SemanticWorkerVersion -notlike '1.3.0*' -or
        -not $State.DuplicateWorkerExists -or
        $State.DuplicateWorkerVersion -notlike '1.3.0*' -or
        -not $State.VisualWorkerExists -or
        $State.VisualWorkerVersion -notlike '1.3.0*' -or
        -not $State.FaceWorkerExists -or
        $State.FaceWorkerVersion -notlike '1.3.0*' -or
        -not $State.MediaWorkerExists -or
        $State.MediaWorkerVersion -notlike '1.3.0*' -or
        $State.ArabicModelSha256 -ne 'E3206D3DC87FD50C24A0FB9F01838615911D25168F4E64415244B67D2BB3E729' -or
        $State.EnglishModelSha256 -ne '7D4322BD2A7749724879683FC3912CB542F19906C83BCC1A52132556427170B2' -or
        $State.SemanticModelSha256 -ne 'DD476DD0C2514E9B9BE83AEB3853FAC0763E0BDF4A71645407587D77C48A2D88' -or
        $State.SemanticTokenizerSha256 -ne 'CFC8146ABE2A0488E9E2A0C56DE7952F7C11AB059ECA145A0A727AFCE0DB2865' -or
        $State.VisualTextModelSha256 -ne 'A65F51BA64196B88B58566DE1AC8DCC09437701C02094606DA70FAD27723FBB7' -or
        $State.VisualVisionModelSha256 -ne '2E0AA5748E1A018696F6E088753DBDA1C5E596687D9B4193D18E32CB9E08B518' -or
        $State.VisualTokenizerSha256 -ne '61A7B147390C64585D6C3543DD6FC636906C9AF3865A5548F27F31AEE1D4C8E2' -or
        $State.FaceDetectorSha256 -ne '8F2383E4DD3CFBB4553EA8718107FC0423210DC964F9F4280604804ED2552FA4' -or
        $State.FaceRecognizerSha256 -ne 'FD81418F780D45D7AF042C9DE400CC49EE0225D277CD4604AC5593C2FEFEA5BE' -or
        -not $State.FaceManifestExists -or
        $State.MediaModelSha256 -ne '818710568DA3CA15689E31A743197B520007872FF9576237BDA97BD1B469C3D7' -or
        -not $State.MediaRuntimeExists -or
        -not $State.MediaNoAvxRuntimeExists -or
        -not $State.ThirdPartyNoticesExist -or
        -not $State.LicenseFilesExist -or
        -not $State.MediaLicenseExists -or
        $State.ServiceState -ne 'Running' -or
        $State.ServiceStartMode -ne 'Auto' -or
        $State.ServiceAccount -ne 'LocalSystem' -or
        -not $State.DelayedAutomaticStart) {
        throw "Installed state is invalid: $($State | ConvertTo-Json -Compress)"
    }
}

function Invoke-InstalledOcrSmoke {
    Add-Type -AssemblyName System.Drawing
    $imagePath = Join-Path $evidenceDirectory 'installed-ocr-screenshot.png'
    $bitmap = [System.Drawing.Bitmap]::new(1800, 600)
    $graphics = [System.Drawing.Graphics]::FromImage($bitmap)
    $font = [System.Drawing.Font]::new('Arial', 92, [System.Drawing.FontStyle]::Bold, [System.Drawing.GraphicsUnit]::Pixel)
    try {
        $graphics.Clear([System.Drawing.Color]::White)
        $graphics.DrawString('INSTALLED OFFLINE OCR 864209', $font, [System.Drawing.Brushes]::Black, 70, 210)
        $bitmap.Save($imagePath, [System.Drawing.Imaging.ImageFormat]::Png)
    }
    finally {
        $font.Dispose()
        $graphics.Dispose()
        $bitmap.Dispose()
    }

    $sourceHash = (Get-FileHash -LiteralPath $imagePath -Algorithm SHA256).Hash
    $startInfo = [System.Diagnostics.ProcessStartInfo]::new($installedOcrWorker)
    $startInfo.UseShellExecute = $false
    $startInfo.CreateNoWindow = $true
    $startInfo.RedirectStandardOutput = $true
    $startInfo.RedirectStandardError = $true
    # Windows PowerShell 5.1 runs this elevated acceptance on .NET Framework,
    # where ProcessStartInfo.ArgumentList is unavailable. These paths are
    # generated by this script, and embedded quotes are rejected defensively.
    $tessdataPath = Join-Path $installedDirectory 'OcrWorker\tessdata'
    if ($imagePath.Contains('"') -or $tessdataPath.Contains('"')) {
        throw 'Generated OCR smoke paths contain an unsupported quote.'
    }
    $startInfo.Arguments = '--path "{0}" --tessdata "{1}"' -f $imagePath, $tessdataPath
    $process = [System.Diagnostics.Process]::Start($startInfo)
    if ($null -eq $process -or -not $process.WaitForExit(30000)) {
        if ($null -ne $process -and -not $process.HasExited) { $process.Kill($true) }
        throw 'Installed OCR worker did not complete within 30 seconds.'
    }

    try {
        $output = $process.StandardOutput.ReadToEnd()
        $errorOutput = $process.StandardError.ReadToEnd()
        if ($process.ExitCode -ne 0) {
            throw "Installed OCR worker failed: $errorOutput"
        }

        $response = $output | ConvertFrom-Json
        if (-not $response.success -or $response.text -notlike '*864209*') {
            throw "Installed OCR worker returned an invalid result: $output"
        }

        $unchanged = $sourceHash -eq (Get-FileHash -LiteralPath $imagePath -Algorithm SHA256).Hash
        if (-not $unchanged) {
            throw 'Installed OCR worker modified its source image.'
        }

        return [pscustomobject]@{
            Success = $true
            SourceUnchanged = $unchanged
            PagesProcessed = $response.pagesProcessed
        }
    }
    finally {
        $process.Dispose()
    }
}

function Invoke-InstalledUiSmoke {
    $startInfo = [System.Diagnostics.ProcessStartInfo]::new($installedApp)
    $startInfo.UseShellExecute = $false
    $startInfo.Arguments = "--data-dir `"$smokeData`""
    $process = [System.Diagnostics.Process]::Start($startInfo)
    if ($null -eq $process) {
        throw 'Installed PCSearch UI could not be launched.'
    }

    try {
        $deadline = [DateTime]::UtcNow.AddSeconds(30)
        while ([DateTime]::UtcNow -lt $deadline -and -not $process.HasExited) {
            $process.Refresh()
            if ($process.MainWindowHandle -ne [IntPtr]::Zero) {
                [void]$process.CloseMainWindow()
                if (-not $process.WaitForExit(15000)) {
                    $process.Kill()
                    $process.WaitForExit()
                    throw 'Installed PCSearch UI did not close gracefully.'
                }

                return $true
            }

            Start-Sleep -Milliseconds 100
        }

        throw 'Installed PCSearch UI did not show a window within 30 seconds.'
    }
    finally {
        if (-not $process.HasExited) {
            $process.Kill()
            $process.WaitForExit()
        }

        $process.Dispose()
    }
}

function Invoke-InstalledDuplicateSmoke {
    $firstPath = Join-Path $evidenceDirectory 'installed-duplicate-a.bin'
    $secondPath = Join-Path $evidenceDirectory 'installed-duplicate-b.bin'
    [System.IO.File]::WriteAllBytes($firstPath, [System.Text.Encoding]::UTF8.GetBytes('PCSearch installed exact duplicate smoke 602184'))
    Copy-Item -LiteralPath $firstPath -Destination $secondPath -Force
    $sourceHash = (Get-FileHash -LiteralPath $firstPath -Algorithm SHA256).Hash

    $responses = @()
    foreach ($path in @($firstPath, $secondPath)) {
        $item = Get-Item -LiteralPath $path
        if ($path.Contains('"')) { throw 'Generated duplicate smoke path contains an unsupported quote.' }
        $startInfo = [System.Diagnostics.ProcessStartInfo]::new($installedDuplicateWorker)
        $startInfo.UseShellExecute = $false
        $startInfo.CreateNoWindow = $true
        $startInfo.RedirectStandardOutput = $true
        $startInfo.RedirectStandardError = $true
        $startInfo.Arguments = '--path "{0}" --kind full --expected-size {1} --expected-modified-ticks {2}' -f `
            $path, $item.Length, $item.LastWriteTimeUtc.Ticks
        $process = [System.Diagnostics.Process]::Start($startInfo)
        if ($null -eq $process) { throw 'Installed duplicate worker could not be started.' }
        try {
            $outputTask = $process.StandardOutput.ReadToEndAsync()
            $errorTask = $process.StandardError.ReadToEndAsync()
            if (-not $process.WaitForExit(30000)) {
                if (-not $process.HasExited) { $process.Kill() }
                throw 'Installed duplicate worker did not complete within 30 seconds.'
            }

            $output = $outputTask.Result
            $errorOutput = $errorTask.Result
            if ($process.ExitCode -ne 0) { throw "Installed duplicate worker failed: $errorOutput" }
            $responses += @($output | ConvertFrom-Json)
        }
        finally {
            $process.Dispose()
        }
    }

    if (@($responses).Count -ne 2 -or
        -not $responses[0].success -or
        -not $responses[1].success -or
        $responses[0].hash -ne $sourceHash -or
        $responses[1].hash -ne $sourceHash) {
        throw "Installed duplicate worker returned an invalid exact hash."
    }

    $unchanged = $sourceHash -eq (Get-FileHash -LiteralPath $firstPath -Algorithm SHA256).Hash
    if (-not $unchanged) { throw 'Installed duplicate worker modified its source.' }
    return [pscustomobject]@{
        Success = $true
        ExactHashesMatch = $responses[0].hash -eq $responses[1].hash
        SourceUnchanged = $unchanged
        BytesRead = $responses[0].bytesRead
    }
}

function Invoke-InstalledSemanticSmoke {
    $modelHashBefore = (Get-FileHash -LiteralPath $installedSemanticModel -Algorithm SHA256).Hash
    $tokenizerHashBefore = (Get-FileHash -LiteralPath $installedSemanticTokenizer -Algorithm SHA256).Hash
    $startInfo = [System.Diagnostics.ProcessStartInfo]::new($installedSemanticWorker)
    $startInfo.UseShellExecute = $false
    $startInfo.CreateNoWindow = $true
    $startInfo.RedirectStandardOutput = $true
    $startInfo.RedirectStandardError = $true
    $arguments = @(
        '--kind', 'query',
        '--text', 'offline household electricity bill search',
        '--model', $installedSemanticModel,
        '--tokenizer', $installedSemanticTokenizer)
    if (@($arguments | Where-Object { $_.Contains('"') }).Count -ne 0) {
        throw 'Generated semantic smoke arguments contain an unsupported quote.'
    }

    $startInfo.Arguments = ($arguments | ForEach-Object { '"{0}"' -f $_ }) -join ' '
    $process = [System.Diagnostics.Process]::Start($startInfo)
    if ($null -eq $process) {
        throw 'Installed semantic worker could not be started.'
    }

    $outputTask = $process.StandardOutput.ReadToEndAsync()
    $errorTask = $process.StandardError.ReadToEndAsync()
    if (-not $process.WaitForExit(30000)) {
        if (-not $process.HasExited) { $process.Kill() }
        throw 'Installed semantic worker did not complete within 30 seconds.'
    }

    try {
        $output = $outputTask.Result
        $errorOutput = $errorTask.Result
        if ($process.ExitCode -ne 0) {
            throw "Installed semantic worker failed: $errorOutput"
        }

        $response = $output | ConvertFrom-Json
        if (-not $response.success -or $response.embedding.Count -ne 384) {
            throw "Installed semantic worker returned an invalid result: $output"
        }

        $squaredNorm = 0.0
        foreach ($value in $response.embedding) { $squaredNorm += [double]$value * [double]$value }
        $norm = [Math]::Sqrt($squaredNorm)
        if ($norm -lt 0.999 -or $norm -gt 1.001) {
            throw "Installed semantic worker returned a non-normalized vector: $norm"
        }

        $unchanged = $modelHashBefore -eq (Get-FileHash -LiteralPath $installedSemanticModel -Algorithm SHA256).Hash -and
            $tokenizerHashBefore -eq (Get-FileHash -LiteralPath $installedSemanticTokenizer -Algorithm SHA256).Hash
        if (-not $unchanged) {
            throw 'Installed semantic worker modified a bundled model asset.'
        }

        return [pscustomobject]@{
            Success = $true
            AssetsUnchanged = $unchanged
            Dimensions = $response.embedding.Count
            Norm = $norm
        }
    }
    finally {
        $process.Dispose()
    }
}

function Invoke-InstalledVisualSmoke {
    Add-Type -AssemblyName System.Drawing
    $imagePath = Join-Path $evidenceDirectory 'installed-visual-red-car.png'
    $bitmap = [System.Drawing.Bitmap]::new(900, 900)
    $graphics = [System.Drawing.Graphics]::FromImage($bitmap)
    try {
        $graphics.Clear([System.Drawing.Color]::LightSkyBlue)
        $graphics.FillRectangle([System.Drawing.Brushes]::DodgerBlue, 0, 470, 900, 430)
        $graphics.FillRectangle([System.Drawing.Brushes]::Red, 180, 500, 540, 210)
        $graphics.FillEllipse([System.Drawing.Brushes]::Black, 240, 650, 140, 140)
        $graphics.FillEllipse([System.Drawing.Brushes]::Black, 550, 650, 140, 140)
        $bitmap.Save($imagePath, [System.Drawing.Imaging.ImageFormat]::Png)
    }
    finally {
        $graphics.Dispose()
        $bitmap.Dispose()
    }

    $sourceHash = (Get-FileHash -LiteralPath $imagePath -Algorithm SHA256).Hash
    $textModelHash = (Get-FileHash -LiteralPath $installedVisualTextModel -Algorithm SHA256).Hash
    $visionModelHash = (Get-FileHash -LiteralPath $installedVisualVisionModel -Algorithm SHA256).Hash
    $tokenizerHash = (Get-FileHash -LiteralPath $installedVisualTokenizer -Algorithm SHA256).Hash
    $startInfo = [System.Diagnostics.ProcessStartInfo]::new($installedVisualWorker)
    $startInfo.UseShellExecute = $false
    $startInfo.CreateNoWindow = $true
    $startInfo.RedirectStandardInput = $true
    $startInfo.RedirectStandardOutput = $true
    $startInfo.RedirectStandardError = $true
    $arguments = @(
        '--serve',
        '--text-model', $installedVisualTextModel,
        '--vision-model', $installedVisualVisionModel,
        '--tokenizer', $installedVisualTokenizer,
        '--idle-seconds', '30')
    if (@($arguments | Where-Object { $_.Contains('"') }).Count -ne 0) {
        throw 'Generated visual smoke arguments contain an unsupported quote.'
    }
    $startInfo.Arguments = ($arguments | ForEach-Object { '"{0}"' -f $_ }) -join ' '
    $process = [System.Diagnostics.Process]::Start($startInfo)
    if ($null -eq $process) { throw 'Installed visual worker could not be started.' }
    try {
        $image = Get-Item -LiteralPath $imagePath
        $arabicTextQuery = -join ([char[]]@(
            0x0635, 0x0648, 0x0631, 0x0629, 0x0020,
            0x0641, 0x064A, 0x0647, 0x0627, 0x0020,
            0x0639, 0x0631, 0x0628, 0x064A, 0x0629, 0x0020,
            0x062D, 0x0645, 0x0631, 0x0627, 0x0020,
            0x0639, 0x0644, 0x0649, 0x0020,
            0x0627, 0x0644, 0x0628, 0x062D, 0x0631
        ))
        $textRequest = [ordered]@{ kind = 0; text = $arabicTextQuery } | ConvertTo-Json -Compress
        $imageRequest = [ordered]@{
            kind = 1
            imagePath = $image.FullName
            expectedSize = $image.Length
            expectedModifiedUtcTicks = $image.LastWriteTimeUtc.Ticks
        } | ConvertTo-Json -Compress
        $requestBytes = [System.Text.UTF8Encoding]::new($false).GetBytes("$textRequest`n$imageRequest`n")
        $process.StandardInput.BaseStream.Write($requestBytes, 0, $requestBytes.Length)
        $process.StandardInput.BaseStream.Flush()
        $process.StandardInput.Close()
        $outputTask = $process.StandardOutput.ReadToEndAsync()
        $errorTask = $process.StandardError.ReadToEndAsync()
        if (-not $process.WaitForExit(120000)) {
            if (-not $process.HasExited) { $process.Kill() }
            throw 'Installed visual worker did not complete within 120 seconds.'
        }
        $output = $outputTask.Result
        $errorOutput = $errorTask.Result
        if ($process.ExitCode -ne 0) { throw "Installed visual worker failed: $errorOutput" }
        $responses = @($output -split "`r?`n" | Where-Object { -not [string]::IsNullOrWhiteSpace($_) } | ForEach-Object { $_ | ConvertFrom-Json })
        if ($responses.Count -ne 2 -or -not $responses[0].success -or -not $responses[1].success -or
            $responses[0].embedding.Count -ne 768 -or $responses[1].embedding.Count -ne 768) {
            throw "Installed visual worker returned an invalid result: $output"
        }
        $norms = foreach ($response in $responses) {
            $squaredNorm = 0.0
            foreach ($value in $response.embedding) { $squaredNorm += [double]$value * [double]$value }
            [Math]::Sqrt($squaredNorm)
        }
        if (@($norms | Where-Object { $_ -lt 0.999 -or $_ -gt 1.001 }).Count -ne 0) {
            throw "Installed visual worker returned a non-normalized vector: $($norms -join ', ')"
        }
        $unchanged = $sourceHash -eq (Get-FileHash -LiteralPath $imagePath -Algorithm SHA256).Hash -and
            $textModelHash -eq (Get-FileHash -LiteralPath $installedVisualTextModel -Algorithm SHA256).Hash -and
            $visionModelHash -eq (Get-FileHash -LiteralPath $installedVisualVisionModel -Algorithm SHA256).Hash -and
            $tokenizerHash -eq (Get-FileHash -LiteralPath $installedVisualTokenizer -Algorithm SHA256).Hash
        if (-not $unchanged) { throw 'Installed visual worker modified a source or model asset.' }
        return [pscustomobject]@{
            Success = $true
            TextDimensions = $responses[0].embedding.Count
            ImageDimensions = $responses[1].embedding.Count
            TextNorm = $norms[0]
            ImageNorm = $norms[1]
            AssetsAndSourceUnchanged = $unchanged
        }
    }
    finally {
        $process.Dispose()
    }
}

function Invoke-InstalledFaceSmoke {
    $sourcePath = Join-Path $evidenceDirectory 'installed-face-group.png'
    Copy-Item -LiteralPath (Join-Path $repositoryRoot 'test-data\face-fixtures\fictional-group-three.png') `
        -Destination $sourcePath -Force
    $source = Get-Item -LiteralPath $sourcePath
    $sourceHash = (Get-FileHash -LiteralPath $sourcePath -Algorithm SHA256).Hash
    $detectorHash = (Get-FileHash -LiteralPath $installedFaceDetector -Algorithm SHA256).Hash
    $recognizerHash = (Get-FileHash -LiteralPath $installedFaceRecognizer -Algorithm SHA256).Hash
    $startInfo = [System.Diagnostics.ProcessStartInfo]::new($installedFaceWorker)
    $startInfo.UseShellExecute = $false
    $startInfo.CreateNoWindow = $true
    $startInfo.RedirectStandardInput = $true
    $startInfo.RedirectStandardOutput = $true
    $startInfo.RedirectStandardError = $true
    $arguments = @('--serve', '--detector', $installedFaceDetector, '--recognizer', $installedFaceRecognizer, '--idle-seconds', '30')
    if (@($arguments | Where-Object { $_.Contains('"') }).Count -ne 0) {
        throw 'Generated face smoke arguments contain an unsupported quote.'
    }
    $startInfo.Arguments = ($arguments | ForEach-Object { '"{0}"' -f $_ }) -join ' '
    $process = [System.Diagnostics.Process]::Start($startInfo)
    if ($null -eq $process) { throw 'Installed face worker could not be started.' }
    try {
        $request = [ordered]@{
            imagePath = $source.FullName
            expectedSize = $source.Length
            expectedModifiedUtcTicks = $source.LastWriteTimeUtc.Ticks
        } | ConvertTo-Json -Compress
        $requestBytes = [System.Text.UTF8Encoding]::new($false).GetBytes("$request`n")
        $process.StandardInput.BaseStream.Write($requestBytes, 0, $requestBytes.Length)
        $process.StandardInput.BaseStream.Flush()
        $process.StandardInput.Close()
        $outputTask = $process.StandardOutput.ReadToEndAsync()
        $errorTask = $process.StandardError.ReadToEndAsync()
        if (-not $process.WaitForExit(120000)) {
            if (-not $process.HasExited) { $process.Kill() }
            throw 'Installed face worker did not complete within 120 seconds.'
        }
        $output = $outputTask.Result
        $errorOutput = $errorTask.Result
        if ($process.ExitCode -ne 0) { throw "Installed face worker failed: $errorOutput" }
        $response = @($output -split "`r?`n" | Where-Object { -not [string]::IsNullOrWhiteSpace($_) } | ForEach-Object { $_ | ConvertFrom-Json })[0]
        if ($null -eq $response -or -not $response.success -or $response.faces.Count -lt 3 -or
            @($response.faces | Where-Object { $_.embedding.Count -ne 256 }).Count -ne 0) {
            throw "Installed face worker returned an invalid result: $output"
        }
        $unchanged = $sourceHash -eq (Get-FileHash -LiteralPath $sourcePath -Algorithm SHA256).Hash -and
            $detectorHash -eq (Get-FileHash -LiteralPath $installedFaceDetector -Algorithm SHA256).Hash -and
            $recognizerHash -eq (Get-FileHash -LiteralPath $installedFaceRecognizer -Algorithm SHA256).Hash
        if (-not $unchanged) { throw 'Installed face worker modified its source or model asset.' }
        return [pscustomobject]@{
            Success = $true
            FacesDetected = $response.faces.Count
            Dimensions = $response.faces[0].embedding.Count
            AssetsAndSourceUnchanged = $unchanged
        }
    }
    finally {
        $process.Dispose()
    }
}

function Invoke-InstalledMediaSmoke {
    $sourcePath = Join-Path $evidenceDirectory 'installed-media-meeting.wav'
    Copy-Item -LiteralPath (Join-Path $repositoryRoot 'test-data\media-fixtures\remote-config-meeting.wav') `
        -Destination $sourcePath -Force
    $source = Get-Item -LiteralPath $sourcePath
    $sourceHash = (Get-FileHash -LiteralPath $sourcePath -Algorithm SHA256).Hash
    $modelHash = (Get-FileHash -LiteralPath $installedMediaModel -Algorithm SHA256).Hash
    $startInfo = [System.Diagnostics.ProcessStartInfo]::new($installedMediaWorker)
    $startInfo.UseShellExecute = $false
    $startInfo.CreateNoWindow = $true
    $startInfo.RedirectStandardInput = $true
    $startInfo.RedirectStandardOutput = $true
    $startInfo.RedirectStandardError = $true
    $arguments = @('--serve', '--model', $installedMediaModel, '--idle-seconds', '30')
    if (@($arguments | Where-Object { $_.Contains('"') }).Count -ne 0) {
        throw 'Generated media smoke arguments contain an unsupported quote.'
    }
    $startInfo.Arguments = ($arguments | ForEach-Object { '"{0}"' -f $_ }) -join ' '
    $process = [System.Diagnostics.Process]::Start($startInfo)
    if ($null -eq $process) { throw 'Installed media worker could not be started.' }
    try {
        $request = [ordered]@{
            sourcePath = $source.FullName
            expectedSize = $source.Length
            expectedModifiedUtcTicks = $source.LastWriteTimeUtc.Ticks
        } | ConvertTo-Json -Compress
        $requestBytes = [System.Text.UTF8Encoding]::new($false).GetBytes("$request`n")
        $process.StandardInput.BaseStream.Write($requestBytes, 0, $requestBytes.Length)
        $process.StandardInput.BaseStream.Flush()
        $process.StandardInput.Close()
        $outputTask = $process.StandardOutput.ReadToEndAsync()
        $errorTask = $process.StandardError.ReadToEndAsync()
        if (-not $process.WaitForExit(120000)) {
            if (-not $process.HasExited) { $process.Kill() }
            throw 'Installed media worker did not complete within 120 seconds.'
        }
        $output = $outputTask.Result
        $errorOutput = $errorTask.Result
        if ($process.ExitCode -ne 0) { throw "Installed media worker failed: $errorOutput" }
        $response = @($output -split "`r?`n" | Where-Object { -not [string]::IsNullOrWhiteSpace($_) } | ForEach-Object { $_ | ConvertFrom-Json })[0]
        if ($null -eq $response -or -not $response.success -or $response.durationMilliseconds -lt 8000 -or
            $response.segments.Count -lt 1 -or -not (($response.segments.text -join ' ') -match 'Remote Config')) {
            throw "Installed media worker returned an invalid transcript: $output"
        }
        $unchanged = $sourceHash -eq (Get-FileHash -LiteralPath $sourcePath -Algorithm SHA256).Hash -and
            $modelHash -eq (Get-FileHash -LiteralPath $installedMediaModel -Algorithm SHA256).Hash
        if (-not $unchanged) { throw 'Installed media worker modified its source or model asset.' }
        return [pscustomobject]@{
            Success = $true
            DurationMilliseconds = $response.durationMilliseconds
            SegmentCount = $response.segments.Count
            AssetsAndSourceUnchanged = $unchanged
        }
    }
    finally {
        $process.Dispose()
    }
}

$uninstallCompleted = $false
$reinstallCompleted = $false
try {
    Invoke-Setup 'upgrade'
    $upgradeState = Get-InstalledState
    Assert-InstalledState $upgradeState
    $upgradeUiSmoke = Invoke-InstalledUiSmoke
    $upgradeOcrSmoke = Invoke-InstalledOcrSmoke
    $upgradeSemanticSmoke = Invoke-InstalledSemanticSmoke
    $upgradeVisualSmoke = Invoke-InstalledVisualSmoke
    $upgradeFaceSmoke = Invoke-InstalledFaceSmoke
    $upgradeMediaSmoke = Invoke-InstalledMediaSmoke
    $upgradeDuplicateSmoke = Invoke-InstalledDuplicateSmoke

    if (-not (Test-Path -LiteralPath $uninstaller)) {
        throw "Uninstaller not found: $uninstaller"
    }

    $uninstallLog = Join-Path $evidenceDirectory 'uninstall.log'
    $uninstallArguments = @('/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART', ('/LOG="' + $uninstallLog + '"'))
    $uninstallProcess = Start-Process -FilePath $uninstaller -ArgumentList $uninstallArguments -Wait -PassThru
    if ($uninstallProcess.ExitCode -ne 0) {
        throw "Uninstall failed with exit code $($uninstallProcess.ExitCode). See $uninstallLog"
    }

    $uninstallCompleted = $true
    $uninstallRemovedPayload = -not (Test-Path -LiteralPath $installedApp)
    $uninstallRemovedService = $null -eq (Get-CimInstance Win32_Service -Filter "Name='PCSearchJournal'" -ErrorAction SilentlyContinue)
    $userDataPreserved = Test-Path -LiteralPath $sentinel
    if (-not $uninstallRemovedPayload -or -not $uninstallRemovedService -or -not $userDataPreserved) {
        throw 'Uninstall did not remove the machine payload/service while preserving per-user data.'
    }

    Invoke-Setup 'reinstall'
    $reinstallCompleted = $true
    $reinstallState = Get-InstalledState
    Assert-InstalledState $reinstallState
    $reinstallUiSmoke = Invoke-InstalledUiSmoke
    $reinstallOcrSmoke = Invoke-InstalledOcrSmoke
    $reinstallSemanticSmoke = Invoke-InstalledSemanticSmoke
    $reinstallVisualSmoke = Invoke-InstalledVisualSmoke
    $reinstallFaceSmoke = Invoke-InstalledFaceSmoke
    $reinstallMediaSmoke = Invoke-InstalledMediaSmoke
    $reinstallDuplicateSmoke = Invoke-InstalledDuplicateSmoke

    $artifact = Get-Item -LiteralPath $installer
    $result = [ordered]@{
        completedUtc = [DateTime]::UtcNow.ToString('o')
        installer = $artifact.FullName
        installerSizeBytes = $artifact.Length
        installerSha256 = (Get-FileHash -LiteralPath $installer -Algorithm SHA256).Hash
        upgradeState = $upgradeState
        upgradeUiSmoke = $upgradeUiSmoke
        upgradeOcrSmoke = $upgradeOcrSmoke
        upgradeSemanticSmoke = $upgradeSemanticSmoke
        upgradeVisualSmoke = $upgradeVisualSmoke
        upgradeFaceSmoke = $upgradeFaceSmoke
        upgradeMediaSmoke = $upgradeMediaSmoke
        upgradeDuplicateSmoke = $upgradeDuplicateSmoke
        uninstallRemovedPayload = $uninstallRemovedPayload
        uninstallRemovedService = $uninstallRemovedService
        userDataPreserved = $userDataPreserved
        reinstallState = $reinstallState
        reinstallUiSmoke = $reinstallUiSmoke
        reinstallOcrSmoke = $reinstallOcrSmoke
        reinstallSemanticSmoke = $reinstallSemanticSmoke
        reinstallVisualSmoke = $reinstallVisualSmoke
        reinstallFaceSmoke = $reinstallFaceSmoke
        reinstallMediaSmoke = $reinstallMediaSmoke
        reinstallDuplicateSmoke = $reinstallDuplicateSmoke
    }
    $resultPath = Join-Path $evidenceDirectory 'result.json'
    $result | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $resultPath -Encoding utf8
    if (Test-Path -LiteralPath $failureResultPath) {
        Remove-Item -LiteralPath $failureResultPath -Force
    }

    Write-Output $resultPath
}
catch {
    $failure = [ordered]@{
        failedUtc = [DateTime]::UtcNow.ToString('o')
        message = $_.Exception.Message
        exception = $_.Exception.ToString()
        scriptStackTrace = $_.ScriptStackTrace
        uninstallCompleted = $uninstallCompleted
        reinstallCompleted = $reinstallCompleted
    }
    $failure | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $failureResultPath -Encoding utf8

    if ($uninstallCompleted -and -not $reinstallCompleted -and -not (Test-Path -LiteralPath $installedApp)) {
        try {
            Invoke-Setup 'reinstall-after-failure'
        }
        catch {
            Write-Warning "Automatic restore failed: $_"
        }
    }

    throw
}
finally {
    if (Test-Path -LiteralPath $sentinel) {
        Remove-Item -LiteralPath $sentinel -Force
    }
}
