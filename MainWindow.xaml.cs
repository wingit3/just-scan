using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using JustScan.Models;
using JustScan.Services;
using Microsoft.Win32;

namespace JustScan;

public partial class MainWindow : Window
{
    private static readonly Brush GrayDot = Frozen(Color.FromRgb(0x94, 0xA3, 0xB8));
    private static readonly Brush GreenDot = Frozen(Color.FromRgb(0x16, 0xA3, 0x4A));
    private static readonly Brush AmberDot = Frozen(Color.FromRgb(0xF5, 0x9E, 0x0B));

    private readonly AppSettings _settings;
    private readonly ObservableCollection<ScannedPage> _pages = new();

    private ScannerCapabilities? _caps;
    private int _pageIndex;
    private int _busyCount;
    private int _previewToken;
    private bool _suppress;
    private string _lastFolder = "";
    private string? _sessionDir;
    private FileStream? _sessionLock;
    private CancellationTokenSource? _scanCancel;
    private CancellationTokenSource? _discoveryCancel;
    private bool _dirty;
    private bool _closeConfirmed;
    private bool _closeWhenIdle;
    private bool _closed;

    public MainWindow()
    {
        InitializeComponent();

        var version = typeof(MainWindow).Assembly.GetName().Version;
        VersionText.Text = version is null
            ? "Just Scan · portable"
            : $"Just Scan {version.Major}.{version.Minor}.{version.Build} · portable";

        _settings = SettingsStore.Load();
        ApplyWindowSize();

        SourceInitialized += (_, _) => ThemeManager.UseDarkTitleBar(this, ThemeManager.IsDark);
        UpdateThemeButton();

        FolderBox.Text = string.IsNullOrWhiteSpace(_settings.OutputFolder)
            ? DefaultFolder
            : _settings.OutputFolder;

        SourceCombo.SelectedIndex = 0;

        PageStrip.ItemsSource = _pages;

        FormatCombo.Items.Add(new ComboBoxItem { Content = "PDF", Tag = ScanFormat.Pdf });
        FormatCombo.Items.Add(new ComboBoxItem { Content = "JPEG", Tag = ScanFormat.Jpeg });
        FormatCombo.Items.Add(new ComboBoxItem { Content = "PNG", Tag = ScanFormat.Png });
        FormatCombo.Items.Add(new ComboBoxItem { Content = "TIFF", Tag = ScanFormat.Tiff });
        SelectTag(FormatCombo, _settings.Format);

        // Show sensible choices even before a scanner is selected.
        PopulateColorCombo(DefaultColors, _settings.Color);
        PopulateDpiCombo(DefaultDpis, _settings.Dpi);
        DpiHint.Text = "Common scan resolutions";
        OpenFolderButton.IsEnabled = true;

        Loaded += MainWindow_Loaded;
        Closing += MainWindow_Closing;
        Closed += (_, _) => _closed = true;
    }

    private static readonly ScanColor[] DefaultColors =
    {
        ScanColor.Color, ScanColor.Grayscale, ScanColor.Monochrome,
    };

    private static readonly int[] DefaultDpis =
    {
        75, 100, 150, 200, 300, 400, 600, 1200,
    };

