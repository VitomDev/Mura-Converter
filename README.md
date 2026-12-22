<p align="center"><img src="assets/mura.png" width="96" alt="Mura Converter"></p>

# 🎧 Mura Converter — Simple Media Converter
[![License: MIT](https://img.shields.io/badge/License-MIT-yellow.svg)](https://opensource.org/licenses/MIT)

A simple desktop media converter built with C# and WPF.  
Paste a link from YouTube, TikTok, Instagram, SoundCloud and many more sites, and download the video or just the audio in the format you need.

<p align="center"><img src="assets/screenshots/screenshot-1.png" width="440" alt="Mura Converter"></p>

> ⚠️ **Legal Disclaimer**

This project was created for **educational and personal use only**.  
I do **not endorse** or take **any responsibility** for how others use this tool, especially if used to violate YouTube’s Terms of Service or download copyrighted content without permission.

**Use at your own risk.**

---

## 🚀 Features

- Video (MP4, MKV or WebM, up to 4K) or audio (MP3, M4A, Opus or lossless WAV)
- Preview before downloading: thumbnail, title, channel and duration
- Download queue: paste several links in a row and they download one after another
- Whole playlists in one go, saved into their own numbered folder; downloading one again only brings what is new
- Trim: pick a section with a two-handle bar or type the times (e.g. 1:20 → 2:45), and see the frame at each end (and under the handle while you drag it); only that part is downloaded
- Cover from video: for MP3 and M4A, pick any frame of the video as the cover instead of the thumbnail
- Subtitles: embedded in the video, in your Windows language and English, when the video has them
- Works with YouTube, TikTok, Instagram, X, Twitch, SoundCloud, Vimeo and [many more](https://github.com/yt-dlp/yt-dlp/blob/master/supportedsites.md)
- Auto-pastes copied links (on launch and when the window gets focus); drag & drop; Enter to download
- Windows notification when a download finishes in the background
- Explorer right-click menu: **"Download copied link with Mura"** downloads the copied link straight into that folder, without opening the window
- Powered by bundled [yt-dlp](https://github.com/yt-dlp/yt-dlp) + FFmpeg, auto-updated daily so it keeps working when YouTube changes
- MP4 prefers H.264 + AAC so files play everywhere; MKV/WebM keep the best streams as-is. No re-encoding (fast)
- Clear error messages (private, age-restricted, removed, no connection…) and one-click retry; leftover partial files are cleaned up
- Light or dark like Windows, in Mura red
- Remembers your format, quality and output folder (default `Downloads\Mura`)

---

## 📦 Install

Download `MuraSetup.exe` from [Releases](https://github.com/VitomDev/Mura-Converter/releases/latest) and run it.

> 🧰 **Recommended:** install it with [Vitool Box](https://github.com/VitomDev/Vitool-Box), which keeps all VitomDev apps in one place and installs or removes them with a switch.

- Per-user install, no admin rights and no .NET needed
- Upgrading keeps your settings; uninstalling removes them along with any leftover partial downloads

Optional: installing [Deno](https://deno.com) (`winget install DenoLand.Deno`) lets yt-dlp see every YouTube format. Mura points it out on YouTube links when it is missing, can install it for you, and picks it up without a restart.

---

## 🖱️ Usage

| Action | How |
| --- | --- |
| Download | Copy a link (it pastes itself when Mura gets focus), choose **Video** or **Audio**, then **Download** or `Enter` |
| Several links | Keep pasting and downloading: each one joins the queue and they download one after another |
| A whole playlist | Paste a playlist link and tick **Download the whole playlist** (**Download all its videos** for channels and pages with several videos) |
| Only a part | Tick **Trim**, drag the two handles or type the times (`1:20`, `1:02:30`); the frames above show where each end falls, and the bubble shows the frame under the handle as you drag. Arrow keys nudge the selected handle by 1 s (`Shift`: 10 s) |
| Subtitles | Tick **Subtitles** (video only). Trimmed clips are saved without them |
| Choose the cover | In **Audio** with MP3 or M4A, tick **Cover from video** and drag the handle to the frame you want |
| Retry a failed download | ↻ next to it in the queue; hover the error to see yt-dlp's own message |
| Cancel or remove | ✕ next to it in the queue |
| Find the file | 📂 next to a finished download, or **Open folder** |
| Change where files go | Click the folder next to **Save to** |
| From Explorer | Copy a link, right-click a folder (or inside one) → **Download copied link with Mura** |

From a terminal: `MuraConverter.exe mp3 <link>` or `MuraConverter.exe mp4 <link>` downloads straight away without opening the window; `--clipboard` takes the copied link and `--dir <folder>` picks where it goes.

Trimmed files carry the range in their name, e.g. *(trim 1m20s-2m45s)*. Playlists go into a folder named after the playlist, numbered in order. A file that already exists is never replaced: the new one gets a number, *Title (2)*. That includes downloading the same video, audio or cut again. A repeated playlist, with the same options and folder, skips the items whose file is still there as Mura saved it. Podcasts and pages that yt-dlp only reads in a generic way are downloaded whole again, as their videos can't be told apart.

If the download folder is not available when a download ends, or Mura is closed while saving it, the finished file is kept and Mura saves it the next time it opens. In the queue you can also save it in another folder or discard it.

The frames for trimming and for the cover are read straight from a small stream of the video, a few kilobytes each: nothing is downloaded until you click **Download**.

---

## ⚡ Performance

Measured on the development PC (Windows 11), with the window open and idle:

| | |
| --- | --- |
| Idle CPU (60 s, window open) | ~0.6 s |
| Memory, window open | 105 MB working set, 48 MB private |
| Memory, minimized | 20 MB working set (Mura gives memory back when minimized and idle) |
| Idle threads | 13 |
| Installer / installed size | 125 MB / 388 MB (includes the .NET runtime, yt-dlp and FFmpeg) |

Mura only runs while its window is open: no tray icon, no background service, nothing at startup.

---

## 🔧 Build

Requirements: .NET 10 SDK and Inno Setup 6 (`winget install JRSoftware.InnoSetup`).

```powershell
.\build.ps1
```

It downloads the pinned yt-dlp and FFmpeg builds into `Mura Converter/tools/` (checking their SHA-256 hashes), runs the tests in `tests/`, publishes the app and writes the installer to `dist/`. `-SkipTests` and `-SkipInstaller` leave those steps out.

---

## 📚 Dependencies

- [yt-dlp](https://github.com/yt-dlp/yt-dlp) — downloading from YouTube and many other sites
- [FFmpeg](https://ffmpeg.org) — merging and converting audio and video

See [third-party notices](THIRD-PARTY-NOTICES.md) for licenses.

---

## 🪟 Compatibility

Windows 10 (version 1809 or newer) and Windows 11, 64-bit.

---

## 🧪 Project Status

✅ Stable.  
This project is fully functional as-is and ready to use.
Future updates to improve features or the interface are not ruled out.

---

## 📄 License

[MIT](LICENSE) © VitomDev

The names and logos are not covered by the license: see [TRADEMARKS.md](TRADEMARKS.md). 💸 Mura is free: if you paid for it, you were scammed. Get it only from GitHub or Vitool Box.

---

## 📲 Contact

Feel free to reach out or follow me:

- 🐙 GitHub: [@VitomDev](https://github.com/VitomDev)
- 🐦 Twitter/X: [@VitomDev](https://twitter.com/VitomDev)
- 🎮 Twitch: [@VitomDev](https://www.twitch.tv/VitomDev)
- 💼 LinkedIn: [VitomDev](https://www.linkedin.com/in/víctor-escós-batalla/)
