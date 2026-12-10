namespace PdfToolbox;

/// <summary>Mot d'une page, en points (1/72 pouce), origine en haut à gauche de la page telle qu'affichée.</summary>
public sealed record WordBox(string Text, double Left, double Top, double Width, double Height)
{
    public double Right => Left + Width;
    public double Bottom => Top + Height;
}

/// <summary>Accès au texte d'un PDF et à la position de chaque mot (bibliothèque PdfPig).</summary>
public sealed class PdfTextSource : IDisposable
{
    private readonly UglyToad.PdfPig.PdfDocument _doc;
    private readonly object _lock = new();
    private bool _disposed;

    private PdfTextSource(UglyToad.PdfPig.PdfDocument doc) => _doc = doc;

    public static PdfTextSource? TryOpen(string path)
    {
        try { return new PdfTextSource(UglyToad.PdfPig.PdfDocument.Open(path)); }
        catch { return null; }   // PDF protégé ou illisible : pas de sélection de texte
    }

    /// <summary>Mots de la page (index base 0). Peut être appelé depuis un thread d'arrière-plan.</summary>
    public IReadOnlyList<WordBox> GetWords(int pageIndex)
    {
        lock (_lock)
        {
            if (_disposed) return Array.Empty<WordBox>();

            var page = _doc.GetPage(pageIndex + 1);
            var crop = page.CropBox.Bounds;
            double left = (double)crop.Left, top = (double)crop.Top;
            double width = (double)crop.Right - left, height = top - (double)crop.Bottom;
            int rotation = ((page.Rotation.Value % 360) + 360) % 360;

            var list = new List<WordBox>();
            foreach (var word in page.GetWords())
            {
                if (string.IsNullOrWhiteSpace(word.Text)) continue;
                var b = word.BoundingBox;

                // Coins du mot, origine en haut à gauche de la page non pivotée
                (double x1, double y1) = Rotate((double)b.Left - left, top - (double)b.Top, width, height, rotation);
                (double x2, double y2) = Rotate((double)b.Right - left, top - (double)b.Bottom, width, height, rotation);

                list.Add(new WordBox(word.Text,
                    Math.Min(x1, x2), Math.Min(y1, y2), Math.Abs(x2 - x1), Math.Abs(y2 - y1)));
            }
            return list;
        }
    }

    // Rotation de page (/Rotate), dans le sens horaire
    private static (double X, double Y) Rotate(double x, double y, double w, double h, int degrees) => degrees switch
    {
        90 => (h - y, x),
        180 => (w - x, h - y),
        270 => (y, w - x),
        _ => (x, y)
    };

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            _doc.Dispose();
        }
    }
}
