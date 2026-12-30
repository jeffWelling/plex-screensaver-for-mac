# Montage

Montage is a macOS screensaver that displays a rotating mosaic of artwork from Plex, Jellyfin, or a local artwork folder. It supports macOS 15 and later, on Apple silicon and Intel.

![Montage running with title reveal](docs/screenshots/montage-grid.png)

## Features

- Browser sign-in and server discovery for Plex; username/password sign-in for Jellyfin.
- Backgrounds, posters, or both, with selectable libraries for each account and server.
- Mosaic, Poster Wall, and Calm presets; adjustable grids, display-aware columns, framing choices, and title reveal.
- Connection-scoped artwork caches, offline readiness, and cancellable artwork preparation.
- Prompt first images, bounded background downloads, and automatic recovery from temporary outages.
- Multiple-display coordination and bounded recent-title history to improve variety across sessions.
- Genre, collection, favorite, and watched-status filters according to each server's capabilities.
- Read-only local folder access, automatic power and thermal adaptation, and suspension while displays sleep.
- Options with a live artwork preview, Cancel, advanced display controls, and private diagnostic summaries.

## Installation

Download and unzip `Montage.saver.zip` from [Releases](https://github.com/jeffWelling/plex-screensaver-for-mac/releases), then double-click `Montage v<version>.saver`. On current macOS, open **System Settings → Wallpaper → Screen Saver… → Custom**, expand **Other → Show All**, scroll down and select **Montage v<version>**, then open **Options…** to connect your server. On macOS 15, use the **Screen Saver** settings pane.

### Build from source

Requires Xcode 16 or later and macOS 15 or later.

```sh
git clone https://github.com/jeffWelling/plex-screensaver-for-mac.git
cd plex-screensaver-for-mac
make test
make install
```

`make build` performs an incremental universal Release build in `build/xcode`. Installation validates the exact bundle, verifies the staged copy, and installs `~/Library/Screen Savers/Montage v<version>.saver`. The filename and bundle display name include the release version so System Settings identifies the selected build. A previous installation is retained as the hidden `.Montage-backups/Previous.saver` recovery copy. Older stable and versioned Montage bundles are removed only when their bundle identifier matches Montage and the replacement has been installed successfully. Reopen System Settings after an update.

The source installer also installs **Montage Options.app** in `~/Applications`; open it to configure and preview the installed screensaver in a regular window. On macOS versions that isolate Apple's screensaver host in a sandbox, the companion can have a separate preferences store. Use the screensaver's **Options…** in System Settings to configure actual playback on those systems.

`make version` reports source and installed versions. `make uninstall` removes only identified Montage screensaver and Options app bundles. Local builds are unsigned by default; they are distinct from signed distribution releases.

## Windows

Montage for Windows is a native screensaver for Windows 10 22H2 and Windows 11, on x64 and Arm64, built from [`windows/`](windows/). See the [Windows README](windows/README.md) for installation, configuration, differences from the Mac version, and development.

## Configuration

| Setting | Default | Behavior |
|---------|---------|----------|
| Rows | 3 | One to ten rows |
| Columns | 4 | One to ten columns, or fitted to each display |
| Delay between changes | 5 seconds | Two to 120 seconds |
| Framing | Fill frame | Crop to fill cells, or show full artwork against black |
| Transition | 1 second | 0.2 to 3 seconds, adjusted for accessibility and power |
| Artwork | Backgrounds | Backgrounds, Posters, or Both |
| Title reveal | On | Reveal the outgoing title before changing artwork |
| Libraries | All | Explicit selection is stored per connection; selecting none shows the setup message |

Choose **Mosaic**, **Poster Wall**, or **Calm** for a presentation preset. Presets retain the connection, selected libraries, and content filters. Expand Advanced for individual layout, timing, and title controls. Both artwork chooses backgrounds for wide cells and posters for tall cells, falling back to another available image when needed.

**Show live preview** shows the actual screensaver inside Options using the draft connection and display choices. It does not save preferences or credentials, or contribute to the installed screensaver's recent-title history. Hide the preview when finished; applying or canceling stops it automatically.

Changes are saved together through **Apply and Close**. **Cancel**, Escape, and closing the Options window discard unsaved display and connection changes. Sign-out and disconnect are staged until Apply. Cache-management actions are separate operations; Cancel does not undo artwork already downloaded or deliberately cleared.

The live preview inside Options uses your unsaved choices. The main System Settings preview and screensaver use saved choices. Applying notifies other Montage host processes to reload their settings, and each playback start refreshes the shared preferences cache. This matters when changing between Plex's HTTPS hostname and its direct LAN address. Montage also starts replacement playback views and stops detached views when macOS omits its usual animation callbacks after Options closes.

Saved connections refresh their available libraries when Options opens. Use **Test / Refresh** after changing server availability or library contents. Filters are saved separately for each connection: Plex supports genres, collections, and unwatched titles; Jellyfin supports genres, favorites, and unwatched titles. Values within one category are alternatives; separate enabled categories must all match. Unwatched Plex series include partly watched series. Unknown watch or favorite status does not qualify for an enabled filter.

### Jellyfin

Enter the complete server URL, including any reverse-proxy base path, for example `https://media.example/Jellyfin`. Server paths retain their case. HTTPS is recommended; Options explains when an explicitly selected HTTP connection sends credentials without encryption.

The password is used only for authentication and is not saved. Access tokens are stored in Keychain. Credential errors are reported explicitly; Montage does not silently fall back to saving tokens in plaintext preferences.

### Plex

Sign in through the browser and select a server connection. **Change server** lists each server’s advertised addresses, labeled **Local network**, **Direct LAN (HTTP)**, or **Remote**. Applying saves the chosen address while preserving library selections and filters for the same account and server.

Plex’s secure local URLs use `plex.direct` DNS names that resolve to LAN IP addresses; they do not require public port forwarding. Some DNS resolvers block those answers (for example, DNS rebinding protection). If the secure hostname fails to resolve, select **Direct LAN (HTTP)**. Montage constructs that option from the local IP address and port Plex advertises separately, even when Plex supplies only an HTTPS URL. It is an explicit, unencrypted connection: your Plex token and artwork travel over HTTP. It is offered only for private LAN addresses and is omitted when Plex reports that the server requires HTTPS. Montage never replaces HTTPS with `https://<IP>` or bypasses certificate validation.

Local access works with Remote Access/port forwarding disabled, as long as your Mac can reach the server’s LAN address and port. Plex’s advertised local addresses can include old or virtual network interfaces; a local label alone does not mean that an address is reachable from this Mac. Allow local network access for Montage Options or the screensaver host if macOS asks. The companion and development app declare local networking access and HTTP exceptions limited to private IP ranges.

Discovery checks advertised secure connections for reachability; listed local addresses may be unavailable when you’re away from the server’s network. Montage tries your selected address first and can retry another advertised HTTPS connection for the same physical server after a network failure; it does not silently downgrade an HTTPS connection to HTTP.

Background: [Plex secure connections and DNS rebinding](https://support.plex.tv/articles/206225077-how-to-use-secure-server-connections/), [Plex network settings](https://support.plex.tv/articles/200430283-network/), and [direct LAN access](https://support.plex.tv/articles/200288666-opening-plex-web-app/). Plex’s separate GDM broadcast discovery is not used by Montage; signed-in discovery uses the account’s advertised server addresses.

### Local artwork folder

Choose **Local folder** as the artwork source, then select a folder using the macOS folder picker. Supported images in subfolders are included; hidden files, packages, and symbolic links are skipped. Filename captions omit the extension. Folder access is stored as a read-only security-scoped bookmark, and artwork never requires a media-server account. If the folder moves or permission becomes unavailable, choose it again in Options.

Local files follow the same bounded decoder and cache budgets as server artwork. Separate files retain their identity even when they have the same name. A single image file is limited to 16 MiB; folders with more than 50,000 visited entries require choosing a smaller folder.

## Cache and offline playback

Artwork is stored under `~/Library/Caches/com.montage.Montage/artwork-v2/`, separated by provider, server, and account. JPEG records retain titles, years, library identity, artwork revisions, requested pixel dimensions, and download dates.

Available cached artwork appears during startup and can continue rotating offline. A seven-day freshness interval controls artwork revalidation; accessing a cached image does not make it fresh, and stale artwork remains usable offline. The disk cache has a 512 MiB limit per connection. Decoded image caching has a shared 96 MiB process budget, pending artwork has a 32 MiB budget per display, and prepared images are limited to eight megapixels. Visible images are a separate working set. Downloads also have explicit byte limits and deadlines.

**Refresh artwork** checks the current catalog and updates saved metadata while preserving working artwork. A failed request does not erase the offline collection. **Clear cache** deliberately removes the current connection's artwork. Applying a staged sign-out removes the relevant saved connection and cached content.

Offline readiness counts valid cached titles prepared for the draft libraries, artwork choice, filters, and requested layout. Original image resolution and the decoder's eight-megapixel limit can reduce detail on very large displays; smaller cached variants remain usable as an offline fallback. Multiple image-size variants count as one title. **Prepare offline artwork** downloads up to 200 eligible titles per pass, prioritizing missing artwork, and can be canceled. Repeat to prepare more; the 512 MiB cache limit still applies, so large collections may not fit in full. The completion status and readiness count report what is actually retained. Downloading is suspended on display sleep or severe thermal pressure.

Recent-title history is scoped to each connection, stores hashed title identities, and is bounded. It influences selection rather than forbidding repeats, so small libraries can keep rotating. Power adaptation reduces prefetch and rotation under Low Power Mode or thermal pressure; severe pressure uses cached artwork, and critical pressure pauses rotation. Old account-unscoped cache data is retained but not used by this version, so the first start after upgrading can download artwork once again.

## Development

SaverTest runs Montage in a regular window with sample artwork and isolated settings, credentials, and cache by default:

```sh
make build SCHEME=SaverTest CONFIG=Debug
open build/xcode/Build/Products/Debug/SaverTest.app
```

Use `-MontageUseInstalledSettings` explicitly when debugging the installed server configuration. The development interface can simulate latency and failures without contacting a live server.

```sh
make test
log stream --predicate 'subsystem CONTAINS "montage" OR subsystem CONTAINS "Montage"' --level debug
```

Tests cover lifecycle cancellation, reservation ownership, cache coordination and limits, library/account isolation, settings validation, provider requests, pagination, authentication, safe endpoint fallback, and artwork decoding. Network tests use fixtures and do not contact Plex or Jellyfin accounts.

## Release validation

`Version.xcconfig` holds the shared marketing version and build number for the Mac screensaver, Options companion, and development targets. The Windows version has its own number in `windows/Directory.Build.props`. `make bump-patch`, `make bump-minor`, and `make bump-major` update it consistently.

CI builds a universal Release screensaver, verifies both architectures for the screensaver and Options app, builds SaverTest, and runs tests with complete Swift concurrency checking on macOS 15 and 26. CI retains clearly labelled unsigned screensaver and Options artifacts.

Signed distribution requires a Developer ID Application identity and an existing `notarytool` Keychain profile:

```sh
SIGN_IDENTITY="Developer ID Application: Your Name (TEAMID)" \
NOTARY_PROFILE="your-notary-profile" \
make release
```

This explicit release command signs both bundles with the same Developer ID identity and hardened runtime, submits them together to Apple's notarization service, staples both accepted tickets, and produces `build/release/Montage.saver.zip` and `build/release/Montage.Options.zip`. Extract the Options archive and place **Montage Options.app** in `~/Applications` to use it with the installed screensaver. No credentials are embedded in repository files.

Before distributing a release, check real host behavior on both supported macOS generations:

- System Settings thumbnail and full preview; Options sheet opening, applying, and reopening after quitting Settings, tested with a physical click.
- Montage Options companion: saved connection restoration, Apply/relaunch, unsaved Cancel, window close/Quit, and missing-bundle errors. Source-window logs or accessibility-triggered opening alone do not establish that Settings displays the remote sheet.
- Screensaver activation, lock/unlock, and immediate stop/start or re-entry.
- One and multiple monitors, Retina/non-Retina scale changes, and display resizing.
- Small and empty libraries, offline startup, server recovery, and expired credentials.
- Keychain access while locked and unlocked, with unavailable access reported without a runtime prompt.
- Reduce Motion, Reduce Transparency, Increase Contrast, keyboard navigation, and long-session energy and memory use.
- Installation of the signed artifact in a clean account or machine.

Automated builds and SaverTest complement these checks; they do not establish compatibility with the actual System Settings and screensaver hosts.

## Troubleshooting

**No artwork source configured:** Open Options and sign in with Plex or Jellyfin, or choose a local folder.

**No libraries selected:** Enable All libraries or select at least one discovered library, then apply.

**Artwork is unavailable:** Check the server address and credentials with Test / Refresh. Existing cached artwork continues offline; temporary failures are retried.

**Credential storage failed:** Read the Keychain error shown in Options and use Unlock saved credentials after unlocking macOS. A failed sign-out is reported so it is not mistaken for a completed logout. The screensaver uses noninteractive credential reads; sharing access between Options and Apple’s playback host still requires validation in those actual hosts.

**Unexpected artwork or cache size:** Check the selected libraries and filters, use Refresh artwork to update the catalog, or deliberately Clear cache. Copy Diagnostics provides versions and aggregate status without credentials, addresses, or media titles.

**Montage does not appear in System Settings:** Confirm `Montage v<version>.saver` exists in `~/Library/Screen Savers/` and reopen System Settings. On current macOS, choose Wallpaper → Screen Saver… → Custom → Other → Show All, then scroll to Montage’s versioned display name. Automatic hides the custom gallery. Avoid installing multiple copies of the same screensaver.

**Options does not open in System Settings:** Open **Montage Options.app** in your user Applications folder. On macOS 27.0.1 we observed Apple’s newly launched `legacyScreenSaver` host crash before Montage loaded, and another host create a source sheet without displaying it in Settings. Closing and reopening Settings did not reliably resolve it. The companion opens the installed saver’s own Options form without remote embedding; this is a fallback, and the native Settings button remains an unresolved compatibility issue. If saved credentials cannot be read by the new app, use **Unlock saved credentials** and respond to macOS’s authorization prompt yourself. Reopen the companion after installing a new saver version.

## License

[GNU General Public License v3.0](LICENSE).

## Created by

The initial project was created with [Claude Code](https://claude.ai/claude-code). Montage is maintained with human review and AI-assisted development.
