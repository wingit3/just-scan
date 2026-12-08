using System.IO;
using System.Text.Json;
using Windows.Devices.Scanners;
using Windows.Storage;

namespace JustScan.Services;

/// <summary>
/// Runs inside the short-lived helper process (JustScan.exe --scan-worker).
/// Opens the scanner, performs exactly one job and writes the result to a
/// response file. The process then exits, which releases the WIA session.
/// </summary>
internal static class ScanWorker
{
    public static int Run(string requestPath, string responsePath)
    {
        ScanWorkerResponse response;

        try
        {
            var json = File.ReadAllText(requestPath);
            var request = JsonSerializer.Deserialize<ScanWorkerRequest>(json, ScanProtocol.Json)
                ?? throw new ScanException("The scan engine received an empty request.");

            response = request.Mode == "capabilities"
                ? CapabilitiesAsync(request).GetAwaiter().GetResult()
                : ScanOnceAsync(request).GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            response = new ScanWorkerResponse
            {
                Ok = false,
                Error = string.IsNullOrWhiteSpace(ex.Message) ? "The scanner reported an error." : ex.Message,
                HResult = ex.HResult,
            };
        }

        try
        {
            var folder = Path.GetDirectoryName(responsePath);
            if (!string.IsNullOrEmpty(folder)) Directory.CreateDirectory(folder);
            File.WriteAllText(responsePath, JsonSerializer.Serialize(response, ScanProtocol.Json));
        }
        catch
        {
            return 3;
        }

        return response.Ok ? 0 : 2;
    }

    private static async Task<ScanWorkerResponse> CapabilitiesAsync(ScanWorkerRequest request)
    {
        var scanner = await OpenScannerAsync(request.DeviceId);
        return new ScanWorkerResponse
        {
            Ok = true,
            Capabilities = ReadCapabilities(scanner),
        };
    }

    private static async Task<ScanWorkerResponse> ScanOnceAsync(ScanWorkerRequest request)
    {
        var scanner = await OpenScannerAsync(request.DeviceId);

        var source = request.Source == ScanSource.Feeder
            ? ImageScannerScanSource.Feeder
            : ImageScannerScanSource.Flatbed;

        if (!scanner.IsScanSourceSupported(source))
        {
            throw new ScanException(request.Source == ScanSource.Feeder
                ? "This scanner does not have a document feeder."
                : "This scanner does not have a flatbed.");
        }

        IImageScannerSourceConfiguration config;
        if (request.Source == ScanSource.Feeder)
        {
            var feeder = scanner.FeederConfiguration;
            try { feeder.Duplex = request.Duplex && feeder.CanScanDuplex; } catch { }
            try { if (feeder.CanAutoDetectPageSize) feeder.AutoDetectPageSize = true; } catch { }
            config = feeder;
        }
        else
        {
            config = scanner.FlatbedConfiguration;
        }

        // Colour mode: use it when the scanner supports it, otherwise keep its default.
        try
        {
            var mode = ScannerService.ToWinRt(request.Color);
            if (config.IsColorModeSupported(mode)) config.ColorMode = mode;
        }
        catch { }

        // Resolution: clamp to the range the scanner reports.
        var dpi = request.Dpi;
        try
        {
            var min = (int)Math.Max(1u, config.MinResolution.DpiX);
            var max = (int)Math.Max((uint)min, config.MaxResolution.DpiX);
            var target = (uint)Math.Clamp(request.Dpi, min, max);
            config.DesiredResolution = new ImageScannerResolution { DpiX = target, DpiY = target };
            dpi = (int)target;
        }
        catch { }

        // Ask the scanner for a lossless raster. PNG when possible,
        // otherwise plain DIB, which every WIA scanner supports.
        var intermediate = ImageScannerFormat.DeviceIndependentBitmap;
        try
        {
            if (config.IsFormatSupported(ImageScannerFormat.Png)) intermediate = ImageScannerFormat.Png;
        }
        catch { }
        try { config.Format = intermediate; } catch { }

        var folder = await StorageFolder.GetFolderFromPathAsync(request.WorkDir);
        var operation = scanner.ScanFilesToFolderAsync(source, folder);

        // The parent creates CancelPath when the user presses Cancel. Asking
        // the operation to cancel lets the driver stop and park the scanner
        // normally; the parent only ends this process if that does not work.
        using var cancelSource = new CancellationTokenSource();
        var watcher = string.IsNullOrEmpty(request.CancelPath)
            ? Task.CompletedTask
            : WatchForCancelAsync(request.CancelPath, cancelSource);

        ImageScannerScanResult result;
        try
        {
            using var registration = cancelSource.Token.Register(() =>
            {
                try { operation.Cancel(); } catch { }
            });

            result = await operation;
        }
        catch (OperationCanceledException)
        {
            throw new ScanException("Scan cancelled.", ScanProtocol.CancelledHResult);
        }
        finally
        {
            cancelSource.Cancel();
            try { await watcher; } catch { }
        }

        var files = result.ScannedFiles
            .Select(f => f.Path)
            .Where(File.Exists)
            .ToList();

        return new ScanWorkerResponse
        {
            Ok = true,
            Files = files,
            Dpi = dpi,
        };
    }

