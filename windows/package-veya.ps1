# Release packaging only. End users install the verified archive from Glide.
param(
    [Parameter(Mandatory=$true)][string]$Destination,
    [string]$Source = (Join-Path $env:LOCALAPPDATA "Clicky\models\veya\english"),
    [string]$VeyaRoot = $env:VeyaRoot
)

$ErrorActionPreference = "Stop"
$Source = (Resolve-Path -LiteralPath $Source).ProviderPath
$Destination = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Destination)
if (!$VeyaRoot) {
    $VeyaRoot = Join-Path $PSScriptRoot "..\..\Laya-Pro"
    if (!(Test-Path -LiteralPath $VeyaRoot)) { $VeyaRoot = Join-Path $PSScriptRoot "..\..\Veya" }
}
$license = Get-Content -LiteralPath (Join-Path $VeyaRoot "LICENSE") -Raw
if ($license -notmatch "Apache License\s+Version 2.0") { throw "Expected Veya's Apache 2.0 license." }

# Include only the published model inputs, never generated tokenizer caches or settings.
$files = [ordered]@{
    "model.onnx" = "4E1C800655A07EED0A7C651297F240911530F8B24C1FC3DAD57F37F2A726D5B4"
    "model.onnx.data" = "627E84B68CA65A3108F63BAB52E0C8C0164E3DC275A68378FAA08992B1678A32"
    "tokenizer/tokenizer.json" = "6C8AAA9A542084F2457EAB775D4EEB51F92A70C0FD9DE28D5EDB0DDEC3C08D30"
    "rl_agent_config.json" = "AE287B56BBCF5F8C4F4541AE9DFD00C914C4C48B940B8398C3058AF37BA92BBD"
}
foreach ($name in $files.Keys) {
    if ((Get-FileHash -LiteralPath (Join-Path $Source $name) -Algorithm SHA256).Hash -ne $files[$name]) {
        throw "Different Veya artifact at $name. Verify the export and update both the release and Glide pins together."
    }
}

Add-Type -AssemblyName System.IO.Compression.FileSystem
$folder = [System.IO.Directory]::CreateDirectory($Destination).FullName
$archive = Join-Path $folder "veya-english-int8.zip"
$temporary = Join-Path $folder ("veya-" + [Guid]::NewGuid().ToString("N") + ".tmp")
try {
    $zip = [System.IO.Compression.ZipFile]::Open($temporary, "Create")
    try {
        foreach ($name in $files.Keys) {
            $entry = $zip.CreateEntry($name, [System.IO.Compression.CompressionLevel]::Optimal)
            $entry.LastWriteTime = [DateTimeOffset]::new(2026, 1, 1, 0, 0, 0, [TimeSpan]::Zero)
            $inputFile = [System.IO.File]::OpenRead((Join-Path $Source $name))
            try {
                $output = $entry.Open()
                try { $inputFile.CopyTo($output) } finally { $output.Dispose() }
            } finally { $inputFile.Dispose() }
        }
    } finally { $zip.Dispose() }
    @"
Glide includes the English Laya checkpoint from Convai Innovations.
https://huggingface.co/convaiinnovations/laya/tree/7b928d828b7b0e022f929d9bd2e44165aa270148
Modified for Glide by exporting to ONNX with Veya and quantizing MatMul weights to INT8.

$license
"@ | Set-Content -LiteralPath (Join-Path $folder "VEYA-NOTICE.txt") -Encoding UTF8
    if (Test-Path -LiteralPath $archive) {
        [System.IO.File]::Replace($temporary, $archive, [NullString]::Value)
    } else {
        [System.IO.File]::Move($temporary, $archive)
    }
    Get-Item -LiteralPath $archive
} finally {
    if (Test-Path -LiteralPath $temporary) { Remove-Item -LiteralPath $temporary }
}
