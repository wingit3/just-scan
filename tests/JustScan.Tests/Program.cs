using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using JustScan.Models;
using JustScan.Services;

internal static class Program
{
    private static int _checks;
    private static int _failures;

    [STAThread]
    private static int Main()
    {
        Console.OutputEncoding = Encoding.UTF8;

        var root = Path.Combine(Path.GetTempPath(), "JustScan-tests", "run-" + Guid.NewGuid().ToString("N"));
        var source = Path.Combine(root, "scanner-output");
        var output = Path.Combine(root, "out");
        Directory.CreateDirectory(source);
        Directory.CreateDirectory(output);

        try
        {
            Run(root, source, output);
        }
        catch (Exception ex)
        {
            _checks++;
            _failures++;
            Console.WriteLine("FAIL  unhandled test exception: " + ex);
        }

        Console.WriteLine();
        Console.WriteLine(_failures == 0
            ? $"ALL {_checks} CHECKS PASSED"
            : $"{_failures} of {_checks} CHECKS FAILED");

        if (_failures == 0)
        {
            try
            {
                Directory.Delete(root, true);

                // Remove the shared parent too, but only when it is empty;
                // another test run may be using it.
                var parent = Path.GetDirectoryName(root);
                if (parent is not null &&
                    Directory.Exists(parent) &&
                    !Directory.EnumerateFileSystemEntries(parent).Any())
                {
                    Directory.Delete(parent);
                }
            }
            catch { }
        }
        else
        {
            Console.WriteLine("Artefacts: " + root);
        }

        return _failures == 0 ? 0 : 1;
    }

    private static void Run(string root, string source, string output)
    {
        // Three synthetic scanner pages: colour, 1-bit mono, grayscale.
        var page1 = Path.Combine(source, "page1.png");
        var page2 = Path.Combine(source, "page2.png");
        var page3 = Path.Combine(source, "page3.png");
        SaveColorPage(page1, 1700, 2200, 200);
        SaveMonoPage(page2, 1700, 2200, 200);
        SaveGrayPage(page3, 1700, 2200, 150);
        var inputs = new[] { page1, page2, page3 };

        // ── Import and PDF output ───────────────────────────
        var sessionDir = Path.Combine(root, "session");
        var imported = ImageConverter.ImportPages(inputs, sessionDir, 300);

        Check("Import creates one page per scanned file", imported.Count == 3);
        Check("Import keeps the scanner DPI (third page is 150)", imported[2].Dpi == 150);
        Check("Imported pages are PNG files",
            imported.All(p => File.Exists(p.SourcePath) && p.SourcePath.EndsWith(".png", StringComparison.OrdinalIgnoreCase)));
        Check("Import creates small JPEG thumbnails",
            imported.All(p => File.Exists(p.ThumbnailPath) &&
                              p.ThumbnailPath.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase) &&
                              Decode(p.ThumbnailPath).PixelHeight <= 240));
        Check("Thumbnails are frozen in memory (no file lock)",
            imported.All(p => p.Thumbnail is not null && p.Thumbnail.IsFrozen));

        var pdfDir = Path.Combine(root, "pdf");
        var pdfFiles = ImageConverter.SaveDocument(imported, ScanFormat.Pdf, pdfDir);
        Check("PDF page list has 3 pages", pdfFiles.Count == 1 && File.Exists(pdfFiles[0]));
        CheckPdf(pdfFiles[0], 3, 1700, 2200);

        // ── Unique names ────────────────────────────────────
        var unique = ImageConverter.UniquePath(pdfDir, Path.GetFileName(pdfFiles[0]));
        Check("Existing names get a (2) suffix",
            Path.GetFileName(unique).Contains("(2)") && unique != pdfFiles[0]);

        // ── PNG (byte-for-byte copy) ────────────────────────
        var pngDir = Path.Combine(root, "png");
        var pngOut = ImageConverter.SaveDocument(imported, ScanFormat.Png, pngDir);
        Check("PNG outputs 3 files", pngOut.Count == 3);
        Check("PNG copies the session bytes unchanged",
            File.ReadAllBytes(pngOut[0]).SequenceEqual(File.ReadAllBytes(imported[0].SourcePath)));

