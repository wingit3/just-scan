using System.IO;
using System.Windows;
using JustScan.Models;
using JustScan.Services;

namespace JustScan;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        // Scans run in a short-lived copy of this executable so the scanner
        // driver session is released when that copy exits. Handle the job
        // before any window is created, then quit. A dedicated STA thread
        // matches the apartment the scanner API normally runs in.
        if (e.Args.Length >= 3 && e.Args[0] == ScanProtocol.WorkerSwitch)
        {
            var exitCode = 3;
            var thread = new Thread(() => exitCode = ScanWorker.Run(e.Args[1], e.Args[2]))
            {
                IsBackground = true,
                Name = "Just Scan worker",
            };
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            thread.Join();

            Environment.Exit(exitCode);
            return;
        }

        base.OnStartup(e);

        // Pick the theme before StartupUri creates the main window so every
        // DynamicResource already has a value when the window is parsed.
        var startupSettings = SettingsStore.Load();
        ThemeManager.Apply(ThemeManager.ResolveDark(startupSettings.Theme));

        // Preview, work and job files are short lived. Remove the stale ones.
        foreach (var folder in new[]
                 {
                     SessionStore.TempPreviewRoot,
                     SessionStore.TempWorkRoot,
                     SessionStore.TempJobsRoot,
                 })
        {
            CleanOldEntries(folder, TimeSpan.FromDays(1));
        }

        // Sessions are deleted on exit. Anything left over is from a crash, so
        // it can go right away unless another running copy still holds it.
        // Only GUID-named folders inside the app's own roots are touched.
        SessionStore.CleanOrphanedSessions(
            SessionStore.PortableSessionRoot,
            SessionStore.PortableOwnerMarker);
        SessionStore.CleanOrphanedSessions(SessionStore.TempSessionRoot);
        SessionStore.TryRemoveEmptyDirectory(SessionStore.TempRoot);

        DispatcherUnhandledException += (_, args) =>
        {
            MessageBox.Show(
                "Just Scan hit an unexpected problem:\n\n" + args.Exception.Message,
                "Just Scan",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            args.Handled = true;
        };
    }

    private static void CleanOldEntries(string folder, TimeSpan maxAge)
    {
        try
        {
            if (!Directory.Exists(folder)) return;

            foreach (var dir in Directory.GetDirectories(folder))
            {
                try
                {
                    if (Directory.GetLastWriteTimeUtc(dir) < DateTime.UtcNow - maxAge)
                        Directory.Delete(dir, true);
                }
                catch { }
            }

            RemoveIfEmpty(folder);
        }
        catch { }
    }

    private static void RemoveIfEmpty(string folder)
    {
        try
        {
            if (Directory.Exists(folder) &&
                !Directory.EnumerateFileSystemEntries(folder).Any())
            {
                Directory.Delete(folder);
            }
        }
        catch { }
    }
}
