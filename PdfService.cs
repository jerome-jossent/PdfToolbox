using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Data.Pdf;
using Windows.Graphics.Imaging;
using Windows.Storage;
using Windows.Storage.Streams;

namespace PdfToolbox;

public static class PdfService
{
    // Facteur d'échelle de l'écran (150 % => 1.5) pour un affichage net
    public static double DisplayScale { get; set; } = 1.0;

    // Windows.Data.Pdf n'aime pas les rendus concurrents : on les sérialise
    private static readonly SemaphoreSlim _renderLock = new(1, 1);

    private const double MaxPixels = 9000; // garde-fou sur la taille d'une image

    public static async Task<PdfDocument> OpenAsync(string path)
    {
        var file = await StorageFile.GetFileFromPathAsync(Path.GetFullPath(path));
        return await PdfDocument.LoadFromFileAsync(file);
    }

    /// <summary>Taille native d'une page en DIP (1/96 pouce).</summary>
    public static (double Width, double Height) GetPageSize(PdfDocument doc, uint index)
    {
        using var page = doc.GetPage(index);
        return (page.Size.Width, page.Size.Height);
    }

    /// <param name="scale">1.0 = 96 dpi (taille native), 2.0 = 192 dpi, etc.</param>
    public static async Task<InMemoryRandomAccessStream> RenderToStreamAsync(
        PdfDocument doc, uint index, double scale, bool transparentBackground = false)
    {
        await _renderLock.WaitAsync();
        try
        {
            using var page = doc.GetPage(index);

            double max = Math.Max(page.Size.Width, page.Size.Height);
            if (max * scale > MaxPixels) scale = MaxPixels / max;

            var options = new PdfPageRenderOptions
            {
                DestinationWidth = (uint)Math.Max(1, Math.Round(page.Size.Width * scale)),
                DestinationHeight = (uint)Math.Max(1, Math.Round(page.Size.Height * scale)),
                // Fond blanc par défaut (sinon transparent => noir en JPG) ; transparent possible pour le PNG
                BackgroundColor = transparentBackground
                    ? Windows.UI.Color.FromArgb(0, 255, 255, 255)
                    : Windows.UI.Color.FromArgb(255, 255, 255, 255)
            };

            var stream = new InMemoryRandomAccessStream();
            await page.RenderToStreamAsync(stream, options);
            stream.Seek(0);
            return stream;
        }
        finally
        {
            _renderLock.Release();
        }
    }

    /// <summary>Rend une page en BitmapImage. À appeler depuis le thread d'interface.</summary>
    public static async Task<BitmapImage> RenderBitmapAsync(PdfDocument doc, uint index, double scale)
    {
        using var stream = await RenderToStreamAsync(doc, index, scale);
        var bmp = new BitmapImage();
        await bmp.SetSourceAsync(stream);
        return bmp;
    }

    /// <summary>Miniature d'une page (largeur en pixels). À appeler depuis le thread d'interface.</summary>
    public static async Task<BitmapImage> RenderThumbnailAsync(PdfDocument doc, uint index, double targetWidthPixels)
    {
        var (w, _) = GetPageSize(doc, index);
        return await RenderBitmapAsync(doc, index, targetWidthPixels / w);
    }

    public enum ImageFormat { Jpg, Png }

    /// <summary>Exporte chaque page du PDF en image (une page = une image). Retourne le nombre d'images écrites.</summary>
    public static async Task<int> ExportAsync(
        PdfDocument doc, string baseName, string outputDir,
        ImageFormat format, int dpi, int quality, bool transparent,
        IProgress<(int Page, int Count)>? progress, CancellationToken ct)
    {
        Directory.CreateDirectory(outputDir);

        int count = (int)doc.PageCount;
        int digits = Math.Max(3, count.ToString().Length);
        string extension = format == ImageFormat.Png ? "png" : "jpg";
        int written = 0;

        for (uint i = 0; i < doc.PageCount; i++)
        {
            ct.ThrowIfCancellationRequested();
            progress?.Report(((int)i, count));

            string target = Path.Combine(outputDir, $"{baseName}_p{(i + 1).ToString().PadLeft(digits, '0')}.{extension}");

            using var rendered = await RenderToStreamAsync(doc, i, dpi / 96.0,
                transparentBackground: format == ImageFormat.Png && transparent);

            if (format == ImageFormat.Png)
            {
                // Le rendu est déjà un PNG (avec canal alpha si le fond est transparent) : on l'enregistre tel quel
                using var source = rendered.AsStreamForRead();
                using var file = new FileStream(target, FileMode.Create, FileAccess.Write);
                await source.CopyToAsync(file, ct);
            }
            else
            {
                var decoder = await BitmapDecoder.CreateAsync(rendered);
                using var software = await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore);

                // Qualité JPEG réglable (0.0 – 1.0)
                var props = new BitmapPropertySet
                {
                    { "ImageQuality", new BitmapTypedValue(quality / 100.0f, Windows.Foundation.PropertyType.Single) }
                };

                using var file = new FileStream(target, FileMode.Create, FileAccess.ReadWrite);
                var output = file.AsRandomAccessStream();
                var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.JpegEncoderId, output, props);
                encoder.SetSoftwareBitmap(software);
                await encoder.FlushAsync();
            }
            written++;
        }

        progress?.Report((count, count));
        return written;
    }
}
