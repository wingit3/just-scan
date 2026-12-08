using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace JustScan.Services;

/// <summary>
/// Turns the raw pages produced by the scanner into editable session pages
/// (one PNG per page) and writes the current document in the requested
/// output format.
/// </summary>
public static class ImageConverter
{
    private const string TempSuffix = ".tmp";
    private const int ThumbnailSize = 240;

    /// <summary>
    /// Normalises everything a single scan returned into one PNG per page in
    /// the session folder. Multi-frame files (usually feeder TIFFs) become
    /// separate pages, so each one can be removed or moved independently.
    /// </summary>
    public static List<ScannedPage> ImportPages(
        IReadOnlyList<string> sourceFiles,
        string sessionDir,
        int fallbackDpi,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var importDir = Path.Combine(sessionDir, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(importDir);

        var pages = new List<ScannedPage>();

        try
        {
            foreach (var file in sourceFiles)
            {
                cancellationToken.ThrowIfCancellationRequested();

                using var stream = File.OpenRead(file);
                var decoder = BitmapDecoder.Create(
                    stream,
                    BitmapCreateOptions.PreservePixelFormat,
                    BitmapCacheOption.OnLoad);

                foreach (var frame in decoder.Frames)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    var dpi = (int)Math.Round(PdfWriter.ResolveDpi(frame.DpiX, fallbackDpi));
                    if (dpi <= 0) dpi = fallbackDpi;

                    var pagePath = Path.Combine(importDir, $"page-{pages.Count + 1:000}.png");
                    var thumbPath = Path.Combine(importDir, $"thumb-{pages.Count + 1:000}.jpg");
                    SavePng(frame, pagePath);
                    SaveThumbnail(frame, thumbPath, ThumbnailSize);

                    pages.Add(new ScannedPage
                    {
                        SourcePath = pagePath,
                        PreviewPath = pagePath,
                        ThumbnailPath = thumbPath,
                        Thumbnail = LoadThumbnail(thumbPath),
                        Dpi = dpi,
                        PixelWidth = frame.PixelWidth,
                        PixelHeight = frame.PixelHeight,
                    });
                }
            }
        }
        catch (FileFormatException)
        {
            TryDeleteDirectory(importDir);
            throw new ScanException(
                "The scanner returned a file format Just Scan cannot read. " +
                "Try JPEG or PNG output, or update the scanner driver.");
        }
        catch (NotSupportedException)
        {
            TryDeleteDirectory(importDir);
            throw new ScanException(
                "The scanner returned an unsupported image format. Try JPEG or PNG output.");
        }
        catch
        {
            TryDeleteDirectory(importDir);
            throw;
        }

        if (pages.Count == 0)
        {
            TryDeleteDirectory(importDir);
            throw new ScanException("The scanner did not return any pages.");
        }

        return pages;
    }

    /// <summary>
    /// Writes the current document — in list order — to the chosen folder.
    /// PDF becomes a single file; image formats become one numbered file per
    /// page. Each file is written under a temporary name and moved into place,
    /// so a failure cannot leave a half-written document behind.
    /// </summary>
    public static List<string> SaveDocument(
        IReadOnlyList<ScannedPage> pages,
        ScanFormat format,
        string outputFolder)
    {
        if (pages.Count == 0)
            throw new ScanException("There are no pages to save. Scan at least one page first.");

        Directory.CreateDirectory(outputFolder);

        var baseName = "Scan_" + DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss", CultureInfo.InvariantCulture);
        var created = new List<string>();

        try
        {
            if (format == ScanFormat.Pdf)
            {
                var pdfPath = UniquePath(outputFolder, baseName + ".pdf");
                var tempPath = TempPathFor(pdfPath);

                try
                {
                    PdfWriter.Write(
                        pages.Select(p => p.SourcePath).ToList(),
                        pages.Select(p => p.Dpi).ToList(),
                        tempPath);

                    File.Move(tempPath, pdfPath);
                }
                catch
                {
                    TryDelete(tempPath);
                    throw;
                }

                created.Add(pdfPath);
                foreach (var page in pages)
                    page.SavedPath = pdfPath;

                return new List<string> { pdfPath };
            }

            var extension = format switch
            {
                ScanFormat.Jpeg => ".jpg",
                ScanFormat.Tiff => ".tif",
                _ => ".png",
            };

            var outputs = new List<string>(pages.Count);
            for (var i = 0; i < pages.Count; i++)
            {
                var destination = ImagePath(outputFolder, baseName, extension, pages.Count, i + 1);
                var tempPath = TempPathFor(destination);

                try
                {
                    if (format == ScanFormat.Png)
                    {
                        // The session already holds lossless PNG pages.
                        File.Copy(pages[i].SourcePath, tempPath, overwrite: false);
                    }
                    else
                    {
                        using var stream = File.OpenRead(pages[i].SourcePath);
                        var frame = BitmapDecoder.Create(
                            stream,
                            BitmapCreateOptions.PreservePixelFormat,
                            BitmapCacheOption.OnLoad).Frames[0];
                        SaveFrame(frame, tempPath, format);
                    }

                    File.Move(tempPath, destination);
                }
                catch
                {
                    TryDelete(tempPath);
                    throw;
                }

                created.Add(destination);
                outputs.Add(destination);
            }

            for (var i = 0; i < pages.Count; i++)
                pages[i].SavedPath = outputs[i];

            return outputs;
        }
        catch (FileFormatException)
        {
            RollBack(created);
            throw new ScanException(
                "One of the scanned pages could not be read. Try scanning it again.");
        }
        catch (NotSupportedException)
        {
            RollBack(created);
            throw new ScanException(
                "One of the scanned pages uses an unsupported image format. Try JPEG or PNG output.");
        }
        catch
        {
            RollBack(created);
            throw;
        }
    }

