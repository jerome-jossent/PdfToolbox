using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Data.Pdf;

namespace PdfToolbox;

public class PdfFile
{
    public PdfFile(string path) => Path = path;
    public string Path { get; }
    public string Name => System.IO.Path.GetFileName(Path);
}

/// <summary>Une page affichée dans le visualiseur. L'image n'est rendue que quand la page devient visible.</summary>
public class PageItem : INotifyPropertyChanged
{
    private readonly PdfDocument _doc;
    private readonly uint _index;
    private double _zoom;
    private ImageSource? _image;
    private bool _requested;
    private CancellationTokenSource? _cts;
    private readonly PdfTextSource? _text;
    private Task? _wordsTask;
    private int _selFrom = -1, _selTo = -1;

    public PageItem(PdfDocument doc, uint index, double zoom, PdfTextSource? text = null)
    {
        _doc = doc;
        _index = index;
        _zoom = zoom;
        _text = text;
        (BaseWidth, BaseHeight) = PdfService.GetPageSize(doc, index);
    }

    public double Zoom => _zoom;

    /// <summary>Mots de la page (null tant qu'ils ne sont pas chargés).</summary>
    public IReadOnlyList<WordBox>? Words { get; private set; }

    /// <summary>Surbrillance de la sélection de texte (coordonnées d'affichage).</summary>
    public Geometry? SelectionGeometry { get; private set; }

    public double BaseWidth { get; }
    public double BaseHeight { get; }
    public double Width => BaseWidth * _zoom;
    public double Height => BaseHeight * _zoom;

    public ImageSource? Image
    {
        get
        {
            EnsureLoaded();
            return _image;
        }
    }

    /// <summary>Lance le rendu si la page est (re)devenue visible.</summary>
    public void EnsureLoaded()
    {
        _ = EnsureWordsAsync();   // le texte est préparé en arrière-plan, pour pouvoir sélectionner / copier
        if (_requested) return;
        _requested = true;
        _ = LoadAsync(0);
    }

    /// <summary>Libère l'image d'une page qui n'est plus affichée (économie de mémoire).</summary>
    public void Release()
    {
        _cts?.Cancel();
        _image = null;
        _requested = false;
    }

    public void SetZoom(double zoom)
    {
        _zoom = zoom;
        OnChanged(nameof(Width));
        OnChanged(nameof(Height));
        if (_selFrom >= 0) RebuildSelection();
        if (_requested) _ = LoadAsync(250); // re-rendu net après un court délai (anti-saccades)
    }

    // ── Texte et sélection ──

    public Task EnsureWordsAsync() => _wordsTask ??= LoadWordsAsync();

    private async Task LoadWordsAsync()
    {
        if (_text == null) { Words = Array.Empty<WordBox>(); return; }
        try
        {
            Words = await Task.Run(() => _text.GetWords((int)_index));
        }
        catch
        {
            Words = Array.Empty<WordBox>();
        }
        RebuildSelection();
    }

    /// <summary>Sélectionne les mots de from à to (inclus) ; to peut valoir int.MaxValue pour « jusqu'à la fin ».</summary>
    public void SetSelection(int from, int to)
    {
        _selFrom = from;
        _selTo = to;
        RebuildSelection();
    }

    public void ClearSelection()
    {
        if (_selFrom < 0) return;
        _selFrom = _selTo = -1;
        RebuildSelection();
    }

    private void RebuildSelection()
    {
        Geometry? geometry = null;
        var words = Words;
        if (_selFrom >= 0 && words != null && words.Count > 0)
        {
            double k = 96.0 / 72.0 * _zoom;               // points -> pixels d'affichage
            var group = new GeometryGroup { FillRule = FillRule.Nonzero };
            int end = Math.Min(_selTo, words.Count - 1);

            // Les mots d'une même ligne sont regroupés en un seul rectangle
            double l = 0, t = 0, r = 0, b = 0;
            bool open = false;
            for (int i = Math.Max(_selFrom, 0); i <= end; i++)
            {
                var w = words[i];
                if (open && Math.Abs(w.Top - t) < w.Height * 0.6 && w.Left >= l - 1)
                {
                    l = Math.Min(l, w.Left); t = Math.Min(t, w.Top);
                    r = Math.Max(r, w.Right); b = Math.Max(b, w.Bottom);
                }
                else
                {
                    if (open) group.Children.Add(Box(l, t, r, b, k));
                    l = w.Left; t = w.Top; r = w.Right; b = w.Bottom;
                    open = true;
                }
            }
            if (open) group.Children.Add(Box(l, t, r, b, k));
            geometry = group;
        }
        SelectionGeometry = geometry;
        OnChanged(nameof(SelectionGeometry));
    }

