using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows.Media.Imaging;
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
    private double _zoom = 1.0;
    private BitmapSource? _image;
    private bool _requested;
    private CancellationTokenSource? _cts;

    public PageItem(PdfDocument doc, uint index, double zoom)
    {
        _doc = doc;
        _index = index;
        _zoom = zoom;
        using var page = doc.GetPage(index);
        BaseWidth = page.Size.Width;
        BaseHeight = page.Size.Height;
    }

    public double BaseWidth { get; }
    public double BaseHeight { get; }
    public int Number => (int)_index + 1;
    public double Width => BaseWidth * _zoom;
    public double Height => BaseHeight * _zoom;

    // Le binding n'appelle ce getter que pour les pages réellement affichées (virtualisation)
    public BitmapSource? Image
    {
        get
        {
            if (!_requested) { _requested = true; _ = LoadAsync(0); }
            return _image;
        }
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
            var img = await PdfService.RenderAsync(_doc, _index, _zoom * PdfService.DisplayScale);
            if (cts.IsCancellationRequested) return;
            _image = img;
            OnChanged(nameof(Image));
        }
        catch (OperationCanceledException) { }
        catch { /* page illisible : on laisse le placeholder blanc */ }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnChanged([CallerMemberName] string? n = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(n));
}