    private static async Task WatchForCancelAsync(string cancelPath, CancellationTokenSource cancelSource)
    {
        try
        {
            while (!cancelSource.IsCancellationRequested)
            {
                if (File.Exists(cancelPath))
                {
                    cancelSource.Cancel();
                    return;
                }

                await Task.Delay(200, cancelSource.Token);
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown, either because the scan finished or was cancelled.
        }
        catch
        {
            // A missing folder must never stop a scan from completing.
        }
    }

    private static async Task<ImageScanner> OpenScannerAsync(string deviceId)
    {
        return await ImageScanner.FromIdAsync(deviceId)
            ?? throw new ScanException("The scanner is not available. Reconnect it and press the refresh button.");
    }

    private static ScannerCapabilities ReadCapabilities(ImageScanner scanner)
    {
        var flatbedSupported = false;
        var feederSupported = false;
        try { flatbedSupported = scanner.IsScanSourceSupported(ImageScannerScanSource.Flatbed); } catch { }
        try { feederSupported = scanner.IsScanSourceSupported(ImageScannerScanSource.Feeder); } catch { }

        SourceCapabilities flatbed = new() { Supported = flatbedSupported };
        SourceCapabilities feeder = new() { Supported = feederSupported };

        if (flatbedSupported)
        {
            try { flatbed = Describe(scanner.FlatbedConfiguration, duplex: false); }
            catch { flatbed = new SourceCapabilities { Supported = true }; }
        }

        if (feederSupported)
        {
            try
            {
                var config = scanner.FeederConfiguration;
                var canDuplex = false;
                try { canDuplex = config.CanScanDuplex; } catch { }
                feeder = Describe(config, duplex: canDuplex);
            }
            catch { feeder = new SourceCapabilities { Supported = true }; }
        }

        return new ScannerCapabilities { Flatbed = flatbed, Feeder = feeder };
    }

    private static SourceCapabilities Describe(IImageScannerSourceConfiguration config, bool duplex)
    {
        var colors = new List<ScanColor>();
        foreach (var color in new[] { ScanColor.Color, ScanColor.Grayscale, ScanColor.Monochrome })
        {
            try
            {
                if (config.IsColorModeSupported(ScannerService.ToWinRt(color))) colors.Add(color);
            }
            catch { }
        }

        var minDpi = 50;
        var maxDpi = 600;
        try { minDpi = (int)Math.Max(1u, config.MinResolution.DpiX); } catch { }
        try { maxDpi = (int)Math.Max((uint)minDpi, config.MaxResolution.DpiX); } catch { }

        return new SourceCapabilities
        {
            Supported = true,
            Duplex = duplex,
            MinDpi = minDpi,
            MaxDpi = maxDpi,
            Colors = colors,
        };
    }
}
