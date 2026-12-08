param(
    [switch]$SkipValidation
)

$ErrorActionPreference = "Stop"
$Root = $PSScriptRoot
Push-Location $Root

try {
    $WixDir = Join-Path $Root "tools\wix314"
    $PayloadDir = Join-Path $Root "installer\payload"
    $CrispDir = Join-Path $PayloadDir "crispasr"
    $ModelsDir = Join-Path $PayloadDir "models"
    $ShimDir = Join-Path $PayloadDir "shim"
    $ObjDir = Join-Path $Root "installer\obj"
    $DistDir = Join-Path $Root "dist"

    New-Item -ItemType Directory -Force -Path $WixDir, $CrispDir, $ModelsDir, $ShimDir, $ObjDir, $DistDir | Out-Null

    if (-not (Test-Path (Join-Path $WixDir "candle.exe"))) {
        Write-Host "Downloading WiX Toolset v3.14..."
        $wixZip = Join-Path $Root "tools\wix314-binaries.zip"
        curl.exe -L -f -o $wixZip "https://github.com/wixtoolset/wix3/releases/download/wix3141rtm/wix314-binaries.zip"
        if ($LASTEXITCODE -ne 0) { throw "Failed to download WiX 3.14" }
        Expand-Archive -Path $wixZip -DestinationPath $WixDir -Force
        Remove-Item $wixZip -Force
    }

    if (-not (Test-Path (Join-Path $CrispDir "crispasr.exe"))) {
        Write-Host "Downloading CrispASR v0.8.57 (Windows x64 CPU)..."
        $crispZip = Join-Path $Root "installer\crispasr-cpu.zip"
        $tmpExtract = Join-Path $PayloadDir "_crisp_tmp"
        New-Item -ItemType Directory -Force -Path $tmpExtract | Out-Null
        curl.exe -L -f -o $crispZip "https://github.com/CrispStrobe/CrispASR/releases/download/v0.8.57/crispasr-windows-x86_64-cpu.zip"
        if ($LASTEXITCODE -ne 0) { throw "Failed to download CrispASR" }
        Expand-Archive -Path $crispZip -DestinationPath $tmpExtract -Force
        Remove-Item $crispZip -Force

        $nested = Get-ChildItem $tmpExtract -Directory | Select-Object -First 1
        if ($nested -and (Test-Path (Join-Path $nested.FullName "crispasr.exe"))) {
            Copy-Item (Join-Path $nested.FullName "*") $CrispDir -Recurse -Force
        } else {
            Copy-Item (Join-Path $tmpExtract "*") $CrispDir -Recurse -Force
        }
        Remove-Item $tmpExtract -Recurse -Force
    }

    $vadBin = Join-Path $ModelsDir "ggml-silero-v6.3.0.bin"
    if (-not (Test-Path $vadBin)) {
        Write-Host "Downloading Silero VAD v6.3.0..."
        curl.exe -L -f -o $vadBin "https://huggingface.co/cstr/silero-vad-GGUF/resolve/baa429e63d02402131ff3ed4369e9b40d4981627/ggml-silero-v6.3.0.bin"
        if ($LASTEXITCODE -ne 0) { throw "Failed to download Silero VAD" }
    }

    $csc = "C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
    if (-not (Test-Path $csc)) { throw "csc.exe not found at $csc" }

    Write-Host "Compiling whisper-faster.exe shim..."
    & $csc /nologo /target:exe /optimize+ /platform:x64 /out:(Join-Path $ShimDir "whisper-faster.exe") (Join-Path $Root "installer\src\PotPlayerCohereShim.cs")
    if ($LASTEXITCODE -ne 0) { throw "Shim compilation failed" }

    Write-Host "Compiling SetupHelper.exe..."
    & $csc /nologo /target:exe /optimize+ /platform:x64 /out:(Join-Path $PayloadDir "SetupHelper.exe") (Join-Path $Root "installer\src\SetupHelper.cs")
    if ($LASTEXITCODE -ne 0) { throw "SetupHelper compilation failed" }

    Write-Host "Building MSI with WiX v3.14..."
    & (Join-Path $WixDir "candle.exe") -nologo -arch x64 -ext WixUIExtension -ext WixUtilExtension -out (Join-Path $ObjDir "Product.wixobj") (Join-Path $Root "installer\Product.wxs")
    if ($LASTEXITCODE -ne 0) { throw "candle.exe failed" }

    $msiOut = Join-Path $DistDir "PotPlayer-CohereTranscribe2-Setup-1.0.0-x64.msi"
    $lightArgs = @("-nologo", "-ext", "WixUIExtension", "-ext", "WixUtilExtension", "-cultures:en-us")
    if ($SkipValidation) { $lightArgs += "-sval" }
    $lightArgs += @("-out", $msiOut, (Join-Path $ObjDir "Product.wixobj"))

    & (Join-Path $WixDir "light.exe") @lightArgs
    if ($LASTEXITCODE -ne 0) { throw "light.exe failed" }

    Write-Host "Built: $msiOut"
    Get-FileHash $msiOut -Algorithm SHA256 | Format-List
}
finally {
    Pop-Location
}
