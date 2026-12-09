<p align="center">
  <img src="docs/images/logo.png" width="128" alt="Boombox Deck logo">
</p>

<h1 align="center">Boombox Deck</h1>

<p align="center">
  A fast, native YouTube Music player for Windows 11<br>
  built with WinUI 3 and .NET NativeAOT. No Electron, no web wrapper.
</p>

<p align="center">
  <a href="LICENSE"><img src="https://img.shields.io/badge/license-MIT-blue" alt="MIT License"></a>
  <img src="https://img.shields.io/badge/platform-Windows%2011-0078D4" alt="Windows 11">
  <img src="https://img.shields.io/badge/WinUI-3-5C2D91" alt="WinUI 3">
  <img src="https://img.shields.io/badge/.NET-NativeAOT-512BD4" alt=".NET NativeAOT">
</p>

<p align="center">
  <b>English</b> · <a href="README.ko.md">한국어</a>
</p>

https://github.com/user-attachments/assets/6cce98f1-32fa-4e3d-93d6-80b58bd7f5bb

## Features

**Feels like Windows 11**
- Mica backdrop, light / dark / system theme, high contrast
- Per-monitor DPI, full keyboard navigation and screen reader support
- NativeAOT: instant start and a small memory footprint
- English and Korean UI, switchable in the app

**Native audio**
- Media Foundation playback engine with gapless playback
- Streaming and offline quality (high up to 256 kbps / normal / low)
- Loudness normalization based on YouTube's loudness data
- Output device picker in the player bar; pauses when the device is unplugged
- Stream cache (512 MB – 10 GB) so the songs you replay start instantly

**Synced lyrics and Now Playing**
- Time-synced lyrics from YouTube Music and LRCLIB: click a line to seek, instrumental gaps shown
- Full-screen Now Playing (F11) with a blurred album-art background and large lyrics
- Always-on-top mini player with a live lyric line, like, and wheel volume

**Your library, offline too**
- Home with mood/genre filters, Explore (new releases, charts by country, moods & genres, history), search with live suggestions
- Liked music, playlists (create, edit, reorder, delete), albums, artist subscriptions
- Save songs, albums and playlists for offline playback; saved playlists sync when you're back online
- Queue up to 500 tracks that survives restarts, drag-and-drop reordering, radio (autoplay) tuner and a Related tab

**Part of the shell**
- System media controls (SMTC) and hardware media keys
- Lives in the system tray, with a two-stage memory saver while idle (playback keeps going)
- Taskbar thumbnail buttons and jump list (Liked Music, recent playlists)
- Track-change toasts in the background and optional start with Windows

## Screenshots

| Now Playing with synced lyrics | Lyrics panel |
|---|---|
| ![Now Playing](docs/images/en-02-nowplaying-lyrics.jpg) | ![Lyrics panel](docs/images/en-03-lyrics-panel.jpg) |
| **Search** | **Explore** |
| ![Search](docs/images/en-04-search.jpg) | ![Explore](docs/images/en-05-explore.jpg) |
| **Home** | |
| ![Home](docs/images/en-01-home.jpg) | |

## Install

