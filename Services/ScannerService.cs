using System.Diagnostics;
using System.IO;
using System.Text.Json;
using Windows.Devices.Enumeration;
using Windows.Devices.Scanners;

namespace JustScan.Services;

public sealed class ScannerInfo
{
    public string Id { get; }
    public string Name { get; }

    public ScannerInfo(string id, string name)
    {
        Id = id;
        Name = name;
    }

    public override string ToString() => Name;
}

public enum ScanSource { Flatbed, Feeder }

public enum ScanColor { Color, Grayscale, Monochrome }

public enum ScanFormat { Pdf, Jpeg, Png, Tiff }

public sealed class SourceCapabilities
{
    public bool Supported { get; init; }
    public bool Duplex { get; init; }
    public int MinDpi { get; init; } = 50;
    public int MaxDpi { get; init; } = 600;
    public IReadOnlyList<ScanColor> Colors { get; init; } = Array.Empty<ScanColor>();
}

public sealed class ScannerCapabilities
{
    public SourceCapabilities Flatbed { get; init; } = new();
    public SourceCapabilities Feeder { get; init; } = new();
}

public sealed class ScanException : Exception
{
    public ScanException(string message) : base(message) { }

    public ScanException(string message, int hresult) : base(message)
    {
        HResult = hresult;
    }
}

public sealed record ScanJob(
    string DeviceId,
    ScanSource Source,
    bool Duplex,
    ScanColor Color,
    int Dpi);

/// <summary>
/// Front end for the Windows scanner API (Windows.Devices.Scanners).
///
/// Discovery happens in this process, but opening a scanner, reading its
/// capabilities and scanning all happen in a short-lived copy of JustScan.exe
/// (see <see cref="ScanWorker"/>). The helper exits after each job, which
/// releases the WIA driver session, so the next scan never inherits a stale
/// "busy" session from the previous one.
/// </summary>
public static class ScannerService
{
    private static readonly TimeSpan CapabilityTimeout = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan ScanTimeout = TimeSpan.FromMinutes(15);

    // After Cancel is pressed the worker is first asked to stop the driver
    // cooperatively, then ended if it does not exit in time.
    private static readonly TimeSpan CancelGrace = TimeSpan.FromSeconds(4);
    private static readonly TimeSpan ExitWait = TimeSpan.FromSeconds(5);

    public static async Task<List<ScannerInfo>> FindScannersAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        // Windows device discovery has no cancel API of its own. Waiting on the
        // projected task with a token lets the window close even when an
        // offline network scanner makes the underlying call hang.
        var found = await DeviceInformation
            .FindAllAsync(ImageScanner.GetDeviceSelector())
            .AsTask(cancellationToken);

