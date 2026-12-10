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

    public PageItem(PdfDocument doc, uint index, double zoom)
    {
        _doc = doc;
        _index = index;
        _zoom = zoom;
        (BaseWidth, BaseHeight) = PdfService.GetPageSize(doc, index);
    }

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
        if (_requested) _ = LoadAsync(250); // re-rendu net après un court délai (anti-saccades)
    }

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