- **Microsoft Store:** [Boombox Deck](https://apps.microsoft.com/detail/9PH1PKX609W9)
- **From source:** see [Development](#development)
- **[GitHub Releases](https://github.com/Seungchan0325/boombox/releases):** release notes for each version. Any package attached there is an unsigned developer build: Windows won't install it until you sign it yourself (see [Local dev signing](#local-dev-signing)), so use the Store unless you need that.

**Requirements:** Windows 11 (22H2, build 22621 or newer), x64 or ARM64, and a YouTube Music Premium (or YouTube Premium) account.

## Privacy

Boombox Deck talks only to YouTube Music (Google) and LRCLIB. There is no developer server, no ads, and no analytics or tracking SDK. Your sign-in stays on your PC, encrypted with Windows DPAPI. See the [privacy policy](docs/store/privacy-policy.md).

> [!NOTE]
> Boombox Deck is an independent app. It is not affiliated with or endorsed by Google LLC or YouTube. YouTube Music is a trademark of Google LLC.

## Development

See [docs/00-design-spec.md](docs/00-design-spec.md) and [docs/README.md](docs/README.md) for the architecture and specification.

### Prerequisites

- Windows 11 (22H2 / Build 22621 or newer)
- .NET 11 SDK
- [WinApp CLI](https://github.com/microsoft/WinAppCli): `winget install Microsoft.winappcli --source winget`
- Visual Studio C++ build tools for NativeAOT (`Microsoft.VisualStudio.Component.VC.Tools.x86.x64`; add `Microsoft.VisualStudio.Component.VC.Tools.ARM64` to cross-compile NativeAOT for `win-arm64`)

### Build & test

```powershell
# Debug (framework-dependent JIT with trim/AOT/CsWinRT analyzers enabled)
dotnet build boombox.csproj -c Debug -p:Platform=x64

# Release (NativeAOT by default; pass -p:BoomboxAot=false for ReadyToRun CoreCLR)
dotnet build boombox.csproj -c Release -p:Platform=x64

# Unit tests
dotnet test tests\Boombox.Tests

# Run locally with MSIX package identity
dotnet run
```

### Packaging & release

Use [scripts/package.ps1](scripts/package.ps1) (PowerShell 7) to produce repeatable MSIX packages under `artifacts\` (gitignored). Packages are **unsigned** by default and bundle the Windows App SDK runtime (`--self-contained`, ~37 MB for x64 NativeAOT) so they install on clean Windows 11 machines without a separate `Microsoft.WindowsAppRuntime.2` framework package.

```powershell
# Unsigned Release NativeAOT packages (x64 + arm64; skips arm64 if MSVC ARM64 tools are missing)
pwsh -File scripts/package.ps1

# Microsoft Store upload package (.msixupload: unsigned, framework-dependent + .appxsym symbols;
# bundles x64 + arm64 when MSVC ARM64 tools exist, otherwise x64-only with a warning)
pwsh -File scripts/package.ps1 -Store

# Smaller framework-dependent MSIX (~13.8 MB, declares Microsoft.WindowsAppRuntime.2)
pwsh -File scripts/package.ps1 -FrameworkDependent

# Multi-architecture .msixbundle (when both x64 and arm64 toolchains are installed)
pwsh -File scripts/package.ps1 -Bundle

# ARM64 fallback without MSVC ARM64 tools (ReadyToRun CoreCLR, -p:BoomboxAot=false)
pwsh -File scripts/package.ps1 -Arm64R2RFallback
```

#### Microsoft Store submission

Before uploading to Partner Center, apply the assigned Partner Center identity (`Package/Identity/Name`, `Package/Identity/Publisher`, `PublisherDisplayName`, and reserved `DisplayName`) with [scripts/set-store-identity.ps1](scripts/set-store-identity.ps1), then build the unsigned `.msixupload`:

```powershell
pwsh -File scripts/set-store-identity.ps1 `
  -IdentityName "<PartnerCenter Package/Identity/Name>" `
  -IdentityPublisher "CN=<GUID>" `
  -PublisherDisplayName "<Publisher Display Name>" `
  -DisplayName "<Reserved App Name>" `
  -Version "1.0.0.0"

pwsh -File scripts/package.ps1 -Store
```

See [docs/store/submission-checklist.md](docs/store/submission-checklist.md), [docs/store/policy-review.md](docs/store/policy-review.md), [docs/store/privacy-policy.md](docs/store/privacy-policy.md), and [docs/store/listing.md](docs/store/listing.md) for the full Store submission guide, policy review, privacy policy, and listing drafts.

#### Local dev signing

Generate a self-signed certificate **outside the repository** (never commit `.pfx` files) matching `Identity.Publisher` in [Package.appxmanifest](Package.appxmanifest):

```powershell
winapp cert generate --manifest .\Package.appxmanifest --output ..\devcert.pfx --export-cer
pwsh -File scripts/package.ps1 -CertPath ..\devcert.pfx
```

For production releases, sign with a CA-issued or Azure Trusted Signing certificate and include an RFC 3161 timestamp server (or set `BOOMBOX_SIGN_CERT`, `BOOMBOX_SIGN_CERT_PASSWORD`, and `BOOMBOX_SIGN_TIMESTAMP`):

```powershell
pwsh -File scripts/package.ps1 -Bundle -CertPath <release.pfx> -CertPassword <password> -Timestamp http://timestamp.digicert.com
```

If you sign and distribute your own build, update `Identity.Name`, `Identity.Publisher`, `PublisherDisplayName`, and `Identity.Version` in [Package.appxmanifest](Package.appxmanifest) to match your release certificate and version.

## License

[MIT](LICENSE)
