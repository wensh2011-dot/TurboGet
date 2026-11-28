$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$env:PATH = "$env:USERPROFILE\.dotnet;$env:PATH"

$dist = Join-Path $root 'dist\TurboGet'
# Only stop copies running from the output folder (they lock the files we replace). An installed TurboGet
# elsewhere may be in the middle of downloads and must not be killed.
Get-Process TurboGet, TurboGet-Setup -ErrorAction SilentlyContinue |
    Where-Object { $_.Path -and $_.Path.StartsWith($dist, [System.StringComparison]::OrdinalIgnoreCase) } |
    Stop-Process -Force -ErrorAction SilentlyContinue
Start-Sleep -Milliseconds 400
if (Test-Path $dist) { Remove-Item $dist -Recurse -Force }
New-Item -ItemType Directory -Force $dist | Out-Null

Write-Host "Publishing TurboGet v1.3.0 (win-x64 unpacked to preserve Microsoft runtime signatures)..."
dotnet publish (Join-Path $root 'src\TurboGet.App\TurboGet.App.csproj') `
    -c Release -r win-x64 --self-contained true `
    -p:PublishSingleFile=false `
    -p:DebugType=None -p:DebugSymbols=false `
    -o $dist

# Create the native GUI Installer executable (TurboGet-Setup.exe)
Copy-Item (Join-Path $dist 'TurboGet.exe') (Join-Path $dist 'TurboGet-Setup.exe') -Force

# Export and trust CodeSigning certificate & sign all custom binaries
try {
    $cert = Get-ChildItem Cert:\CurrentUser\My -CodeSigningCert | Where-Object { $_.Subject -eq 'CN=TurboGet Project' } | Select-Object -First 1
    if (-not $cert) {
        $cert = New-SelfSignedCertificate -Type CodeSigningCert -Subject "CN=TurboGet Project" -CertStoreLocation "Cert:\CurrentUser\My" -NotAfter (Get-Date).AddYears(5)
    }

    # Export public certificate (.cer) so the Setup Wizard can trust it on any target PC
    $cerPath = Join-Path $dist 'TurboGet-Certificate.cer'
    Export-Certificate -Cert $cert -FilePath $cerPath -Force | Out-Null

    # Add to CurrentUser TrustedPublisher so local Authenticode verification succeeds
    try {
        $tpStore = New-Object System.Security.Cryptography.X509Certificates.X509Store('TrustedPublisher', 'CurrentUser')
        $tpStore.Open('ReadWrite')
        if (-not ($tpStore.Certificates | Where-Object { $_.Thumbprint -eq $cert.Thumbprint })) {
            $tpStore.Add($cert)
        }
        $tpStore.Close()
    } catch {}

    foreach ($f in @('TurboGet.exe', 'TurboGet-Setup.exe', 'TurboGet.dll', 'TurboGet.Core.dll')) {
        $p = Join-Path $dist $f
        if (Test-Path $p) {
            Set-AuthenticodeSignature -FilePath $p -Certificate $cert -HashAlgorithm SHA256 -ErrorAction SilentlyContinue | Out-Null
        }
    }
    Write-Host "Signed TurboGet & TurboGet-Setup binaries with SHA256 certificate ($($cert.Thumbprint))."
} catch {
    Write-Host "Warning: Could not sign binaries: $($_.Exception.Message)"
}

Copy-Item (Join-Path $root 'LICENSE') (Join-Path $dist 'LICENSE.txt') -Force
Copy-Item (Join-Path $root 'THIRD-PARTY-NOTICES.md') (Join-Path $dist 'THIRD-PARTY-NOTICES.md') -Force

