# TurboGet — Fast Download Manager for Windows

**English** | [العربية](README.ar.md)

TurboGet is a download accelerator for Windows, written from scratch in **C# / .NET 8 (WPF)**, with a browser
extension for Chrome, Edge and Brave that captures videos and download links automatically.
The app's interface is in Arabic (right-to-left).

## Download

Get the latest installer from the [**Releases**](https://github.com/wensh2011-dot/TurboGet/releases/latest) page:

1. Download `TurboGet-Setup-v1.3.zip` and extract it.
2. Run `TurboGet-Setup.exe` and click **Install**.
   It installs to `%LOCALAPPDATA%\Programs\TurboGet`, creates Desktop and Start-menu shortcuts,
   and puts the browser extension on your Desktop.

No .NET installation is needed — the package is self-contained and already includes yt-dlp and FFmpeg.

> The build is not signed with a commercial certificate, so Windows SmartScreen may warn on first launch.
> Click **More info → Run anyway**.

### Browser extension (Chrome / Edge / Brave)

1. Open `chrome://extensions` (or `edge://extensions`).
2. Turn on **Developer mode**.
3. Click **Load unpacked** and choose the `TurboGet-Extension` folder on your Desktop
   (or the `extension` folder in this repository).

## Features

**Accelerated downloads**
- Splits each file into up to 32 parallel connections using HTTP `Range` requests.
- Dynamic splitting: a connection that finishes early splits the largest remaining part and takes a share of it,
  so every connection stays busy until the last byte.
- Pause and resume at any time without corrupting the file. Progress is saved while downloading,
  so downloads survive crashes, restarts and power cuts.

**Download windows**
- File-info window for downloads from the browser: category, save location (remembered per category),
  description, file size and type, with **Start download**, **Download later** or **Cancel**.
- Progress window for each download: status, size, speed, time left, a per-download speed limit,
  actions on completion, and a map of where each connection starts and how far it has got.
- Download-complete window with **Open**, **Open with…** and **Open folder**.
- Each window can be turned off in Settings.

**Video capture from the browser**
- The extension (Manifest V3) detects media requests (`mp4`, `webm`, `mkv`, `mp3`, `m3u8`, …) and shows a
  **Download video** button over video players.
- Optionally takes over regular browser downloads. If TurboGet is not running, or the hand-off fails,
  the browser simply keeps the download.
- Right-click menu on any link or video: **Download with TurboGet**.

**YouTube and video sites** (via [yt-dlp](https://github.com/yt-dlp/yt-dlp))
- Best quality, 720p or audio-only (MP3), with video and audio merged by FFmpeg.
- Streams are downloaded by TurboGet's own multi-connection engine, and paused videos resume where they stopped.

**HLS streams (`m3u8`)**
- Parses master playlists, picks the highest resolution and the matching audio track.
- Downloads segments in parallel, decrypts standard `AES-128`, and merges them into a ready-to-play `MP4`.

**Scheduling and speed limit**
- Global speed limiter (token bucket), adjustable while downloads are running.
- Daily download window (for example 02:00–07:00), or a start time for a single download.

**Organisation and system integration**
- Sorts finished files into folders: `Video`, `Music`, `Documents`, `Programs`, `Compressed`, `Images`, `Other`.
- Tray icon with notifications when a download completes, and optional start with Windows.

## Building from source

Requirements: Windows and the [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0).

```powershell
# Run all tests
dotnet test tests/TurboGet.Tests

# Build the self-contained installer package
powershell -ExecutionPolicy Bypass -File tools\package.ps1
```

The package is written to `dist\TurboGet\`, and a copy is placed on your Desktop
(`TurboGet-Installer` folder and `TurboGet-Setup-v1.3.zip`).

On the first build, `package.ps1` downloads FFmpeg 9.1 from [gyan.dev](https://www.gyan.dev/ffmpeg/builds/)
(about 114 MB), verifies its SHA-256 checksum, and stores it in `tools\ffmpeg.exe`.
It is not committed to git because GitHub rejects files larger than 100 MB.

### Project layout

| Path | Contents |
|---|---|
| `src/TurboGet.Core` | Download engines (HTTP, HLS, yt-dlp), queue and scheduler, browser bridge |
| `src/TurboGet.App` | WPF desktop app and installer window |
| `extension/` | Browser extension (Manifest V3) |
| `tests/TurboGet.Tests` | Unit and integration tests against a local test server |
| `tools/` | Packaging script, icon generator, bundled yt-dlp |

## License

TurboGet is released under the [MIT License](LICENSE). You may use, modify and distribute it,
including commercially, as long as the copyright notice and license text are kept.

The installer also bundles third-party components under their own licenses: yt-dlp (Unlicense) and
FFmpeg (GPL v3, [source code](https://ffmpeg.org/releases/ffmpeg-9.1.tar.xz)).
See [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).

## About

This program was developed with the help of **Claude**, the AI assistant by Anthropic.
