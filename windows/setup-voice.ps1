# Install the local English speech model once. Clicky never downloads it at runtime.
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$modelName = 'vosk-model-small-en-us-0.15'
$expectedHash = '30F26242C4EB449F948E42CB302DD7A686CB29A3423A8367F99FF41780942498'
$models = Join-Path $env:LOCALAPPDATA 'Clicky\models'
$destination = Join-Path $models $modelName

if (Test-Path -LiteralPath $destination) {
    foreach ($file in @('am\final.mdl', 'conf\model.conf', 'graph\HCLr.fst', 'graph\Gr.fst', 'ivector\final.ie')) {
        if (-not (Test-Path -LiteralPath (Join-Path $destination $file) -PathType Leaf)) {
            throw "Incomplete speech model at $destination. Move that directory aside and run setup again."
        }
    }
    Write-Host "Speech model already installed at $destination"
    return
}

$cache = Join-Path (Split-Path $PSScriptRoot -Parent) '.tmp\voice'
New-Item -Path $cache -ItemType Directory -Force | Out-Null
$archive = Join-Path $cache "$modelName.zip"
if (-not (Test-Path -LiteralPath $archive) -or (Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash -ne $expectedHash) {
    Write-Host 'Downloading the 40 MB English Vosk model ...'
    Invoke-WebRequest -Uri "https://alphacephei.com/vosk/models/$modelName.zip" -UseBasicParsing -OutFile $archive
}
if ((Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash -ne $expectedHash) {
    throw "Speech model download failed SHA-256 verification. No model installed."
}
Expand-Archive -LiteralPath $archive -DestinationPath $models
Write-Host "Speech model installed at $destination"