# Bundle Browser Extension and unpacked yt-dlp engine
Copy-Item (Join-Path $root 'extension') (Join-Path $dist 'extension') -Recurse -Force
$toolsDst = Join-Path $dist 'tools'
New-Item -ItemType Directory -Force $toolsDst | Out-Null
$ytdlpDirSrc = Join-Path $root 'tools\yt-dlp'
if (Test-Path $ytdlpDirSrc) {
    Copy-Item $ytdlpDirSrc (Join-Path $toolsDst 'yt-dlp') -Recurse -Force
}
$ytdlpSrc = Join-Path $root 'tools\yt-dlp.exe'
if (Test-Path $ytdlpSrc) {
    Copy-Item $ytdlpSrc (Join-Path $toolsDst 'yt-dlp.exe') -Force
}
# ffmpeg enables 1080p+ merging, MP3 conversion and HLS muxing; Ffmpeg.Find() looks in <exe>\tools.
# It is too big for git (GitHub rejects files > 100 MB), so it is fetched once into tools\ (git-ignored),
# pinned to a version and verified against its SHA-256 before use.
$ffmpegSrc = Join-Path $root 'tools\ffmpeg.exe'
$ffmpegLicense = Join-Path $root 'tools\ffmpeg-LICENSE.txt'
if (-not (Test-Path $ffmpegSrc)) {
    $ffVer = '9.1'
    $ffSha = 'b9bbbb3acece000cbeec994f856649354e52c773807841e78908374b24d658fd'
    $ffUrl = "https://www.gyan.dev/ffmpeg/builds/packages/ffmpeg-$ffVer-essentials_build.zip"
    $work = Join-Path ([IO.Path]::GetTempPath()) ('turboget-ffmpeg-' + [Guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory -Force $work | Out-Null
    try {
        Write-Host "Downloading ffmpeg $ffVer (~114 MB, first build only)..."
        $zip = Join-Path $work 'ffmpeg.zip'
        $ProgressPreference = 'SilentlyContinue'
        Invoke-WebRequest -UseBasicParsing -Uri $ffUrl -OutFile $zip
        $actual = (Get-FileHash $zip -Algorithm SHA256).Hash
        if ($actual -ne $ffSha) { throw "checksum mismatch (got $actual)" }
        Add-Type -AssemblyName System.IO.Compression.FileSystem
        $archive = [IO.Compression.ZipFile]::OpenRead($zip)
        try {
            $exe = $archive.Entries | Where-Object { $_.FullName -like '*/bin/ffmpeg.exe' } | Select-Object -First 1
            if (-not $exe) { throw 'ffmpeg.exe not found in the archive' }
            [IO.Compression.ZipFileExtensions]::ExtractToFile($exe, $ffmpegSrc, $true)
            $lic = $archive.Entries | Where-Object { $_.FullName -match '^[^/]+/LICENSE(\.txt)?$' } | Select-Object -First 1
            if ($lic) { [IO.Compression.ZipFileExtensions]::ExtractToFile($lic, $ffmpegLicense, $true) }
        } finally { $archive.Dispose() }
        Write-Host "ffmpeg $ffVer verified and saved to tools\ffmpeg.exe"
    } catch {
        Write-Host "Warning: could not fetch ffmpeg ($($_.Exception.Message)); packaging without it."
    } finally {
        Remove-Item $work -Recurse -Force -ErrorAction SilentlyContinue
    }
}
if (Test-Path $ffmpegSrc) {
    Copy-Item $ffmpegSrc (Join-Path $toolsDst 'ffmpeg.exe') -Force
    # ffmpeg is GPL: its license must ship alongside the binary.
    if (Test-Path $ffmpegLicense) { Copy-Item $ffmpegLicense (Join-Path $toolsDst 'ffmpeg-LICENSE.txt') -Force }
} else {
    Write-Host "Note: no ffmpeg - package will work without high-quality merge / MP3."
}

$readme = @"
============================================================
   TurboGet Download Manager v1.3.0 - Setup Guide
============================================================

1. Run: TurboGet-Setup.exe
2. Click the Install button to automatically:
   - Install TurboGet and all 16-channel acceleration tools (yt-dlp, ffmpeg)
   - Create Desktop & Start Menu shortcuts
   - Copy TurboGet-Extension to your Desktop
   (Optional checkbox: trust the self-signed TurboGet-Certificate.cer on this PC.)

3. To enable the Browser Extension (Chrome / Edge / Brave):
   - Open chrome://extensions (or edge://extensions)
   - Enable Developer mode
   - Click 'Load unpacked' and select 'TurboGet-Extension' on your Desktop.
============================================================
"@
[System.IO.File]::WriteAllText((Join-Path $dist 'README-Install.txt'), $readme, [System.Text.Encoding]::UTF8)

# Sync extension to Desktop\TurboGet-Extension
$desktop = [Environment]::GetFolderPath('Desktop')
$deskExt = Join-Path $desktop 'TurboGet-Extension'
if (Test-Path $deskExt) {
    Copy-Item (Join-Path $root 'extension\*.js') $deskExt -Force -ErrorAction SilentlyContinue
    Copy-Item (Join-Path $root 'extension\*.json') $deskExt -Force -ErrorAction SilentlyContinue
    Copy-Item (Join-Path $root 'extension\*.html') $deskExt -Force -ErrorAction SilentlyContinue
    Copy-Item (Join-Path $root 'extension\*.css') $deskExt -Force -ErrorAction SilentlyContinue
}

# Create ready-to-share Installer folder and ZIP package on Desktop
$deskInstaller = Join-Path $desktop 'TurboGet-Installer'
if (Test-Path $deskInstaller) { Remove-Item $deskInstaller -Recurse -Force -ErrorAction SilentlyContinue }
New-Item -ItemType Directory -Force $deskInstaller | Out-Null
Copy-Item "$dist\*" $deskInstaller -Recurse -Force

$zipPath = Join-Path $desktop 'TurboGet-Setup-v1.3.zip'
if (Test-Path $zipPath) { Remove-Item $zipPath -Force -ErrorAction SilentlyContinue }
Compress-Archive -Path "$dist\*" -DestinationPath $zipPath -CompressionLevel Optimal -Force

Write-Host "Done! Output is in: $dist"
Write-Host "Desktop Installer Folder: $deskInstaller"
Write-Host "Desktop Portable ZIP: $zipPath"