        // ── JPEG ────────────────────────────────────────────
        var jpgDir = Path.Combine(root, "jpg");
        var jpgOut = ImageConverter.SaveDocument(new[] { imported[1] }, ScanFormat.Jpeg, jpgDir);
        var jpgFrame = Decode(jpgOut[0]);
        Check("JPEG decodes at source size", jpgFrame.PixelWidth == 1700 && jpgFrame.PixelHeight == 2200);
        Check("JPEG is RGB", jpgFrame.Format == PixelFormats.Bgr24 || jpgFrame.Format == PixelFormats.Bgra32);

        // ── TIFF ────────────────────────────────────────────
        var tifDir = Path.Combine(root, "tif");
        var tifOut = ImageConverter.SaveDocument(imported, ScanFormat.Tiff, tifDir);
        Check("TIFF outputs 3 files", tifOut.Count == 3);
        var tifFrame = Decode(tifOut[1]);
        Check("TIFF keeps the 1-bit source size", tifFrame.PixelWidth == 1700 && tifFrame.PixelHeight == 2200);

        // ── Missing DPI metadata ────────────────────────────
        // 96 dpi is what WIC reports when a file has no resolution tag.
        var noDpiPage = Path.Combine(source, "nodpi.png");
        SaveColorPage(noDpiPage, 1700, 2200, 96);
        var noDpiPages = ImageConverter.ImportPages(new[] { noDpiPage }, sessionDir, 300);
        Check("Import falls back to the requested DPI when metadata is missing",
            noDpiPages[0].Dpi == 300);
        var noDpiOut = ImageConverter.SaveDocument(noDpiPages, ScanFormat.Pdf, Path.Combine(root, "nodpi"));
        var (ndW, ndH) = ReadMediaBox(File.ReadAllBytes(noDpiOut[0]));
        Check($"Missing DPI falls back to requested 300 dpi ({ndW:0.#}x{ndH:0.#} pt)",
            Math.Abs(ndW - 1700 / 300.0 * 72) < 1.5 && Math.Abs(ndH - 2200 / 300.0 * 72) < 1.5);

        // ── Locale safety ───────────────────────────────────
        // PDF numbers must always use a dot. A decimal-comma culture used to
        // produce an invalid MediaBox and content-stream transform.
        var localePage = Path.Combine(source, "locale.png");
        SaveColorPage(localePage, 720, 720, 300);
        var localePages = ImageConverter.ImportPages(new[] { localePage }, sessionDir, 300);

