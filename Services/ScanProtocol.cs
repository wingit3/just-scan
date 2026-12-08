using System.Text.Json;
using System.Text.Json.Serialization;

namespace JustScan.Services;

/// <summary>
/// Messages exchanged with the short-lived scan worker process.
///
/// Windows keeps the WIA session of an <c>ImageScanner</c> alive until the
/// object is finalized, and the WinRT type has no Close/Dispose method. In
/// practice that means a process can scan once but a second session against
/// the same device reports "busy" until the app is closed. To make repeated
/// scans reliable, every scan (and every capability read) runs in a separate
/// worker process that exits afterwards. Process exit tears down the driver
/// session deterministically, so the next scan always gets a clean device.
/// </summary>
internal static class ScanProtocol
{
    public const string WorkerSwitch = "--scan-worker";

    /// <summary>HRESULT used when the user cancels a scan (ERROR_CANCELLED).</summary>
    public const int CancelledHResult = unchecked((int)0x800704C7);

    public static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() },
    };
}

internal sealed class ScanWorkerRequest
{
    /// <summary>"capabilities" or "scan".</summary>
    public string Mode { get; set; } = "scan";

    public string DeviceId { get; set; } = string.Empty;
    public ScanSource Source { get; set; }
    public bool Duplex { get; set; }
    public ScanColor Color { get; set; }
    public int Dpi { get; set; }
    public string WorkDir { get; set; } = string.Empty;

    /// <summary>
    /// Watched by the worker. The parent creates it to ask the driver to stop
    /// cooperatively before resorting to ending the worker process.
    /// </summary>
    public string CancelPath { get; set; } = string.Empty;
}

internal sealed class ScanWorkerResponse
{
    public bool Ok { get; set; }
    public string? Error { get; set; }
    public int HResult { get; set; }
    public List<string> Files { get; set; } = new();
    public int Dpi { get; set; }
    public ScannerCapabilities? Capabilities { get; set; }
}
