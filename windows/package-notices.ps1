#requires -Version 7.2
# Assemble the offline notices from a fresh self-contained publish and its restored dependencies.
param(
    [Parameter(Mandatory=$true)][string]$Destination,
    [Parameter(Mandatory=$true)][string]$AssetsFile
)
$ErrorActionPreference = 'Stop'
$Destination = (Resolve-Path -LiteralPath $Destination).ProviderPath
$assets = Get-Content -Raw -LiteralPath $AssetsFile | ConvertFrom-Json -AsHashtable
$deps = Get-Content -Raw -LiteralPath (Join-Path $Destination 'Glide.deps.json') | ConvertFrom-Json -AsHashtable
$directory = Join-Path $Destination 'Notices'
if (Test-Path -LiteralPath $directory) { throw 'Create the notices in a fresh publish directory.' }
$null = [IO.Directory]::CreateDirectory($directory)
foreach ($file in 'README.txt', 'MIT.txt', 'OpenBLAS-LAPACK.txt', 'libwinpthread.txt') {
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot "Notices\$file") -Destination $directory
}
Copy-Item -LiteralPath (Join-Path $PSScriptRoot '..\LICENSE') -Destination (Join-Path $directory 'Clicky-LICENSE.txt')

# The .deps.json file includes the runtime packs, but the Whisper native libraries
# are linked as individual files. Read their versions from the same restore.
$packages = @{}
foreach ($key in $deps.libraries.Keys) {
    $name, $version = $key -split '/', 2
    if ($name -in 'Glide', 'Veya.Onnx.Reference') { continue }
    $packages[($name -replace '^runtimepack\.', '')] = $version
}
foreach ($key in $assets.libraries.Keys) {
    $name, $version = $key -split '/', 2
    if ($name -in 'Whisper.net.Runtime', 'Whisper.net.Runtime.Vulkan') { $packages[$name] = $version }
}
function Copy-PackageNotice([string]$Name, [string]$File, [string]$OutputName) {
    foreach ($folder in $assets.packageFolders.Keys) {
        $path = Join-Path $folder $Name $packages[$Name] $File
        if (Test-Path -LiteralPath $path -PathType Leaf) {
            Copy-Item -LiteralPath $path -Destination (Join-Path $directory $OutputName)
            return
        }
    }
    throw "Could not find $File for $Name $($packages[$Name]) in the restored NuGet packages."
}
Copy-PackageNotice Microsoft.NETCore.App.Runtime.win-x64 LICENSE.TXT DotNet-LICENSE.txt
Copy-PackageNotice Microsoft.NETCore.App.Runtime.win-x64 THIRD-PARTY-NOTICES.TXT DotNet-ThirdPartyNotices.txt
Copy-PackageNotice Microsoft.WindowsDesktop.App.Runtime.win-x64 LICENSE WindowsDesktop-LICENSE.txt
Copy-PackageNotice System.Numerics.Tensors LICENSE.TXT Tensors-LICENSE.txt
Copy-PackageNotice System.Numerics.Tensors THIRD-PARTY-NOTICES.TXT Tensors-ThirdPartyNotices.txt
Copy-PackageNotice Microsoft.ML.OnnxRuntime LICENSE ONNX-LICENSE.txt
Copy-PackageNotice Microsoft.ML.OnnxRuntime ThirdPartyNotices.txt ONNX-ThirdPartyNotices.txt
Copy-PackageNotice Whisper.net LICENSE Whisper.net-LICENSE.txt

# Read only published IDs and declared attributions. Never ship a restore manifest,
# local path, raw build log or developer configuration.
$inventory = @(
    'Windows x64 packages'
    foreach ($name in ($packages.Keys | Sort-Object)) {
        $version = $packages[$name]
        if ($name -eq 'Veya.Onnx') { "Veya.Onnx $version - Convai Innovations (Apache-2.0)"; continue }
        if ($name -notmatch '^[a-zA-Z0-9._-]+$' -or $version -notmatch '^[a-zA-Z0-9.+-]+$') {
            throw 'Unexpected NuGet package identity.'
        }
        foreach ($folder in $assets.packageFolders.Keys) {
            $spec = Join-Path $folder $name $version "$name.nuspec"
            if (Test-Path -LiteralPath $spec -PathType Leaf) { break }
        }
        $meta = ([xml](Get-Content -LiteralPath $spec -Raw)).package.metadata
        $credit = if ($meta.copyright) { $meta.copyright } else { $meta.authors }
        $license = $meta.license.'#text'
        if ($meta.license.type -eq 'file') { $license = 'see accompanying license' }
        "$name $version - $credit ($license)"
        "  https://www.nuget.org/packages/$name/$version"
    }
    ''
    'Microsoft Visual C++ Runtime'
    foreach ($name in 'msvcp140.dll', 'msvcp140_1.dll', 'vcruntime140.dll', 'vcruntime140_1.dll', 'vcomp140.dll') {
        $file = Get-Item -LiteralPath (Join-Path $Destination $name)
        "$name $($file.VersionInfo.FileVersion)"
    }
)
$inventory | Set-Content -LiteralPath (Join-Path $directory 'Packages.txt') -Encoding utf8

# Cargo resolves the same locked Windows dependency graph without network access.
$manifest = Join-Path $PSScriptRoot 'Executor\Cargo.toml'
$graph = cargo metadata --locked --offline --manifest-path $manifest --format-version 1 --filter-platform x86_64-pc-windows-msvc
if ($LASTEXITCODE -ne 0) { throw 'Could not resolve the published Rust dependencies.' }
$crates = ($graph | ConvertFrom-Json).packages | Where-Object name -ne 'glide-executor'
$licenses = foreach ($crate in $crates) {
    $folder = Split-Path -Parent $crate.manifest_path
    $files = Get-ChildItem -LiteralPath $folder -File | Where-Object Name -in 'LICENSE-MIT', 'LICENSE-UNICODE'
    if (!$files) { $files = Get-Item -LiteralPath (Join-Path $folder LICENSE) }
    if ($crate.license -notmatch 'MIT') { throw "Review the new license for $($crate.name)." }
    "$($crate.name) $($crate.version) - $($crate.license)"
    "https://crates.io/crates/$($crate.name)/$($crate.version)"
    foreach ($file in $files) { Get-Content -LiteralPath $file.FullName -Raw -Encoding utf8 }
    ''
}
$licenses | Set-Content -LiteralPath (Join-Path $directory 'Rust-crates.txt') -Encoding utf8

$sysroot = rustc --print sysroot
if ($LASTEXITCODE -ne 0) { throw 'Could not locate the Rust toolchain.' }
$docs = Join-Path $sysroot 'share\doc\rust'
$library = Join-Path $docs 'COPYRIGHT-library.html'
if (!(Test-Path -LiteralPath $library)) { throw 'Install rust-docs to include standard library notices.' }
$html = Get-Content -LiteralPath $library -Raw -Encoding utf8
[Net.WebUtility]::HtmlDecode(($html -replace '<[^>]+>', '')) | Set-Content -LiteralPath (Join-Path $directory 'Rust-library.txt') -Encoding utf8
foreach ($name in 'Apache-2.0', 'Unicode-3.0', 'GCC-exception-3.1', 'GPL-3.0-or-later') {
    $outName = $name -replace '-or-later$', ''
    Copy-Item -LiteralPath (Join-Path $docs "licenses\$name.txt") -Destination (Join-Path $directory "$outName.txt")
}
