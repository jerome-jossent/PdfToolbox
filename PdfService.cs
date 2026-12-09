using System.IO;
using System.Windows.Media.Imaging;
using Windows.Data.Pdf;
using Windows.Storage;
using Windows.Storage.Streams;

namespace PdfToolbox;

public static class PdfService
{
    // Facteur d'échelle de l'écran (150 % => 1.5) pour un affichage net
    public static double DisplayScale { get; set; } = 1.0;

    // Windows.Data.Pdf n'aime pas les rendus concurrents : on sérialise
    private static readonly SemaphoreSlim _renderLock = new(1, 1);

    private const double MaxPixels = 9000; // garde-fou sur la taille d'une image

    public static async Task<PdfDocument> OpenAsync(string path)
    {
        var file = await StorageFile.GetFileFromPathAsync(Path.GetFullPath(path));
        return await PdfDocument.LoadFromFileAsync(file);
    }

    /// <param name="scale">1.0 = 96 dpi (taille "native" WPF), 2.0 = 192 dpi, etc.</param>
    public static async Task<BitmapSource> RenderAsync(PdfDocument doc, uint pageIndex, double scale)
    {
        await _renderLock.WaitAsync();
        try
        {
            using var page = doc.GetPage(pageIndex);

            double max = Math.Max(page.Size.Width, page.Size.Height);
            if (max * scale > MaxPixels) scale = MaxPixels / max;

            var options = new PdfPageRenderOptions
            {
                DestinationWidth = (uint)Math.Max(1, Math.Round(page.Size.Width * scale)),
                DestinationHeight = (uint)Math.Max(1, Math.Round(page.Size.Height * scale)),
                // Fond blanc : sinon transparent => noir une fois enregistré en JPG
                BackgroundColor = Windows.UI.Color.FromArgb(255, 255, 255, 255)
            };

            using var ms = new InMemoryRandomAccessStream();
            await page.RenderToStreamAsync(ms, options);
            ms.Seek(0);

            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.StreamSource = ms.AsStreamForRead();
            bmp.EndInit();
            bmp.Freeze(); // utilisable depuis n'importe quel thread
            return bmp;
        }
        finally
        {
            _renderLock.Release();
        }
    }

    public record ExportProgress(int FileIndex, int FileCount, int Page, int PageCount, string FileName);

    /// <summary>Exporte chaque page du PDF en JPG. Retourne le nombre d'images écrites.</summary>
    public static async Task<int> ExportToJpgAsync(
        string pdfPath, string outputDir, int dpi, int quality,
        int fileIndex, int fileCount,
        IProgress<ExportProgress>? progress, CancellationToken ct)
    {
        var doc = await OpenAsync(pdfPath);
        string name = Path.GetFileNameWithoutExtension(pdfPath);
        Directory.CreateDirectory(outputDir);

        int count = (int)doc.PageCount;
        int digits = Math.Max(3, count.ToString().Length);
        int written = 0;

        for (uint i = 0; i < doc.PageCount; i++)
        {
            ct.ThrowIfCancellationRequested();
            progress?.Report(new ExportProgress(fileIndex, fileCount, (int)i, count, name));

            var bmp = await RenderAsync(doc, i, dpi / 96.0);
            string target = Path.Combine(outputDir, $"{name}_p{(i + 1).ToString().PadLeft(digits, '0')}.jpg");

            await Task.Run(() =>
            {
                var encoder = new JpegBitmapEncoder { QualityLevel = quality };
                encoder.Frames.Add(BitmapFrame.Create(bmp));
                using var fs = File.Create(target);
                encoder.Save(fs);
            }, ct);
            written++;
        }

        progress?.Report(new ExportProgress(fileIndex, fileCount, count, count, name));
        return written;
    }
}