    /// <summary>
    /// Rotates a session page in place (90 degrees per call) and rebuilds its
    /// thumbnail. PNG is lossless, so repeatedly rotating causes no quality
    /// loss.
    /// </summary>
    public static ImageSource RotatePage(ScannedPage page, bool clockwise)
    {
        BitmapSource source;
        using (var stream = File.OpenRead(page.SourcePath))
        {
            var decoder = BitmapDecoder.Create(
                stream,
                BitmapCreateOptions.PreservePixelFormat,
                BitmapCacheOption.OnLoad);
            source = decoder.Frames[0];
        }

        var rotated = new TransformedBitmap(source, new RotateTransform(clockwise ? 90 : -90));
        rotated.Freeze();

        ReplacePng(rotated, page.SourcePath);
        page.PixelWidth = rotated.PixelWidth;
        page.PixelHeight = rotated.PixelHeight;
        ReplaceThumbnail(rotated, page.ThumbnailPath, ThumbnailSize);
        return LoadThumbnail(page.ThumbnailPath);
    }

    /// <summary>
    /// Keeps only <paramref name="cropRect"/> of a session page and rebuilds
    /// its thumbnail. The page DPI does not change, so its physical size on
    /// paper shrinks with the crop.
    /// </summary>
    public static ImageSource CropPage(ScannedPage page, Int32Rect cropRect)
    {
        BitmapSource source;
        using (var stream = File.OpenRead(page.SourcePath))
        {
            var decoder = BitmapDecoder.Create(
                stream,
                BitmapCreateOptions.PreservePixelFormat,
                BitmapCacheOption.OnLoad);
            source = decoder.Frames[0];
        }

        var rect = ClampCrop(cropRect, source.PixelWidth, source.PixelHeight);
        var cropped = new CroppedBitmap(source, rect);
        cropped.Freeze();

        ReplacePng(cropped, page.SourcePath);
        page.PixelWidth = cropped.PixelWidth;
        page.PixelHeight = cropped.PixelHeight;
        ReplaceThumbnail(cropped, page.ThumbnailPath, ThumbnailSize);
        return LoadThumbnail(page.ThumbnailPath);
    }

    private static Int32Rect ClampCrop(Int32Rect crop, int width, int height)
    {
        if (crop.Width <= 0 || crop.Height <= 0)
            throw new ScanException("The crop area is empty. Drag over the part of the page you want to keep.");

        var left = Math.Max(0, crop.X);
        var top = Math.Max(0, crop.Y);
        var right = Math.Min(width, crop.X + crop.Width);
        var bottom = Math.Min(height, crop.Y + crop.Height);

        if (right <= left || bottom <= top)
            throw new ScanException("The crop area is outside the page. Drag over the page and try again.");

        return new Int32Rect(left, top, right - left, bottom - top);
    }

    /// <summary>Loads a page for display at a reduced size. The returned image
    /// is frozen and holds no file handle.</summary>
    public static BitmapSource LoadPreview(string path, int maxDimension)
    {
        using var stream = File.OpenRead(path);
        var bitmap = new BitmapImage();
        bitmap.BeginInit();
        bitmap.CacheOption = BitmapCacheOption.OnLoad;
        bitmap.DecodePixelWidth = maxDimension;
        bitmap.StreamSource = stream;
        bitmap.EndInit();
        bitmap.Freeze();
        return bitmap;
    }

