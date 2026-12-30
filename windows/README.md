# Montage for Windows

Montage is a screensaver that displays a rotating mosaic of artwork from Plex, Jellyfin, or a local artwork folder. This is the Windows version of [Montage for macOS](../README.md). It runs on Windows 10 22H2 and Windows 11, on x64 and Arm64, and needs no separately installed runtime.

## Install

1. Get `Montage-Setup-<version>-x64.exe`, or `-arm64.exe` for an Arm PC. **Settings → System → About → System type** says which you have. The files come from a release, from the artifacts of a CI run, or from [your own build](#building). `SHA256SUMS` lists their checksums.
2. Run it and follow the wizard.

The wizard shows the licence and asks one question: whether to use Montage as your screensaver. No administrator rights are needed. Installation:

- copies Montage to `%LOCALAPPDATA%\Programs\Montage\Montage.scr`, keeping the version it replaces in `Previous\`;
- selects it as your screensaver, unless you clear that box;
- adds **Montage Options** to the Start menu and **Montage** to **Settings → Apps**.

The last page can open Montage Options so that you can choose your artwork. You can delete the setup file afterwards. To update, run the newer setup file. Clearing the box when Montage is already selected brings back the screensaver you had before.

Then check how long Windows waits before starting a screensaver: open Start, search for **Change screen saver**, and set **Wait**. **On resume, display logon screen** in the same window is Windows' own setting.

### SmartScreen warning

This build is not signed: the project has no code-signing certificate. Windows may show **Windows protected your PC** or a security warning when you run the setup file, and may warn again when you first open Montage Options. If you trust where you got the file, choose **More info → Run anyway**. You can compare the file with `SHA256SUMS` first:

```powershell
Get-FileHash .\Montage-Setup-<version>-x64.exe
```

Where **Smart App Control** or a company policy blocks unsigned programs, Montage will not run.

## Uninstall

Use **Settings → Apps → Installed apps → Montage → Uninstall**. If Montage is still the selected screensaver, the one you had before is selected again.

Uninstalling keeps your settings, saved artwork and sign-in tokens. To remove them too, delete the folder `%LOCALAPPDATA%\Montage`, then open **Credential Manager → Windows Credentials** and remove the generic credentials whose names begin `Montage/`. The folder `%TEMP%\.net\Montage`, where the program unpacks some of its libraries, can also be deleted.

## Configure

Open **Montage Options** from the Start menu, or press **Settings…** with Montage selected in the Screen Saver Settings window.

Choose a source (Plex, Jellyfin or a local folder), its libraries, and how the grid looks. **Mosaic**, **Poster Wall** and **Calm** are presets. **Show live preview** shows your unsaved choices inside the window. **Apply and Close** saves; **Cancel** or closing the window discards. **Prepare offline artwork**, **Refresh artwork** and **Clear cache** act immediately and are not undone by **Cancel**.

Sources, settings and offline playback behave as described in the [macOS README](../README.md#configuration), with the differences [listed below](#differences-from-macos).

## Where things are stored

| What | Where |
|------|-------|
| Settings | `%LOCALAPPDATA%\Montage\settings.json` |
| Saved artwork, up to 512 MiB per connection | `%LOCALAPPDATA%\Montage\artwork-v2\` |
| Recent-title history (hashed) | `%LOCALAPPDATA%\Montage\recent-titles-v1\` |
| Log: event names and numbers, no titles, addresses or tokens | `%LOCALAPPDATA%\Montage\logs\montage.log` |
| Sign-in tokens | Windows Credential Manager, generic credentials named `Montage/…` |
| The program | `%LOCALAPPDATA%\Programs\Montage\` |

Tokens are never written to `settings.json` or the log. Passwords are not saved.

## Differences from macOS

- **Installing:** a setup wizard instead of a `.saver` bundle. One copy is installed, and its name carries no version.
- **Options:** Montage Options is a Start menu shortcut to the same program as the screensaver, not a separate app, and shares its settings with it.
- **Credentials:** Windows Credential Manager replaces Keychain. There is no separate unlock step, so **Unlock saved credentials** is **Try again**.
- **Local folders:** the folder's path is saved; if the folder moves, choose it again. Hidden and system files, symbolic links and junctions are skipped. JPEG, PNG, BMP, GIF, TIFF and ICO files work; HEIC, AVIF and WebP need the matching codec installed in Windows.
- **Power:** Energy Saver (battery saver before Windows 11 24H2) counts as Low Power Mode, plugged in or not. Windows has no public thermal state, so Montage reads the *Thermal Zone Information* performance counter; a PC that does not publish it is treated as cool.
- **Accessibility:** turning off **Animation effects** reduces motion, turning off **Transparency effects** reduces transparency, and a contrast theme increases contrast.
- **Signing:** the Mac release process signs and notarizes; Windows builds are unsigned.

## Troubleshooting

**Montage never starts.** Set **Wait** in Screen Saver Settings. It must be shorter than the time after which Windows turns the display off (**Settings → System → Power**). A company policy can also disable screensavers.

**Montage is missing from the Screen Saver Settings list.** Windows lists a screensaver installed for one user only while it is selected. If you picked another one, run the setup file again with **Use Montage as my screensaver** ticked.

**The screensaver closes by itself.** Any key, click, wheel, touch, pointer movement of more than a few pixels, or another application taking focus ends it. A mouse on an uneven surface can be enough.

**The setup file does not start.** Check that it matches your PC. The arm64 file does not run on an x64 PC.

**No artwork source configured, or no libraries selected.** Open Montage Options, sign in or choose a folder, select at least one library, and press **Apply and Close**.

**Artwork is unavailable.** Check the server address and sign-in with **Test / Refresh**. Saved artwork keeps playing offline, and temporary failures are retried. If a secure Plex address does not resolve, see the [notes on Plex addresses](../README.md#plex).

**Something else.** Press **Copy diagnostics** in Montage Options (the copy holds no credentials, addresses or titles) and look at `logs\montage.log`.

## Development

### Building

You need the .NET 10 SDK ([global.json](global.json) sets the version). The first build downloads the test packages and Microsoft's Windows runtime packs from nuget.org.

On Windows, with Windows PowerShell 5.1 or PowerShell 7:

```powershell
powershell -ExecutionPolicy Bypass -File windows\build.ps1
```

On macOS or Linux:

```sh
windows/build.sh
```

With Homebrew's keg-only `dotnet@10`, first:

```sh
export PATH="/opt/homebrew/opt/dotnet@10/bin:$PATH"
export DOTNET_ROOT="/opt/homebrew/opt/dotnet@10/libexec"
```

Both scripts run the tests, publish self-contained single-file builds, and write `dist/Montage-Setup-<version>-<arch>.exe` for x64 and arm64 plus `dist/SHA256SUMS`. A setup file is the published program under another name: run as an `.exe` it shows the wizard, and installing copies it as `Montage.scr`. The version comes from `MontageVersion` in [`Directory.Build.props`](Directory.Build.props). It is separate from the Mac version; when you raise it, raise `MontageBuild` too. Each run first removes earlier packages from `dist`.

| `build.sh` | `build.ps1` | Effect |
|------------|-------------|--------|
| `--skip-tests` | `-SkipTests` | Package without testing |
| `--arch x64` or `--arch arm64` | `-Arch x64` or `-Arch arm64` | Build one architecture |

The single file is compressed, which makes it smaller on disk and slower to start. `EnableCompressionInSingleFile` in [`Montage.Windows.csproj`](src/Montage.Windows/Montage.Windows.csproj) controls this; an environment variable of the same name set to `false` overrides it for one build.

### Tests

From `windows/`:

```sh
dotnet test tests/Montage.Core.Tests      # any system
dotnet test tests/Montage.Windows.Tests   # Windows only
```

The Windows projects compile on macOS and Linux but their tests cannot run there. Tests use fixtures and temporary folders and never contact Plex or Jellyfin.

### Layout

| Path | Contents |
|------|----------|
| `src/Montage.Core` | All logic, with no Windows or WPF references |
| `src/Montage.Windows` | WPF views, image decoding, Credential Manager, power, displays, installation |
| `tests/` | xUnit tests for each |
| `packaging/` | The icon and the script that draws it |

See the [design](../docs/plans/2026-12-29-windows-version-design.md) for the contracts between them.

### Development window

`/w` runs Montage in an ordinary window with sample artwork. Its settings, artwork and tokens are kept apart from the installed ones, under `Montage.Development`.

```powershell
dotnet run --project src/Montage.Windows -- /w
```

| Switch | Effect |
|--------|--------|
| `--use-installed-settings` | Use the installed settings and server connection |
| `--simulate-offline` | Start with the sample source offline |
| `--simulated-latency <seconds>` | Delay the sample source, 0 to 3 seconds |

With sample artwork, the window also has controls for the offline and delay settings.

Other arguments: `/s` full screen, `/p <hwnd>` thumbnail, `/c[:hwnd]` or none for Options, `/install` (the setup wizard) and `/uninstall`. A published build with an `.exe` name and no argument also opens the wizard. Installing does not work from a development build.

### Debug overlay

Add `"ShowDebugHUD": true` to `settings.json`, then start playback again.
