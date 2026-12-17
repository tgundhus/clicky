#requires -Version 7.2
# Build in a new folder. Never zip a tester's working copy or alter its model directory.
[CmdletBinding()]
param(
    [string]$OutputDirectory = (Join-Path $PSScriptRoot '..\releases'),
    [string]$VeyaSource = (Join-Path $env:LOCALAPPDATA 'Clicky\models\veya\english'),
    [switch]$WithInstaller,
    [string]$VoiceFile = (Join-Path $env:LOCALAPPDATA 'Clicky\models\ggml-large-v3-turbo-q8_0.bin')
)

$ErrorActionPreference = 'Stop'
if (!$IsWindows) { throw 'Build Glide on Windows with the .NET 10 SDK and the Rust MSVC toolchain.' }
$root = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..')).ProviderPath
$OutputDirectory = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDirectory)
$volume = [IO.Path]::GetPathRoot($OutputDirectory)
if ($volume -ne [IO.Path]::GetPathRoot($root) -or !$OutputDirectory.Substring($volume.Length).Trim('\').Contains('\')) {
    throw 'Choose a project subfolder or another non-root directory on the project volume for atomic publication.'
}

$VeyaSource = (Resolve-Path -LiteralPath $VeyaSource).ProviderPath
if ($WithInstaller) {
    $compiler = Join-Path $env:LOCALAPPDATA 'Programs\Inno Setup 6\ISCC.exe'
    if (!(Test-Path -LiteralPath $compiler -PathType Leaf)) { throw 'Install Inno Setup 6 for the current user.' }
    $VoiceFile = (Resolve-Path -LiteralPath $VoiceFile).ProviderPath
    # Pinned Whisper Large v3 Turbo Q8_0, shared with WhisperVoice.cs.
    $turboHash = '317EB69C11673C9DE1E1F0D459B253999804EC71AC4C23C17ECF5FBE24E259A1'
    if ((Get-FileHash -LiteralPath $VoiceFile).Hash -ne $turboHash) {
        throw 'Unexpected Turbo speech model. Install Whisper Large v3 Turbo from Glide or specify -VoiceFile.'
    }
}

function Test-GlideBundle([string]$App) {
    # Both the managed and native assets in the published dependency graph are
    # flattened to the app root. Missing DLLs may be masked by a developer PC.
    $deps = Get-Content -LiteralPath (Join-Path $App 'Glide.deps.json') -Raw | ConvertFrom-Json -AsHashtable
    $target = $deps.targets[$deps.runtimeTarget.name]
    if (!$target -or !$deps.runtimeTarget.name.EndsWith('/win-x64')) { throw 'Missing win-x64 dependency graph.' }
    $libraries = foreach ($package in $target.Values) {
        foreach ($kind in 'runtime', 'native') {
            foreach ($key in $package[$kind].Keys) {
                if ($key -like '*.dll') { [IO.Path]::GetFileName($key) }
            }
        }
    }
    # Vosk, Whisper and the app-local C++ redistributables are copied by
    # build targets outside the dependency graph. Verify those files too.
    foreach ($name in @(
        'Glide.exe', 'Glide.dll', 'Glide.runtimeconfig.json', 'Glide.deps.json', 'glide-executor.exe',
        'coreclr.dll', 'PresentationFramework.dll', 'Veya.Onnx.dll', 'onnxruntime.dll', 'hf_tokenizers.dll',
        'libvosk.dll', 'libgcc_s_seh-1.dll', 'libstdc++-6.dll', 'libwinpthread-1.dll',
        'VCRUNTIME140.dll', 'VCRUNTIME140_1.dll', 'MSVCP140.dll', 'MSVCP140_1.dll', 'VCOMP140.dll',
        'runtimes\vulkan\win-x64\ggml-vulkan-whisper.dll',
        'veya-english-int8.zip', 'VEYA-NOTICE.txt', 'START HERE.txt', 'Notices\README.txt', 'Notices\Clicky-LICENSE.txt'
        $libraries
        foreach ($backend in 'runtimes\win-x64', 'runtimes\vulkan\win-x64') {
            foreach ($library in 'whisper.dll', 'ggml-whisper.dll', 'ggml-base-whisper.dll', 'ggml-cpu-whisper.dll') {
                Join-Path $backend $library
            }
        }
    )) {
        $file = Get-Item -LiteralPath (Join-Path $App $name)
        if ($file.PSIsContainer -or !$file.Length -or $file.LinkType) { throw "Missing or linked release asset $name" }
    }
    # Read exactly what the WPF client checks at launch, without starting it.
    $client = [Reflection.Assembly]::Load([IO.File]::ReadAllBytes((Join-Path $App 'Glide.dll')))
    $reader = [IO.StreamReader]::new($client.GetManifestResourceStream('Glide.ExecutorDigest'))
    try { $expected = $reader.ReadToEnd().Trim() } finally { $reader.Dispose() }
    if ((Get-FileHash -LiteralPath (Join-Path $App 'glide-executor.exe')).Hash -ne $expected) {
        throw 'The Rust executor does not match the published Glide client.'
    }
    foreach ($name in 'Glide.exe', 'Glide.dll', 'glide-executor.exe', 'Veya.Onnx.dll') {
        $content = [Text.Encoding]::UTF8.GetString([IO.File]::ReadAllBytes((Join-Path $App $name))).Replace('/', '\')
        foreach ($prefix in $root, $env:USERPROFILE, $cargoHome, $sysroot) {
            if ($content.Contains("$prefix\", [StringComparison]::OrdinalIgnoreCase)) {
                throw "Found an absolute developer path in $name."
            }
        }
    }
}

function New-GlideArchive([string]$App, [string]$Path) {
    $files = Get-ChildItem -LiteralPath $App -File -Recurse -Force | Sort-Object FullName
    $hashes = @{}
    $zip = [IO.Compression.ZipFile]::Open($Path, 'Create')
    try {
        foreach ($file in $files) {
            $key = 'Glide/' + [IO.Path]::GetRelativePath($App, $file.FullName).Replace('\', '/')
            if ($file.LinkType -or $file.Extension -in '.pdb', '.ps1', '.db', '.log', '.env') {
                throw "Unexpected file in package $key"
            }
            $hashes[$key] = (Get-FileHash -LiteralPath $file.FullName).Hash
            $level = if ($file.Extension -eq '.zip') { 'NoCompression' } else { 'Optimal' }
            $null = [IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip, $file.FullName, $key, $level)
        }
    } finally { $zip.Dispose() }

    $zip = [IO.Compression.ZipFile]::OpenRead($Path)
    try {
        if ($zip.Entries.Count -ne $hashes.Count) { throw 'Unexpected ZIP entry count.' }
        foreach ($name in $hashes.Keys) {
            $stream = $zip.GetEntry($name).Open()
            try { $digest = (Get-FileHash -InputStream $stream).Hash } finally { $stream.Dispose() }
            if ($digest -ne $hashes[$name]) { throw "ZIP verification failed for $name" }
        }
    } finally { $zip.Dispose() }
    Write-Host "Verified $($hashes.Count) files in the portable ZIP."
}

function Publish-GlideFiles([string]$Staging, [string]$Destination, [string[]]$Names) {
    $null = [IO.Directory]::CreateDirectory($Destination)
    $changed = [Collections.Generic.Stack[string]]::new()
    try {
        foreach ($name in $Names) {
            $source = Join-Path $Staging $name
            $target = Join-Path $Destination $name
            if (Test-Path -LiteralPath $target) {
                if ((Get-Item -LiteralPath $target -Force).LinkType) { throw "Refusing to replace link $target" }
                [IO.File]::Replace($source, $target, (Join-Path $Staging "$name.previous"))
            } else {
                [IO.File]::Move($source, $target)
            }
            $changed.Push($name)
        }
    } catch {
        # A locked sidecar must not leave new artifacts alongside obsolete hashes.
        while ($changed.Count) {
            $name = $changed.Pop()
            $target = Join-Path $Destination $name
            $backup = Join-Path $Staging "$name.previous"
            [IO.File]::Move($target, (Join-Path $Staging $name))
            if ([IO.File]::Exists($backup)) { [IO.File]::Move($backup, $target) }
        }
        throw
    }
}

$base = Join-Path $root '.tmp\glide-release'
$run = [Guid]::NewGuid().ToString('N')
$stage = [IO.Directory]::CreateDirectory((Join-Path $base $run)).FullName
$artifacts = Join-Path $stage 'build'
$published = Join-Path $stage 'publish'
$app = Join-Path $stage 'Glide'
$oldTemp, $oldTmp = $env:TEMP, $env:TMP
$oldFlags = $env:CARGO_ENCODED_RUSTFLAGS
$cargoHome = if ($env:CARGO_HOME) { $env:CARGO_HOME } else { Join-Path $env:USERPROFILE '.cargo' }
try {
    $env:TEMP = $env:TMP = $stage
    # Rust panic locations otherwise contain the builder's full registry and toolchain paths.
    # Keep remapped artifacts separate from ordinary development builds.
    $rust = Join-Path $base 'rust-target'
    # Resolve the executor's toolchain without moving the caller's working
    # directory while dotnet, the archive builder or ISCC write to a pipeline.
    Push-Location -LiteralPath (Join-Path $PSScriptRoot 'Executor')
    try { $sysroot = rustc --print sysroot }
    finally { Pop-Location }
    if ($LASTEXITCODE -ne 0 -or !$sysroot) { throw 'Could not locate the Rust toolchain.' }
    $flags = @(
        if ($oldFlags) { $oldFlags } elseif ($env:RUSTFLAGS) { $env:RUSTFLAGS.Trim() -split '\s+' }
        "--remap-path-prefix=$root=/glide"
        "--remap-path-prefix=$cargoHome=/cargo"
        "--remap-path-prefix=$sysroot=/rust"
    )
    $env:CARGO_ENCODED_RUSTFLAGS = $flags -join [char]31
    $options = @(
        '-c', 'Release', '-r', 'win-x64', '--self-contained', 'true', '--artifacts-path', $artifacts, '-o', $published,
        "-p:ExecutorTarget=$rust", '-p:DebugSymbols=false', '-p:DebugType=None', '-p:IncludeSourceRevisionInInformationalVersion=false',
        '-p:EnableSourceLink=false', '-p:GenerateRepositoryUrlAttribute=false', '--nologo'
    )
    dotnet publish (Join-Path $PSScriptRoot 'Clicky\Clicky.csproj') @options
    $env:CARGO_ENCODED_RUSTFLAGS = $oldFlags
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed ($LASTEXITCODE)." }

    # Exclude developer scripts, import libraries, debug symbols and non-x64 native runtimes.
    foreach ($file in Get-ChildItem -LiteralPath $published -File -Recurse) {
        $relative = [IO.Path]::GetRelativePath($published, $file.FullName)
        if ($relative -match '^runtimes\\(?!(vulkan\\)?win-x64\\)') { continue }
        if ($file.Extension -ne '.dll' -and $relative -notin 'Glide.exe', 'glide-executor.exe', 'createdump.exe',
            'Glide.deps.json', 'Glide.runtimeconfig.json') { continue }
        $target = Join-Path $app $relative
        $null = [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($target))
        [IO.File]::Copy($file.FullName, $target)
    }
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'START HERE.txt') -Destination $app
    & (Join-Path $PSScriptRoot 'package-runtime.ps1') -Destination $app
    Push-Location -LiteralPath (Join-Path $PSScriptRoot 'Executor')
    try {
        & (Join-Path $PSScriptRoot 'package-notices.ps1') -Destination $app -AssetsFile (Join-Path $artifacts 'obj\Clicky\project.assets.json')
    } finally { Pop-Location }
    & (Join-Path $PSScriptRoot 'package-veya.ps1') -Destination $app -Source $VeyaSource
    Test-GlideBundle $app

    $packages = @('Glide-Windows-x64.zip')
    New-GlideArchive $app (Join-Path $stage $packages[0])
    if ($WithInstaller) {
        $models = Join-Path $stage 'veya'
        [IO.Compression.ZipFile]::ExtractToDirectory((Join-Path $app 'veya-english-int8.zip'), $models)
        $compilerOutput = [IO.Directory]::CreateDirectory((Join-Path $stage 'setup')).FullName
        # Hold the model open during compilation to keep the hash check and source in sync.
        $speech = [IO.File]::OpenRead($VoiceFile)
        try {
            if ((Get-FileHash -InputStream $speech).Hash -ne $turboHash) { throw 'Turbo changed during the build.' }
            & $compiler /Q "/DSourceFolder=$app" "/DVoiceFile=$VoiceFile" "/DVeyaFolder=$models" "/O$compilerOutput" (Join-Path $PSScriptRoot 'Glide.iss')
            if ($LASTEXITCODE -ne 0) { throw "Inno Setup failed ($LASTEXITCODE)." }
        } finally { $speech.Dispose() }
        $installer = 'Glide-Setup-x64.exe'
        $built = Get-ChildItem -LiteralPath $compilerOutput -File
        if (@($built).Count -ne 1 -or $built.Name -ne $installer -or !$built.Length) {
            throw 'Expected one standalone installer.'
        }
        [IO.File]::Move($built.FullName, (Join-Path $stage $installer))
        $packages += $installer
    }

    $files = foreach ($name in $packages) {
        $path = Join-Path $stage $name
        $hash = (Get-FileHash -LiteralPath $path).Hash
        "$hash  $name" | Set-Content -LiteralPath "$path.sha256" -Encoding ascii
        $name
        "$name.sha256"
    }
    Publish-GlideFiles $stage $OutputDirectory $files
    foreach ($name in $files) { Get-Item -LiteralPath (Join-Path $OutputDirectory $name) }
} finally {
    $env:CARGO_ENCODED_RUSTFLAGS = $oldFlags
    $env:TEMP, $env:TMP = $oldTemp, $oldTmp
}

# Clean only this successful build's own workspace. Keep failures available for inspection.
$work = Get-Item -LiteralPath $stage
if ($work.Name -eq $run -and $work.Parent.FullName -eq $base -and !$work.LinkType -and
    !$work.Parent.LinkTarget -and !$work.Parent.Parent.LinkTarget) {
    Remove-Item -LiteralPath $work.FullName -Force -Recurse
}
