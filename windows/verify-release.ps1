#requires -Version 7.2
# Verify a trusted local build. The hashes detect file damage and mismatched artifacts.
[CmdletBinding()]
param(
    [string]$Directory = (Join-Path $PSScriptRoot '..\releases'),
    [switch]$WithInstaller
)

$ErrorActionPreference = 'Stop'
$Directory = (Resolve-Path -LiteralPath $Directory).ProviderPath
$base = Join-Path (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..')).ProviderPath '.tmp\verify-release'
$id = [Guid]::NewGuid().ToString('N')
$stage = [IO.Directory]::CreateDirectory((Join-Path $base $id)).FullName

function Test-GlideHash([string]$Name) {
    $path = Join-Path $Directory $Name
    $expected = (Get-Content -LiteralPath "$path.sha256" -Raw).Trim()
    if ($expected -ne "$((Get-FileHash -LiteralPath $path).Hash)  $Name") {
        throw "Unexpected or missing checksum for $Name."
    }
    return $path
}

function Invoke-GlideCheck([string]$Path, [string[]]$Arguments, [int]$Expected = 0, [switch]$CpuOnly) {
    $start = [Diagnostics.ProcessStartInfo]::new($Path)
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.WindowStyle = 'Hidden'
    $start.WorkingDirectory = $stage
    foreach ($item in $Arguments) { $start.ArgumentList.Add($item) }
    foreach ($name in @($start.Environment.Keys)) {
        if ($name -match '^(CLICKY_|VEYA|DOTNET_|COREHOST_)') { $null = $start.Environment.Remove($name) }
    }
    $start.Environment['PATH'] = [Environment]::SystemDirectory
    if ($CpuOnly) { $start.Environment['CLICKY_WHISPER_CPU_ONLY'] = '1' }
    $start.Environment['TEMP'] = $start.Environment['TMP'] = $stage
    $process = [Diagnostics.Process]::Start($start)
    try {
        if (!$process.WaitForExit(300000)) {
            $process.Kill($true)
            throw "Timed out running $Path"
        }
        if ($process.ExitCode -ne $Expected) { throw "$Path returned $($process.ExitCode), expected $Expected." }
    } finally { $process.Dispose() }
}

$portable = Join-Path $stage 'Portable test'
[IO.Compression.ZipFile]::ExtractToDirectory((Test-GlideHash 'Glide-Windows-x64.zip'), $portable)
$app = Join-Path $portable 'Glide'
$exe = Join-Path $app 'Glide.exe'
Invoke-GlideCheck $exe @('--check-install')
# The check must fail if the paired Rust file is gone. Change only this disposable copy.
$helper = Join-Path $app 'glide-executor.exe'
[IO.File]::Move($helper, "$helper.off")
try { Invoke-GlideCheck $exe @('--check-install') 11 }
finally { [IO.File]::Move("$helper.off", $helper) }
Write-Host 'Portable app, offline Veya archive, Rust IPC and missing-helper rejection passed.'

if ($WithInstaller) {
    $setup = Test-GlideHash 'Glide-Setup-x64.exe'
    $dest = Join-Path $stage 'Glide test Ø'
    $extract = @('/EXTRACTONLY=1', '/VERYSILENT', '/SP-', '/NORESTART', '/NOICONS', '/SUPPRESSMSGBOXES', "/DIR=$dest")
    Invoke-GlideCheck $setup ($extract + "/LOG=$stage\installer.log")
    if ((Test-Path -LiteralPath (Join-Path $dest 'veya-english-int8.zip')) -or
        (Get-ChildItem -LiteralPath $dest -Filter 'unins*.exe')) { throw 'Unexpected extraction layout.' }
    foreach ($item in Get-ChildItem -LiteralPath $app -File -Recurse) {
        if ($item.Name -eq 'veya-english-int8.zip') { continue }
        $relative = [IO.Path]::GetRelativePath($app, $item.FullName)
        if ((Get-FileHash -LiteralPath (Join-Path $dest $relative)).Hash -ne (Get-FileHash -LiteralPath $item.FullName).Hash) {
            throw "Installer and ZIP do not match for $relative"
        }
    }
    # Inno Setup exit 7 means PrepareToInstall stopped before changing files.
    # Even after upgrades begin reusing prior destinations, extraction must not.
    Invoke-GlideCheck $setup ($extract + "/LOG=$stage\repeat.log") 7
    $installed = Join-Path $dest 'Glide.exe'
    Invoke-GlideCheck $installed @('--check-install')
    # The native backend is fixed per process. Test CPU fallback independently
    # even if Vulkan succeeded on this build machine.
    Invoke-GlideCheck $installed @('--check-install') -CpuOnly
    Write-Host 'Setup extraction, app parity, bundled Veya inference, default and CPU-only Whisper startup passed.'
}

# Remove only our unique scratch folder after success. Leave failed cases available to debug.
$work = Get-Item -LiteralPath $stage
if ($work.Name -eq $id -and $work.Parent.FullName -eq $base -and !$work.LinkType -and
    !$work.Parent.LinkTarget -and !$work.Parent.Parent.LinkTarget) {
    Remove-Item -LiteralPath $work.FullName -Force -Recurse
}
