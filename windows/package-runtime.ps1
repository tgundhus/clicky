#requires -Version 7.2
# Use only unmodified release files from a licensed Visual Studio toolchain.
# https://learn.microsoft.com/en-us/visualstudio/releases/2022/redistribution#visual-c-runtime-files
param([Parameter(Mandatory=$true)][string]$Destination)

$ErrorActionPreference = "Stop"
$folder = Get-Item -LiteralPath $Destination
if (!$folder.PSIsContainer -or !$folder.Parent -or $folder.LinkType -or
    !(Test-Path -LiteralPath (Join-Path $folder.FullName "Glide.exe") -PathType Leaf)) {
    throw "Expected a staged Glide application directory."
}

$vswhere = Join-Path ${env:ProgramFiles(x86)} "Microsoft Visual Studio\Installer\vswhere.exe"
if (!(Test-Path -LiteralPath $vswhere -PathType Leaf)) { throw "Install the Visual Studio 2022 C++ build tools." }
$studio = & $vswhere -latest -products '*' -version '[17.0,18.0)' -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
if ($LASTEXITCODE -ne 0 -or !$studio) { throw "Visual Studio 2022 with the x64 C++ tools is required for packaging." }
$version = (Get-Content -LiteralPath (Join-Path $studio "VC\Auxiliary\Build\Microsoft.VCRedistVersion.default.txt") -Raw).Trim()
if ($version -notmatch '^14\.\d+\.\d+(\.\d+)?$') { throw "Unexpected Visual C++ redistributable version." }
$redist = Join-Path $studio "VC\Redist\MSVC\$version\x64"

# The Rust executor needs VCRUNTIME. ONNX also needs the C++ STL, and both
# Whisper backends use OpenMP. Keep all five next to the executables.
$libraries = [ordered]@{
    CRT = @("msvcp140.dll", "msvcp140_1.dll", "vcruntime140.dll", "vcruntime140_1.dll")
    OpenMP = @("vcomp140.dll")
}
foreach ($group in $libraries.Keys) {
    foreach ($name in $libraries[$group]) {
        $source = Get-Item -LiteralPath (Join-Path $redist "Microsoft.VC143.$group\$name")
        $signature = Get-AuthenticodeSignature -LiteralPath $source.FullName
        if ($signature.Status -ne "Valid" -or $signature.SignerCertificate.Subject -notmatch '(^|,\s*)O=Microsoft Corporation(,|$)' -or
            $source.VersionInfo.OriginalFilename -ne $name) {
            throw "Unexpected Microsoft publisher, filename or invalid signature for $name."
        }
        $pe = [System.Reflection.PortableExecutable.PEReader]::new($source.OpenRead())
        try {
            if ($pe.PEHeaders.CoffHeader.Machine -ne "Amd64") { throw "Expected an x64 build of $name." }
        } finally { $pe.Dispose() }

        $path = Join-Path $folder.FullName $name
        $sha = (Get-FileHash -LiteralPath $source.FullName -Algorithm SHA256).Hash
        if (!(Test-Path -LiteralPath $path)) { [IO.File]::Copy($source.FullName, $path) }
        if ((Get-Item -LiteralPath $path).LinkType -or (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash -ne $sha) {
            throw "Unexpected or conflicting Visual C++ library at $path."
        }
    }
}
