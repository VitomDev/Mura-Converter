# Builds Mura Converter, runs its tests and builds the MuraSetup.exe installer.
#
#   .\build.ps1                 Build the app, run the tests and build the installer (dist\MuraSetup.exe).
#   .\build.ps1 -SkipTests      Don't run the tests.
#   .\build.ps1 -SkipInstaller  Build the app only (publish\).
#
# Requirements: .NET 10 SDK and Inno Setup 6. The pinned yt-dlp and FFmpeg builds are
# downloaded into "Mura Converter\tools" and checked against their SHA-256 hashes.

param(
    [switch]$SkipTests,
    [switch]$SkipInstaller
)

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$root = $PSScriptRoot
$project = Join-Path $root 'Mura Converter'
$tools = Join-Path $project 'tools'
New-Item -ItemType Directory -Force $tools | Out-Null

# 1. Bundled tools (not tracked in git). The installed app updates yt-dlp by itself every day;
#    these pins only fix what goes into the installer. To move a pin, change the version,
#    the URL and the hashes together.
$ytDlpVersion = '2026.11.23'
$ytDlpUrl = "https://github.com/yt-dlp/yt-dlp/releases/download/$ytDlpVersion/yt-dlp.exe"
$ytDlpHash = '622ed48023cac1daa52a3bf3a6ac38f03514de214b5f0fa069389fd0f6d17e5c'

$ffmpegVersion = '9.1'
$ffmpegUrl = "https://github.com/GyanD/codexffmpeg/releases/download/$ffmpegVersion/ffmpeg-$ffmpegVersion-essentials_build.zip"
$ffmpegZipHash = 'b9bbbb3acece000cbeec994f856649354e52c773807841e78908374b24d658fd'
$ffmpegHashes = @{
    'ffmpeg.exe'  = 'ed8f66cb877087a96f5bbb40a2944f0e764f2ad8870d5cb647360d912e62bc07'
    'ffprobe.exe' = 'df0199f606faa88e9ad192732a7c3987acfb647663534c297772e17730611a08'
}

function Test-Hash($path, $hash) {
    (Test-Path $path) -and (Get-FileHash $path -Algorithm SHA256).Hash -eq $hash
}

function Assert-Hash($path, $hash) {
    if (-not (Test-Hash $path $hash)) {
        Remove-Item -Force $path -ErrorAction SilentlyContinue
        throw "SHA-256 mismatch for $path"
    }
}

$ytdlp = Join-Path $tools 'yt-dlp.exe'
if (-not (Test-Hash $ytdlp $ytDlpHash)) {
    Write-Host "Downloading yt-dlp $ytDlpVersion..."
    Invoke-WebRequest $ytDlpUrl -OutFile $ytdlp
    Assert-Hash $ytdlp $ytDlpHash
}

if ($ffmpegHashes.Keys | Where-Object { -not (Test-Hash (Join-Path $tools $_) $ffmpegHashes[$_]) }) {
    Write-Host "Downloading FFmpeg $ffmpegVersion (essentials)..."
    $zip = Join-Path $env:TEMP "ffmpeg-$ffmpegVersion-essentials.zip"
    $extract = Join-Path $env:TEMP "ffmpeg-$ffmpegVersion-essentials"
    Invoke-WebRequest $ffmpegUrl -OutFile $zip
    Assert-Hash $zip $ffmpegZipHash
    Remove-Item -Recurse -Force $extract -ErrorAction SilentlyContinue
    Expand-Archive $zip $extract
    foreach ($name in $ffmpegHashes.Keys) {
        $target = Join-Path $tools $name
        Get-ChildItem $extract -Recurse -Filter $name | Select-Object -First 1 | Copy-Item -Destination $target
        Assert-Hash $target $ffmpegHashes[$name]
    }
    Remove-Item -Recurse -Force $zip, $extract -ErrorAction SilentlyContinue
}

# 2. Tests.
if (-not $SkipTests) {
    dotnet run --project (Join-Path $root 'tests\MuraTests.csproj') -c Release
    if ($LASTEXITCODE) { throw 'Tests failed' }
}

# 3. Publish (self-contained, ReadyToRun).
$publish = Join-Path $root 'publish'
Remove-Item -Recurse -Force $publish -ErrorAction SilentlyContinue
dotnet publish (Join-Path $project 'Mura Converter.csproj') -c Release -o $publish
if ($LASTEXITCODE) { throw 'dotnet publish failed' }

# 4. Installer.
if ($SkipInstaller) { return }

$iscc = @(
    "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe",
    "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe"
) | Where-Object { Test-Path $_ } | Select-Object -First 1
if (-not $iscc) { throw 'Inno Setup not found. Install it with: winget install JRSoftware.InnoSetup' }

& $iscc (Join-Path $root 'installer\MuraConverter.iss')
if ($LASTEXITCODE) { throw 'Inno Setup failed' }

Write-Host "Installer: $(Join-Path $root 'dist\MuraSetup.exe')"
