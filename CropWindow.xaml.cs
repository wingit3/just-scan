using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using JustScan.Services;

namespace JustScan;

/// <summary>
/// Modal crop editor. The page is shown fitted to the window with a full-page
/// selection and eight handles. The result is returned as a pixel rectangle for
/// the full resolution page.
/// </summary>
public partial class CropWindow : Window
{
    private const double HandleSize = 12;
    private const double EdgeHandleLength = 18;
    private const double EdgeHandleThickness = 4;
    private const double HitPadding = 4;
    private const double MinSelectionDisplay = 16;

    private readonly ScannedPage _page;
    private readonly Rectangle[] _handles;

    private Point _dragStart;
    private CropHandle _activeHandle = CropHandle.None;
    private Rect _startSelection;
    private Rect _selection = new(0, 0, 1, 1); // Normalised (0..1) within the page.

    public Int32Rect CropRect { get; private set; }

    public CropWindow(ScannedPage page, ImageSource? preview)
    {
        InitializeComponent();

        _page = page;
        PageImage.Source = preview;

        // The crop editor stays dark in either app theme.
        SourceInitialized += (_, _) => ThemeManager.UseDarkTitleBar(this, true);

        _handles =
        [
            TopLeftHandle,
            TopHandle,
            TopRightHandle,
            RightHandle,
            BottomRightHandle,
            BottomHandle,
            BottomLeftHandle,
            LeftHandle,
        ];

        Loaded += (_, _) =>
        {
            EnsurePreview();
            DrawSelection();
            UpdateSelectionUi();
        };

        // Loaded can run before the fitted image has its final size; redraw
        // once the window content has rendered so the initial full-page
        // selection and its handles are visible immediately.
        ContentRendered += (_, _) =>
        {
            DrawSelection();
            UpdateSelectionUi();
        };
    }

    private void EnsurePreview()
    {
        if (PageImage.Source is not null) return;

        try
        {
            PageImage.Source = ImageConverter.LoadPreview(_page.PreviewPath, 2400);
        }
        catch (Exception ex)
        {
            LoadError.Text = "Could not open this page for cropping.\n" + ex.Message;
            LoadError.Visibility = Visibility.Visible;
        }
    }

    private void ImageHost_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (GetContentRect().IsEmpty) return;

        var point = e.GetPosition(ImageHost);
        var handle = HitTestHandle(point);
        if (handle == CropHandle.None) return;

        _dragStart = point;
        _startSelection = _selection;
        _activeHandle = handle;

