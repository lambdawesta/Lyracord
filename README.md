<p align="center">
  <img src="docs/banner.png" alt="Lyracord — Discord for Windows 10 Mobile" width="100%">
</p>

<h1 align="center">Lyracord</h1>

<p align="center">
  <strong>Unofficial Windows Phone Metro Discord client with DAVE E2EE voice &amp; two-way video calls, Go Live screen sharing, and native QR/password sign-in for Windows 10 Mobile &amp; Windows 10/11</strong>
</p>

<p align="center">
  <a href="https://github.com/lambdawesta/Lyracord/releases/latest"><strong>Latest Release (.appx)</strong></a>
  &nbsp;·&nbsp;
  <a href="https://t.me/lyracord"><strong>Telegram Community</strong></a>
  &nbsp;·&nbsp;
  <a href="LICENSE"><strong>MIT License</strong></a>
</p>

---

Lyracord is a fork of [Unicord](https://github.com/UnicordDev/Unicord) by Thomas May (WamWooWam), rebuilt and maintained by **lambdawesta** to keep **Windows 10 Mobile** (`10.0.15254`, ARM32 — e.g. Lumia 950 / 950 XL) running smoothly on modern Discord servers.

## Features

- **Modern Discord Voice & Two-Way Video (DAVE E2EE):** voice gateway v8, `aead_xchacha20_poly1305_rtpsize` transport encryption, end-to-end encryption via Discord's open-source [libdave](https://github.com/discord/libdave), and two-way H.264 video calls (front/rear camera switching, picture-in-picture preview, fullscreen stage, and per-user volume `0%–200%`) powered by the native **Lyracord.Voice** engine.
- **Server Voice & Direct Message Calls:** join server voice channels or ring friends directly in 1-on-1 DMs and group DMs — with live participant tiles, join/leave chimes, speaking rings, VoIP audio route switcher (speaker / earpiece / headset / Bluetooth), lock-screen background execution, and silent **Action Center call controls** (mute / deafen / leave on top of any app).
- **Go Live Screen Sharing & Stream Viewer:** broadcast your phone's entire screen (plus system audio via WASAPI Loopback with **WebRTC AEC3** removing call voices) in voice channels and DM calls using DXGI Desktop Duplication + Adreno GPU downscaling, auto-rotation, and quality presets — plus full H.264/Opus stream viewing with RTCP NACK/RTX packet recovery.
- **Native Sign-In & Built-In hCaptcha on W10M:** sign in directly via **QR Remote Auth v2**, **Email / Phone + Password + 2FA** (TOTP, SMS, backup codes), or Discord token — with built-in interactive **hCaptcha** via EdgeHTML WebView on Windows 10 Mobile (and WebView2 on Desktop) and Chrome-aligned DSharpPlus identity headers.
- **Windows Phone Metro** stays dark with an AMOLED-black background, even when the phone uses a light theme.
  - Metro Start hub with accent-coloured tiles, a live friends tile, an active call tile, and up to four pinned chats.
  - Unified Windows Phone "Messaging" speech bubbles across both direct messages and server text channels (square avatars, role colours, Discord server tags `primary_guild`, stickers & attachments);
  - Full-screen Metro profile cards & redesigned Metro **Account** settings (Discord banners, badges, server tags, live status picker, activity & game widgets, connected accounts, and one-tap message/call/friend actions);
  - Instant search across servers, direct messages, and friends, plus **Add Friend**, incoming/outgoing request management, and **Join Server** by invite link;
  - Unified Metro settings, turnstile & feather animations, and optional **Rich Presence** (*Lyracord · Windows 10 Mobile*).
- **Activity** groups unread chats, favorites and text drafts. Muted chats appear in **Unread** only for mentions. Press and hold a chat to add it to favorites or pin a favorite to the home screen. Deleted drafts have a five-second **Undo** option.
- **Replies and reactions** are available by touch. Swipe right to reply without opening the keyboard, or double-tap a message to choose from six emoji. Tap a quote to highlight the original. Use **Return** or **Back** to retrace a chain of replies.
- **Reading positions and bookmarks** are stored on your device. Lyracord remembers your place in each chat across restarts. Choose **Add bookmark** from the message menu, then open **Start → Bookmarks** to search or sort messages into folders. Bookmarks are local to each account. Short excerpts can remain on the device after the original message is deleted.
- **Voice messages** can be reviewed before sending. Listen to the recording, then tap **Send** or **Delete**. Tap the waveform during playback to seek. Lyracord remembers your speed (1×, 1.5× or 2×) on supported devices.
- **Call sounds** come in three themes — Warm, Drops and Wave. In **Settings → Sounds**, preview or mute each of the four signals and adjust their shared volume independently of the call.
- **Chat tools** include forwarding, polls (create, vote, live results), bot buttons, selects and forms, **slash commands** (parameters, file uploads, the bot's suggestions while typing) and apps' commands for a message or its author, threads, forums (new posts, tags, sorting), GIF & sticker picker with favourites, the "new messages" bar, a mentions tab, pins, search and a quick switcher (`Ctrl+K`).
- **Servers & Direct Messages** include server events (mark "interested", jump to the channel), invites with expiry and use limits, server and channel notifications, server management, a **role editor** (colour, permissions, order and member roles), the **audit log**, group DMs (create, add people, rename, members, leave), custom status and several accounts. Editing a role preserves newer permissions such as creating polls and sending voice messages.
- **Pictures and stickers** have fallback previews. Lyracord requests PNG versions of WebP images on Windows 10 Mobile. If a preview fails, the app can load the original attachment. Tap **Retry** in chat if needed. Lottie stickers and stickers that fail to load appear by name only, both in chat and in the picker.
- **On Lumia**, Lyracord reconnects after you return to the app or regain network access. The cache manager and Lite mode help limit memory and data use. Lite mode also activates temporarily when memory runs low.
- **Fast Startup & Low Bandwidth (`CLIENT_STATE_V2`):** binary local server cache, versioned read states and server notification settings (cutting `READY` payload sizes from ~4 MB to ~485 KB), streaming `JsonReader` guild channel parsing, and fast background `MESSAGE_ACK` badge updates.
- **In-App GitHub Updates:** checks GitHub Releases automatically, syncs release notes on the *About* page, and downloads architecture-matched `.appx` updates directly to `Downloads`.
- **Languages:** English, Русский, and Українська (switchable on the sign-in screen and in Metro settings).
- **Privacy & Diagnostics:** 50 MB capped local image cache with one-tap clear, DPAPI-encrypted background token copy, saveable `.txt` / clipboard diagnostic reports with no tokens or private keys, and optional settings override for `ClientBuildNumber` / guild cache.

> **Unofficial client.** Lyracord is not affiliated with, endorsed, or supported by Discord Inc. "Discord" is a trademark of Discord Inc. Discord's Terms of Service do not permit unofficial clients — use at your own risk.

## Installing on Windows 10 Mobile (Lumia)

1. Download the latest release files from [**Releases**](https://github.com/lambdawesta/Lyracord/releases/latest):
   - `Lyracord_<version>_ARM.appx`
   - `Lyracord.cer` *(only needed once on first install)*
   - `Lyracord_ARM_Dependencies.zip` *(extract and attach the `Microsoft.*.appx` files if your phone does not already have them)*
2. On your phone, enable **Developer Mode** and **Device Portal** (*Settings → Update & security → For developers*).
3. Open Windows Device Portal in your browser → **Apps → Apps manager → Install app**.
4. Select `Lyracord_<version>_ARM.appx`, attach `Lyracord.cer` (first install) and any missing dependency `.appx` files, then click **Go**.
5. Launch **Lyracord** and sign in using **QR Code** (scan with the official Discord mobile app), **Email/Phone + Password (+ 2FA)**, or your Discord token. Never share your token with anyone.

Open **Settings → About** and find **Updates** to check GitHub Releases and download the latest package. Install it over the existing app to keep your sign-in and settings.

## Community & Support

- Telegram community: **[t.me/lyracord](https://t.me/lyracord)**
- Issues & feedback: **[GitHub Issues](https://github.com/lambdawesta/Lyracord/issues)**

## Project Layout

| Path | Description |
| --- | --- |
| `Lyracord/` | Main UWP app (C#, min contract `10.0.15063` / W10M `15254`). |
| `Lyracord.Package/` | Desktop packaging project (`Lyracord.Desktop`). |
| `Lyracord.Shared/` | Shared constants, badge/tile helpers & interop models. |
| `Lyracord.Background/` & `Lyracord.Background.Tasks/` | Background notifications & live tile tasks. |
| `Libraries/DSharpPlus/` | Vendored DSharpPlus with Lyracord patches (`CLIENT_STATE_V2` binary guild/read-state/settings cache, streaming channel reader, `primary_guild`, DM voice & `CALL_CONNECT`, friend/invite APIs, Chrome-aligned headers). |
| `Libraries/LocalPackages/` | Local NuGet feed containing the native C++/WinRT voice, H.264 video & Go Live module `Lyracord.Voice` (`1.19.14`). |
| `tools/build.ps1` | Sideload build script for ARM (phones) and x64 (PCs). |
| `tools/branding/` | Procedural generator for Lyracord's geometric Metro icons & wordmarks. |
| `docs/` | Project branding assets. |

## Building from Source

Requirements:
- Visual Studio 2022 Build Tools (UWP workload, MSVC v143 C++ x64/ARM, CMake);
- Windows SDK `10.0.19041` (required for ARM32 UWP) and `10.0.22621` / `10.0.26100`;
- .NET Framework 4.7.2 targeting pack and .NET SDK;
- Self-signed code-signing certificate **`CN=Lyracord`** in `CurrentUser\My`.

Package identity: `Name="Lyracord"`, `Publisher="CN=Lyracord"`, `PublisherDisplayName="lambdawesta"`.

```sh
git submodule update --init --recursive
```

Build via the helper script (handles 8.3 short paths and `/m:1` for Windows Community Toolkit):

```powershell
powershell -ExecutionPolicy Bypass -File tools\build.ps1 -Platform ARM
# or -Platform x64
```

## License

MIT, see [LICENSE](LICENSE). Lyracord preserves the original Unicord copyright notice; third-party components and their licenses are listed in [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md) and on the app's *About* page.
