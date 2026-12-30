# Montage for Windows: design

**Date:** 2026-12-29
**Mac reference:** Montage 0.7.7 (`6f01de9`)

## Goal

A native Windows screensaver with every user-facing feature of Montage for macOS 0.7.7, kept in this repository under `windows/` with its own version number, starting at 0.0.1. "Feature complete" means every row of the parity table below is implemented, or is listed under *Deliberate differences* with a reason.

Supported systems: Windows 10 22H2 and Windows 11, x64 and Arm64.

## Technology

C# on .NET 10 LTS (supported until November 2028) with WPF. The release is one self-contained setup file per architecture, which installs itself as `Montage.scr`, so users install no runtime.

Alternatives considered:

- **Rust with Direct2D.** A much smaller binary, but the Options window would need a hand-built Win32 UI. That is the largest and most stateful part of the app.
- **.NET Framework 4.8 with WPF.** Already present on every PC and tiny, but it lacks the modern HTTP, JSON and async APIs this design relies on, and Microsoft no longer adds features to it.

## Layout

```
windows/
  global.json  Directory.Build.props  Montage.slnx  README.md
  build.sh  build.ps1                 test, publish and package
  packaging/                          icon source
  src/Montage.Core/                   net10.0, no Windows or WPF references
  src/Montage.Windows/                net10.0-windows, WPF, AssemblyName Montage
  tests/Montage.Core.Tests/           net10.0, xUnit; runs on macOS and Windows
  tests/Montage.Windows.Tests/        net10.0-windows, xUnit; compiles anywhere, runs on Windows
```

All logic lives in `Montage.Core` behind small interfaces, including the grid coordinator, the playback lifecycle and the Options view model. `Montage.Windows` holds only what needs Windows: WPF views, image decoding, Credential Manager, power state, display handling and installation. This lets the ported Mac tests run on either system.

**Packages:** only `xunit`, `xunit.runner.visualstudio` and `Microsoft.NET.Test.Sdk`, plus Microsoft's runtime packs. No other NuGet dependency.

**Build settings:** nullable enabled, warnings as errors, invariant culture for all persisted or transmitted text. `Directory.Build.props` sets the Windows version (`MontageVersion`, `MontageBuild`), independent of the Mac's `Version.xcconfig`.

## Contracts

Names are binding, because several authors build against them at once.