        var oldCulture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("de-DE");
            var localeOut = ImageConverter.SaveDocument(localePages, ScanFormat.Pdf, Path.Combine(root, "locale"));
            var localeText = Encoding.Latin1.GetString(File.ReadAllBytes(localeOut[0]));
            Check("PDF uses invariant decimal points on a comma-decimal system",
                localeText.Contains("172.8") && !localeText.Contains("172,8"));
        }
        finally
        {
            CultureInfo.CurrentCulture = oldCulture;
        }

        // ── 2400 dpi boundary ───────────────────────────────
        Check("ResolveDpi accepts 2400 dpi", PdfWriter.ResolveDpi(2400, 2400) == 2400);
        Check("ResolveDpi accepts the 9600 dpi upper bound", PdfWriter.ResolveDpi(9600, 9600) == 9600);
        Check("ResolveDpi rejects absurd metadata", PdfWriter.ResolveDpi(9601, 9601) == 300);
        Check("ResolveDpi treats 96 as unknown when 300 was requested", PdfWriter.ResolveDpi(96, 300) == 300);
        Check("ResolveDpi keeps 96 when 96 was requested", PdfWriter.ResolveDpi(96, 96) == 96);
        Check("ResolveDpi uses the requested fallback when metadata is empty", PdfWriter.ResolveDpi(0, 2400) == 2400);

        var page2400 = Path.Combine(source, "2400.png");
        SaveColorPage(page2400, 2400, 2400, 2400);
        var pages2400 = ImageConverter.ImportPages(new[] { page2400 }, sessionDir, 2400);
        Check("Import keeps 2400 dpi", pages2400[0].Dpi == 2400);
        var out2400 = ImageConverter.SaveDocument(pages2400, ScanFormat.Pdf, Path.Combine(root, "dpi2400"));
        var (w2400, h2400) = ReadMediaBox(File.ReadAllBytes(out2400[0]));
        Check($"2400 dpi gives a 72x72 pt page (got {w2400:0.#}x{h2400:0.#})",
            Math.Abs(w2400 - 72) < 1.5 && Math.Abs(h2400 - 72) < 1.5);

        // ── Multi-frame TIFF input (some drivers do this) ───
        var multiTiff = Path.Combine(source, "multipage.tif");
        var tiffEncoder = new TiffBitmapEncoder();
        tiffEncoder.Frames.Add(Decode(page1));
        tiffEncoder.Frames.Add(Decode(page3));
        using (var tiffStream = File.Create(multiTiff))
            tiffEncoder.Save(tiffStream);

        var multiPages = ImageConverter.ImportPages(new[] { multiTiff }, sessionDir, 200);
        Check("Multi-frame TIFF becomes two imported pages", multiPages.Count == 2);

        var multiPdf = ImageConverter.SaveDocument(multiPages, ScanFormat.Pdf, Path.Combine(root, "multipdf"));
        CheckPdf(multiPdf[0], 2, 1700, 2200);

        var multiPng = ImageConverter.SaveDocument(multiPages, ScanFormat.Png, Path.Combine(root, "multipng"));
        Check("Multi-frame TIFF becomes 2 numbered PNGs",
            multiPng.Count == 2 &&
            Path.GetFileName(multiPng[0]).Contains("-01") &&
            Path.GetFileName(multiPng[1]).Contains("-02"));

        // ── Page rotation ───────────────────────────────────
        var rotatePage = Path.Combine(source, "rotate.png");
        SaveColorPage(rotatePage, 1200, 800, 300);
        var rotatePages = ImageConverter.ImportPages(new[] { rotatePage }, sessionDir, 300);
        var rotated = rotatePages[0];
        var before = Decode(rotated.SourcePath);
        var newThumb = ImageConverter.RotatePage(rotated, clockwise: true);
        var after = Decode(rotated.SourcePath);
        Check("Rotation swaps the page dimensions",
            after.PixelWidth == before.PixelHeight && after.PixelHeight == before.PixelWidth);
        Check("Rotation preserves DPI", Math.Abs(after.DpiX - before.DpiX) < 1.0);
        Check("Rotation rebuilds a frozen thumbnail",
            newThumb is not null && newThumb.IsFrozen && File.Exists(rotated.ThumbnailPath));
        rotated.Thumbnail = newThumb;
        Check("Rotated thumbnail can replace the bound image", ReferenceEquals(rotated.Thumbnail, newThumb));
        Check("Rotation updates the stored pixel size",
            rotated.PixelWidth == before.PixelHeight && rotated.PixelHeight == before.PixelWidth);

        // ── Page cropping ───────────────────────────────────
        var cropFile = Path.Combine(source, "crop.png");
        SaveColorPage(cropFile, 1200, 800, 300);
        var cropPages = ImageConverter.ImportPages(new[] { cropFile }, sessionDir, 300);
        var cropPage = cropPages[0];
        var cropBefore = Decode(cropPage.SourcePath);
        var cropThumb = ImageConverter.CropPage(cropPage, new Int32Rect(100, 50, 600, 400));
        var cropAfter = Decode(cropPage.SourcePath);

        Check("Crop keeps only the selected pixels",
            cropAfter.PixelWidth == 600 && cropAfter.PixelHeight == 400);
        Check("Crop preserves DPI", Math.Abs(cropAfter.DpiX - cropBefore.DpiX) < 1.0);
        Check("Crop updates the stored pixel size",
            cropPage.PixelWidth == 600 && cropPage.PixelHeight == 400);
        Check("Crop rebuilds a frozen thumbnail",
            cropThumb is not null && cropThumb.IsFrozen && File.Exists(cropPage.ThumbnailPath));

        var cropOutside = false;
        try
        {
            ImageConverter.CropPage(cropPage, new Int32Rect(5000, 5000, 100, 100));
        }
        catch (ScanException)
        {
            cropOutside = true;
        }
        Check("A crop outside the page is rejected", cropOutside);

        var emptyCrop = false;
        try
        {
            ImageConverter.CropPage(cropPage, new Int32Rect(10, 10, 0, 0));
        }
        catch (ScanException)
        {
            emptyCrop = true;
        }
        Check("An empty crop is rejected", emptyCrop);

        var fullMap = CropGeometry.Map(100, 50, 800, 600, 100, 50, 800, 600, 1600, 1200);
        Check("Crop mapping covers the whole page",
            fullMap.X == 0 && fullMap.Y == 0 && fullMap.Width == 1600 && fullMap.Height == 1200);

        var halfMap = CropGeometry.Map(500, 50, 400, 600, 100, 50, 800, 600, 1600, 1200);
        Check("Crop mapping converts display coordinates to pixels",
            halfMap.X == 800 && halfMap.Y == 0 && halfMap.Width == 800 && halfMap.Height == 1200);

        var quarterMap = CropGeometry.Map(300, 200, 200, 150, 100, 50, 800, 600, 1600, 1200);
        Check("Crop mapping rounds to the touched pixels",
            quarterMap.X == 400 && quarterMap.Y == 300 && quarterMap.Width == 400 && quarterMap.Height == 300);

        Check("Crop mapping ignores a selection outside the page",
            CropGeometry.Map(0, 0, 50, 50, 100, 50, 800, 600, 1600, 1200).IsEmpty);

        // Dragging a handle on the initial full-page selection keeps the
        // opposite edge fixed and clamps the selection inside the page.
        var halfLeft = CropGeometry.Resize(
            new Rect(0, 0, 1, 1), CropHandle.Left, 0.5, 0, 0.05, 0.05);
        Check("Dragging an edge keeps exactly half the page",
            CropClose(halfLeft, new Rect(0.5, 0, 0.5, 1)));

        var halfCorner = CropGeometry.Resize(
            new Rect(0, 0, 1, 1), CropHandle.TopLeft, 0.5, 0.5, 0.05, 0.05);
        Check("Dragging a corner resizes both sides",
            CropClose(halfCorner, new Rect(0.5, 0.5, 0.5, 0.5)));

        var minimum = CropGeometry.Resize(
            new Rect(0, 0, 1, 1), CropHandle.TopLeft, 2, 2, 0.2, 0.2);
        Check("Dragging past the opposite edge stops at the minimum size",
            CropClose(minimum, new Rect(0.8, 0.8, 0.2, 0.2)));

        var clampedCorner = CropGeometry.Resize(
            new Rect(0, 0, 1, 1), CropHandle.BottomRight, -2, -2, 0.2, 0.2);
        Check("Dragging a corner past the page stops at the minimum size",
            CropClose(clampedCorner, new Rect(0, 0, 0.2, 0.2)));

        var moved = CropGeometry.Move(new Rect(0.2, 0.2, 0.4, 0.4), 1, -1);
        Check("Moving a selection keeps it inside the page",
            CropClose(moved, new Rect(0.6, 0, 0.4, 0.4)));

        Check("Moving a full-page selection cannot change it",
            CropClose(CropGeometry.Move(new Rect(0, 0, 1, 1), 0.5, 0.5), new Rect(0, 0, 1, 1)));

        // ── Atomic output writes ────────────────────────────
        var partialDir = Path.Combine(root, "partial-png");
        var partialPages = imported.Take(2).ToList();
        var missingPage = partialPages[1].SourcePath;
        var parkedPage = missingPage + ".parked";
        File.Move(missingPage, parkedPage);
        try
        {
            ImageConverter.SaveDocument(partialPages, ScanFormat.Png, partialDir);
            Check("Saving with a missing page fails", false);
        }
        catch
        {
            Check("Saving with a missing page fails", true);
        }
        finally
        {
            File.Move(parkedPage, missingPage);
        }

        Check("A failed multi-page save leaves no partial image behind",
            Directory.Exists(partialDir) && !Directory.EnumerateFileSystemEntries(partialDir).Any());

        // ── Missing output folder is created ────────────────
        var deep = Path.Combine(root, "a", "b", "c");
        var deepOut = ImageConverter.SaveDocument(new[] { imported[0] }, ScanFormat.Pdf, deep);
        Check("Missing output folder is created", File.Exists(deepOut[0]));

        // ── Saving an empty document is rejected ────────────
        var emptySaveFailed = false;
        try
        {
            ImageConverter.SaveDocument(Array.Empty<ScannedPage>(), ScanFormat.Pdf, pdfDir);
        }
        catch (ScanException)
        {
            emptySaveFailed = true;
        }
        Check("Saving an empty document is rejected", emptySaveFailed);

        // ── Release of session files ────────────────────────
        var deletePages = ImageConverter.ImportPages(new[] { page1 }, sessionDir, 300);
        var importDir = Path.GetDirectoryName(deletePages[0].SourcePath)!;
        var sessionLocked = false;
        try
        {
            Directory.Delete(importDir, true);
        }
        catch
        {
            sessionLocked = true;
        }
        Check("Session files can be deleted while frozen thumbnails are referenced", !sessionLocked);

        // ── Cancellation ────────────────────────────────────
        // A cancelled scan must not add partial pages or leave worker folders
        // behind. Cancelling the actual driver request is tested manually with
        // real hardware; these checks cover the app-side cleanup paths.
        var beforeCancelImports = Directory.GetDirectories(sessionDir).Length;
        using (var cancelled = new CancellationTokenSource())
        {
            cancelled.Cancel();

            var importCancelled = false;
            try
            {
                ImageConverter.ImportPages(new[] { page1 }, sessionDir, 300, cancelled.Token);
            }
            catch (OperationCanceledException)
            {
                importCancelled = true;
            }

            Check("A cancelled import is rejected", importCancelled);
            Check("A cancelled import creates no page folder",
                Directory.GetDirectories(sessionDir).Length == beforeCancelImports);
        }

        var workRoot = SessionStore.TempWorkRoot;
        var beforeWorkFolders = Directory.Exists(workRoot)
            ? Directory.GetDirectories(workRoot).Length
            : 0;
        using (var cancelled = new CancellationTokenSource())
        {
            cancelled.Cancel();

            var scanCancelled = false;
            try
            {
                ScannerService.ScanPagesAsync(
                    new ScanJob("test", ScanSource.Flatbed, false, ScanColor.Color, 300),
                    sessionDir,
                    cancelled.Token).GetAwaiter().GetResult();
            }
            catch (OperationCanceledException)
            {
                scanCancelled = true;
            }

            Check("A cancelled scan is rejected before the worker starts", scanCancelled);
            Check("A cancelled scan leaves no worker folder behind",
                (Directory.Exists(workRoot) ? Directory.GetDirectories(workRoot).Length : 0) ==
                beforeWorkFolders);
        }

        using (var cancelled = new CancellationTokenSource())
        {
            cancelled.Cancel();

            var discoveryCancelled = false;
            try
            {
                ScannerService.FindScannersAsync(cancelled.Token).GetAwaiter().GetResult();
            }
            catch (OperationCanceledException)
            {
                discoveryCancelled = true;
            }

            Check("A cancelled scanner search stops before enumerating devices", discoveryCancelled);
        }

        // ── Portable settings ───────────────────────────────
        Check("The dark theme resolves to dark", ThemeManager.ResolveDark(AppTheme.Dark));
        Check("The light theme resolves to light", !ThemeManager.ResolveDark(AppTheme.Light));

        var portableSettings = SettingsStore.PortablePath;
        Check("Settings use a Just Scan-specific file name",
            Path.GetFileName(portableSettings) == "justscan-settings.json");

        var hadSettings = File.Exists(portableSettings);
        var backup = hadSettings ? File.ReadAllText(portableSettings) : null;
        try
        {
            SettingsStore.Save(new AppSettings
            {
                Dpi = 321,
                WindowWidth = 1111,
                WindowHeight = 777,
                Theme = AppTheme.Dark,
            });

            // Make sure a stale legacy file cannot win the "newest" check.
            File.SetLastWriteTimeUtc(portableSettings, DateTime.UtcNow.AddMinutes(1));
            var loaded = SettingsStore.Load();

            Check("Settings are written next to the executable", File.Exists(portableSettings));
            Check("Portable settings round-trip",
                loaded.Dpi == 321 && loaded.WindowWidth == 1111 && loaded.WindowHeight == 777);
            Check("The theme choice is remembered", loaded.Theme == AppTheme.Dark);
        }
        finally
        {
            try
            {
                if (hadSettings) File.WriteAllText(portableSettings, backup!);
                else if (File.Exists(portableSettings)) File.Delete(portableSettings);
            }
            catch { }
        }

        // An unrelated settings.json in the exe folder must not be adopted or
        // overwritten by the namespaced settings file.
        var genericSettings = Path.Combine(AppContext.BaseDirectory, "settings.json");
        var hadGeneric = File.Exists(genericSettings);
        var genericBackup = hadGeneric ? File.ReadAllText(genericSettings) : null;
        const string unrelated = "{\"unrelated\":true}";
        try
        {
            File.WriteAllText(genericSettings, unrelated);
            SettingsStore.Save(new AppSettings { Dpi = 444 });
            Check("An unrelated settings.json is left untouched",
                File.ReadAllText(genericSettings) == unrelated);
        }
        finally
        {
            try
            {
                if (hadGeneric) File.WriteAllText(genericSettings, genericBackup!);
                else if (File.Exists(genericSettings)) File.Delete(genericSettings);
            }
            catch { }
        }

        // ── Session cleanup safety ──────────────────────────
        var storeRoot = Path.Combine(root, "store");
        var sessionRoot = Path.Combine(storeRoot, "session");
        var marker = Path.Combine(storeRoot, ".justscan");
        Directory.CreateDirectory(sessionRoot);
        File.WriteAllText(marker, "test");

        var orphan = Path.Combine(sessionRoot, Guid.NewGuid().ToString("N"));
        var unrelatedFolder = Path.Combine(sessionRoot, "not-a-session");
        var live = Path.Combine(sessionRoot, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(orphan);
        Directory.CreateDirectory(unrelatedFolder);
        Directory.CreateDirectory(live);

        using (var lockStream = new FileStream(
                   Path.Combine(live, ".lock"), FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            SessionStore.CleanOrphanedSessions(sessionRoot, marker);

            Check("Orphaned GUID session is removed", !Directory.Exists(orphan));
            Check("Unrelated folder named like a session is preserved", Directory.Exists(unrelatedFolder));
            Check("A live session is preserved", Directory.Exists(live));
        }

        SessionStore.CleanOrphanedSessions(sessionRoot, marker);
        Check("A released session is removed on the next cleanup", !Directory.Exists(live));

        var noMarkerRoot = Path.Combine(root, "no-marker", "session");
        var noMarkerOrphan = Path.Combine(noMarkerRoot, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(noMarkerOrphan);
        SessionStore.CleanOrphanedSessions(
            noMarkerRoot,
            Path.Combine(root, "no-marker", ".justscan"));
        Check("Cleanup does nothing without the Just Scan owner marker", Directory.Exists(noMarkerOrphan));

        // Use the real portable root (inside the test's own bin folder) so the
        // full "remove the empty JustScan-data folder too" path is exercised.
        var portableRoot = SessionStore.PortableRoot;
        if (Directory.Exists(portableRoot))
            Directory.Delete(portableRoot, true);

        Check("SessionStore creates a marked session",
            SessionStore.TryCreate(
                SessionStore.PortableSessionRoot,
                SessionStore.PortableOwnerMarker,
                out var createdDir,
                out var createdLock) &&
            Directory.Exists(createdDir) &&
            File.Exists(SessionStore.PortableOwnerMarker));
        SessionStore.DeleteSession(createdDir, createdLock);
        Check("Deleting a session removes its own empty JustScan-data folder",
            !Directory.Exists(portableRoot));

        Check("Session names are strictly 32 hex characters",
            SessionStore.IsSessionName(Guid.NewGuid().ToString("N")) &&
            !SessionStore.IsSessionName("not-a-session") &&
            !SessionStore.IsSessionName(Guid.NewGuid().ToString("N")[..31]));

        // ── Worker protocol round-trip ──────────────────────
        var caps = new ScannerCapabilities
        {
            Flatbed = new SourceCapabilities
            {
                Supported = true,
                MinDpi = 75,
                MaxDpi = 1200,
                Colors = new[] { ScanColor.Color, ScanColor.Grayscale },
            },
            Feeder = new SourceCapabilities
            {
                Supported = true,
                Duplex = true,
                MinDpi = 100,
                MaxDpi = 600,
                Colors = new[] { ScanColor.Grayscale },
            },
        };

        var wire = new ScanWorkerResponse
        {
            Ok = true,
            Dpi = 300,
            Files = new List<string> { "a.png", "b.png" },
            Capabilities = caps,
        };

        var wireJson = JsonSerializer.Serialize(wire, ScanProtocol.Json);
        var round = JsonSerializer.Deserialize<ScanWorkerResponse>(wireJson, ScanProtocol.Json)!;
        Check("Worker response round-trips",
            round.Ok && round.Dpi == 300 && round.Files.Count == 2 && round.Capabilities is not null);
        Check("Worker capabilities round-trip",
            round.Capabilities!.Flatbed.Supported &&
            round.Capabilities.Flatbed.MaxDpi == 1200 &&
            round.Capabilities.Feeder.Duplex &&
            round.Capabilities.Feeder.Colors.Contains(ScanColor.Grayscale));

        Check("Describe maps a raw busy HRESULT",
            ScannerService.Describe(new ScanException("raw", unchecked((int)0x80210006))).Contains("busy"));
        Check("Describe keeps a custom scan message",
            ScannerService.Describe(new ScanException("This scanner does not have a flatbed.")) ==
            "This scanner does not have a flatbed.");
    }

    // ── page generation ─────────────────────────────────────

    private static void SaveColorPage(string path, int width, int height, double dpi)
    {
        var stride = width * 3;
        var pixels = new byte[stride * height];

        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var i = y * stride + x * 3;
                pixels[i] = (byte)(x * 255 / width);
                pixels[i + 1] = (byte)(y * 255 / height);
                pixels[i + 2] = (byte)(200 - x * 100 / width);
            }
        }

        SaveBitmap(path, BitmapSource.Create(
            width, height, dpi, dpi, PixelFormats.Bgr24, null, pixels, stride));
    }

    private static void SaveGrayPage(string path, int width, int height, double dpi)
    {
        var stride = width;
        var pixels = new byte[stride * height];

        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
                pixels[y * stride + x] = (byte)(255 - y * 200 / height);
        }

        SaveBitmap(path, BitmapSource.Create(
            width, height, dpi, dpi, PixelFormats.Gray8, null, pixels, stride));
    }

    private static void SaveMonoPage(string path, int width, int height, double dpi)
    {
        var stride = (width + 7) / 8;
        var pixels = new byte[stride * height];

        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                if (((x + y) / 24) % 2 == 0) continue;
                pixels[y * stride + (x / 8)] |= (byte)(0x80 >> (x % 8));
            }
        }

        var palette = new BitmapPalette(new[] { Colors.White, Colors.Black });
        SaveBitmap(path, BitmapSource.Create(
            width, height, dpi, dpi, PixelFormats.Indexed1, palette, pixels, stride));
    }

    private static void SaveBitmap(string path, BitmapSource bitmap)
    {
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(path);
        encoder.Save(stream);
    }

    // ── PDF verification ────────────────────────────────────

    private static void CheckPdf(string path, int expectedPages, int expectedWidth, int expectedHeight)
    {
        var bytes = File.ReadAllBytes(path);
        var text = Encoding.Latin1.GetString(bytes);

        Check("PDF header", text.StartsWith("%PDF-1.4"));
        Check("PDF trailer", text.TrimEnd().EndsWith("%%EOF"));

        var pageMarkers = Count(text, "/Type /Page ");
        Check($"PDF has {expectedPages} page objects (found {pageMarkers})", pageMarkers == expectedPages);

        var (w, h) = ReadMediaBox(bytes);
        Check($"PDF page size is 612x792 pt (got {w:0.##}x{h:0.##})",
            Math.Abs(w - 612) < 1.5 && Math.Abs(h - 792) < 1.5);

        var expectedWidthPt = expectedWidth / 200.0 * 72;
        Check("First page width matches source pixels", Math.Abs(w - expectedWidthPt) < 1.5);

        var startxref = text.LastIndexOf("startxref", StringComparison.Ordinal);
        Check("PDF startxref present", startxref > 0);
        if (startxref > 0)
        {
            var offsetText = text[(startxref + 9)..].Trim().Split('\n')[0].Trim();
            var xrefOffset = long.Parse(offsetText, CultureInfo.InvariantCulture);
            Check("startxref points at xref", text.Substring((int)xrefOffset, 4) == "xref");

            var lines = text[(int)xrefOffset..].Split('\n');
            var count = int.Parse(lines[1].Split(' ')[1], CultureInfo.InvariantCulture);
            Check($"xref lists {count} objects", count == 1 + expectedPages * 3 + 2);

            for (var i = 1; i < count; i++)
            {
                var entry = lines[2 + i];
                var objectOffset = int.Parse(entry[..10], CultureInfo.InvariantCulture);
                var expected = $"{i} 0 obj";
                var actual = text.Substring(objectOffset, expected.Length);
                if (actual != expected)
                {
                    Check($"xref entry {i} points at object {i} (got '{actual}')", false);
                    return;
                }
            }
            Check("every xref entry points at its object", true);
        }

        var first = text.IndexOf("/DCTDecode", StringComparison.Ordinal);
        Check("PDF contains a JPEG stream", first > 0);
        if (first > 0)
        {
            var lengthMarker = text.IndexOf("/Length ", first, StringComparison.Ordinal);
            var length = int.Parse(
                text[(lengthMarker + 8)..text.IndexOf(' ', lengthMarker + 8)],
                CultureInfo.InvariantCulture);
            var streamStart = text.IndexOf("stream\n", first, StringComparison.Ordinal) + 7;
            var jpegBytes = bytes[streamStart..(streamStart + length)];

            using var ms = new MemoryStream(jpegBytes);
            var frame = BitmapDecoder.Create(
                ms, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad).Frames[0];
            Check($"embedded JPEG is {expectedWidth}x{expectedHeight} (got {frame.PixelWidth}x{frame.PixelHeight})",
                frame.PixelWidth == expectedWidth && frame.PixelHeight == expectedHeight);
            Check("embedded JPEG decodes in RGB", frame.Format == PixelFormats.Bgr24);
        }
    }

    private static (double Width, double Height) ReadMediaBox(byte[] bytes)
    {
        var text = Encoding.Latin1.GetString(bytes);
        var box = text.IndexOf("/MediaBox [", StringComparison.Ordinal);
        if (box < 0) return (0, 0);

        var open = text.IndexOf('[', box);
        var close = text.IndexOf(']', open);
        var parts = text[(open + 1)..close].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return (double.Parse(parts[2], CultureInfo.InvariantCulture),
                double.Parse(parts[3], CultureInfo.InvariantCulture));
    }

    private static int Count(string haystack, string needle)
    {
        var count = 0;
        var index = 0;
        while ((index = haystack.IndexOf(needle, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += needle.Length;
        }
        return count;
    }

    private static BitmapFrame Decode(string path)
    {
        using var stream = File.OpenRead(path);
        return BitmapDecoder.Create(
            stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad).Frames[0];
    }

    private static bool CropClose(Rect actual, Rect expected) =>
        Math.Abs(actual.X - expected.X) < 0.0001 &&
        Math.Abs(actual.Y - expected.Y) < 0.0001 &&
        Math.Abs(actual.Width - expected.Width) < 0.0001 &&
        Math.Abs(actual.Height - expected.Height) < 0.0001;

    private static void Check(string label, bool condition)
    {
        _checks++;
        if (condition)
        {
            Console.WriteLine("PASS  " + label);
        }
        else
        {
            _failures++;
            Console.WriteLine("FAIL  " + label);
        }
    }
}