        ImageHost.Cursor = CursorFor(handle);
        ImageHost.CaptureMouse();
        e.Handled = true;
    }

    private void ImageHost_MouseMove(object sender, MouseEventArgs e)
    {
        var content = GetContentRect();
        if (content.IsEmpty)
        {
            ImageHost.Cursor = Cursors.Arrow;
            return;
        }

        var point = e.GetPosition(ImageHost);

        if (_activeHandle == CropHandle.None)
        {
            ImageHost.Cursor = CursorFor(HitTestHandle(point));
            return;
        }

        if (e.LeftButton != MouseButtonState.Pressed)
        {
            FinishDrag();
            return;
        }

        var deltaX = (point.X - _dragStart.X) / content.Width;
        var deltaY = (point.Y - _dragStart.Y) / content.Height;
        var minWidth = Math.Min(1, MinSelectionDisplay / content.Width);
        var minHeight = Math.Min(1, MinSelectionDisplay / content.Height);

        _selection = _activeHandle == CropHandle.Move
            ? CropGeometry.Move(_startSelection, deltaX, deltaY)
            : CropGeometry.Resize(
                _startSelection,
                _activeHandle,
                deltaX,
                deltaY,
                minWidth,
                minHeight);

        DrawSelection();
        UpdateSelectionUi();
    }

    private void ImageHost_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_activeHandle == CropHandle.None) return;

        FinishDrag();
        e.Handled = true;
    }

    private void ImageHost_MouseLeave(object sender, MouseEventArgs e)
    {
        if (_activeHandle == CropHandle.None)
            ImageHost.Cursor = Cursors.Arrow;
    }

    private void FinishDrag()
    {
        _activeHandle = CropHandle.None;
        if (ImageHost.IsMouseCaptured) ImageHost.ReleaseMouseCapture();

        ImageHost.Cursor = Cursors.Arrow;
        DrawSelection();
        UpdateSelectionUi();
    }

    private void ImageHost_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        DrawSelection();
        UpdateSelectionUi();
    }

    private void ResetButton_Click(object sender, RoutedEventArgs e)
    {
        _activeHandle = CropHandle.None;
        if (ImageHost.IsMouseCaptured) ImageHost.ReleaseMouseCapture();

        _selection = new Rect(0, 0, 1, 1);
        DrawSelection();
        UpdateSelectionUi();
    }

    private void ApplyButton_Click(object sender, RoutedEventArgs e)
    {
        var rect = ComputeCropRect();
        if (rect.Width <= 0 || rect.Height <= 0) return;

        CropRect = rect;
        DialogResult = true;
    }

    private void DrawSelection()
    {
        var display = GetSelectionDisplayRect();
        var content = GetContentRect();
        var visible = !display.IsEmpty && display.Width > 0 && display.Height > 0;

        SelectionRect.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        SelectionShade.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;

        foreach (var handle in _handles)
            handle.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;

        if (!visible || content.IsEmpty)
        {
            SelectionShade.Data = null;
            return;
        }

        Canvas.SetLeft(SelectionRect, display.X);
        Canvas.SetTop(SelectionRect, display.Y);
        SelectionRect.Width = display.Width;
        SelectionRect.Height = display.Height;

        // Dim the page outside the selection. With the initial full-page
        // selection the two rectangles cancel out, so no tint is drawn.
        var shade = new GeometryGroup { FillRule = FillRule.EvenOdd };
        shade.Children.Add(new RectangleGeometry(content));
        shade.Children.Add(new RectangleGeometry(display));
        SelectionShade.Data = shade;

        PositionHandles(display);
    }

    private void PositionHandles(Rect display)
    {
        Place(TopLeftHandle, display.Left - HandleSize / 2, display.Top - HandleSize / 2);
        Place(TopRightHandle, display.Right - HandleSize / 2, display.Top - HandleSize / 2);
        Place(BottomLeftHandle, display.Left - HandleSize / 2, display.Bottom - HandleSize / 2);
        Place(BottomRightHandle, display.Right - HandleSize / 2, display.Bottom - HandleSize / 2);

        var centerX = display.Left + display.Width / 2;
        var centerY = display.Top + display.Height / 2;

        Place(TopHandle,
            centerX - EdgeHandleLength / 2,
            display.Top - EdgeHandleThickness / 2);
        Place(BottomHandle,
            centerX - EdgeHandleLength / 2,
            display.Bottom - EdgeHandleThickness / 2);
        Place(LeftHandle,
            display.Left - EdgeHandleThickness / 2,
            centerY - EdgeHandleLength / 2);
        Place(RightHandle,
            display.Right - EdgeHandleThickness / 2,
            centerY - EdgeHandleLength / 2);
    }

    private static void Place(FrameworkElement handle, double left, double top)
    {
        Canvas.SetLeft(handle, left);
        Canvas.SetTop(handle, top);
    }

    private CropHandle HitTestHandle(Point point)
    {
        var display = GetSelectionDisplayRect();
        if (display.IsEmpty) return CropHandle.None;

        // Corners take priority over edges, which take priority over moving.
        var cornerRadius = HandleSize / 2 + HitPadding;
        if (Near(point, display.TopLeft, cornerRadius)) return CropHandle.TopLeft;
        if (Near(point, display.TopRight, cornerRadius)) return CropHandle.TopRight;
        if (Near(point, display.BottomLeft, cornerRadius)) return CropHandle.BottomLeft;
        if (Near(point, display.BottomRight, cornerRadius)) return CropHandle.BottomRight;

        var centerX = display.Left + display.Width / 2;
        var centerY = display.Top + display.Height / 2;
        var edgeRadiusX = EdgeHandleLength / 2 + HitPadding;
        var edgeRadiusY = EdgeHandleThickness / 2 + HitPadding;

        if (Near(point, new Point(centerX, display.Top), edgeRadiusX, edgeRadiusY))
            return CropHandle.Top;
        if (Near(point, new Point(centerX, display.Bottom), edgeRadiusX, edgeRadiusY))
            return CropHandle.Bottom;
        if (Near(point, new Point(display.Left, centerY), edgeRadiusY, edgeRadiusX))
            return CropHandle.Left;
        if (Near(point, new Point(display.Right, centerY), edgeRadiusY, edgeRadiusX))
            return CropHandle.Right;

        return display.Contains(point) ? CropHandle.Move : CropHandle.None;
    }

    private static bool Near(Point point, Point target, double radius) =>
        Math.Abs(point.X - target.X) <= radius &&
        Math.Abs(point.Y - target.Y) <= radius;

    private static bool Near(Point point, Point target, double radiusX, double radiusY) =>
        Math.Abs(point.X - target.X) <= radiusX &&
        Math.Abs(point.Y - target.Y) <= radiusY;

    private static Cursor CursorFor(CropHandle handle) => handle switch
    {
        CropHandle.TopLeft or CropHandle.BottomRight => Cursors.SizeNWSE,
        CropHandle.TopRight or CropHandle.BottomLeft => Cursors.SizeNESW,
        CropHandle.Top or CropHandle.Bottom => Cursors.SizeNS,
        CropHandle.Left or CropHandle.Right => Cursors.SizeWE,
        CropHandle.Move => Cursors.SizeAll,
        _ => Cursors.Arrow,
    };

    private void UpdateSelectionUi()
    {
        var display = GetSelectionDisplayRect();
        var rect = ComputeCropRect();
        var usable = !display.IsEmpty &&
                     display.Width >= 8 &&
                     display.Height >= 8 &&
                     rect.Width > 0 &&
                     rect.Height > 0;

        ApplyButton.IsEnabled = usable;
        ResetButton.IsEnabled = !IsFullPage(_selection);

        if (!usable)
        {
            SelectionText.Text = "Drag a handle to choose the area to keep.";
            return;
        }

        SelectionText.Text = IsFullPage(_selection)
            ? $"Full page selected ({rect.Width} × {rect.Height} pixels)"
            : $"Crop area: {rect.Width} × {rect.Height} pixels";
    }

    private static bool IsFullPage(Rect selection) =>
        selection.Left <= 0.0001 &&
        selection.Top <= 0.0001 &&
        selection.Right >= 0.9999 &&
        selection.Bottom >= 0.9999;

    private Int32Rect ComputeCropRect()
    {
        var content = GetContentRect();
        var display = GetSelectionDisplayRect();
        if (content.IsEmpty || display.IsEmpty) return Int32Rect.Empty;

        return CropGeometry.Map(
            display.X,
            display.Y,
            display.Width,
            display.Height,
            content.X,
            content.Y,
            content.Width,
            content.Height,
            _page.PixelWidth,
            _page.PixelHeight);
    }

    /// <summary>The part of the host actually covered by the fitted page.</summary>
    private Rect GetContentRect()
    {
        if (PageImage.Source is not ImageSource source) return Rect.Empty;

        var availableWidth = PageImage.ActualWidth;
        var availableHeight = PageImage.ActualHeight;
        var imageWidth = source.Width;
        var imageHeight = source.Height;
        if (availableWidth <= 0 || availableHeight <= 0 ||
            imageWidth <= 0 || imageHeight <= 0)
        {
            return Rect.Empty;
        }

        // Stretch="Uniform" centres the scaled image in the control's bounds.
        var scale = Math.Min(availableWidth / imageWidth, availableHeight / imageHeight);
        var width = imageWidth * scale;
        var height = imageHeight * scale;

        var origin = PageImage.TranslatePoint(
            new Point((availableWidth - width) / 2, (availableHeight - height) / 2),
            ImageHost);

        return new Rect(origin, new Size(width, height));
    }

    private Rect GetSelectionDisplayRect()
    {
        if (_selection.IsEmpty) return Rect.Empty;

        var content = GetContentRect();
        if (content.IsEmpty) return Rect.Empty;

        return new Rect(
            content.X + _selection.X * content.Width,
            content.Y + _selection.Y * content.Height,
            _selection.Width * content.Width,
            _selection.Height * content.Height);
    }
}
