using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using JustScan.Services;

namespace JustScan.Models;

public sealed class AppSettings
{
    /// <summary>Marks the file as Just Scan settings when migrating old files.</summary>
    public int Schema { get; set; } = 1;

    public string? DeviceId { get; set; }
    public ScanSource Source { get; set; } = ScanSource.Flatbed;
    public bool Duplex { get; set; }
    public ScanColor Color { get; set; } = ScanColor.Color;
    public int Dpi { get; set; } = 300;
    public ScanFormat Format { get; set; } = ScanFormat.Pdf;
    public string? OutputFolder { get; set; }

    /// <summary>System follows the Windows app theme until the user toggles it.</summary>
    public AppTheme Theme { get; set; } = AppTheme.System;

    // Window size, so the app opens the way it was left. Zero means "use the
    // default size for this screen".
    public double WindowWidth { get; set; }
    public double WindowHeight { get; set; }
    public bool WindowMaximized { get; set; }
}

public static class SettingsStore
{
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    /// <summary>
    /// Settings live next to the executable, keeping the app portable. The
    /// Just Scan-specific name avoids overwriting an unrelated settings.json
    /// in whatever folder the portable exe happens to sit in.
    /// </summary>
    public static string PortablePath => Path.Combine(AppContext.BaseDirectory, "justscan-settings.json");

    /// <summary>Versions up to 1.2 used this generic name. It is read only for
    /// migration, never overwritten blindly.</summary>
    private static string LegacyPortablePath => Path.Combine(AppContext.BaseDirectory, "settings.json");

    /// <summary>Where versions before 1.2 kept settings; also the read-only fallback.</summary>
    private static string LegacyPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "JustScan",
        "settings.json");

    public static AppSettings Load()
    {
        var portable = ReadCandidate(PortablePath);
        var legacy = ReadCandidate(LegacyPath);

        // Prefer the newest valid file. This keeps working when the portable
        // location is read-only and saves have been going to the fallback.
        var newest = portable is not null && legacy is not null
            ? (portable.Value.Time >= legacy.Value.Time ? portable : legacy)
            : portable ?? legacy;

        if (newest is not null)
        {
            if (newest.Value.IsLegacy) Save(newest.Value.Settings);
            return newest.Value.Settings;
        }

        // One-time migration from the old generic portable file. Only accept
        // it when it actually looks like Just Scan settings.
        var oldPortable = TryReadOldPortable();
        if (oldPortable is not null)
        {
            Save(oldPortable);
            return oldPortable;
        }

        return new AppSettings();
    }

    public static bool Save(AppSettings settings)
    {
        try
        {
            var json = JsonSerializer.Serialize(settings, Options);

            // If the executable sits in a read-only place (Program Files, a
            // locked USB stick) fall back to the user profile so the settings
            // still survive.
            if (TryWrite(PortablePath, json)) return true;
            return TryWrite(LegacyPath, json);
        }
        catch
        {
            return false;
        }
    }

    private static (AppSettings Settings, DateTime Time, bool IsLegacy)? ReadCandidate(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;

            var json = File.ReadAllText(path);
            var settings = JsonSerializer.Deserialize<AppSettings>(json, Options);
            if (settings is null) return null;

            return (settings, File.GetLastWriteTimeUtc(path), path == LegacyPath);
        }
        catch
        {
            return null;
        }
    }

    private static AppSettings? TryReadOldPortable()
    {
        try
        {
            if (!File.Exists(LegacyPortablePath)) return null;

            var json = File.ReadAllText(LegacyPortablePath);
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Object) return null;

            // 1.2 wrote PascalCase property names. Require at least one known
            // key before adopting the file, so an unrelated settings.json is
            // left alone.
            var known = new[]
            {
                "Schema", "DeviceId", "Source", "Duplex", "Color", "Dpi",
                "Format", "OutputFolder", "WindowWidth", "WindowHeight",
                "WindowMaximized",
            };
            if (!known.Any(key => document.RootElement.TryGetProperty(key, out _))) return null;

            return JsonSerializer.Deserialize<AppSettings>(json, Options);
        }
        catch
        {
            return null;
        }
    }

    private static bool TryWrite(string path, string json)
    {
        string? temp = null;
        try
        {
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            // Write beside the target, then replace it, so a crash cannot
            // leave a half-written settings file behind. A unique name keeps
            // two running copies from clobbering each other's temp file.
            temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllText(temp, json);
            File.Move(temp, path, overwrite: true);
            return true;
        }
        catch
        {
            try
            {
                if (temp is not null && File.Exists(temp)) File.Delete(temp);
            }
            catch { }

            return false;
        }
    }
}
