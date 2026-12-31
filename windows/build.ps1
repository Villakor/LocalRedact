param([string]$OcrDirectory, [string]$RuntimeVersion = "10.0.16")
$ErrorActionPreference = "Stop"
if (!$OcrDirectory) {
    $OcrDirectory = Join-Path $PSScriptRoot "build\ocr"
    if (!(Test-Path -LiteralPath (Join-Path $OcrDirectory "tesseract.exe"))) {
        throw "Сначала подготовьте OCR по инструкции BUILD.md или задайте -OcrDirectory."
    }
}
$Architecture = "x64"
$revision = "8152"
$hash = "cee2b0e9990bc67c0721774932961b9dbf2766046c10eec925acd4cfba6fdfe3"
$destination = Join-Path $PSScriptRoot "dist\single-file-win-$Architecture"
$temp = Join-Path ([System.IO.Path]::GetTempPath()) ("LocalRedact-build-" + [guid]::NewGuid().ToString("N"))
try {
    New-Item -ItemType Directory -Path $temp | Out-Null
    $asset = Join-Path $temp "pdfium.tgz"
    Invoke-WebRequest "https://github.com/bblanchon/pdfium-binaries/releases/download/chromium/$revision/pdfium-win-$Architecture.tgz" -OutFile $asset
    if ((Get-FileHash $asset -Algorithm SHA256).Hash.ToLowerInvariant() -ne $hash) {
        throw "Контрольная сумма PDFium не совпадает."
    }
    tar.exe -xzf $asset -C $temp
    if ($LASTEXITCODE -ne 0) { throw "Не удалось распаковать PDFium." }
    $pdfium = Join-Path $temp "bin\pdfium.dll"
    $OcrDirectory = (Resolve-Path -LiteralPath $OcrDirectory).Path
    foreach ($required in @("tesseract.exe", "tessdata\rus.traineddata", "tessdata\eng.traineddata")) {
        if (!(Test-Path -LiteralPath (Join-Path $OcrDirectory $required) -PathType Leaf)) {
            throw "В каталоге OCR нет файла $required."
        }
    }
    $ocr = Join-Path $temp "Ocr.zip"
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    [System.IO.Compression.ZipFile]::CreateFromDirectory($OcrDirectory, $ocr)
    dotnet publish (Join-Path $PSScriptRoot "App\LocalRedact.csproj") -c Release -r "win-$Architecture" --self-contained true "-p:RuntimeFrameworkVersion=$RuntimeVersion" -o $destination "-p:PdfiumLibrary=$pdfium" "-p:OcrArchive=$ocr"
    if ($LASTEXITCODE -ne 0) { throw "Не удалось собрать LocalRedact." }
    Write-Host (Join-Path $destination "LocalRedactCommunity.exe")
}
finally {
    if (Test-Path -LiteralPath $temp) { Remove-Item -LiteralPath $temp -Recurse -Force }
}
