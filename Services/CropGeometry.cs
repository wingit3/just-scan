using System.Windows;

namespace JustScan.Services;

/// <summary>The part of the crop selection being dragged.</summary>
public enum CropHandle
{
    None,
    Move,
    TopLeft,
    Top,
    TopRight,
    Right,
    BottomRight,
    Bottom,
    BottomLeft,
    Left,
}

/// <summary>
/// Maps a rectangle dragged on the displayed preview to pixels on the full
/// resolution page, and keeps a dragged selection inside the page. Kept
/// separate from the crop window so the clamping and rounding rules can be
/// tested without showing UI.
/// </summary>
public static class CropGeometry
{
    /// <summary>
    /// Moves a normalised selection without changing its size. The result stays
    /// inside the page, so the selection can never be dragged off the scan.
    /// </summary>
    public static Rect Move(Rect start, double deltaX, double deltaY)
    {
        var width = Math.Clamp(start.Width, 0, 1);
        var height = Math.Clamp(start.Height, 0, 1);
        var left = Math.Clamp(start.Left + deltaX, 0, 1 - width);
        var top = Math.Clamp(start.Top + deltaY, 0, 1 - height);
        return new Rect(left, top, width, height);
    }

    /// <summary>
    /// Resizes a normalised selection by dragging one of its handles. The
    /// opposite edge stays put and the selection cannot become smaller than
    /// <paramref name="minWidth"/> or <paramref name="minHeight"/>.
    /// </summary>
    public static Rect Resize(
        Rect start,
        CropHandle handle,
        double deltaX,
        double deltaY,
        double minWidth,
        double minHeight)
    {
        if (handle is CropHandle.None or CropHandle.Move) return start;

        minWidth = Math.Clamp(minWidth, 0, 1);
        minHeight = Math.Clamp(minHeight, 0, 1);

        var left = start.Left;
        var top = start.Top;
        var right = start.Right;
        var bottom = start.Bottom;

        switch (handle)
        {
            case CropHandle.TopLeft:
                left = Math.Clamp(start.Left + deltaX, 0, right - minWidth);
                top = Math.Clamp(start.Top + deltaY, 0, bottom - minHeight);
                break;
            case CropHandle.Top:
                top = Math.Clamp(start.Top + deltaY, 0, bottom - minHeight);
                break;
            case CropHandle.TopRight:
                right = Math.Clamp(start.Right + deltaX, left + minWidth, 1);
                top = Math.Clamp(start.Top + deltaY, 0, bottom - minHeight);
                break;
            case CropHandle.Right:
                right = Math.Clamp(start.Right + deltaX, left + minWidth, 1);
                break;
            case CropHandle.BottomRight:
                right = Math.Clamp(start.Right + deltaX, left + minWidth, 1);
                bottom = Math.Clamp(start.Bottom + deltaY, top + minHeight, 1);
                break;
            case CropHandle.Bottom:
                bottom = Math.Clamp(start.Bottom + deltaY, top + minHeight, 1);
                break;
            case CropHandle.BottomLeft:
                left = Math.Clamp(start.Left + deltaX, 0, right - minWidth);
                bottom = Math.Clamp(start.Bottom + deltaY, top + minHeight, 1);
                break;
            case CropHandle.Left:
                left = Math.Clamp(start.Left + deltaX, 0, right - minWidth);
                break;
        }

        return new Rect(left, top, Math.Max(0, right - left), Math.Max(0, bottom - top));
    }

    /// <summary>
    /// Returns the pixel rectangle covered by a selection. The selection is
    /// clipped to the displayed page first, so dragging beyond the image edge
    /// cannot produce an invalid crop.
    /// </summary>
    public static Int32Rect Map(
        double selectionX,
        double selectionY,
        double selectionWidth,
        double selectionHeight,
        double imageX,
        double imageY,
        double imageWidth,
        double imageHeight,
        int pixelWidth,
        int pixelHeight)
    {
        if (pixelWidth <= 0 || pixelHeight <= 0) return Int32Rect.Empty;
        if (imageWidth <= 0 || imageHeight <= 0) return Int32Rect.Empty;

        var left = Math.Max(selectionX, imageX);
        var top = Math.Max(selectionY, imageY);
        var right = Math.Min(selectionX + selectionWidth, imageX + imageWidth);
        var bottom = Math.Min(selectionY + selectionHeight, imageY + imageHeight);
        if (right <= left || bottom <= top) return Int32Rect.Empty;

        // Floor the top-left and ceil the bottom-right, so the crop includes
        // every partially touched pixel.
        var x0 = (int)Math.Floor((left - imageX) / imageWidth * pixelWidth);
        var y0 = (int)Math.Floor((top - imageY) / imageHeight * pixelHeight);
        var x1 = (int)Math.Ceiling((right - imageX) / imageWidth * pixelWidth);
        var y1 = (int)Math.Ceiling((bottom - imageY) / imageHeight * pixelHeight);

        x0 = Math.Clamp(x0, 0, pixelWidth - 1);
        y0 = Math.Clamp(y0, 0, pixelHeight - 1);
        x1 = Math.Clamp(x1, x0 + 1, pixelWidth);
        y1 = Math.Clamp(y1, y0 + 1, pixelHeight);

        return new Int32Rect(x0, y0, x1 - x0, y1 - y0);
    }
}
