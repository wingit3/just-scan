using System.Globalization;
using System.IO;
using System.Text;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace JustScan.Services;

/// <summary>
/// Minimal, dependency-free PDF writer: every page is embedded as a
/// JPEG (DCTDecode) image. Enough for scanned documents and keeps the
/// app a single portable executable with no third-party libraries.
/// </summary>
public static class PdfWriter
{
    /// <summary>
    /// Writes a PDF from pages whose resolution is already known
    /// (one image file per page, in the order they should appear).
    /// </summary>
    public static void Write(
        IReadOnlyList<string> imagePaths,
        IReadOnlyList<int> pageDpis,
        string pdfPath)
    {
        if (pageDpis.Count != imagePaths.Count)
            throw new ArgumentException("One DPI value is required for each page.", nameof(pageDpis));

        var pages = BuildPages(imagePaths, pageDpis, fallbackDpi: 300);

        if (pages.Count == 0)
            throw new ScanException("No pages were returned by the scanner.");

        WriteDocument(pdfPath, pages);
    }

    private static List<Page> BuildPages(
        IReadOnlyList<string> imagePaths,
        IReadOnlyList<int> pageDpis,
        int fallbackDpi)
    {
        var pages = new List<Page>();

        for (var index = 0; index < imagePaths.Count; index++)
        {
            using var stream = File.OpenRead(imagePaths[index]);
            var decoder = BitmapDecoder.Create(
                stream,
                BitmapCreateOptions.PreservePixelFormat,
                BitmapCacheOption.OnLoad);

            foreach (var frame in decoder.Frames)
            {
                var jpeg = EncodeJpeg(frame, 90);

                var dpiX = ResolveDpi(frame.DpiX, pageDpis[index]);
                var dpiY = ResolveDpi(frame.DpiY, pageDpis[index]);

                var widthPoints = Math.Clamp(frame.PixelWidth / dpiX * 72.0, 1, 14400);
                var heightPoints = Math.Clamp(frame.PixelHeight / dpiY * 72.0, 1, 14400);

                pages.Add(new Page(jpeg, frame.PixelWidth, frame.PixelHeight, widthPoints, heightPoints));
            }
        }

        return pages;
    }

    // 2400 dpi is a normal setting in the UI, so it must count as sane here
    // too. The upper bound only exists to reject obvious garbage metadata.
    private static bool IsSaneDpi(double dpi) => dpi is > 40 and <= 9600;

    /// <summary>
    /// Works out the DPI to use for the physical page size. Scanned files often
    /// contain no resolution metadata, and WIC then reports 96 dpi for them, so
    /// 96 is treated as "unknown" unless that is what we asked the scanner for.
    /// </summary>
    internal static double ResolveDpi(double reported, int requested)
    {
        var fallback = IsSaneDpi(requested) ? requested : 300;
        if (!IsSaneDpi(reported)) return fallback;

        // 96 dpi is WIC's default when the file carries no DPI information.
        if (Math.Abs(reported - 96) < 0.5 && Math.Abs(fallback - 96) > 0.5)
            return fallback;

        return reported;
    }

    private static byte[] EncodeJpeg(BitmapSource source, int quality)
    {
        // Force 3-channel RGB so the PDF can always declare /DeviceRGB.
        var rgb = source.Format == PixelFormats.Bgr24
            ? source
            : new FormatConvertedBitmap(source, PixelFormats.Bgr24, null, 0);

        var encoder = new JpegBitmapEncoder { QualityLevel = quality };
        encoder.Frames.Add(BitmapFrame.Create(rgb));

        using var buffer = new MemoryStream();
        encoder.Save(buffer);
        return buffer.ToArray();
    }

    private sealed record Page(byte[] Jpeg, int PixelWidth, int PixelHeight, double WidthPoints, double HeightPoints);

    private static void WriteDocument(string path, IReadOnlyList<Page> pages)
    {
        using var stream = File.Create(path);

        void Write(string text)
        {
            var bytes = Encoding.ASCII.GetBytes(text);
            stream.Write(bytes, 0, bytes.Length);
        }

        var offsets = new List<long>();

        void BeginObject(int number)
        {
            offsets.Add(stream.Position);
            Write($"{number} 0 obj\n");
        }

        void EndObject() => Write("endobj\n");

        Write("%PDF-1.4\n");

        var pageCount = pages.Count;
        const int firstPageObject = 3;
        var objectCount = 2 + pageCount * 3;

        BeginObject(1);
        Write("<< /Type /Catalog /Pages 2 0 R >>\n");
        EndObject();

        BeginObject(2);
        var kids = string.Join(" ", Enumerable.Range(0, pageCount).Select(i => $"{firstPageObject + i * 3} 0 R"));
        Write($"<< /Type /Pages /Kids [{kids}] /Count {pageCount} >>\n");
        EndObject();

        for (var i = 0; i < pageCount; i++)
        {
            var page = pages[i];
            var pageObject = firstPageObject + i * 3;
            var contentObject = pageObject + 1;
            var imageObject = pageObject + 2;

            BeginObject(pageObject);
            Write($"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 {Points(page.WidthPoints)} {Points(page.HeightPoints)}] " +
                  $"/Resources << /XObject << /Im0 {imageObject} 0 R >> >> /Contents {contentObject} 0 R >>\n");
            EndObject();

            var content = $"q\n{Points(page.WidthPoints)} 0 0 {Points(page.HeightPoints)} 0 0 cm\n/Im0 Do\nQ\n";

            BeginObject(contentObject);
            Write($"<< /Length {Encoding.ASCII.GetByteCount(content)} >>\nstream\n");
            Write(content);
            Write("endstream\n");
            EndObject();

            BeginObject(imageObject);
            Write($"<< /Type /XObject /Subtype /Image /Width {page.PixelWidth} /Height {page.PixelHeight} " +
                  $"/ColorSpace /DeviceRGB /BitsPerComponent 8 /Filter /DCTDecode /Length {page.Jpeg.Length} >>\nstream\n");
            stream.Write(page.Jpeg, 0, page.Jpeg.Length);
            Write("\nendstream\n");
            EndObject();
        }

        var xrefOffset = stream.Position;
        Write($"xref\n0 {objectCount + 1}\n");
        Write("0000000000 65535 f \n");
        foreach (var offset in offsets)
            Write(offset.ToString("D10", CultureInfo.InvariantCulture) + " 00000 n \n");

        Write($"trailer\n<< /Size {objectCount + 1} /Root 1 0 R >>\nstartxref\n{xrefOffset}\n%%EOF\n");
    }

    // PDF numbers are always written with a dot, never with the user's
    // decimal separator, or the file is invalid on comma-decimal systems.
    private static string Points(double value) => value.ToString("0.##", CultureInfo.InvariantCulture);
}
