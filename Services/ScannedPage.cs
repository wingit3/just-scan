using System.ComponentModel;
using System.Windows.Media;

namespace JustScan.Services;

/// <summary>
/// One page in the document being built. Scanned pages are normalised to
/// individual PNG files in a temporary session folder, which makes removing
/// and reordering them cheap and lets a multi-page feeder scan be edited
/// page by page.
/// </summary>
public sealed class ScannedPage : INotifyPropertyChanged
{
    private int _number;

    public required string SourcePath { get; init; }

    public required string PreviewPath { get; init; }

    /// <summary>Small JPEG used by the page strip.</summary>
    public required string ThumbnailPath { get; init; }

    private ImageSource? _thumbnail;

    /// <summary>
    /// Decoded once, on a background thread, and frozen so the UI can bind to
    /// it without holding the JPEG file open. Replaced after a rotation.
    /// </summary>
    public ImageSource? Thumbnail
    {
        get => _thumbnail;
        set
        {
            if (ReferenceEquals(_thumbnail, value)) return;

            _thumbnail = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Thumbnail)));
        }
    }

    public required int Dpi { get; init; }

    /// <summary>Current pixel size of <see cref="SourcePath"/>. Updated by rotation and cropping.</summary>
    public int PixelWidth { get; set; }

    public int PixelHeight { get; set; }

    /// <summary>1-based position in the document; kept up to date by the UI.</summary>
    public int Number
    {
        get => _number;
        set
        {
            if (_number == value) return;

            _number = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Number)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Label)));
        }
    }

    public string Label => $"Page {Number}";

    /// <summary>Set after the page has been written to an output file.</summary>
    public string? SavedPath { get; set; }

    public event PropertyChangedEventHandler? PropertyChanged;
}
