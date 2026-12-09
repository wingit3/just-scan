# Just Scan

A small, portable document scanner for Windows. One `.exe`, no installer, no
Microsoft Store, no account, no admin rights.

![Just Scan](docs/screenshot.png)

Just Scan talks to scanners through the modern Windows scanning API
(`Windows.Devices.Scanners`) — the same API used by current Windows scanning
apps. It scans from a flatbed or a document feeder, previews the pages, and
saves them as PDF, JPEG, PNG or TIFF.

## Features

- **Build one document from several scans.** Scan sheet after sheet from the
  flatbed, or a whole stack from the feeder, then see every page as a thumbnail,
  remove pages you do not want, move pages left or right, rotate pages that came
  out sideways, and crop away borders or unwanted edges. Save the result as a
  single PDF (or as numbered JPEG, PNG or TIFF files).
- **Flatbed and document feeder (ADF)**, including duplex when the feeder
  supports it.
- **Colour, grayscale and black & white** — the modes the scanner reports, with
  a sensible fallback when a driver reports none.
- **75–2400 dpi**, limited to the range the scanner supports.
- **PDF, JPEG, PNG and TIFF output.** Multi-page scans become one PDF or
  numbered image files.
- **Built-in page preview** with page navigation, rotation, cropping, clear-all,
  plus Open / Open folder buttons.
- **Cancel a slow scan** without losing the pages already in the document.
- **Close at any time**, including while Just Scan is still looking for a
  scanner or reading its settings from a slow or offline device.
- **Light and dark themes**, following your Windows app theme on first run,
  with a one-click toggle in the header.
- **Remembers your setup** (scanner, source, colour, DPI, format and folder) and
  the window size you last used.
- **Save, discard or keep working** when you close a document with unsaved
  pages.
- **Friendly error messages** for jams, empty feeders, offline scanners,
  open covers and other common problems.
- **No telemetry and no background services.** Just Scan makes no outbound
  connections of its own; network scanners are reached through Windows.

## Requirements

- Windows 10 version 2004 (build 19041) or newer, or Windows 11
- 64-bit (x64) Windows
- A scanner with a Windows driver that exposes the Windows scanner API. Most
  USB and network (WSD/eSCL) scanners with current vendor drivers work. Devices
  that only provide a legacy TWAIN interface and no WIA/WinRT driver do not
  appear in the app.

There is nothing to install: the executable is self-contained and includes the
.NET runtime.

## Run it

1. Download `JustScan.exe` (from the Releases page, or build it yourself).
2. Put it anywhere you like — a USB stick works too.
3. Double-click it. That's it.

The executable is not code-signed, so Windows SmartScreen may show a warning
the first time. Choose **More info → Run anyway** if you trust the download
source (or build it yourself from this repository).

Settings are stored in `justscan-settings.json` next to the executable, and
pages waiting to be saved are kept in `JustScan-data\session` beside it. The
session folder is removed when the app closes; settings are kept so your setup
survives. If Just Scan is run from a read-only location, settings fall back to
`%LOCALAPPDATA%\JustScan` and session pages to `%TEMP%\JustScan`. Scans are
saved to `Pictures\Just Scan` by default; you can choose any folder in the app.

## Build from source

You need the [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0).
Nothing else — no Visual Studio, no NuGet packages, no WiX.

```powershell
.\build.ps1
```

The script regenerates the icon and publishes a single file to `dist\JustScan.exe`.
If PowerShell blocks the script, run
`powershell -ExecutionPolicy Bypass -File build.ps1` instead.

Or publish manually:

```powershell
dotnet publish JustScan.csproj -c Release -o dist -p:DebugType=none
```

Run the test suite (no test framework or NuGet packages needed):

```powershell
dotnet run --project tests\JustScan.Tests\JustScan.Tests.csproj -c Release
```

## Project layout

```
App.xaml / App.xaml.cs          Application entry point and crash handling
MainWindow.xaml / .xaml.cs      The whole UI and interaction logic
CropWindow.xaml / .xaml.cs      Modal handle-based page cropper
Models/AppSettings.cs           Settings load/save (JSON next to the exe)
Services/ScannerService.cs      Scanner discovery and job orchestration
Services/ScanWorker.cs          Per-scan helper that talks to the scanner driver
Services/ScanProtocol.cs        Messages exchanged with the scan helper
Services/ScannedPage.cs         One editable page in the current document
Services/ImageConverter.cs      Page import, rotation, cropping and output encoding
Services/CropGeometry.cs        Maps a dragged selection to full-resolution pixels
Services/PdfWriter.cs           Small dependency-free PDF writer
Services/SessionStore.cs        Safe creation and cleanup of session folders
tests/JustScan.Tests            Dependency-free console test suite
build/make-icon.ps1             Generates assets/app.ico
app.manifest                    Per-monitor DPI and long path awareness
```

## How it works

- Scanners are discovered with `ImageScanner.GetDeviceSelector()` and opened
  with `ImageScanner.FromIdAsync()`, so no package identity or Store install is
  involved.
- Pressing **Scan** adds pages to the document; they are normalised to PNG in
  `JustScan-data\session` (or `%TEMP%\JustScan` if that folder is read-only) so
  they can be deleted, rotated, cropped or reordered. The page strip shows every
  page as a thumbnail. Pressing **Save** writes the pages, in the order shown, as
  one PDF or as numbered images. Output is written to a temporary name and moved
  into place, so a failed save does not leave a half-written document behind.
- **Crop** opens the current page with the whole page selected. Drag a corner
  or edge handle to shrink the selection, or drag inside it to move it. The crop
  is applied to the full-resolution page, not the preview, and the scanner DPI
  is preserved, so the trimmed page prints at its new smaller size.
- Each capability read and each scan runs in a short-lived helper process
  (the same executable started with `--scan-worker`). The helper exits as soon
  as the job is done, which makes Windows release the scanner's WIA session.
  That is what allows repeated scans without restarting the app.
- **Cancel scan** asks the helper to cancel the driver operation. If the driver
  does not stop within a few seconds, Just Scan ends the helper process, which
  releases the scanner session. The partial result is discarded and the pages
  already in the document are kept.
- Closing the window while Just Scan is **looking for scanners** or **reading
  capabilities** cancels that work and closes within a few seconds. A scanner
  that is switched off or unreachable can make Windows take minutes to answer,
  so the app does not wait for it indefinitely.
- Pages are scanned to a temporary folder as PNG, falling back to a plain DIB
  when a scanner cannot produce PNG. Everything else — including PDF — is
  produced by Just Scan itself, so PDF output works even on scanners that have
  no PDF support.
- The PDF writer embeds one JPEG per page (`/DCTDecode`) at quality 90. Page
  size is calculated from the pixel dimensions and the scanner's DPI metadata,
  so printed pages come out at the right physical size.
- All scanning happens locally. The app never sends anything over the network.

## Known limitations

- A flatbed scan captures one page per scan; the feeder can capture a whole
  stack in one go.
- Pages are kept only in the session folder until you save or close the app.
  Closing with unsaved pages lets you save them, discard them or cancel.
- Cancelling a scan is a request to the scanner driver. Most flatbeds stop and
  park immediately; some finish the current movement first, so the button can
  show **Cancelling…** for a few seconds.
- **Crop** changes the page in place, like rotation. If you crop too much, scan
  the sheet again.
- No deskew, colour correction or OCR (yet).
- PDF pages are JPEG-compressed. Choose PNG or TIFF if you need lossless
  output.
- Windows x64 only.

## License

MIT — see [LICENSE](LICENSE). Just Scan is an independent project and is not
affiliated with any scanner manufacturer.