```csharp
namespace Montage.Core.Models;
enum ImageSourceType { Fanart, Posters, Mixed }        // JSON: "fanart", "posters", "mixed"
enum ProviderType { Plex, Jellyfin, Local }            // JSON: camelCase
enum ArtworkFraming { Fill, Fit }
enum PresentationPreset { Mosaic, PosterWall, Calm }   // each enum has DisplayName() text identical to Swift
record MediaLibrary(string Id, string Name, string Type);
record MediaItem                                       // init-only; TitleKey computed exactly as in Swift
record MediaFilter, MediaFilterCapabilities, MediaFilterOptions
abstract record LibrarySelection                       // LibrarySelection.All, LibrarySelection.Selected(ids); Includes(string?)
record ConnectionProfile                               // equality and hash by Namespace only
record SaverSettings                                   // constructor clamps exactly as in Swift; Applying(preset)
record ConnectionSnapshot
record LocalFolderReference(string Path)               // replaces the macOS bookmark; DisplayName, Identity
static class ArtworkSelection

namespace Montage.Core.Imaging;
interface IArtworkImage { int PixelWidth { get; } int PixelHeight { get; } long ByteCost { get; } }
record struct ImageDimensions(int Width, int Height);
interface IArtworkCodec {
    IArtworkImage Decode(byte[] data, int width, int height, CancellationToken ct);  // throws MediaNetworkException(InvalidImageData)
    byte[]? EncodeJpeg(IArtworkImage image);                                         // quality 85
    ImageDimensions? ReadDimensions(string path);                                    // header only; null if missing, corrupt or over 16 MiB
    IArtworkImage CreateFromBgra(int width, int height, byte[] pixels);
    IReadOnlySet<string> SupportedFileExtensions { get; }                            // ".jpg"; case-insensitive
}
static class ArtworkDecodePlan   // pure size maths and limits: 16 MiB, 32768 px side, 100 MP source, 8 MP decoded, 8192 px side

namespace Montage.Core.Networking;
sealed class MediaNetworkException : Exception { MediaNetworkError Error; TimeSpan? RetryAfter; int? StatusCode; }
enum MediaNetworkError { InvalidUrl, InvalidCredential, AuthenticationRequired, MissingArtwork, Throttled, Unavailable,
                         NameResolutionFailed, HttpError, InvalidResponse, InvalidImageData, OversizedPayload }
interface INetworkTransport { Task<byte[]> SendAsync(HttpRequestMessage request, long maximumBytes, CancellationToken ct); }
sealed class HttpTransport : INetworkTransport         // MaximumImageBytes = 16 MiB, MaximumJsonBytes = 32 MiB
sealed class ServerEndpoint                            // Parse / TryParse, CanonicalUrl, IsSecure, BuildUri(path, query), PathComponent
static class Credential { static string Validate(string value); }

namespace Montage.Core.Providers;
interface IMediaProvider {
    string ServerName { get; } bool RequiresNetwork { get; } MediaFilterCapabilities FilterCapabilities { get; }
    Task<IReadOnlyList<MediaLibrary>> FetchLibrariesAsync(CancellationToken ct);
    Task<IReadOnlyList<MediaItem>> FetchItemsAsync(string libraryId, CancellationToken ct);
    Task<IArtworkImage> FetchImageAsync(string path, int width, int height, CancellationToken ct);
    Task<MediaFilterOptions> FetchFilterOptionsAsync(IReadOnlyCollection<string> libraryIds, CancellationToken ct);
}
interface IMediaProviderFactory { IMediaProvider Create(ConnectionSnapshot connection); }

namespace Montage.Core.Settings;
sealed record MontageEnvironment                       // Module, DataDirectory, CacheDirectory, Version, Build, OsDescription
sealed class SettingsStore                             // settings.json; Reload, SettingsSnapshot, SaveSettings, per-profile selection and filter
interface ISecretStore { string? Read(string key); void Write(string key, string value); void Remove(string key); }
sealed class CredentialRepository                      // tombstone before delete or replace, verify after write
sealed class ConfigurationChangeSignal                 // cross-process change notice; ignores its own writes

namespace Montage.Core.Playback;
sealed record PlaybackRuntimePolicy                    // Resolve(bool lowPower, ThermalState state)
enum ThermalState { Nominal, Fair, Serious, Critical }
interface IGridCellView {
    void ShowTitle(string title, TimeSpan fade);
    bool DisplayImage(IArtworkImage image, TimeSpan transition, Action? completion);
    void FinishTransition();  void Clear();  void UpdateRuntimePolicy(PlaybackRuntimePolicy policy);
}
interface IMontageSurface {
    double Width { get; } double Height { get; } double Scale { get; } bool ReduceMotion { get; }
    IReadOnlyList<IGridCellView> BuildGrid(int rows, int columns, ArtworkFraming framing);  // replaces any earlier grid
    void RemoveGrid();
    void ShowCover();  void RevealCover(TimeSpan duration);  void RemoveCover();
    void ShowStatus(string text, bool compact);  void RemoveStatus();
    void ShowHud(string text);  void RemoveHud();
}
static class GridLayout                                // AutoColumns, AdaptiveDimensions, ResolveReveal
sealed class GridController                            // port of GridManager's state, leases and timers
sealed class MontageController                         // port of MontageView's lifecycle
sealed class DisplayTracker                            // port of InstanceTracker

namespace Montage.Core.Options;
sealed class OptionsViewModel : INotifyPropertyChanged // port of ConfigurationViewModel; no WPF types
interface IOptionsPlatform                             // open URL, copy text, pick folder, connected displays, sleep and thermal events
interface IOfflineArtworkPreparing;  sealed class OfflineArtworkPreparation
```