    private static string DefaultFolder =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "Just Scan");

    private bool Busy => _busyCount > 0;

    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        await LoadScannersAsync();
    }

    private async void MainWindow_Closing(object? sender, CancelEventArgs e)
    {
        // Let the second Close() call below finish without prompting again.
        if (_closeConfirmed)
        {
            SaveSettings();
            CleanupSession();
            return;
        }

        // Never delete the session folder underneath a worker that is still
        // reading or writing it.
        if (Busy)
        {
            // Scanning can be cancelled safely: the worker is stopped, the
            // partial result is discarded, and pages already in the document
            // stay put.
            if (_scanCancel is not null)
            {
                e.Cancel = true;
                var answer = MessageBox.Show(
                    this,
                    "A scan is still running.\n\nCancel the scan and close Just Scan? " +
                    "Pages already in the document will be kept.",
                    "Just Scan",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Question,
                    MessageBoxResult.No);

                if (answer == MessageBoxResult.Yes)
                {
                    e.Cancel = true;
                    _closeWhenIdle = true;
                    CancelScanForClose();
                }
                return;
            }

            // Scanner discovery/capability reads can hang when a device is off
            // or unreachable. They do not touch the session folder, so they are
            // cancelled and the window closes as soon as the cancellation has
            // unwound. A grace period makes sure a wedged driver cannot trap the
            // window either.
            if (_discoveryCancel is not null)
            {
                e.Cancel = true;
                _closeWhenIdle = true;
                CancelDiscoveryForClose();
                SetStatus("Stopping the scanner search and closing…");
                ScheduleForcedClose(TimeSpan.FromSeconds(12));
                return;
            }

            e.Cancel = true;
            SetStatus("Wait for the current work to finish before closing.", error: true);
            MessageBox.Show(
                this,
                "Just Scan is still working. Wait for it to finish, then close the window.",
                "Just Scan",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            return;
        }

        if (_pages.Count > 0 && _dirty)
        {
            var answer = MessageBox.Show(
                this,
                $"You have {_pages.Count} unsaved page{(_pages.Count == 1 ? "" : "s")}.\n\n" +
                "Save them before closing?",
                "Just Scan",
                MessageBoxButton.YesNoCancel,
                MessageBoxImage.Question);

            if (answer == MessageBoxResult.Cancel)
            {
                e.Cancel = true;
                return;
            }

            if (answer == MessageBoxResult.Yes)
            {
                // Saving is asynchronous, so keep the window alive, save, then
                // close it again with the confirmation flag set.
                e.Cancel = true;
                if (await SaveDocumentAsync())
                {
                    _closeConfirmed = true;
                    Close();
                }
                return;
            }
        }

        SaveSettings();
        CleanupSession();
    }

    private void CancelScanForClose()
    {
        var cancel = _scanCancel;
        if (cancel is null || cancel.IsCancellationRequested) return;

        cancel.Cancel();
        SetStatus("Cancelling the scan and closing…");
        UpdateBusyUi();
    }

    private void CancelDiscoveryForClose()
    {
        var cancel = _discoveryCancel;
        if (cancel is null || cancel.IsCancellationRequested) return;

        cancel.Cancel();
        UpdateBusyUi();
    }

    /// <summary>
    /// Closes the window after <paramref name="grace"/> if the user has already
    /// asked to close but a cancelled operation never reported back. This keeps
    /// a slow or offline scanner driver from trapping the window.
    /// </summary>
    private async void ScheduleForcedClose(TimeSpan grace)
    {
        await Task.Delay(grace);
        if (_closed) return;

        // The cancelled operation never unwound. Close anyway instead of
        // leaving the window trapped.
        _closeWhenIdle = false;
        _closeConfirmed = true;
        Close();
    }

    // ──────────────────────────────────────────────────────────────
    //  Scanner discovery
    // ──────────────────────────────────────────────────────────────

    private CancellationTokenSource BeginDiscoveryCancel()
    {
        _discoveryCancel?.Cancel();
        _discoveryCancel?.Dispose();
        var cancel = new CancellationTokenSource();
        _discoveryCancel = cancel;
        return cancel;
    }

    private async Task LoadScannersAsync()
    {
        // Discovery can hang when an offline network scanner is present. It uses
        // the same short-lived worker as scanning, so it can be cancelled safely.
        var cancel = BeginDiscoveryCancel();

        PushBusy();
        SetStatus("Looking for scanners… close the window to stop.");
        try
        {
            var scanners = await ScannerService.FindScannersAsync(cancel.Token);
            cancel.Token.ThrowIfCancellationRequested();

            _suppress = true;
            ScannerCombo.ItemsSource = scanners;
            if (scanners.Count == 0)
            {
                ScannerCombo.SelectedItem = null;
                _caps = null;
                ShowEmptyState(noScanner: true);
                SetStatus("No scanner found. Connect a scanner (USB or network) and press the refresh button.", error: true);
            }
            else
            {
                var pick = scanners.FirstOrDefault(s => s.Id == _settings.DeviceId) ?? scanners[0];
                ScannerCombo.SelectedItem = pick;
                ShowEmptyState(noScanner: false);
            }
            _suppress = false;

            if (scanners.Count > 0 && ScannerCombo.SelectedItem is ScannerInfo selected)
                await LoadCapabilitiesAsync(selected, cancel.Token);
        }
        catch (OperationCanceledException)
        {
            _suppress = false;
            if (_closeWhenIdle || _closeConfirmed) return;
            SetStatus("Scanner search stopped.");
        }
        catch (Exception ex)
        {
            _suppress = false;
            SetStatus("Could not list scanners: " + ScannerService.Describe(ex), error: true);
        }
        finally
        {
            if (ReferenceEquals(_discoveryCancel, cancel))
                _discoveryCancel = null;
            cancel.Dispose();
            _suppress = false;
            PopBusy();
        }
    }

    private async Task LoadCapabilitiesAsync(ScannerInfo info, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        PushBusy();
        SetStatus("Reading scanner capabilities… close the window to stop.");
        try
        {
            _caps = await ScannerService.GetCapabilitiesAsync(info.Id, cancellationToken);
            ApplyCapabilities();
            ShowEmptyState(noScanner: false);

            var caps = CurrentCaps();
            SetStatus(caps is null ? "Ready." : "Ready. " + DescribeCaps(caps));
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _caps = null;
            SetStatus("Could not read the scanner: " + ScannerService.Describe(ex), error: true);
        }
        finally
        {
            PopBusy();
        }
    }

    private async void ScannerCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppress) return;
        if (ScannerCombo.SelectedItem is not ScannerInfo info)
        {
            _caps = null;
            UpdateScannerState();
            return;
        }

        var cancel = BeginDiscoveryCancel();
        try
        {
            await LoadCapabilitiesAsync(info, cancel.Token);
        }
        catch (OperationCanceledException)
        {
            // Closing or switching scanners cancelled the read.
        }
        finally
        {
            if (ReferenceEquals(_discoveryCancel, cancel))
                _discoveryCancel = null;
            cancel.Dispose();
        }
    }

    private void RefreshButton_Click(object sender, RoutedEventArgs e)
    {
        if (Busy) return;

        // Each scan already opens its own short-lived session, so refreshing
        // only has to rediscover the device list.
        _ = LoadScannersAsync();
    }

    private void ThemeButton_Click(object sender, RoutedEventArgs e)
    {
        var dark = !ThemeManager.IsDark;
        ThemeManager.Apply(dark);
        ThemeManager.UseDarkTitleBar(this, dark);

        _settings.Theme = dark ? AppTheme.Dark : AppTheme.Light;
        SaveSettings();
        UpdateThemeButton();
    }

    private void UpdateThemeButton()
    {
        ThemeButton.Content = ThemeManager.IsDark ? "\u2600" : "\u263E";
        ThemeButton.ToolTip = ThemeManager.IsDark
            ? "Switch to light theme"
            : "Switch to dark theme";
    }

    // ──────────────────────────────────────────────────────────────
    //  Settings / capabilities
    // ──────────────────────────────────────────────────────────────

    private void ApplyCapabilities()
    {
        if (_caps is null) return;

        _suppress = true;

        ((ComboBoxItem)SourceCombo.Items[0]).IsEnabled = _caps.Flatbed.Supported;
        ((ComboBoxItem)SourceCombo.Items[1]).IsEnabled = _caps.Feeder.Supported;

        var wanted = _settings.Source;
        if (wanted == ScanSource.Flatbed && !_caps.Flatbed.Supported) wanted = ScanSource.Feeder;
        if (wanted == ScanSource.Feeder && !_caps.Feeder.Supported) wanted = ScanSource.Flatbed;

        SourceCombo.SelectedIndex = wanted == ScanSource.Feeder ? 1 : 0;

        ApplySourceOptions(restoreSaved: true);

        _suppress = false;
    }

    private void ApplySourceOptions(bool restoreSaved)
    {
        var caps = CurrentCaps();
        if (caps is null) return;

        _suppress = true;

        var source = SelectedSource();
        var previousColor = TagOf<ScanColor>(ColorCombo);
        var previousDpi = TagOf<int>(DpiCombo);
        var previousDuplex = DuplexCheck.IsChecked == true;

        // Colour modes the scanner supports for this source.
        var colors = caps.Colors.Count > 0
            ? caps.Colors.ToList()
            : new List<ScanColor> { ScanColor.Color, ScanColor.Grayscale };
        PopulateColorCombo(colors, restoreSaved ? _settings.Color : (previousColor ?? ScanColor.Color));

        // Resolutions inside the range the scanner reports.
        var standards = new[] { 75, 100, 150, 200, 300, 400, 600, 1200, 2400 };
        var values = standards
            .Where(d => d >= caps.MinDpi && d <= caps.MaxDpi)
            .Distinct()
            .ToList();
        if (values.Count == 0)
            values.Add(Math.Clamp(300, caps.MinDpi, caps.MaxDpi));

        var wantedDpi = Math.Clamp(restoreSaved ? _settings.Dpi : (previousDpi ?? 300), caps.MinDpi, caps.MaxDpi);
        PopulateDpiCombo(values, wantedDpi);

        DpiHint.Text = caps.MinDpi == caps.MaxDpi
            ? $"Fixed at {caps.MaxDpi} dpi"
            : $"Supported: {caps.MinDpi}\u2013{caps.MaxDpi} dpi";

        // Duplex only exists on the feeder.
        DuplexCheck.IsEnabled = source == ScanSource.Feeder && caps.Duplex;
        DuplexCheck.IsChecked = DuplexCheck.IsEnabled && (restoreSaved ? _settings.Duplex : previousDuplex);

        _suppress = false;
    }

    private void SourceCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppress || _caps is null) return;

        ApplySourceOptions(restoreSaved: false);

        var caps = CurrentCaps();
        if (caps is { Supported: true })
            SetStatus("Ready. " + DescribeCaps(caps));

        UpdateScannerState();
    }

    // ──────────────────────────────────────────────────────────────
    //  Scanning
    // ──────────────────────────────────────────────────────────────

    private async void ScanButton_Click(object sender, RoutedEventArgs e)
    {
        if (Busy) return;

        if (ScannerCombo.SelectedItem is not ScannerInfo info)
        {
            SetStatus("No scanner selected. Press the refresh button.", error: true);
            return;
        }

        var job = new ScanJob(
            info.Id,
            SelectedSource(),
            DuplexCheck.IsChecked == true,
            TagOf<ScanColor>(ColorCombo) ?? ScanColor.Color,
            TagOf<int>(DpiCombo) ?? 300);

        SaveSettings();

        var cancel = new CancellationTokenSource();
        _scanCancel = cancel;

        PushBusy();
        SetStatus("Scanning… the scanner may take a moment to warm up. Press Cancel scan to stop.");
        try
        {
            _sessionDir ??= CreateSessionDir();
            var scanned = await ScannerService.ScanPagesAsync(job, _sessionDir, cancel.Token);

            foreach (var page in scanned)
                _pages.Add(page);
            _dirty = true;
            ClearSavedPaths();
            _pageIndex = _pages.Count - scanned.Count;
            ShowPage(_pageIndex);

            var total = _pages.Count;
            ResultText.Text = total == 1 ? "1 page · not saved" : $"{total} pages · not saved";
            ResultText.ToolTip = null;

            SetStatus(scanned.Count == 1
                ? "Page added. Place the next sheet and press Scan, or press Save when you are done."
                : $"{scanned.Count} pages added. Press Save when you are done.");
        }
        catch (OperationCanceledException)
        {
            SetStatus("Scan cancelled. Pages already in the document were kept.");
        }
        catch (Exception ex)
        {
            SetStatus(ScannerService.Describe(ex), error: true);
        }
        finally
        {
            if (ReferenceEquals(_scanCancel, cancel)) _scanCancel = null;
            cancel.Dispose();
            PopBusy();
        }
    }

    private void CancelButton_Click(object sender, RoutedEventArgs e)
    {
        var cancel = _scanCancel;
        if (cancel is null || cancel.IsCancellationRequested) return;

        cancel.Cancel();
        SetStatus("Cancelling… waiting for the scanner to stop.");
        UpdateBusyUi();
    }

    private async void SaveButton_Click(object sender, RoutedEventArgs e) => await SaveDocumentAsync();

    /// <summary>
    /// Saves the current document and returns whether it succeeded. Used by
    /// both the Save button and the save-on-close prompt.
    /// </summary>
    private async Task<bool> SaveDocumentAsync()
    {
        if (Busy || _pages.Count == 0) return false;

        var folder = (FolderBox.Text ?? string.Empty).Trim();
        if (folder.Length == 0)
        {
            SetStatus("Choose a folder to save scans.", error: true);
            return false;
        }

        SaveSettings();

        var format = TagOf<ScanFormat>(FormatCombo) ?? ScanFormat.Pdf;
        var pages = _pages.ToList();
        var count = pages.Count;

        PushBusy();
        SetStatus($"Saving {count} page{(count == 1 ? "" : "s")}…");
        try
        {
            // Folder creation and encoding can be slow (network shares, large
            // feeder scans), so keep both off the UI thread.
            var files = await Task.Run(() =>
            {
                Directory.CreateDirectory(folder);
                return ImageConverter.SaveDocument(pages, format, folder);
            });

            _dirty = false;
            _lastFolder = folder;
            OpenFolderButton.IsEnabled = true;

            ResultText.Text = files.Count == 1
                ? Path.GetFileName(files[0])
                : $"{count} pages · {Path.GetFileName(files[0])}";
            ResultText.ToolTip = string.Join(Environment.NewLine, files);

            SetStatus($"Saved {count} page{(count == 1 ? "" : "s")} to {folder}");
            return true;
        }
        catch (Exception ex)
        {
            SetStatus(ScannerService.Describe(ex), error: true);
            return false;
        }
        finally
        {
            PopBusy();
        }
    }

    // ──────────────────────────────────────────────────────────────
    //  Preview
    // ──────────────────────────────────────────────────────────────

    private async void ShowPage(int index)
    {
        // Invalidate any preview that is still loading, including one for a
        // page that is about to disappear from an empty document.
        var token = ++_previewToken;

        if (_pages.Count == 0)
        {
            ShowEmptyState(noScanner: ScannerCombo.SelectedItem is not ScannerInfo);
            PageLabel.Text = string.Empty;
            OpenFileButton.IsEnabled = false;
            UpdateDocumentUi();
            return;
        }

        _pageIndex = Math.Clamp(index, 0, _pages.Count - 1);
        PageLabel.Text = $"Page {_pageIndex + 1} of {_pages.Count}";
        OpenSettingsButton.Visibility = Visibility.Collapsed;
        UpdateDocumentUi();

        var image = await LoadPreviewAsync(_pages[_pageIndex].PreviewPath);
        if (token != _previewToken) return;

        if (image is not null)
        {
            PreviewImage.Source = image;
            PreviewImage.Visibility = Visibility.Visible;
            EmptyState.Visibility = Visibility.Collapsed;
        }
        else
        {
            PreviewImage.Source = null;
            PreviewImage.Visibility = Visibility.Collapsed;
            EmptyState.Visibility = Visibility.Visible;
            EmptyHint.Text = "Preview not available. Use Open to view the file.";
        }
    }

    private void DeletePage_Click(object sender, RoutedEventArgs e)
    {
        if (Busy || _pages.Count == 0) return;

        _suppress = true;
        _pages.RemoveAt(_pageIndex);
        _suppress = false;

        MarkChanged();

        if (_pages.Count == 0) _pageIndex = 0;
        else if (_pageIndex >= _pages.Count) _pageIndex = _pages.Count - 1;

        ShowPage(_pageIndex);

        SetStatus(_pages.Count == 0
            ? "All pages removed. Scan a page to start again."
            : $"Page removed. {_pages.Count} page{(_pages.Count == 1 ? "" : "s")} left.");
    }

    private async void RotateLeft_Click(object sender, RoutedEventArgs e) => await RotatePageAsync(clockwise: false);

    private async void RotateRight_Click(object sender, RoutedEventArgs e) => await RotatePageAsync(clockwise: true);

    private async Task RotatePageAsync(bool clockwise)
    {
        if (Busy || _pages.Count == 0) return;

        var page = _pages[Math.Clamp(_pageIndex, 0, _pages.Count - 1)];

        PushBusy();
        SetStatus(clockwise ? "Rotating page right…" : "Rotating page left…");
        try
        {
            var thumbnail = await Task.Run(() => ImageConverter.RotatePage(page, clockwise));

            page.Thumbnail = thumbnail;
            MarkChanged();
            ShowPage(_pageIndex);
            SetStatus($"Page {_pageIndex + 1} rotated.");
        }
        catch (Exception ex)
        {
            SetStatus("Could not rotate the page: " + ScannerService.Describe(ex), error: true);
        }
        finally
        {
            PopBusy();
        }
    }

    private async void CropPage_Click(object sender, RoutedEventArgs e)
    {
        if (Busy || _pages.Count == 0) return;

        var page = _pages[Math.Clamp(_pageIndex, 0, _pages.Count - 1)];

        // Let the crop window load its own preview so a preview that is still
        // loading for the previous page can never be used with these pixels.
        var dialog = new CropWindow(page, preview: null) { Owner = this };

        if (dialog.ShowDialog() != true) return;

        var rect = dialog.CropRect;
        if (rect.Width <= 0 || rect.Height <= 0) return;

        PushBusy();
        SetStatus("Cropping page…");
        try
        {
            var thumbnail = await Task.Run(() => ImageConverter.CropPage(page, rect));

            page.Thumbnail = thumbnail;
            MarkChanged();
            ShowPage(_pageIndex);
            SetStatus($"Page {_pageIndex + 1} cropped.");
        }
        catch (Exception ex)
        {
            SetStatus("Could not crop the page: " + ScannerService.Describe(ex), error: true);
        }
        finally
        {
            PopBusy();
        }
    }

    private void ClearButton_Click(object sender, RoutedEventArgs e)
    {
        if (Busy || _pages.Count == 0) return;

        var answer = MessageBox.Show(
            this,
            $"Remove all {_pages.Count} page{(_pages.Count == 1 ? "" : "s")} from this document?",
            "Just Scan",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);

        if (answer != MessageBoxResult.Yes) return;

        _suppress = true;
        _pages.Clear();
        _suppress = false;

        _pageIndex = 0;
        _dirty = false;
        ResultText.Text = string.Empty;
        ResultText.ToolTip = null;

        ShowPage(0);
        SetStatus("All pages cleared. Scan a page to start again.");
    }

    private void MoveLeft_Click(object sender, RoutedEventArgs e) => MovePage(-1);

    private void MoveRight_Click(object sender, RoutedEventArgs e) => MovePage(1);

    private void MovePage(int direction)
    {
        if (Busy) return;

        var target = _pageIndex + direction;
        if (target < 0 || target >= _pages.Count) return;

        _suppress = true;
        (_pages[_pageIndex], _pages[target]) = (_pages[target], _pages[_pageIndex]);
        _suppress = false;

        _pageIndex = target;
        MarkChanged();
        ShowPage(_pageIndex);
        SetStatus($"Page moved to position {_pageIndex + 1} of {_pages.Count}.");
    }

    private void MarkChanged()
    {
        _dirty = true;
        ClearSavedPaths();

        if (_pages.Count == 0)
        {
            ResultText.Text = string.Empty;
            ResultText.ToolTip = null;
        }
        else
        {
            ResultText.Text = _pages.Count == 1 ? "1 page · not saved" : $"{_pages.Count} pages · not saved";
            ResultText.ToolTip = null;
        }

        UpdateDocumentUi();
    }

    private void UpdateDocumentUi()
    {
        var count = _pages.Count;

        for (var i = 0; i < count; i++)
            _pages[i].Number = i + 1;

        SaveButton.Content = count switch
        {
            0 => "Save",
            1 => "Save 1 page",
            _ => $"Save {count} pages",
        };
        SaveButton.IsEnabled = !Busy && count > 0;

        DeletePageButton.IsEnabled = !Busy && count > 0;
        RotateLeftButton.IsEnabled = !Busy && count > 0;
        RotateRightButton.IsEnabled = !Busy && count > 0;
        CropButton.IsEnabled = !Busy && count > 0;
        ClearButton.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
        ClearButton.IsEnabled = !Busy && count > 0;
        MoveLeftButton.IsEnabled = !Busy && count > 1 && _pageIndex > 0;
        MoveRightButton.IsEnabled = !Busy && count > 1 && _pageIndex < count - 1;
        PrevPageButton.IsEnabled = !Busy && _pageIndex > 0;
        NextPageButton.IsEnabled = !Busy && count > 0 && _pageIndex < count - 1;

        var current = count > 0 ? _pages[Math.Clamp(_pageIndex, 0, count - 1)] : null;
        OpenFileButton.IsEnabled = !Busy && current?.SavedPath is not null;

        var hasPages = count > 0;
        PageStrip.Visibility = hasPages ? Visibility.Visible : Visibility.Collapsed;

        if (hasPages)
        {
            var index = Math.Clamp(_pageIndex, 0, count - 1);
            if (PageStrip.SelectedIndex != index)
            {
                _suppress = true;
                PageStrip.SelectedIndex = index;
                _suppress = false;
            }

            PageStrip.ScrollIntoView(_pages[index]);
        }
        else if (PageStrip.SelectedIndex != -1)
        {
            _suppress = true;
            PageStrip.SelectedIndex = -1;
            _suppress = false;
        }
    }

    private void PageStrip_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppress) return;

        var index = PageStrip.SelectedIndex;
        if (index < 0 || index >= _pages.Count || index == _pageIndex) return;

        ShowPage(index);
    }

    private static async Task<BitmapImage?> LoadPreviewAsync(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (info.Exists && info.Length > 0)
            {
                // Use a stream rather than a file URI: legal characters such as
                // '#' in the exe or temp path would otherwise be treated as a
                // URI fragment and break the preview.
                using var stream = File.OpenRead(path);
                var bitmap = new BitmapImage();
                bitmap.BeginInit();
                bitmap.CacheOption = BitmapCacheOption.OnLoad;
                bitmap.DecodePixelWidth = 1600;
                bitmap.StreamSource = stream;
                bitmap.EndInit();
                bitmap.Freeze();
                return bitmap;
            }
        }
        catch
        {
            // Not an image (for example a PDF) - fall through to the shell thumbnail.
        }

        try
        {
            var file = await Windows.Storage.StorageFile.GetFileFromPathAsync(path);
            var thumb = await file.GetThumbnailAsync(
                Windows.Storage.FileProperties.ThumbnailMode.DocumentsView,
                1600,
                Windows.Storage.FileProperties.ThumbnailOptions.UseCurrentScale);

            if (thumb is not null)
            {
                using var input = thumb.AsStreamForRead();
                using var buffer = new MemoryStream();
                input.CopyTo(buffer);
                buffer.Position = 0;

                var bitmap = new BitmapImage();
                bitmap.BeginInit();
                bitmap.CacheOption = BitmapCacheOption.OnLoad;
                bitmap.StreamSource = buffer;
                bitmap.EndInit();
                bitmap.Freeze();
                return bitmap;
            }
        }
        catch
        {
            // No thumbnail available.
        }

        return null;
    }

    private void PrevPage_Click(object sender, RoutedEventArgs e) => ShowPage(_pageIndex - 1);

    private void NextPage_Click(object sender, RoutedEventArgs e) => ShowPage(_pageIndex + 1);

    // ──────────────────────────────────────────────────────────────
    //  Buttons
    // ──────────────────────────────────────────────────────────────

    private void BrowseButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var dialog = new OpenFolderDialog
            {
                Title = "Choose where to save scans",
                InitialDirectory = FolderBox.Text,
            };
            if (dialog.ShowDialog(this) == true)
                FolderBox.Text = dialog.FolderName;
        }
        catch { }
    }

    private void OpenFolder_Click(object sender, RoutedEventArgs e)
    {
        // Prefer the folder currently shown in the box; fall back to the one
        // used by the last save.
        var folder = (FolderBox.Text ?? string.Empty).Trim();
        if (folder.Length == 0) folder = _lastFolder;

        if (folder.Length == 0) return;

        try
        {
            if (!Directory.Exists(folder))
            {
                SetStatus("That folder does not exist yet. Save a scan first.", error: true);
                return;
            }

            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{folder}\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            SetStatus("Could not open the folder: " + ex.Message, error: true);
        }
    }

    private void OpenFile_Click(object sender, RoutedEventArgs e)
    {
        if (_pages.Count == 0) return;

        var path = _pages[_pageIndex].SavedPath;
        if (string.IsNullOrEmpty(path)) return;

        try
        {
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            SetStatus("Could not open the file: " + ex.Message, error: true);
        }
    }

    private void OpenScannerSettings_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo("ms-settings:printers") { UseShellExecute = true });
        }
        catch { }
    }

    // ──────────────────────────────────────────────────────────────
    //  Small helpers
    // ──────────────────────────────────────────────────────────────

    private ScanSource SelectedSource() =>
        SourceCombo.SelectedItem is ComboBoxItem { Tag: string tag } && tag == "Feeder"
            ? ScanSource.Feeder
            : ScanSource.Flatbed;

    private string CreateSessionDir()
    {
        // Keep the working pages next to the executable, like the settings.
        // The JustScan-data marker proves the folder belongs to this app, so
        // startup cleanup never touches an unrelated "session" folder.
        if (SessionStore.TryCreate(
                SessionStore.PortableSessionRoot,
                SessionStore.PortableOwnerMarker,
                out var dir,
                out var lockStream))
        {
            _sessionLock = lockStream;
            return dir;
        }

        // Read-only location (Program Files, locked USB stick): use temp.
        if (SessionStore.TryCreate(
                SessionStore.TempSessionRoot,
                ownerMarker: null,
                out dir,
                out lockStream))
        {
            _sessionLock = lockStream;
            return dir;
        }

        throw new ScanException(
            "Could not create a folder for scanned pages. " +
            "Check that Just Scan can write next to its .exe or to your temp folder.");
    }

    private void CleanupSession()
    {
        // Release anything that could still be reading the files.
        PageStrip.ItemsSource = null;
        PreviewImage.Source = null;

        var lockStream = _sessionLock;
        _sessionLock = null;

        if (_sessionDir is not null)
        {
            var sessionDir = _sessionDir;
            _sessionDir = null;
            SessionStore.DeleteSession(sessionDir, lockStream);
        }
        else
        {
            try { lockStream?.Dispose(); } catch { }
        }

        CleanTempScratch();
    }

    private static void CleanTempScratch()
    {
        // Worker hand-off files are deleted as each scan finishes; remove the
        // now-empty folders too, so closing the app leaves no trace in %TEMP%.
        try
        {
            foreach (var folder in new[]
                     {
                         SessionStore.TempWorkRoot,
                         SessionStore.TempJobsRoot,
                         SessionStore.TempSessionRoot,
                     })
            {
                SessionStore.TryRemoveEmptyDirectory(folder);
            }

            SessionStore.TryRemoveEmptyDirectory(SessionStore.TempRoot);
        }
        catch { }
    }

    private void ClearSavedPaths()
    {
        foreach (var page in _pages)
            page.SavedPath = null;
    }

    private SourceCapabilities? CurrentCaps() => _caps is null
        ? null
        : SelectedSource() == ScanSource.Feeder ? _caps.Feeder : _caps.Flatbed;

    private void ShowEmptyState(bool noScanner)
    {
        OpenSettingsButton.Visibility = noScanner ? Visibility.Visible : Visibility.Collapsed;

        // Never cover a document that is already being edited.
        if (_pages.Count > 0) return;

        PreviewImage.Source = null;
        PreviewImage.Visibility = Visibility.Collapsed;
        EmptyState.Visibility = Visibility.Visible;
        EmptyHint.Text = noScanner
            ? "No scanner detected on this PC."
            : "Place a document on the scanner and press Scan.";
    }

    private void SetStatus(string message, bool error = false)
    {
        StatusText.Text = message;
        StatusText.Foreground = error ? (Brush)FindResource("Danger") : (Brush)FindResource("Muted");
    }

    private void UpdateScannerState()
    {
        var info = ScannerCombo.SelectedItem as ScannerInfo;

        if (info is null)
        {
            ScannerBadge.Text = "No scanner";
            StatusDot.Fill = GrayDot;
            ScanButton.IsEnabled = false;
            return;
        }

        ScannerBadge.Text = info.Name;
        var caps = CurrentCaps();
        var ready = caps is { Supported: true };
        StatusDot.Fill = ready ? GreenDot : AmberDot;
        ScanButton.IsEnabled = !Busy && ready;
    }

    private void UpdateBusyUi()
    {
        var busy = Busy;

        ScannerCombo.IsEnabled = !busy;
        RefreshButton.IsEnabled = !busy;
        SourceCombo.IsEnabled = !busy;
        ColorCombo.IsEnabled = !busy;
        DpiCombo.IsEnabled = !busy;
        FormatCombo.IsEnabled = !busy;
        FolderBox.IsEnabled = !busy;
        BrowseButton.IsEnabled = !busy;
        DuplexCheck.IsEnabled = !busy
            && SelectedSource() == ScanSource.Feeder
            && _caps?.Feeder.Duplex == true;
        ScanProgress.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;

        var cancel = _scanCancel;
        var cancelling = cancel?.IsCancellationRequested == true;
        CancelButton.Visibility = cancel is null ? Visibility.Collapsed : Visibility.Visible;
        CancelButton.IsEnabled = cancel is not null && !cancelling;
        CancelButton.Content = cancelling ? "Cancelling…" : "Cancel scan";

        UpdateScannerState();
        UpdateDocumentUi();
    }

    private void PushBusy()
    {
        _busyCount++;
        UpdateBusyUi();
    }

    private void PopBusy()
    {
        if (_busyCount > 0) _busyCount--;
        UpdateBusyUi();

        // If the user asked to close while work was in progress, finish the
        // close once the cancelled operation has unwound. Running the normal
        // close path again keeps the unsaved-pages prompt available.
        if (_closeWhenIdle && !Busy && !_closed)
        {
            _closeWhenIdle = false;
            Close();
        }
    }

    private void SaveSettings()
    {
        try
        {
            // Keep the remembered scanner even if it is currently unplugged.
            if (ScannerCombo.SelectedItem is ScannerInfo selected)
                _settings.DeviceId = selected.Id;
            _settings.Source = SelectedSource();
            _settings.Duplex = DuplexCheck.IsChecked == true;
            _settings.Color = TagOf<ScanColor>(ColorCombo) ?? _settings.Color;
            _settings.Dpi = TagOf<int>(DpiCombo) ?? _settings.Dpi;
            _settings.Format = TagOf<ScanFormat>(FormatCombo) ?? _settings.Format;
            _settings.OutputFolder = FolderBox.Text?.Trim();

            var bounds = WindowState == WindowState.Normal
                ? new Rect(Left, Top, Width, Height)
                : RestoreBounds;

            if (bounds.Width >= MinWidth && bounds.Height >= MinHeight)
            {
                _settings.WindowWidth = bounds.Width;
                _settings.WindowHeight = bounds.Height;
            }

            _settings.WindowMaximized = WindowState == WindowState.Maximized;

            SettingsStore.Save(_settings);
        }
        catch { }
    }

    private void ApplyWindowSize()
    {
        var area = SystemParameters.WorkArea;

        var maxWidth = Math.Max(MinWidth, area.Width - 32);
        var maxHeight = Math.Max(MinHeight, area.Height - 64);

        var width = _settings.WindowWidth > 0 ? _settings.WindowWidth : 1080;
        var height = _settings.WindowHeight > 0 ? _settings.WindowHeight : 800;

        Width = Math.Clamp(width, MinWidth, maxWidth);
        Height = Math.Clamp(height, MinHeight, maxHeight);

        if (_settings.WindowMaximized)
            WindowState = WindowState.Maximized;
    }

    private static T? TagOf<T>(ComboBox combo) where T : struct =>
        combo.SelectedItem is ComboBoxItem { Tag: T value } ? value : null;

    private static void SelectTag<T>(ComboBox combo, T value) where T : struct
    {
        foreach (var item in combo.Items)
        {
            if (item is ComboBoxItem { Tag: T tag } && EqualityComparer<T>.Default.Equals(tag, value))
            {
                combo.SelectedItem = item;
                return;
            }
        }
        if (combo.Items.Count > 0) combo.SelectedIndex = 0;
    }

    private void PopulateColorCombo(IReadOnlyList<ScanColor> colors, ScanColor wanted)
    {
        ColorCombo.Items.Clear();
        foreach (var color in colors)
            ColorCombo.Items.Add(new ComboBoxItem { Content = ColorLabel(color), Tag = color });

        if (!colors.Contains(wanted))
            wanted = colors.Contains(ScanColor.Color) ? ScanColor.Color : colors[0];

        SelectTag(ColorCombo, wanted);
    }

    private void PopulateDpiCombo(IReadOnlyList<int> values, int wanted)
    {
        DpiCombo.Items.Clear();
        foreach (var dpi in values)
            DpiCombo.Items.Add(new ComboBoxItem { Content = $"{dpi} dpi", Tag = dpi });

        var closest = values.Contains(wanted)
            ? wanted
            : values.OrderBy(d => Math.Abs(d - wanted)).First();

        SelectTag(DpiCombo, closest);
    }

    private static string ColorLabel(ScanColor color) => color switch
    {
        ScanColor.Grayscale => "Grayscale",
        ScanColor.Monochrome => "Black & white",
        _ => "Color",
    };

    private static string DescribeCaps(SourceCapabilities caps)
    {
        var range = caps.MinDpi == caps.MaxDpi
            ? $"{caps.MaxDpi} dpi"
            : $"{caps.MinDpi}\u2013{caps.MaxDpi} dpi";
        var duplex = caps.Duplex ? ", duplex" : string.Empty;
        return $"{range}{duplex}.";
    }

    private static Brush Frozen(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }
}
