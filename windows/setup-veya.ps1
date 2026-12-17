# One-time conversion. Runtime reads only the installed ONNX directory.
param(
    [string]$VeyaRoot = $env:VeyaRoot,
    [string]$Python,
    [string]$TempRoot = (Join-Path (Split-Path $PSScriptRoot -Parent) ".tmp\veya"),
    [switch]$Offline
)

$ErrorActionPreference = "Stop"
$destination = Join-Path $env:LOCALAPPDATA "Clicky\models\veya\english"
if (Test-Path -LiteralPath $destination) {
    foreach ($name in @("model.onnx", "model.onnx.data", "tokenizer\tokenizer.json", "rl_agent_config.json")) {
        $artifact = Join-Path $destination $name
        if (-not (Test-Path -LiteralPath $artifact -PathType Leaf) -or (Get-Item -LiteralPath $artifact).Length -eq 0) {
            throw "Incomplete model at $destination. Move it aside before retrying."
        }
    }
    Write-Host "Veya already installed at $destination"
    return
}

if (!$VeyaRoot) {
    $VeyaRoot = Join-Path $PSScriptRoot "..\..\Laya-Pro"
    if (!(Test-Path -LiteralPath (Join-Path $VeyaRoot "veya-dotnet\src\Veya\Veya.csproj"))) {
        $VeyaRoot = Join-Path $PSScriptRoot "..\..\Veya"
    }
}
$exporter = Join-Path $VeyaRoot "veya-dotnet\tools\export_onnx.py"
if (!(Test-Path -LiteralPath $exporter)) { throw "Specify -VeyaRoot pointing to your tgundhus/Veya checkout." }
if (!$Python) { $Python = Join-Path $VeyaRoot ".venv\Scripts\python.exe" }
if (!(Test-Path -LiteralPath $Python)) {
    throw "Pass -Python with an interpreter set up as described in Veya's veya-dotnet/MODELS.md."
}

$revision = "7b928d828b7b0e022f929d9bd2e44165aa270148"
$stage = Join-Path $TempRoot ([Guid]::NewGuid().ToString("N"))
New-Item -ItemType Directory -Path $stage | Out-Null
$export = Join-Path $stage "english"
$optimized = Join-Path $stage "int8"
$original = @{}
foreach ($name in @("TEMP", "TMP", "HF_HUB_OFFLINE", "OMP_NUM_THREADS", "PYTHONUTF8")) {
    $original[$name] = [Environment]::GetEnvironmentVariable($name)
}
try {
    $env:TEMP = $stage
    $env:TMP = $stage
    $env:OMP_NUM_THREADS = "4"
    $env:PYTHONUTF8 = "1"
    if ($Offline) { $env:HF_HUB_OFFLINE = "1" }
    & $Python -B $exporter --model english --revision $revision --out $stage
    if ($LASTEXITCODE -ne 0) { throw "Veya ONNX export failed." }

    Write-Host "Optimizing the English model for the local CPU..."
    New-Item -ItemType Directory -Path $optimized | Out-Null
    Copy-Item -LiteralPath (Join-Path $export "tokenizer"), (Join-Path $export "rl_agent_config.json") -Destination $optimized -Recurse
    @"
from pathlib import Path
import sys
import onnx
from onnxruntime.quantization import quantize_dynamic, QuantType

source, target = map(Path, sys.argv[1:])
model = onnx.load(source / 'model.onnx', load_external_data=False)
# ORT transposes Gemm weights during graph rewriting. Drop duplicate, stale
# shape metadata for these weights so shape inference uses the actual tensors.
weights = {node.input[1] for node in model.graph.node if node.op_type == 'Gemm'}
for entry in list(model.graph.value_info):
    if entry.name in weights:
        model.graph.value_info.remove(entry)
onnx.save(model, source / 'prepared.onnx')
quantize_dynamic(source / 'prepared.onnx', target / 'model.onnx',
                 weight_type=QuantType.QInt8, op_types_to_quantize=['MatMul'],
                 per_channel=True, use_external_data_format=True)
onnx.checker.check_model(str(target / 'model.onnx'))
"@ | & $Python -B - $export $optimized
    if ($LASTEXITCODE -ne 0) { throw "Veya model optimization failed." }

    New-Item -ItemType Directory -Path (Split-Path $destination -Parent) -Force | Out-Null
    if (Test-Path -LiteralPath $destination) { throw "The destination already exists at $destination." }
    Move-Item -LiteralPath $optimized -Destination $destination
    Write-Host "Veya installed at $destination"
}
finally {
    foreach ($name in $original.Keys) { [Environment]::SetEnvironmentVariable($name, $original[$name]) }
    # The exported full-precision sidecar is large and is only needed for conversion.
    $sidecar = Join-Path $export "model.onnx.data"
    if (Test-Path -LiteralPath $sidecar) { Remove-Item -LiteralPath $sidecar }
}