### Concurrency

Swift actors become classes with a private lock. **A lock is never held across an `await`**; after every `await` the code re-checks its generation, exactly where the Swift does. `GridController`, `MontageController` and `OptionsViewModel` are confined to one synchronization context, the counterpart of `@MainActor`. Tests supply a single-threaded context. Disk transactions run on the thread pool.

## Windows behavior

**Command line.** `/s` runs full screen, `/p <hwnd>` draws in the Screen Saver Settings thumbnail, `/c[:hwnd]` or no argument opens Options. Arguments are case-insensitive and accept `-` or `/`. `/w` opens the development window. `/install` opens the setup wizard and `/uninstall` removes the per-user installation. A published build whose file name ends in `.exe`, given no argument, is the setup file and opens the wizard too.

**Full screen.** One process with one borderless topmost window per monitor, positioned in physical pixels with per-monitor DPI awareness. Any key, click, wheel, touch, or pointer movement beyond 10 pixels from its first reported position ends it, as does losing activation to another app. A display change rebuilds the windows. The cursor is hidden.

**Thumbnail.** A child `HwndSource` inside the given window, sized to its client area, that exits when that window is destroyed.

**Storage.** `%LOCALAPPDATA%\Montage\` holds `settings.json`, `artwork-v2\` and `recent-titles-v1\`. The development window uses `Montage.Development` unless given `--use-installed-settings`. Tokens are stored in Windows Credential Manager as generic, local-machine credentials. They are never written to `settings.json` or a log.

**Power.** Battery saver, and Energy Saver on Windows 11 24H2 (also while plugged in), map to Low Power Mode. Display-off notices map to display sleep. Windows has no public equivalent of macOS thermal state, so Montage samples the *Thermal Zone Information* performance counter's passive limit: 100% is nominal, 75–99% fair, 40–74% serious, and below 40% critical. A PC that does not publish the counter is treated as nominal.

**Accessibility.** "Animation effects" off maps to Reduce Motion, "Transparency effects" off to Reduce Transparency, and a contrast theme to Increase Contrast. Every Options control has an accessible name and works from the keyboard.

**Options layout.** Jeff chose the *Preview stage* layout on 2026-12-29. A black stage fills the top of the window. It shows the live preview when it is on, and otherwise the grid layout diagram. Both are centred on the stage in the primary display's shape, so the preview fits the same columns and crops artwork as that display does. The Mosaic, Poster Wall and Calm buttons and the preview button sit directly under it. Below, two columns hold the settings and collapse to one when the window is narrow: Artwork source, Libraries and Personalize selection on the left; Display, Advanced display controls, and Offline artwork and storage on the right. Cancel and Apply and Close stay visible at the bottom. Section headings use Bahnschrift, which ships with Windows; everything else uses the Windows interface font. Colors follow Windows' light, dark and contrast themes through WPF's Fluent theme, apart from the stage, which is always black.

**Local folders.** The folder path is stored directly. Hidden and system files are skipped, and symbolic links and junctions are never followed. Before reading, the opened file's final path must still be inside the chosen folder. HEIC and AVIF work when Windows has the matching codec installed.

**Installation.** The setup file is the program itself under an `.exe` name; no installer toolkit is involved. Its wizard has Welcome, Licence, Choices, progress and Finish pages, and its only choice is whether to use Montage as the screensaver. It copies the running file to `%LOCALAPPDATA%\Programs\Montage\Montage.scr`, keeps the earlier version as `Previous\Montage.scr`, and adds a **Montage Options** Start menu shortcut and an entry in Settings → Apps. With the choice ticked it selects Montage as the current screensaver; without it, a Montage that was selected gives way to the screensaver selected before. The exit code is 0 if Montage was installed and 1 otherwise. It needs no administrator rights. `/uninstall` restores the previously selected screensaver if Montage is still selected.

## Parity table

| # | Mac feature | Windows implementation |
|---|---|---|
| 1 | Plex browser sign-in (PIN, 120 s limit), account ID, server discovery, reachability probes | Same requests, headers, limits and ordering |
| 2 | Server address choice with Local, Direct LAN (HTTP) and Remote labels; HTTPS fallback, never a downgrade | Same rules and warning text |
| 3 | Jellyfin password sign-in, base paths, HTTP warning; password never stored | Same |
| 4 | Local folder source, 50,000-entry and 16 MiB limits, recovery when a folder returns | Same limits; path containment check replaces the sandbox bookmark |
| 5 | Backgrounds, Posters, Both, chosen by cell shape with fallback | Same |
| 6 | Library selection per connection; an explicit empty choice means none | Same |
| 7 | Genre, collection, favorite and unwatched filters by provider capability | Same |
| 8 | Mosaic, Poster Wall and Calm presets | Same values |
| 9 | 1–10 rows and columns, or columns fitted to each display (up to 20) | Same |
| 10 | Fill or fit framing, fade 0.2–3 s, delay 2–120 s | Same |
| 11 | Title reveal before each change, bottom left, clamped to headroom | Same |
| 12 | Weighted random rotation, progressive first fill, adaptive grid for small libraries | Same algorithm |
| 13 | No duplicate title on screen across displays; leases released exactly once | Same registry |
| 14 | Recent-title history: hashed, 200 entries, 7 days, per connection | Same |
| 15 | Disk cache: 512 MiB per connection, 7-day freshness, offline fallback, multi-process locking | Same; exclusive lock file |
| 16 | Memory budgets: 96 MiB process cache, 32 MiB queue per display, 8 MP images | Same |
| 17 | Request coalescing across displays, bounded downloads, throttling and retry backoff | Same |
| 18 | Offline preparation: 200 titles a run, progress, cancel, readiness count | Same |
| 19 | Refresh artwork and Clear cache | Same |
| 20 | Power and thermal adaptation; pause while displays sleep | See *Power* |
| 21 | Status messages, expired sign-in notice, retry from 30 s up to 300 s | Same text, adapted for Windows |
| 22 | Options: draft state, Apply and Close, Cancel, staged sign-out, late results rejected | Same state machine |
| 23 | Live preview in Options using unsaved settings, isolated reservations, no history | Same |
| 24 | Settings reach running Montage processes after Apply | Change signal file |
| 25 | Copy diagnostics without addresses, titles or credentials | Same |
| 26 | Standalone Montage Options app | Start menu shortcut to the same Options window |
| 27 | System Settings thumbnail | `/p` |
| 28 | Development app with sample artwork, offline and latency simulation, isolated settings | `/w` window |
| 29 | Debug overlay (`ShowDebugHUD`) | Same key in `settings.json` |
| 30 | Install, uninstall, version, previous-version backup | Setup wizard, `/uninstall`, `Previous\` |
| 31 | CI build, tests and artifacts | `windows` job in `ci.yml` |

## Deliberate differences

- **No migration code.** Mac handling for older preferences, plaintext tokens and token-derived account IDs has nothing to migrate on Windows.
- **No "Unlock saved credentials".** Credential Manager has no separate lock. The button becomes **Try again**.
- **No signing or notarization step.** Windows signing needs a certificate the project does not have, so SmartScreen warns on first run. The README says so.
- **"1 library".** The connection result reads "Connected · 1 library", where the Mac reads "1 libraries". One is the usual count for a local folder.
- **No title in a very narrow cell.** A cell too narrow to show readable text draws no title, where the Mac shows a truncated one.

## Testing

Every Mac test whose behavior exists on Windows is ported by name. Tests use fixtures and temporary folders, and never contact Plex or Jellyfin or touch real settings. Windows-only tests cover decoding, Credential Manager under a test prefix, argument parsing, window placement, installation, the setup wizard and the Options window. Acceptance runs in a Windows 11 Arm64 VM: install, thumbnail, full screen, Options, live preview, offline playback, and uninstall.