    private static void SavePng(BitmapSource source, string path)
    {
        // Keep efficient pixel formats (1-bit, grayscale, indexed) as they are;
        // only convert the odd ones the PNG encoder cannot store directly.
        BitmapSource image = source;
        if (source.Format != PixelFormats.Bgr24 &&
            source.Format != PixelFormats.Bgra32 &&
            source.Format != PixelFormats.Gray8 &&
            source.Format != PixelFormats.Indexed1 &&
            source.Format != PixelFormats.Indexed8)
        {
            image = new FormatConvertedBitmap(source, PixelFormats.Bgr24, null, 0);
        }

        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(image));
        using var output = File.Create(path);
        encoder.Save(output);
    }

    private static void SaveThumbnail(BitmapSource source, string path, int maxDimension)
    {
        var scale = Math.Min(1.0, (double)maxDimension / Math.Max(source.PixelWidth, source.PixelHeight));
        BitmapSource thumbnail = scale < 1.0
            ? new TransformedBitmap(source, new ScaleTransform(scale, scale))
            : source;

        // JPEG cannot store indexed/1-bit frames, and scanning in black &
        // white is a common choice, so normalise before encoding.
        if (thumbnail.Format != PixelFormats.Bgr24 &&
            thumbnail.Format != PixelFormats.Bgra32 &&
            thumbnail.Format != PixelFormats.Gray8)
        {
            thumbnail = new FormatConvertedBitmap(thumbnail, PixelFormats.Bgr24, null, 0);
        }

        var encoder = new JpegBitmapEncoder { QualityLevel = 85 };
        encoder.Frames.Add(BitmapFrame.Create(thumbnail));
        using var stream = File.Create(path);
        encoder.Save(stream);
    }

    private static void ReplacePng(BitmapSource source, string path) =>
        ReplaceFile(path, temp => SavePng(source, temp));

    private static void ReplaceThumbnail(BitmapSource source, string path, int maxDimension) =>
        ReplaceFile(path, temp => SaveThumbnail(source, temp, maxDimension));

    private static void ReplaceFile(string path, Action<string> writeTemp)
    {
        var temp = TempPathFor(path);
        try
        {
            writeTemp(temp);
            File.Move(temp, path, overwrite: true);
        }
        catch
        {
            TryDelete(temp);
            throw;
        }
    }

    private static BitmapImage LoadThumbnail(string path)
    {
        // OnLoad reads the file into memory and closes it, so the session
        // folder can be deleted even while the thumbnails are still on screen.
        // A stream also avoids file-URI problems when the path contains '#'.
        using var stream = File.OpenRead(path);
        var bitmap = new BitmapImage();
        bitmap.BeginInit();
        bitmap.CacheOption = BitmapCacheOption.OnLoad;
        bitmap.DecodePixelWidth = ThumbnailSize;
        bitmap.StreamSource = stream;
        bitmap.EndInit();
        bitmap.Freeze();
        return bitmap;
    }

    private static string ImagePath(string folder, string baseName, string extension, int totalPages, int pageNumber)
    {
        var fileName = totalPages > 1
            ? $"{baseName}-{pageNumber:00}{extension}"
            : baseName + extension;
        return UniquePath(folder, fileName);
    }

    private static void SaveFrame(BitmapFrame frame, string destination, ScanFormat format)
    {
        BitmapEncoder encoder = format switch
        {
            ScanFormat.Jpeg => new JpegBitmapEncoder { QualityLevel = 92 },
            ScanFormat.Tiff => new TiffBitmapEncoder { Compression = TiffCompressOption.Zip },
            _ => new PngBitmapEncoder(),
        };

        // Normalise odd pixel formats (indexed, 1-bit) so every format can store them.
        BitmapSource source = frame;
        if (frame.Format != PixelFormats.Bgr24 && frame.Format != PixelFormats.Bgra32 &&
            frame.Format != PixelFormats.Gray8)
        {
            source = new FormatConvertedBitmap(frame, PixelFormats.Bgr24, null, 0);
        }

        encoder.Frames.Add(BitmapFrame.Create(source));
        using var output = File.Create(destination);
        encoder.Save(output);
    }

    public static string UniquePath(string folder, string fileName)
    {
        var path = Path.Combine(folder, fileName);
        if (!File.Exists(path)) return path;

        var name = Path.GetFileNameWithoutExtension(fileName);
        var extension = Path.GetExtension(fileName);
        for (var i = 2; ; i++)
        {
            path = Path.Combine(folder, $"{name} ({i}){extension}");
            if (!File.Exists(path)) return path;
        }
    }

    /// <summary>
    /// A temporary sibling of the destination. The unique name lets two running
    /// copies save to the same folder without overwriting each other's
    /// in-progress file.
    /// </summary>
    private static string TempPathFor(string destination) =>
        destination + "." + Guid.NewGuid().ToString("N") + TempSuffix;

    private static void RollBack(List<string> created)
    {
        foreach (var file in created)
            TryDelete(file);
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch { }
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, true);
        }
        catch { }
    }
}