    private static RectangleGeometry Box(double l, double t, double r, double b, double k) =>
        new() { Rect = new Windows.Foundation.Rect(l * k, t * k, (r - l) * k, (b - t) * k) };

    private async Task LoadAsync(int delayMs)
    {
        _cts?.Cancel();
        var cts = _cts = new CancellationTokenSource();
        try
        {
            if (delayMs > 0) await Task.Delay(delayMs, cts.Token);
            var img = await PdfService.RenderBitmapAsync(_doc, _index, _zoom * PdfService.DisplayScale);
            if (cts.IsCancellationRequested) return;
            _image = img;
            OnChanged(nameof(Image));
        }
        catch (OperationCanceledException) { }
        catch { /* page illisible : on laisse le fond blanc */ }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnChanged([CallerMemberName] string? n = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(n));
}

/// <summary>Un PDF source du montage, avec sa couleur et un cache de miniatures.</summary>
public class SourceDoc
{
    public const double ThumbWidthPixels = 200;

    private static readonly Windows.UI.Color[] Palette =
    {
        Windows.UI.Color.FromArgb(255, 0, 120, 212),   // bleu
        Windows.UI.Color.FromArgb(255, 216, 59, 1),    // orange
        Windows.UI.Color.FromArgb(255, 16, 124, 16),   // vert
        Windows.UI.Color.FromArgb(255, 135, 100, 184), // violet
        Windows.UI.Color.FromArgb(255, 0, 130, 138),   // turquoise
        Windows.UI.Color.FromArgb(255, 194, 57, 179),  // magenta
        Windows.UI.Color.FromArgb(255, 142, 86, 46),   // brun
        Windows.UI.Color.FromArgb(255, 86, 124, 115),  // gris-vert
    };
    private static int _nextColor;

    private readonly Dictionary<int, Task<BitmapImage>> _thumbs = new();

    public SourceDoc(string path, PdfDocument doc)
    {
        Path = path;
        Doc = doc;
        Brush = new SolidColorBrush(Palette[_nextColor++ % Palette.Length]);
    }

    public string Path { get; }
    public string Name => System.IO.Path.GetFileName(Path);
    public PdfDocument Doc { get; }
    public int PageCount => (int)Doc.PageCount;
    public SolidColorBrush Brush { get; }

    /// <summary>Pages affichées dans la grille « sources ».</summary>
    public ObservableCollection<PagePick> Pages { get; } = new();

    public Task<BitmapImage> GetThumbAsync(int pageIndex)
    {
        if (!_thumbs.TryGetValue(pageIndex, out var task))
        {
            task = PdfService.RenderThumbnailAsync(Doc, (uint)pageIndex, ThumbWidthPixels);
            _thumbs[pageIndex] = task;
        }
        return task;
    }
}

/// <summary>Référence à une page d'un PDF source : sert à la fois dans la grille des sources et dans la piste.</summary>
public class PagePick : INotifyPropertyChanged
{
    private int _position;
    private ImageSource? _thumb;
    private bool _requested;

    public PagePick(SourceDoc source, int pageIndex)
    {
        Source = source;
        PageIndex = pageIndex;
    }

    public SourceDoc Source { get; }
    public int PageIndex { get; }                 // base 0
    public int Number => PageIndex + 1;
    public SolidColorBrush Brush => Source.Brush;
    public string SourceName => Source.Name;

    /// <summary>Position dans la piste (base 1) ; 0 pour une page de la grille des sources.</summary>
    public int Position
    {
        get => _position;
        set
        {
            if (_position == value) return;
            _position = value;
            OnChanged(nameof(Position));
            OnChanged(nameof(Label));
        }
    }

    public string Label => _position > 0 ? $"{_position} · p.{Number}" : $"p.{Number}";

    public ImageSource? Thumb
    {
        get
        {
            if (!_requested) { _requested = true; _ = LoadThumbAsync(); }
            return _thumb;
        }
    }

    private async Task LoadThumbAsync()
    {
        try
        {
            _thumb = await Source.GetThumbAsync(PageIndex);
            OnChanged(nameof(Thumb));
        }
        catch { /* page illisible : vignette vide */ }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnChanged(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