        cancellationToken.ThrowIfCancellationRequested();
        var list = new List<ScannerInfo>(found.Count);
        foreach (var device in found)
        {
            var name = string.IsNullOrWhiteSpace(device.Name) ? "Scanner" : device.Name;
            list.Add(new ScannerInfo(device.Id, name));
        }
        return list;
    }

    public static async Task<ScannerCapabilities> GetCapabilitiesAsync(
        string deviceId,
        CancellationToken cancellationToken = default)
    {
        var request = new ScanWorkerRequest
        {
            Mode = "capabilities",
            DeviceId = deviceId,
        };

        var response = await RunWorkerAsync(request, CapabilityTimeout, cancellationToken);
        return response.Capabilities
            ?? throw new ScanException("The scanner did not report any capabilities.");
    }

    /// <summary>
    /// Scans once and adds the resulting pages to the document session.
    /// Nothing is written to the output folder until the user saves.
    /// </summary>
    public static async Task<List<ScannedPage>> ScanPagesAsync(
        ScanJob job,
        string sessionDir,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var workDir = Path.Combine(Path.GetTempPath(), "JustScan", "work", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(workDir);

        try
        {
            ScanWorkerResponse response;

            try
            {
                response = await RunScanWorkerAsync(job, workDir, cancellationToken);
            }
            catch (ScanException ex) when ((uint)ex.HResult == 0x80210006)
            {
                // Every worker starts with a fresh session, so a busy result
                // now almost always means the scanner itself is still winding
                // down. Give it a moment, then try once more.
                await Task.Delay(1200, cancellationToken);
                response = await RunScanWorkerAsync(job, workDir, cancellationToken);
            }

            // The scanner may have finished just as Cancel was pressed. Drop
            // that result so the document does not change after cancellation.
            cancellationToken.ThrowIfCancellationRequested();

            var files = response.Files.Where(File.Exists).ToList();
            if (files.Count == 0)
                throw new ScanException("The scanner did not return any pages. Check that a document is placed on the scanner.");

            // Decoding and normalising is CPU work; keep the UI responsive.
            return await Task.Run(
                () => ImageConverter.ImportPages(files, sessionDir, response.Dpi, cancellationToken),
                cancellationToken);
        }
        finally
        {
            try { Directory.Delete(workDir, true); } catch { }
        }
    }

    private static Task<ScanWorkerResponse> RunScanWorkerAsync(
        ScanJob job,
        string workDir,
        CancellationToken cancellationToken)
    {
        var request = new ScanWorkerRequest
        {
            Mode = "scan",
            DeviceId = job.DeviceId,
            Source = job.Source,
            Duplex = job.Duplex,
            Color = job.Color,
            Dpi = job.Dpi,
            WorkDir = workDir,
        };

        return RunWorkerAsync(request, ScanTimeout, cancellationToken);
    }

    private static async Task<ScanWorkerResponse> RunWorkerAsync(
        ScanWorkerRequest request,
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var exe = Environment.ProcessPath;
        if (string.IsNullOrEmpty(exe) || !File.Exists(exe))
            throw new ScanException("The scan engine could not be started. Rebuild or re-download JustScan.exe.");

        var jobDir = Path.Combine(Path.GetTempPath(), "JustScan", "jobs", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(jobDir);

        var requestPath = Path.Combine(jobDir, "request.json");
        var responsePath = Path.Combine(jobDir, "response.json");
        var cancelPath = Path.Combine(jobDir, "cancel");
        request.CancelPath = cancelPath;

        try
        {
            await File.WriteAllTextAsync(requestPath, JsonSerializer.Serialize(request, ScanProtocol.Json));

            var startInfo = new ProcessStartInfo(exe)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = Path.GetDirectoryName(exe) ?? AppContext.BaseDirectory,
            };
            startInfo.ArgumentList.Add(ScanProtocol.WorkerSwitch);
            startInfo.ArgumentList.Add(requestPath);
            startInfo.ArgumentList.Add(responsePath);

            using var process = Process.Start(startInfo)
                ?? throw new ScanException("The scan engine could not be started.");

            using var timeoutSource = new CancellationTokenSource(timeout);
            using var linkedSource = CancellationTokenSource.CreateLinkedTokenSource(
                timeoutSource.Token,
                cancellationToken);

            try
            {
                await process.WaitForExitAsync(linkedSource.Token);
            }
            catch (OperationCanceledException)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    // Ask the driver to stop, then make sure the worker is
                    // really gone before the caller cleans up its folder.
                    await StopWorkerAsync(process, cancelPath);
                    throw new OperationCanceledException(cancellationToken);
                }

                KillWorker(process);
                await WaitForExitAsync(process, ExitWait);
                throw new ScanException("The scan took too long and was stopped. Check the scanner and try again.");
            }

            // The worker may have completed while Cancel was being pressed.
            cancellationToken.ThrowIfCancellationRequested();

            if (!File.Exists(responsePath))
            {
                throw new ScanException(
                    "The scan engine stopped unexpectedly. Close any other scanning software and try again.");
            }

            var json = await File.ReadAllTextAsync(responsePath);
            var response = JsonSerializer.Deserialize<ScanWorkerResponse>(json, ScanProtocol.Json)
                ?? throw new ScanException("The scan engine returned an empty response.");

            if (!response.Ok)
            {
                var message = string.IsNullOrWhiteSpace(response.Error) ? "The scan failed." : response.Error;
                throw new ScanException(message, response.HResult);
            }

            return response;
        }
        finally
        {
            try { Directory.Delete(jobDir, true); } catch { }
        }
    }

    private static async Task StopWorkerAsync(Process process, string cancelPath)
    {
        // Cooperative stop first: the worker watches this file and calls
        // Cancel() on the WinRT scan operation, letting the driver park the
        // scanner. The process then exits normally.
        try { await File.WriteAllTextAsync(cancelPath, "cancel"); } catch { }

        if (await WaitForExitAsync(process, CancelGrace)) return;

        // The driver ignored the request. Ending the worker releases the WIA
        // session deterministically, which is the same mechanism every normal
        // scan relies on when its worker exits.
        KillWorker(process);
        await WaitForExitAsync(process, ExitWait);
    }

    private static void KillWorker(Process process)
    {
        try
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
        catch { }
    }

    private static async Task<bool> WaitForExitAsync(Process process, TimeSpan timeout)
    {
        try
        {
            using var source = new CancellationTokenSource(timeout);
            await process.WaitForExitAsync(source.Token);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    /// <summary>
    /// Turns an exception into a message a person can act on. The worker sends
    /// the raw HRESULT back, so common scanner errors are mapped here.
    /// </summary>
    public static string Describe(Exception ex)
    {
        var mapped = (uint)ex.HResult switch
        {
            0x80210001 => "The scanner reported a general error.",
            0x80210002 => "Paper jam. Clear the feeder and try again.",
            0x80210003 => "The feeder is empty. Load a document and try again.",
            0x80210004 => "There is a problem with the paper in the feeder.",
            0x80210005 => "The scanner is offline. Check the cable or the network connection.",
            0x80210006 => "The scanner is busy. Wait a moment and try again.",
            0x80210007 => "The scanner is warming up. Try again in a few seconds.",
            0x80210008 => "The scanner needs attention. Check the device.",
            0x80210009 => "The scan item was removed. Try again.",
            0x8021000A => "Communication with the scanner failed. Check the connection.",
            0x8021000B => "The scanner rejected the scan settings.",
            0x8021000C => "The scanner does not support these settings. Try another resolution or colour mode.",
            0x8021000D => "The scanner driver is not working correctly. Reinstall or update the scanner driver.",
            0x8021000E => "The scanner driver reported an error.",
            0x8021000F => "The scanner gave an invalid response.",
            0x80210010 => "The scanner cover is open. Close it and try again.",
            0x80210011 => "The scanner lamp is off.",
            0x80210012 => "The scanner could not write the scanned data.",
            0x80210013 => "A network scan reservation failed. Try again.",
            0x80070005 => "Access denied. Check the folder and scanner permissions, then try again.",
            0x80070070 => "There is not enough free disk space.",
            _ => null,
        };

        if (mapped is not null) return mapped;

        return string.IsNullOrWhiteSpace(ex.Message)
            ? "The scan failed. Check the scanner and try again."
            : ex.Message;
    }

    public static ImageScannerColorMode ToWinRt(ScanColor color) => color switch
    {
        ScanColor.Grayscale => ImageScannerColorMode.Grayscale,
        ScanColor.Monochrome => ImageScannerColorMode.Monochrome,
        _ => ImageScannerColorMode.Color,
    };
}
