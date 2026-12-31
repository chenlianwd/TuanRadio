<div align="center">

<img src="docs/branding/banner.jpg" alt="TuanRadio — A retro radio experience powered by AI DJs." width="100%" />

# TuanRadio

**A retro radio experience powered by AI DJs.**

[![Release](https://img.shields.io/github/v/release/chenlianwd/TuanRadio?style=flat-square&color=56F5C4)](https://github.com/chenlianwd/TuanRadio/releases)
[![Platform](https://img.shields.io/badge/platform-Windows%2010%2F11%20x64-0078D6?style=flat-square)](https://github.com/chenlianwd/TuanRadio/releases)
[![Android](https://img.shields.io/badge/Android%208%2B-ARM64-237D47?style=flat-square)](#android)
[![.NET](https://img.shields.io/badge/.NET-10-512BD4?style=flat-square)](https://dotnet.microsoft.com/)
[![License](https://img.shields.io/badge/license-GPL--3.0--only-blue?style=flat-square)](LICENSE)

[简体中文](README.md) | **English**

</div>

---

TuanRadio is a retro AI radio player built with **.NET 10** and **Avalonia**. Ask a DJ for a song, listen to personalized sets with spoken introductions, or play local music, online tracks, internet radio and podcasts directly.

The [Windows desktop app](#quick-start) supports offline voice requests, audio loopback visualization and a LAN remote. The [standalone Android app](#android) supports text requests and background playback without a PC.

<div align="center">
  <img src="docs/screenshots/en/demo.gif" alt="TuanRadio live demo — retro clock stage, real-time spectrum, synced lyrics, and AI DJ chat" width="520" />
  <br />
  <sub><em>Live demo: pixel-art DJ lip-sync & studio red ON AIR lamp, live spectrum switching, hover-revealed edge progress rail, and Clock ↔ Synced Lyrics mode.</em></sub>
</div>

---

## Quick Start

### Option 1: Install & Listen in 1 Minute (Recommended for Users)

No build tools or API keys required to start listening right away (local library, Audius, global internet radio, and podcasts work out of the box):

1. Download the latest Windows release from **[GitHub Releases](https://github.com/chenlianwd/TuanRadio/releases)**:
   - **Installer (Recommended):** `TuanRadio-win-Setup.exe` — no admin rights needed, self-contained .NET runtime, desktop shortcut, and one-click in-app delta auto-updates via Velopack.
   - **Portable ZIP:** `TuanRadio-v*-win-x64.zip` — unzip anywhere and launch `AIRadio.exe`.
2. Launch TuanRadio and press play — or open **Settings → AI Service** to connect any OpenAI-compatible, Anthropic-compatible, or local Ollama LLM to unlock AI DJ hosting, voice requests, and smart curation. No API key? Click **Enable free** in the status bar and pick one of two paths in the wizard: sign up with Zhipu for a free GLM-4-Flash (and GLM-4.7-Flash) key, or choose **Run offline on this PC** and let the player download and start a local AI for you (about 4.7 GB, works without Internet; needs a dedicated GPU to feel fast — the wizard tells you honestly whether your PC can handle it first).

> **Windows Notes**
> - **Minimum OS:** Windows 10 2004 (Build 19041) or later, x64.
> - **SmartScreen:** Releases are currently unsigned. On first launch, click **More info → Run anyway** if prompted.
> - **On-Demand Downloads:** Hold-to-talk voice requests download the offline Whisper model (`ggml-base.bin`, ~140 MB) on first use (can also be placed manually at `%LOCALAPPDATA%\AIRadio\models\ggml-base.bin`). Choosing **Run offline on this PC** downloads a local AI runtime and model on demand (about 4.7 GB, stored under `%LOCALAPPDATA%\AIRadio\ollama`; removable from **Settings → AI Service**).

> **Public releases (Windows v1.7.0 / Android v1.1.0 and later)** remove built-in NetEase, Kugou, Kuwo, Migu, YouTube, and SoundCloud integrations along with bundled proxies, hardcoded third-party radio streams, and cross-source lyrics/artwork lookups. Existing favorites, playlist track IDs, and source preferences are preserved, and legacy local credentials can be cleared in Settings. Extract portable builds to a new folder.

**Music plugins** — Open **Manage music plugins** in the source settings. Windows supports manual updates and restoring the preceding signed package. Each provider runs in a separate Windows AppContainer with internet access. On Android, install or update the companion app through the system. Verify the publisher certificate fingerprint independently and review permissions after each update. Filter plugins that need attention, review permission changes, and copy a redacted summary from **Details**. See the [plugin guide and test fixtures](plugins/README.md).

**Development build** — On Windows, choose **＋ Platforms → Import or update** in Library or Search, select a `.trplugin` file and review it before installing. Dropping the file onto **My music platforms**, or double-clicking it, starts the same review; nothing is installed until you confirm. On Android, install and open the companion once, then pair it under **Discover → Music → ＋ Add platform / My playlists**. Standard setup suggests search and playback when both are available. For personal playlists, allow sign-in and playlist access. AI DJ defaults to off. Use **Find versions** to review matches before saving older favorites or playlists as new copies. The public host does not distribute commercial plugins.

### Option 2: Run from Source in 3 Minutes (For Developers)

**Prerequisites:** Windows 10/11 (x64) and [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0).

```bash
# 1. Clone the repository
git clone https://github.com/chenlianwd/TuanRadio.git
cd TuanRadio

# 2. Run the public build
dotnet run --project AIRadio.Desktop/AIRadio.Desktop.csproj

# Verify upgrade compatibility
dotnet test tools/PublicHostChecks -c Release

# 3. Run the automated test suites (3,900+ xUnit & Avalonia headless tests)
dotnet test AIRadio.Core.Tests/AIRadio.Core.Tests.csproj -v:minimal
dotnet test AIRadio.Desktop.Tests/AIRadio.Desktop.Tests/AIRadio.Desktop.Tests.csproj -v:minimal -p:UseSharedCompilation=false
```

> **Tip:** In Git Bash, always use `-p:` instead of `/p:` for MSBuild properties.

---

## Android

Runs on **ARM64 phones with Android 8.0 or later**. Testing on a Meizu 20 running Android 16 covered playback, podcast covers and bitrate badges, lock-screen media controls, Bluetooth A2DP output, same-signer plugin upgrades, and multi-source search; extended screen-off playback, incoming calls, and Bluetooth switching remain in ongoing testing. See the [device test results](docs/plans/2026-12-10-android-port-design.md#32-首轮真机验收与音源修复) (Chinese).

On the [Releases](https://github.com/chenlianwd/TuanRadio/releases) page, open the release whose tag starts with `android-v` (the one marked Latest is the Windows version) and download `TuanRadio-Android-vX.Y.Z-arm64.apk`. You can also open a successful [Android build](https://github.com/chenlianwd/TuanRadio/actions/workflows/android.yml), download `tuanradio-android-arm64` under **Artifacts**, extract the archive and install the APK. If Android reports a signing mismatch, back up anything you need before uninstalling. Uninstalling clears local app data. The app shows stable `android-vX.Y.Z` updates with an APK, along with a few lines of what's new; tap **Update** to download and verify the package inside the app and hand it to the system installer (the first time, allow "install unknown apps" for TuanRadio in system Settings), or use **Release page** to download and install yourself; the automatic check can be turned off in Settings. (The release notes, the automatic-check switch and in-app download arrive after v1.0.0; v1.0.0 only points you to the release page when it finds a new version.)

- **Radio and AI DJ** support swipe controls, four repeat modes, song feedback and stories. If tracks are queued, mood changes take effect at the next recommendation. Local rules handle common song requests when the model is unavailable or unconfigured. Online search still needs a connection. Saying you don't want a song (for example "don't play this one") never queues that same song, even if the DJ goes ahead with it; the DJ picking a different song still works. This rule is shared with the desktop app. The heart next to the song title is a favorites switch; saving a song also tells the DJ you like it. While a stream is being resolved or buffered, the play button shows a waiting state and tapping it pauses. Ask the DJ to change the volume, set a sleep timer, switch repeat or change light/dark mode: changes that apply right away get a receipt under the reply with an Undo button, and changes such as switching host ask you to confirm first. Plain commands such as “音量调到 30” (volume to 30), “定时 30 分钟” (sleep timer in 30 minutes), “单曲循环” (repeat one), “深色模式” (dark mode), “暂停” (pause), “下一首” (next track) or “继续播放” (resume) take effect right away, without waiting for the model, and work without one. Local commands are primarily in Chinese, with limited English support for volume. Song requests can name several artists to alternate between them, or chain several songs in one sentence.
- **Hosts and voices** Each of the six built-in hosts can use any of the free Edge voices, with pitch and rate adjustments and a short preview for each voice. Settings lets you create custom hosts (name, bio, persona, accent color, avatar). Speech can use the built-in voices or an OpenAI-compatible, GPT-SoVITS or Fish Audio service (HTTPS only; keys are encrypted on the device). Character cards can be imported and exported without secrets. The host avatar on the radio tab lip-syncs to announcements and changes expression with the DJ's mood. Radio sound effects can be turned off.
- **Live spectrum, lyrics and background playback** The spectrum follows the music and the DJ's voice. Pull down on the stage to open full-page lyrics and tap a line to jump there. The list can be scrolled by hand and follows the current line again a few seconds after you let go; previous, play/pause and next sit at the bottom of the page. Album covers for online songs are fetched automatically, podcast episodes use the show's own image, and both are shown in the lock screen and notification controls; the quality badge shows the codec and bitrate actually playing. When another app briefly interrupts playback, it pauses or lowers the volume and resumes afterwards.
- **Chat and interaction details** The chat tab can clear the current conversation in one tap (the DJ's saved music taste is kept), and tapping a DJ reply copies it. While the on-screen keyboard is open, tapping the blank part of the chat puts it away and keeps the unsent draft. Clearing the play queue and removing legacy account data ask for confirmation first. Play, skip, favorites and drag-to-reorder give light haptic feedback, and sheets can be dismissed by dragging their title downward.
- **Discover and Settings** support local music, online favorites, per-track queue editing and play-next, podcast speed controls and AI summaries based on episode notes. Radio stations can be browsed by genre and favorited. Custom stations are probed before they are saved, and M3U / M3U8 / PLS playlists can be imported. Podcasts can be unsubscribed, and subscriptions can be imported and exported as OPML. Light or dark mode can follow the system. You can reorder sources, choose a fallback strategy and diagnose each source. The AI model service's model list can be fetched. Disabling a source lets the current track finish. Queued online tracks are checked again before playback. Unavailable or disabled local documents never trigger online fallback searches.
- **Upgrading** Favorites, playlist identifiers and source preferences are preserved. For a retired source, choose **Find versions** to search by title and artist. Check the version, then choose **Save version** on Windows or use ♡ to favorite it or ⋯ to queue it on Android. The original entry is kept. Legacy credentials stay local until you confirm cleanup in Settings.
- **Batch matching** The Windows library and favorites, and Android favorites and queue, show how many retired tracks can be matched. Review the sources before starting. Pause, resume or retry within the panel. Select strong matches together and review other versions individually. Confirm to save. Android queue matches go to favorites without changing playback. Closing the panel discards unsaved choices.
- **Source connections** appear under Settings → Sources. OpenSubsonic tests your HTTPS server URL, username and password before saving. Jamendo needs a Client ID and shows per-track creator attribution, CC license, and track-page links; Audius includes direct links to its Terms and Privacy Policy. Credentials are encrypted on the device. Disabling a source keeps its credentials. Tap Configured → Remove credentials and confirm to delete them.
- **Learn from chats is on by default.** You can turn it off under Settings → Profile → Learn from chats. While it is on, the app keeps up to 20 excerpts locally, each up to 200 characters. It sends them to your configured AI service for a summary, typically after eight excerpts or on manual refresh. Success clears the excerpts used. Turning the option off clears the excerpts and personality summary from your profile while keeping music preferences. Taste learning is on by default and can be turned off in the same card. Turning it off only pauses it; what it learned is kept.
- **Weather** estimates your city from your public IP and queries Open-Meteo for local conditions. The DJ may include the location name and weather in requests to your configured AI service.

---

## Screenshots

| Clock Stage (Default) | Synced Lyrics Mode |
| :---: | :---: |
| ![Clock Stage](docs/screenshots/en/main-stage.png) | ![Lyrics Mode](docs/screenshots/en/main-lyrics.png) |

*Left: Retro pixel-art DJ avatar + pulsing-colon digital clock + real-time 1024-point WASAPI loopback spectrum + ambient weather + edge-glow progress & volume rails + conversational AI DJ chat with host avatars. Right: Click the center stage to toggle between the clock and line-by-line synced lyrics while keeping live dual-side spectrums active.*

| Settings: AI Service & Presets | Settings: Music Sources & Governance |
| :---: | :---: |
| ![Settings AI](docs/screenshots/en/settings-top.png) | ![Settings Sources](docs/screenshots/en/settings-bottom.png) |

<div align="center">
  <img src="docs/screenshots/en/compact-mode.png" alt="Compact Mode" />
  <br />
  <sub><em>Compact Mode: one-click collapse to a 2-row mini player with live single-line lyrics, synced mini spectrum, lossless badge, and optional always-on-top pinning.</em></sub>
</div>

---

## Key Features

- **Tune your station (development build)** Send “more oldies”, “less sad music”, “more relaxing music” or “more upbeat music” as a standalone chat message on either device. No model setup is required. The preference applies to future automatic picks without interrupting playback or changing your queue. Focus and sleep modes take priority. Say “reset recommendations” or restart the app to clear it.
- **Recent music (development build)** Replay up to 100 songs from this device under Favorites → Recent on Windows or Discover → Music → Recent on Android. Replaying a song moves it to the top. Clearing history keeps your favorites, queue and listening profile.
- **Daily & sync (development build)** Open the Windows library or Discover → Music on Android to create morning and evening editions, revisit saved programs or save the current queue. Automatic recommendations locally deprioritize recent songs. Select categories for a plaintext backup or a one-time LAN transfer with a pairing code from Windows. Preview changes before merging.
- **Playback preferences (release candidate)** Open Daily & sync → Queue & picks to enable continuous playback, fade-out or ReplayGain for this session. Continuous playback requests the next URL near the end of the track. Leveling reduces loud tracks with ReplayGain tags. After speech or a navigation prompt, the music returns to the latest volume setting.
- **DJ memory (release candidate)** While a track is playing, say “remember this artist”, “who did I ask you to remember?” or “forget my artist”. Each DJ stores one artist locally. Automatic recommendations use this preference to rank comparable candidates. Ask “what’s up next” to preview the queue. Shuffle leaves the order open.
- **Search and handoff (release candidate)** In Explore library, combine title, artist and album keywords in any order and narrow the results to favorites. Plugin playlists also support version keywords. Android shows up to 40 tracks per queue page. Choose Back to now playing to return. When Windows lists several network addresses, select the one on the same network as the phone before pairing.
- **Mobile playback (next development build)** Swipe left or right on the full-screen lyrics header for the next or previous track. Swipe down to close. After scrolling, tap Follow lyrics to return to the active line without seeking. Long queues have First and Last page shortcuts.
- **Sleep timer (next development build)** In Android Radio → Tune → Sleep timer, choose 15, 30, 45, 60 or 90 minutes, matching the desktop presets. You can also stop after the current track except during live streams. The button shows time remaining and the check mark shows the original duration.
- **Queue & picks (development build)** Review why songs were picked, edit a queue copy, favorite online tracks in bulk or find other versions. Save a handoff to capture the current position and the remaining portable tracks. Selecting Playlists transfers all portable lists. After confirming the import, open the handoff in Saved lists and choose Resume. Both devices need their own source access.
- **Explore library (development build)** Open Daily & sync → Explore library to browse tracks on this device by artist, album or keyword. Select Favorites only, then Organize to save a selection as a playlist. Related tracks share albums, artists or playlists. Browsing does not change what sync can transfer.
- **DJ memory (next development build)** Open Daily & sync → Queue & picks → DJ memory to view, add, edit or remove up to eight artists per DJ on this device. The artist from the previous version carries over. “Forget my artist” clears the current DJ’s entire list. Disabling chat learning or resetting the profile clears all DJs’ lists.
- **Plan a program (next development build)** Under Queue & picks, lock tracks in place, reorder the others or select New picks. A short batch keeps some earlier picks. Only Play and replace queue changes playback. Leaving the editor discards the draft.
- **Automatic picks (next development build)** With listening history learning enabled, the default station ranks artists locally using favorites and up to 20 recent signals from the past 24 hours. Finishing or liking a song boosts its artist. Repeated skips of the same song count once. Programs try to separate songs by the same artist or in the same genre. Turn off learning to stop short-term ranking.
- **LAN troubleshooting** Choose Send on one device and Receive on the other. Select the PC adapter on the phone’s network. If the PC is unreachable, check guest Wi-Fi and client isolation. If the connection is refused, reopen Send or Receive on the PC and use a new pairing code.
- **Playback transitions (development build)** Queue & picks offers session-only controls for continuous playback, fade-out and ReplayGain. Continuous playback requests the next URL early from supported sources. The player still needs time to open the media. Leveling only attenuates tracks with negative gain tags. When retrying a song from the same source with valid timing information, playback attempts to resume half a second before the interruption.
- **Playback diagnostics (development build)** Open Daily & sync → Playback diagnostics to review the last 20 requests per source. Refresh reads local records without contacting a source. After repeated failures stop playback, retry the current track while keeping the queue. Model statistics summarize calls, failures, cancellations and average duration for this session. Internal retries count as one call. These statistics store no conversation text.
- **Recommendations and cleanup (development build)** Under Queue & picks → Recommendation preferences, target 25%, 50% or 75% unfamiliar artists in normal radio for four hours. Review the reasons for program picks while planning. In a queue copy, Select duplicates marks every occurrence after the first for each track ID across all pages. Review the selection before removing tracks.
- **Temporary preferences (development build)** Try “play relaxing Cantonese oldies”, “more discovery”, “more familiar artists” or “skip this artist”. Preferences expire after four hours. Say “reset recommendations” to clear them. Daily radio also offers five themed sets and a weekly recap based on retained local history.
- **Plugin playlists (development build)** Typing filters the loaded tracks locally. Search entire playlist reads up to 60 additional pages per pass. Repeat if more remain. Groups display up to 100 tracks each and preserve the original playback order. Reopening the last playlist shortly after leaving it restores the filter and group. Switching accounts clears this state.
- **Library and source switching (next development build)** Toggling Favorites only keeps the current artist or album open. Automatic fallback checks explicit live and acoustic labels. Playback may stop when no matching version is available.

- 🎙️ **Conversational AI DJ, Custom Hosts & Multi-Track Queueing**: Chat naturally to request single songs, curate artist-verified multi-track queues (with background pre-scheduling of the next radio batch), or **adjust radio preferences directly through chat with tiered confirmation** (plain Chinese commands for volume, the sleep timer, repeat and light/dark mode take effect right away, with or without a model)—or hold the mic button for offline Whisper speech recognition (with LLM homophone correction). Enjoy time-aware opening greetings, automatic transitions, and `STORY` trivia powered by built-in pixel-art DJs or **custom AI hosts** (static/multi-frame animated avatars, expanded language-filtered free **Edge TTS** voices with pitch/rate fine-tuning, OpenAI-compatible / GPT-SoVITS / Fish Audio TTS engines, and shareable character card import/export).
- 📻 **Retro Radio Aesthetics & Scene Modes**: Procedurally synthesized FM static and station chimes (zero bundled audio bloat), 1024-point WASAPI hardware loopback FFT spectrum (**6 clickable styles**: Classic Bars / Mirrored Pulse / Neon Wave / Star Particles / **Retro VFD** / **Aurora Glow**), hairline edge-glow progress & volume rails, **Focus Mode** (instrumental-friendly, uninterrupted playback), and **Sleep Timer + Bedtime Mode** (gentle fade-out, calmer curation, softer DJ whisper cadence).
- 🌍 **Global Internet Radio & Custom Streams**: Built-in global open radio directory with 8 curated offline fallback genres, custom stream URL entry with ICY metadata probing (supports LAN streams), and batch M3U / M3U8 / PLS playlist import.
- 🎧 **Podcast RSS / OPML & AI 1-Minute Digests**: Subscribe to RSS/Atom feeds, import/export OPML, persist episode resume positions, and control playback with dedicated **0.75x–2.0x speed** and **-15s / +30s** skip buttons. Tap **AI Digest** for a 1-minute spoken briefing from Shownotes—automatically falling back to built-in Whisper transcription when Shownotes are missing.
- 📱 **Zero-Dependency LAN Web Remote**: Embedded HTTP/WebSocket server with QR code pairing and constant-time token auth. Control playback, volume, seeking, podcast speed, Focus/Sleep modes, live synced lyrics, AI DJ chat, and browse playlists/radio/podcasts right from your phone on the same Wi-Fi.
- 🧠 **Local Long-Term Taste Profile**: Privacy-first local listening profile (30-day half-life artist affinity, language mix, time-of-day preferences, dislike blacklist, and LLM taste digest) injected into both Radio Mode curation and AI DJ conversations while actively preventing filter bubbles.
- 🔀 **Multi-source search** supports the local library, OpenSubsonic and Audius. Configure a Jamendo Client ID to include CC-licensed tracks with attribution and backlinks. Search all enabled sources or filter by source.
- 💎 **Transparent True Audio Quality**: Displays live quality badges (`Standard` / `HQ` / `Lossless` / `Preview`) with real codec, bitrate, sample rate, and channels decoded directly from LibVLC in tooltips.
- 🎨 **WCAG-Verified Themes, Palettes & Winter Christmas Mode**: System / Light / Dark modes paired with 5 accent palettes (Mint / Warm Amber / Vapor Purple / Ice Blue / **Winter Christmas**), automatically verified against WCAG 2.1 contrast gates. Winter Christmas adds a 2D dynamic snowfield with smooth melt-reset, rotating crystal snowflakes, warm stage fairy lights, a clickable shaking Christmas tree, a pixel Rudolph & Santa sleigh gliding across the progress bar, 4 clickable sled dog breeds (Samoyed / Shiba / Malamute / Husky) with 5 continuous animations and 2D footprints, a typing snow-splash chat bar, and DJ Santa hats.
- 🖥️ **Deep Windows Integration**: Velopack in-app delta auto-updates with a title-bar update reminder and a daily automatic check (can be turned off in Settings); if playback was paused before the update restart, the app stays idle afterwards. Offers hardware media key support, Windows SMTC lockscreen/overlay metadata, and system tray minimization.

---

## Interface & Settings Tour

### Main Window Regions

- **Title Bar & Brand Header**: Top chrome provides one-click Compact Mode collapse, minimize, and close; below it, the Brand Header hosts the animated retro pixel-art (or custom multi-frame) DJ avatar and bio with voice-driven lip-sync, expressions, and natural blinking (click to open the host roster card grid), paired with the 5-button action cluster (multi-source search overlay, Focus Mode, Sleep Timer, LAN Web Remote QR pairing, Settings).
- **Clock Stage & Lyrics**: Recessed glass stage featuring a pulsing-colon retro digital clock (subtle dark-mode VFD glow) and line-by-line synced lyrics toggled with a single click, flanked by 1024-point real-time WASAPI loopback spectrums (click to cycle 6 styles including Retro VFD and Aurora Glow) and an Open-Meteo ambient weather indicator.
- **Player Deck**: Live 3-bar mini level meter, track metadata and true audio quality badge, tactile transport controls (including Shuffle and 4-state Repeat `DJ/ALL/ONE/OFF`) and heart favorite, library/radio/podcast drawer button, matching hairline glow volume rail (2px at rest with persistent percentage readout, thickening to 4px with a centered tuning needle on hover/drag), instant feedback row (`NOPE` / `SIM` / `CALM` / `FIRE` / `STORY`; automatically switches to podcast speed & `-15s / +30s` controls during podcast episodes), and bottom edge hairline glow progress rail.
- **Chat & Status Bar**: Studio logbook DJ subtitles (tagged with each speaking host's avatar & accent) and song-request note bubbles with multi-track queue curation and hold-to-talk offline Whisper voice requests, paired with the `TUANRADIO FM` callsign and unified broadcast indicator (`ON AIR` / `CURATING` / `SEARCHING` / `SPEAKING` / `ERROR`, switching to studio red when the DJ speaks or the mic is live).

### Settings Navigation (5 Sections)

| Section | What You Can Configure |
| :--- | :--- |
| **AI Service** | Multi-endpoint preset catalog (DeepSeek, Zhipu GLM, Kimi, Qwen, SiliconFlow, OpenAI, Anthropic, Gemini, local Ollama) with provider & billing-tier endpoint switching, per-domain DPAPI-encrypted credentials, recommended & remote-fetched model picker, and one-click connection diagnostics; an **Enable AI DJ for free** wizard (free-model badges, one-click Zhipu free key setup, or running offline on this PC: hardware check, resumable download, and automatic start of a local AI runtime and model, with an uninstall entry) appears until an LLM is configured |
| **Music Sources** | OpenSubsonic / Audius / Jamendo credentials and disclosures, per-source enable/priority ordering (including Local Library; folder import & rescan live in the Library drawer), global source policy, and per-source health/entitlement/risk diagnostics |
| **Host & Voice** | Built-in & custom AI host creation/editing, static or multi-frame avatar preview & prompt copy, expanded language-filtered free Edge TTS voices with pitch/rate fine-tuning, OpenAI-compatible / GPT-SoVITS / Fish Audio external TTS engines, character card import/export, voice broadcast & procedural FM static/chimes toggles, and music ducking vs. pause-on-speak mixing |
| **Appearance & General** | English / Chinese UI & AI reply language, weather city search or IP auto-location, System / Light / Dark themes × 5 WCAG-checked palettes (including interactive Winter Christmas), starfield & spectrum style, Compact Mode pinning/lyrics/wheel volume, close-to-tray behavior, LAN Web Remote settings, and Velopack in-app updates |
| **Listening Profile** | Taste learning toggle, LLM taste digest & listener impression, language mix and time-of-day preferences, favorite/avoided artists, Dislike blacklist management, and one-click profile reset |

> **Data & Logs:** All settings, playlists, local taste profiles, and logs are stored locally under `%APPDATA%\AIRadio\` (check `logs\airadio-*.log` if troubleshooting playback).

---

## Project Structure

```text
AIRadio.Core/               Cross-platform core domain library (net10.0, platform-free, source-generated JSON)
  Models/                   RadioState, TrackComparer, VoiceOption, and shared models
  Services/                 AudioService core, RadioOrchestrator, AI DJ, LLM, Edge TTS, Lyrics,
                            Listening Profile, Sleep Timer, and Scene Modes
AIRadio.Desktop/            Windows desktop host app (Avalonia 11.3.9 + ReactiveUI + Velopack)
  Assets/                   App icons and vector assets
  Converters/               Shared XAML value converters
  Services/                 LibVLC playback engine, NAudio TTS output, WASAPI spectrum, Whisper STT,
                            Podcast transcription, LAN Web Remote (WebRemote/), System Tray & SMTC
  Themes/                   Colors.axaml tokens + 5 WCAG-checked accent palettes (incl. Winter Christmas)
  ViewModels/ Views/        ReactiveUI ViewModels & Avalonia views (Main, Settings, Compact, Search, Drawer)
AIRadio.Desktop.Music/      Standalone music domain library (net10.0, shared by Windows & Android)
  Models/                   Track, RadioStation, PodcastFeed, PodcastEpisode, RadioSceneMode
  Services/Music/           Contracts, Broker (orchestration, policy, cache),
                            Plugin protocol and playback transport policy,
                            Providers (Local, OpenSubsonic, Audius, Jamendo, Radio, Podcast),
                            Adapters, and Playback security (MediaUriPolicy & redirect guard)
AIRadio.Android/            Standalone Android app (net10.0-android36.0, Avalonia.Android + Media3 ExoPlayer)
  Platform/                 Media3 playback/TTS engines, AndroidKeyStore storage, permissions & settings
  Services/                 Foreground MediaSession service and process-scoped radio host
  UI/                       Dark/Light × 5 palettes, starfield/9-style spectrum/clock-lyrics stage, and 4-tab mobile UI
AIRadio.Core.Tests/         Shared core, plugin protocol and headless Android host tests
AIRadio.Desktop.Tests/      Windows desktop, Avalonia headless and Android headless UI tests
tools/                      Release pipeline (publish.ps1), branding scripts, screenshot utilities
```

---

## Architecture & Reliability

- **Decoupled Service Broker**: `AudioService` centralizes LibVLC playback, TTS ducking/interruption, and procedural FM audio; `MusicSourceBroker` orchestrates multi-source search, health circuit-breaking, policy ranking, and cross-source recovery behind `IMusicSourceBroker`.
- **Defense-in-Depth Playback Security**: Every external media URL passes fail-closed validation (`MediaUriPolicy`: scheme allowlist, private IPv4/IPv6 blocking, DNS re-check, no embedded credentials) plus hop-by-hop redirect inspection (`PlaybackRedirectGuard`).
- **Atomic Local Persistence**: Settings, playlists, podcast progress, and listener profiles use temp-file write-and-replace atomic saves with immutable cross-thread snapshots.

---

## Known Limitations

[Data use, clearing local records and reporting issues (Chinese)](docs/data-and-feedback.md)

- Third-party streaming APIs may change due to upstream rate limits or regional restrictions; mitigated via strict timeouts, health circuit breakers, lookahead preflighting, and cross-source fallback.
- Playback `Referer` headers are best-effort due to an upstream LibVLC 3 HTTP client limitation (`User-Agent` and `Cookie` headers are delivered reliably).
- Listening profiles are stored locally in `listener-profile.json` without cross-device sync. AI summaries, recommendations and DJ conversations may send relevant preferences or summaries to your configured model service.

---

## License

Released under **GPL-3.0-only** (see [LICENSE](LICENSE)), Copyright (C) 2026 chenlianwd.  
Third-party component licenses and attributions are listed in [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).
