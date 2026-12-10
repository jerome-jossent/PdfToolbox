using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Printing;
using Windows.ApplicationModel.DataTransfer;
using Windows.Data.Pdf;
using Windows.Foundation;
using Windows.Graphics.Printing;
using Windows.Storage;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace PdfToolbox;

public sealed partial class MainWindow : Window
{
    private const string AppTitle = "PDF Toolbox";
    private const double PanelWidth = 320;

    // true = la ligne du nom de fichier (en bas) reste toujours visible ; false = visible seulement au survol
    private const bool FileNameBarAlwaysVisible = false;

    private enum FitMode { None, Width, Height }

    private readonly ObservableCollection<PdfFile> _files = new();
    private readonly ObservableCollection<PageItem> _pages = new();
    private readonly IntPtr _hwnd;

    private PdfFile? _current;
    private PdfDocument? _doc;
    private double _zoom = 1.0;
    private bool _updatingSlider;
    private bool _ready;
    private bool _dialogOpen;
    private FitMode _fit = FitMode.Width;          // ajustement à la largeur actif par défaut
    private CancellationTokenSource? _exportCts;
    private bool _barVisible;
    private DispatcherQueueTimer? _hoverTimer;

    // Texte : sélection / copie
    private PdfTextSource? _text;
    private bool _selecting, _selMoved;
    private Point _pressPoint;
    private (int Page, int Word)? _anchor, _focus;
    private int _selMinPage = -1, _selMaxPage = -1;

    // Plein écran / fenêtre agrandie => ajustement à la hauteur
    private bool _wasBig;
    private FitMode _fitBeforeBig = FitMode.Width;

    // Déplacement de la fenêtre au clic molette
    private bool _winDragging;
    private POINT _winDragCursor;
    private Windows.Graphics.PointInt32 _winDragOrigin;

    // Montage PDF
    private readonly ObservableCollection<SourceDoc> _sources = new();
    private readonly ObservableCollection<PagePick> _track = new();
    private List<PagePick>? _dragItems;
    private bool _dragFromTrack;
    private bool _editorActive;
    private ScrollViewer? _trackScroll;

    // Détection de la souris sur la fenêtre (fonctionne aussi pour la zone de titre)
    [StructLayout(LayoutKind.Sequential)] private struct POINT { public int X; public int Y; }
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out POINT p);
    [DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(POINT p);
    [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr hwnd, uint flags);
    private const uint GA_ROOT = 2;

    public MainWindow()
    {
        InitializeComponent();
        _hwnd = WindowNative.GetWindowHandle(this);

        Title = AppTitle;

        // Barre de titre personnalisée : la zone de titre devient notre barre flottante (masquée hors survol)
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(DragArea);
        if (AppWindowTitleBar.IsCustomizationSupported())
            AppWindow.TitleBar.PreferredHeightOption = TitleBarHeightOption.Tall;

        AppWindow.Resize(new Windows.Graphics.SizeInt32(1200, 800));
        try { AppWindow.SetIcon(System.IO.Path.Combine(AppContext.BaseDirectory, "app.ico")); } catch { }

        FileList.ItemsSource = _files;
        PageRepeater.ItemsSource = _pages;
        SourceList.ItemsSource = _sources;
        TrackList.ItemsSource = _track;
        FitWidthBtn.IsChecked = true;
        if (FileNameBarAlwaysVisible) BottomBar.Opacity = 1;

        // Ctrl + molette = zoom (handledEventsToo : le ScrollViewer marque l'évènement comme traité)
        PageScroll.AddHandler(UIElement.PointerWheelChangedEvent,
            new PointerEventHandler(PageScroll_PointerWheel), true);

        // Clic molette (maintenu) = déplacer la fenêtre, comme avec la barre de titre
        RootGrid.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(Root_PointerPressed), true);
        RootGrid.AddHandler(UIElement.PointerMovedEvent, new PointerEventHandler(Root_PointerMoved), true);
        RootGrid.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler(Root_PointerReleased), true);
        RootGrid.AddHandler(UIElement.PointerCaptureLostEvent, new PointerEventHandler(Root_PointerCaptureLost), true);

        // Plein écran / agrandie : ajustement à la hauteur
        AppWindow.Changed += AppWindow_Changed;

        Closed += (_, _) =>
        {
            _text?.Dispose();
            _exportCts?.Cancel();
            _hoverTimer?.Stop();
        };
        _ready = true;
        RenumberTrack();
        UpdateFormatUi();
        UpdateTargetFolder();
    }

    private async void RootGrid_Loaded(object sender, RoutedEventArgs e)
    {
        PdfService.DisplayScale = RootGrid.XamlRoot.RasterizationScale;
        OutDirBox.Text = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures);
        UpdateTargetFolder();

        // Espace réservé aux boutons réduire / agrandir / fermer
        UpdateCaptionInset();
        RootGrid.SizeChanged += (_, _) => UpdateCaptionInset();

        // Barre masquée au départ ; un minuteur la montre / la cache selon la position de la souris
        SetCaptionButtonsVisible(false);
        _hoverTimer = DispatcherQueue.CreateTimer();
        _hoverTimer.Interval = TimeSpan.FromMilliseconds(120);
        _hoverTimer.Tick += (_, _) => ShowTopBar(IsPointerOverWindow());
        _hoverTimer.Start();

        // Ouverture depuis l'Explorateur (double-clic, « Ouvrir avec »…) : les fichiers arrivent en arguments
        var args = Environment.GetCommandLineArgs().Skip(1)
            .Where(a => a.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase) && File.Exists(a))
            .ToList();
        if (args.Count > 0) AddFiles(args);
        await Task.CompletedTask;
    }

    // ───────────── Boîtes de dialogue ─────────────

    private async Task<ContentDialogResult> ShowDialogAsync(string title, string text,
        string? primary = null, string close = "OK")
    {
        while (_dialogOpen) await Task.Delay(100);
        _dialogOpen = true;
        try
        {
            var dialog = new ContentDialog
            {
                XamlRoot = RootGrid.XamlRoot,
                Title = title,
                Content = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap },
                CloseButtonText = close,
                PrimaryButtonText = primary ?? "",
                DefaultButton = primary != null ? ContentDialogButton.Primary : ContentDialogButton.Close
            };
            return await dialog.ShowAsync();
        }
        finally
        {
            _dialogOpen = false;
        }
    }

    // ───────────── Barre d'outils : visible seulement si la souris est sur la fenêtre ─────────────

    private bool IsPointerOverWindow()
    {
        if (!GetCursorPos(out var pt)) return false;
        var hwnd = WindowFromPoint(pt);
        return hwnd != IntPtr.Zero && GetAncestor(hwnd, GA_ROOT) == _hwnd;
    }

    private void UpdateCaptionInset()
    {
        double scale = RootGrid.XamlRoot?.RasterizationScale ?? 1.0;
        double inset = AppWindowTitleBar.IsCustomizationSupported() ? AppWindow.TitleBar.RightInset / scale : 0;
        CaptionInset.Width = new GridLength(Math.Max(inset, 0));
    }

    private void SetCaptionButtonsVisible(bool visible)
    {
        if (!AppWindowTitleBar.IsCustomizationSupported()) return;
        var bar = AppWindow.TitleBar;
        var clear = Colors.Transparent;
        var fg = visible ? Colors.White : Colors.Transparent;
        var hover = visible ? Windows.UI.Color.FromArgb(0x40, 0xFF, 0xFF, 0xFF) : Colors.Transparent;
        var pressed = visible ? Windows.UI.Color.FromArgb(0x70, 0xFF, 0xFF, 0xFF) : Colors.Transparent;

        bar.BackgroundColor = clear;
        bar.InactiveBackgroundColor = clear;
        bar.ButtonBackgroundColor = clear;
        bar.ButtonInactiveBackgroundColor = clear;
        bar.ButtonForegroundColor = fg;
        bar.ButtonInactiveForegroundColor = fg;
        bar.ButtonHoverBackgroundColor = hover;
        bar.ButtonHoverForegroundColor = fg;
        bar.ButtonPressedBackgroundColor = pressed;
        bar.ButtonPressedForegroundColor = fg;
    }

    private void ShowTopBar(bool show)
    {
        if (_barVisible == show) return;
        _barVisible = show;

        TopBar.IsHitTestVisible = show;
        SetCaptionButtonsVisible(show);

        Fade(TopBar, show);
        if (!FileNameBarAlwaysVisible) Fade(BottomBar, show);
    }

    private static void Fade(UIElement target, bool show)
    {
        var anim = new DoubleAnimation
        {
            To = show ? 1 : 0,
            Duration = new Duration(TimeSpan.FromMilliseconds(show ? 120 : 250))
        };
        Storyboard.SetTarget(anim, target);
        Storyboard.SetTargetProperty(anim, "Opacity");
        var sb = new Storyboard();
        sb.Children.Add(anim);
        sb.Begin();
    }

    private void SetDocTitle(string? name)
    {
        Title = name == null ? AppTitle : $"{name} — {AppTitle}";   // barre des tâches
        FileNameText.Text = name ?? "";                                // ligne dédiée en bas de la fenêtre
        UpdateTargetFolder();
    }

    // ───────────── Fenêtre : premier plan, panneau ─────────────

    private void Pin_Click(object sender, RoutedEventArgs e)
    {
        if (AppWindow.Presenter is OverlappedPresenter presenter)
            presenter.IsAlwaysOnTop = PinToggle.IsChecked == true;
    }

    private void PanelToggle_Changed(object sender, RoutedEventArgs e) =>
        SetPanelVisible(PanelToggle.IsChecked == true);

    private void SetPanelVisible(bool visible)
    {
        LeftCol.Width = new GridLength(visible ? PanelWidth : 0);
        LeftPanel.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        if (PanelToggle.IsChecked != visible) PanelToggle.IsChecked = visible;
    }

    // ───────────── Liste de fichiers ─────────────

    private async void AddFiles_Click(object sender, RoutedEventArgs e) => await PickFilesAsync();

    private async void OpenAccel_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        await PickFilesAsync();
    }

    private async Task PickFilesAsync()
    {
        var picker = new FileOpenPicker();
        InitializeWithWindow.Initialize(picker, _hwnd);
        picker.FileTypeFilter.Add(".pdf");
        var files = await picker.PickMultipleFilesAsync();
        if (files != null && files.Count > 0) AddFiles(files.Select(f => f.Path));
    }

    private void Root_DragOver(object sender, DragEventArgs e)
    {
        if (e.DataView.Contains(StandardDataFormats.StorageItems))
            e.AcceptedOperation = DataPackageOperation.Copy;
    }

    private async void Root_Drop(object sender, DragEventArgs e)
    {
        if (!e.DataView.Contains(StandardDataFormats.StorageItems)) return;
        var deferral = e.GetDeferral();
        try
        {
            var items = await e.DataView.GetStorageItemsAsync();
            var paths = items.OfType<StorageFile>()
                .Select(f => f.Path)
                .Where(p => p.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (paths.Count > 0)
            {
                if (_editorActive) await AddSourcesAsync(paths);
                else AddFiles(paths);
            }
        }
        finally
        {
            deferral.Complete();
        }
    }

    private void AddFiles(IEnumerable<string> paths)
    {
        var list = paths.ToList();
        PdfFile? first = null;
        foreach (var p in list)
        {
            var existing = _files.FirstOrDefault(f => string.Equals(f.Path, p, StringComparison.OrdinalIgnoreCase));
            if (existing == null)
            {
                existing = new PdfFile(p);
                _files.Add(existing);
            }
            first ??= existing;
        }
        // Le premier fichier ouvert est toujours affiché (même si le panneau est masqué)
        if (first != null)
        {
            if (FileList.SelectedItem == first) _ = ShowAsync(first);
            else FileList.SelectedItem = first;
        }
        // Plusieurs fichiers : on montre le panneau pour pouvoir naviguer / exporter
        if (list.Count > 1) SetPanelVisible(true);
    }

    private void Remove_Click(object sender, RoutedEventArgs e)
    {
        foreach (var f in FileList.SelectedItems.OfType<PdfFile>().ToList()) _files.Remove(f);
        if (_current != null && !_files.Contains(_current)) CloseViewer();
    }

    private void Clear_Click(object sender, RoutedEventArgs e)
    {
        _files.Clear();
        CloseViewer();
    }

    private async void FileList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (FileList.SelectedItem is PdfFile f && f != _current)
            await ShowAsync(f);
    }

    // ───────────── Visualiseur ─────────────

    private async Task ShowAsync(PdfFile file)
    {
        try
        {
            var doc = await PdfService.OpenAsync(file.Path);
            var text = await Task.Run(() => PdfTextSource.TryOpen(file.Path));   // texte et position des mots
            ClearSelection();
            _current = file;
            _doc = doc;
            _pages.Clear();
            _text?.Dispose();
            _text = text;
            for (uint i = 0; i < doc.PageCount; i++)
                _pages.Add(new PageItem(doc, i, _zoom, _text));
            SetDocTitle(file.Name);
            ApplyFit();
            UpdateVisiblePages();
        }
        catch (Exception ex)
        {
            CloseViewer();
            await ShowDialogAsync("Erreur",
                $"Impossible d'ouvrir « {file.Name} ».\n(PDF protégé par mot de passe ou corrompu ?)\n\n{ex.Message}");
        }
    }

    private void CloseViewer()
    {
        ClearSelection();
        _current = null;
        _doc = null;
        _pages.Clear();
        _text?.Dispose();
        _text = null;
        SetDocTitle(null);
        PageRangeText.Text = "";
    }

    // Les éléments sortis de l'écran libèrent leur image ; ceux qui reviennent la redemandent
    private void PageRepeater_ElementPrepared(ItemsRepeater sender, ItemsRepeaterElementPreparedEventArgs args)
    {
        if (args.Element is FrameworkElement fe && args.Index >= 0 && args.Index < _pages.Count)
        {
            var item = _pages[args.Index];
            fe.Tag = item;
            item.EnsureLoaded();
        }
    }

    private void PageRepeater_ElementClearing(ItemsRepeater sender, ItemsRepeaterElementClearingEventArgs args)
    {
        if (args.Element is FrameworkElement fe && fe.Tag is PageItem item)
        {
            item.Release();
            fe.Tag = null;
        }
    }

    // ───────────── Zoom ─────────────

    // Zoom "technique" : ne modifie pas le mode d'ajustement
    private void SetZoom(double zoom)
    {
        zoom = Math.Clamp(zoom, 0.1, 6.0);
        if (Math.Abs(zoom - _zoom) < 0.0005) return;
        _zoom = zoom;
        _updatingSlider = true;
        ZoomSlider.Value = _zoom;
        _updatingSlider = false;
        ToolTipService.SetToolTip(ZoomSlider, $"{_zoom * 100:0} %");
        foreach (var p in _pages) p.SetZoom(_zoom);
        UpdateVisiblePages();
    }

    // Zoom manuel : désactive l'ajustement automatique
    private void ApplyZoom(double zoom)
    {
        SetFit(FitMode.None);
        SetZoom(zoom);
    }

    private void ZoomSlider_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (!_ready || _updatingSlider) return;
        ApplyZoom(e.NewValue);
    }

    private void Zoom100_Click(object sender, RoutedEventArgs e) => ApplyZoom(1.0);

    private void PageScroll_PointerWheel(object sender, PointerRoutedEventArgs e)
    {
        if (!e.KeyModifiers.HasFlag(Windows.System.VirtualKeyModifiers.Control)) return;
        int delta = e.GetCurrentPoint(PageScroll).Properties.MouseWheelDelta;
        ApplyZoom(delta > 0 ? _zoom * 1.1 : _zoom / 1.1);
        e.Handled = true;
    }

    // ───────────── Ajustement automatique largeur / hauteur ─────────────

    private void FitWidth_Click(object sender, RoutedEventArgs e) =>
        SetFit(FitWidthBtn.IsChecked == true ? FitMode.Width : FitMode.None);

    private void FitHeight_Click(object sender, RoutedEventArgs e) =>
        SetFit(FitHeightBtn.IsChecked == true ? FitMode.Height : FitMode.None);

    private void SetFit(FitMode mode)
    {
        _fit = mode;
        if (!_ready) return;
        FitWidthBtn.IsChecked = mode == FitMode.Width;
        FitHeightBtn.IsChecked = mode == FitMode.Height;
        ApplyFit();
    }

    private void ApplyFit()
    {
        if (_fit == FitMode.None || _pages.Count == 0) return;

        double zoom;
        if (_fit == FitMode.Width)
        {
            double avail = PageScroll.ActualWidth - 1;      // pleine largeur : plus de marges à gauche / droite
            if (avail <= 0) return;
            zoom = avail / _pages.Max(p => p.BaseWidth);
        }
        else
        {
            double avail = PageScroll.ActualHeight - 32;    // marges haut/bas
            if (avail <= 0) return;
            zoom = avail / _pages.Max(p => p.BaseHeight);
        }
        SetZoom(zoom);
    }

    // Le mode d'ajustement suit le redimensionnement de la fenêtre / du panneau
    private void PageScroll_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        ApplyFit();
        UpdateVisiblePages();
    }

    // ───────────── Sélection et copie du texte ─────────────

    // Retourne la page sous le pointeur et la position locale (pixels d'affichage de la page).
    // nearest = true : au-delà des pages ou entre deux pages, on prend la page la plus proche.
    private (int Index, PageItem Item, Point Local)? HitPage(PointerRoutedEventArgs e, bool nearest)
    {
        var p = e.GetCurrentPoint(PageRepeater).Position;
        int found = -1;
        double y = 0;
        for (int i = 0; i < _pages.Count; i++)
        {
            double h = _pages[i].Height;
            if (p.Y < y + h)
            {
                if (p.Y >= y || nearest) found = i;
                break;
            }
            y += h + 16;                                   // espacement entre les pages
            if (i == _pages.Count - 1 && nearest) found = i;
        }
        if (found < 0) return null;

        if (PageRepeater.TryGetElement(found) is not FrameworkElement element) return null;
        return (found, _pages[found], e.GetCurrentPoint(element).Position);
    }

    private static int NearestWord(IReadOnlyList<WordBox> words, double x, double y, double maxDistance)
    {
        int best = -1;
        double bestDistance = double.MaxValue;
        for (int i = 0; i < words.Count; i++)
        {
            var w = words[i];
            double dx = x < w.Left ? w.Left - x : x > w.Right ? x - w.Right : 0;
            double dy = y < w.Top ? w.Top - y : y > w.Bottom ? y - w.Bottom : 0;
            double d = dx * dx + dy * dy;
            if (d < bestDistance) { bestDistance = d; best = i; }
        }
        return bestDistance <= maxDistance * maxDistance ? best : -1;
    }

    private void PageScroll_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (!e.GetCurrentPoint(PageScroll).Properties.IsLeftButtonPressed) return;

        ClearSelection();
        var hit = HitPage(e, nearest: false);
        if (hit == null || hit.Value.Item.Words == null) return;

        var (index, item, local) = hit.Value;
        double k = 72.0 / 96.0 / item.Zoom;                // pixels d'affichage -> points
        int word = NearestWord(item.Words, local.X * k, local.Y * k, 10);
        if (word < 0) return;                              // clic dans le vide : rien à sélectionner

        _anchor = _focus = (index, word);
        _pressPoint = e.GetCurrentPoint(PageScroll).Position;
        _selecting = true;
        _selMoved = false;
        PageScroll.CapturePointer(e.Pointer);
    }

    private void PageScroll_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_selecting) return;

        var pos = e.GetCurrentPoint(PageScroll).Position;
        if (!_selMoved)
        {
            if (Math.Abs(pos.X - _pressPoint.X) < 4 && Math.Abs(pos.Y - _pressPoint.Y) < 4) return;
            _selMoved = true;                              // simple clic : pas de sélection
        }

        var hit = HitPage(e, nearest: true);
        if (hit != null && hit.Value.Item.Words != null)
        {
            var (index, item, local) = hit.Value;
            double k = 72.0 / 96.0 / item.Zoom;
            int word = NearestWord(item.Words, local.X * k, local.Y * k, double.MaxValue);
            if (word >= 0)
            {
                _focus = (index, word);
                ApplySelection();
            }
        }

        // Défilement automatique près des bords
        if (pos.Y < 30)
            PageScroll.ChangeView(null, Math.Max(0, PageScroll.VerticalOffset - 30), null, true);
        else if (pos.Y > PageScroll.ActualHeight - 30)
            PageScroll.ChangeView(null, PageScroll.VerticalOffset + 30, null, true);

        e.Handled = true;
    }

    private void PageScroll_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_selecting) return;
        _selecting = false;
        PageScroll.ReleasePointerCapture(e.Pointer);
        if (!_selMoved) ClearSelection();
    }

    private void PageScroll_PointerCaptureLost(object sender, PointerRoutedEventArgs e) => _selecting = false;

    private ((int Page, int Word) Lo, (int Page, int Word) Hi)? SelectionBounds()
    {
        if (_anchor is not { } a || _focus is not { } f) return null;
        bool aFirst = a.Page < f.Page || (a.Page == f.Page && a.Word <= f.Word);
        return aFirst ? (a, f) : (f, a);
    }

    private void ApplySelection()
    {
        if (SelectionBounds() is not { } sel) return;
        var (lo, hi) = sel;

        int from = _selMinPage < 0 ? lo.Page : Math.Min(_selMinPage, lo.Page);
        int to = _selMaxPage < 0 ? hi.Page : Math.Max(_selMaxPage, hi.Page);
        for (int i = from; i <= to; i++)
        {
            if (i < 0 || i >= _pages.Count) continue;
            if (i < lo.Page || i > hi.Page) _pages[i].ClearSelection();
            else _pages[i].SetSelection(i == lo.Page ? lo.Word : 0, i == hi.Page ? hi.Word : int.MaxValue);
        }
        _selMinPage = lo.Page;
        _selMaxPage = hi.Page;
    }

    private void ClearSelection()
    {
        if (_selMinPage >= 0)
            for (int i = _selMinPage; i <= _selMaxPage && i < _pages.Count; i++) _pages[i].ClearSelection();
        _selMinPage = _selMaxPage = -1;
        _anchor = _focus = null;
        _selecting = false;
    }

    private async void CopyAccel_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        // Dans un champ de texte (dossier de sortie…), Ctrl+C garde son rôle habituel
        if (FocusManager.GetFocusedElement(RootGrid.XamlRoot) is TextBox) return;
        if (SelectionBounds() == null) return;
        args.Handled = true;
        await CopySelectionAsync();
    }

    private async Task CopySelectionAsync()
    {
        if (SelectionBounds() is not { } sel) return;
        var (lo, hi) = sel;

        var sb = new StringBuilder();
        for (int p = lo.Page; p <= hi.Page && p < _pages.Count; p++)
        {
            await _pages[p].EnsureWordsAsync();
            var words = _pages[p].Words;
            if (words == null || words.Count == 0) continue;

            int from = p == lo.Page ? lo.Word : 0;
            int to = Math.Min(p == hi.Page ? hi.Word : words.Count - 1, words.Count - 1);
            WordBox? previous = null;
            for (int i = from; i <= to; i++)
            {
                var w = words[i];
                if (previous != null)
                    sb.Append(Math.Abs(previous.Top - w.Top) < Math.Max(previous.Height, w.Height) * 0.6 ? ' ' : '\n');
                sb.Append(w.Text);
                previous = w;
            }
            if (p < hi.Page) sb.Append("\n\n");
        }

        if (sb.Length == 0) return;
        var data = new DataPackage();
        data.SetText(sb.ToString());
        Clipboard.SetContent(data);
    }

    // ───────────── Plein écran / agrandie => ajustement à la hauteur ─────────────

    private bool IsFullOrMaximized() => AppWindow.Presenter switch
    {
        OverlappedPresenter p => p.State == OverlappedPresenterState.Maximized,
        FullScreenPresenter => true,
        _ => false
    };

    private void AppWindow_Changed(AppWindow sender, AppWindowChangedEventArgs args)
    {
        if (!args.DidPresenterChange && !args.DidSizeChange) return;
        DispatcherQueue.TryEnqueue(() =>
        {
            bool big = IsFullOrMaximized();
            if (big == _wasBig) return;
            _wasBig = big;
            if (big)
            {
                _fitBeforeBig = _fit;
                SetFit(FitMode.Height);
            }
            else if (_fit == FitMode.Height)
            {
                SetFit(_fitBeforeBig);                   // retour au mode précédent en quittant le plein écran
            }
        });
    }

    // F11 : plein écran / fenêtre normale
    private void FullScreenAccel_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        AppWindow.SetPresenter(AppWindow.Presenter.Kind == AppWindowPresenterKind.FullScreen
            ? AppWindowPresenterKind.Overlapped
            : AppWindowPresenterKind.FullScreen);
    }

    // ───────────── Clic molette : déplacer la fenêtre ─────────────

    private void Root_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (!e.GetCurrentPoint(RootGrid).Properties.IsMiddleButtonPressed) return;
        if (IsFullOrMaximized()) return;
        if (!GetCursorPos(out _winDragCursor)) return;

        _winDragOrigin = AppWindow.Position;
        _winDragging = true;
        RootGrid.CapturePointer(e.Pointer);
        e.Handled = true;
    }

    private void Root_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_winDragging || !GetCursorPos(out var cursor)) return;
        AppWindow.Move(new Windows.Graphics.PointInt32(
            _winDragOrigin.X + cursor.X - _winDragCursor.X,
            _winDragOrigin.Y + cursor.Y - _winDragCursor.Y));
    }

    private void Root_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_winDragging || e.GetCurrentPoint(RootGrid).Properties.IsMiddleButtonPressed) return;
        _winDragging = false;
        RootGrid.ReleasePointerCapture(e.Pointer);
    }

    private void Root_PointerCaptureLost(object sender, PointerRoutedEventArgs e) => _winDragging = false;

    // ───────────── Numéros des pages visibles (ex. 23, 22-23, 20-25) ─────────────

    private void PageScroll_ViewChanged(object? sender, ScrollViewerViewChangedEventArgs e) => UpdateVisiblePages();

    private void UpdateVisiblePages()
    {
        if (!_ready) return;
        if (_pages.Count == 0)
        {
            PageRangeText.Text = "";
            return;
        }

        double top = PageScroll.VerticalOffset;
        double bottom = top + PageScroll.ViewportHeight;
        double y = 8;                       // marge haute de la liste de pages
        int first = -1, last = -1;

        for (int i = 0; i < _pages.Count; i++)
        {
            double height = _pages[i].Height;
            double pageTop = y, pageBottom = y + height;
            if (pageTop >= bottom) break;

            // Une page compte comme visible si une part suffisante est à l'écran (évite les « 22-23 » pour 3 pixels)
            double overlap = Math.Min(pageBottom, bottom) - Math.Max(pageTop, top);
            if (overlap >= Math.Min(height * 0.2, 80))
            {
                if (first < 0) first = i;
                last = i;
            }
            y = pageBottom + 16;            // espacement entre les pages
        }

        if (first < 0) return;              // entre deux pages : on garde l'affichage précédent
        PageRangeText.Text = first == last ? $"{first + 1}" : $"{first + 1}-{last + 1}";
    }

    // ───────────── Export du PDF ouvert ─────────────

    private async void BrowseOut_Click(object sender, RoutedEventArgs e)
    {
        var picker = new FolderPicker();
        InitializeWithWindow.Initialize(picker, _hwnd);
        picker.FileTypeFilter.Add("*");
        var folder = await picker.PickSingleFolderAsync();
        if (folder != null) OutDirBox.Text = folder.Path;
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => _exportCts?.Cancel();

    private void OutDirBox_TextChanged(object sender, TextChangedEventArgs e) => UpdateTargetFolder();
    private void SubFolderBox_Changed(object sender, RoutedEventArgs e) => UpdateTargetFolder();
    private void FormatBox_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateFormatUi();

    // Qualité = JPG uniquement ; fond transparent = PNG uniquement
    private void UpdateFormatUi()
    {
        if (!_ready) return;
        bool png = FormatBox.SelectedIndex == 1;
        QualitySlider.IsEnabled = !png;
        TransparentBox.IsEnabled = png;
    }

    /// <summary>Dossier cible : dossier de sortie, + sous-dossier au nom du PDF si la case est cochée.</summary>
    private string GetTargetDir()
    {
        string root = OutDirBox.Text.Trim();
        if (SubFolderBox.IsChecked == true && _current != null)
            return System.IO.Path.Combine(root, System.IO.Path.GetFileNameWithoutExtension(_current.Path));
        return root;
    }

    private void UpdateTargetFolder()
    {
        if (!_ready) return;
        TargetFolderText.Text = string.IsNullOrWhiteSpace(OutDirBox.Text) ? "" : GetTargetDir();
    }

    private async void Export_Click(object sender, RoutedEventArgs e)
    {
        if (_doc == null || _current == null)
        {
            await ShowDialogAsync("Export", "Ouvrez d'abord un PDF.");
            return;
        }
        if (string.IsNullOrWhiteSpace(OutDirBox.Text))
        {
            await ShowDialogAsync("Export", "Choisissez un dossier de sortie.");
            return;
        }

        // Le fichier ouvert au moment du clic (l'utilisateur peut en ouvrir un autre pendant l'export)
        var doc = _doc;
        string baseName = System.IO.Path.GetFileNameWithoutExtension(_current.Path);
        string targetDir = GetTargetDir();

        var format = FormatBox.SelectedIndex == 1 ? PdfService.ImageFormat.Png : PdfService.ImageFormat.Jpg;
        int dpi = int.Parse(DpiBox.SelectedItem?.ToString() ?? "150");
        int quality = (int)QualitySlider.Value;
        bool transparent = format == PdfService.ImageFormat.Png && TransparentBox.IsChecked == true;

        _exportCts = new CancellationTokenSource();
        ExportBtn.IsEnabled = false;
        CancelBtn.IsEnabled = true;
        ExportProgressBar.Value = 0;

        var progress = new Progress<(int Page, int Count)>(p =>
        {
            ExportProgressBar.Value = p.Count == 0 ? 100 : 100.0 * p.Page / p.Count;
            ToolTipService.SetToolTip(ExportProgressBar, $"{Math.Min(p.Page + 1, p.Count)}/{p.Count}");
        });

        int total = 0;
        bool cancelled = false;
        string? error = null;
        try
        {
            total = await PdfService.ExportAsync(doc, baseName, targetDir, format, dpi, quality, transparent,
                progress, _exportCts.Token);
            ExportProgressBar.Value = 100;
        }
        catch (OperationCanceledException)
        {
            cancelled = true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
        }
        finally
        {
            ExportBtn.IsEnabled = true;
            CancelBtn.IsEnabled = false;
            _exportCts = null;
        }

        if (cancelled) return;
        if (error != null)
        {
            await ShowDialogAsync("Export", $"L'export a échoué :\n{error}");
            return;
        }
        if (total == 0) return;

        var answer = await ShowDialogAsync("Export terminé",
            $"{total} image(s) créée(s) dans :\n{targetDir}\n\nOuvrir le dossier ?",
            primary: "Oui", close: "Non");

        if (answer == ContentDialogResult.Primary)
        {
            try
            {
                Process.Start(new ProcessStartInfo { FileName = targetDir, UseShellExecute = true });
            }
            catch (Exception ex)
            {
                await ShowDialogAsync("Erreur", $"Impossible d'ouvrir le dossier :\n{ex.Message}");
            }
        }
    }

    // ───────────── Montage : insérer, déplacer, supprimer, concaténer ─────────────

    private void EditorToggle_Click(object sender, RoutedEventArgs e) => SetEditorVisible(EditorToggle.IsChecked == true);
    private void EditorBack_Click(object sender, RoutedEventArgs e) => SetEditorVisible(false);

    private void SetEditorVisible(bool visible)
    {
        _editorActive = visible;
        EditorView.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        if (EditorToggle.IsChecked != visible) EditorToggle.IsChecked = visible;

        // Première ouverture : le PDF affiché devient la première source, toutes ses pages sont sur la piste
        // (il suffit alors de supprimer les pages à retirer, puis d'enregistrer)
        if (visible && _sources.Count == 0 && _track.Count == 0 && _current != null)
            _ = InitEditorFromCurrentAsync(_current.Path);
    }

    private async Task InitEditorFromCurrentAsync(string path)
    {
        var source = await AddSourceAsync(path);
        if (source == null) return;
        for (int i = 0; i < source.PageCount; i++) _track.Add(new PagePick(source, i));
        RenumberTrack();
        SourceList.SelectedItem = source;
    }

    private async Task<SourceDoc?> AddSourceAsync(string path)
    {
        var existing = _sources.FirstOrDefault(s => string.Equals(s.Path, path, StringComparison.OrdinalIgnoreCase));
        if (existing != null) return existing;
        try
        {
            var doc = await PdfService.OpenAsync(path);
            var source = new SourceDoc(path, doc);
            for (int i = 0; i < source.PageCount; i++) source.Pages.Add(new PagePick(source, i));
            _sources.Add(source);
            return source;
        }
        catch (Exception ex)
        {
            await ShowDialogAsync("Erreur",
                $"Impossible d'ouvrir « {System.IO.Path.GetFileName(path)} ».\n(PDF protégé par mot de passe ou corrompu ?)\n\n{ex.Message}");
            return null;
        }
    }

    private async Task AddSourcesAsync(IEnumerable<string> paths)
    {
        SourceDoc? first = null;
        foreach (var path in paths.ToList())
        {
            var source = await AddSourceAsync(path);
            first ??= source;
        }
        if (first != null) SourceList.SelectedItem = first;
    }

    private async void AddSources_Click(object sender, RoutedEventArgs e)
    {
        var picker = new FileOpenPicker();
        InitializeWithWindow.Initialize(picker, _hwnd);
        picker.FileTypeFilter.Add(".pdf");
        var files = await picker.PickMultipleFilesAsync();
        if (files != null && files.Count > 0) await AddSourcesAsync(files.Select(f => f.Path));
    }

    private void RemoveSource_Click(object sender, RoutedEventArgs e)
    {
        if (SourceList.SelectedItem is not SourceDoc source) return;

        for (int i = _track.Count - 1; i >= 0; i--)
            if (_track[i].Source == source) _track.RemoveAt(i);
        _sources.Remove(source);
        RenumberTrack();

        SourceList.SelectedItem = _sources.FirstOrDefault();
        if (_sources.Count == 0) SourcePagesGrid.ItemsSource = null;
    }

    private void SourceList_SelectionChanged(object sender, SelectionChangedEventArgs e) =>
        SourcePagesGrid.ItemsSource = (SourceList.SelectedItem as SourceDoc)?.Pages;

    // Bouton « ajouter à la piste » (alternative au glisser-déposer)
    private void AddToTrack_Click(object sender, RoutedEventArgs e)
    {
        if (SourceList.SelectedItem is not SourceDoc source) return;

        var picks = SourcePagesGrid.SelectedItems.OfType<PagePick>().OrderBy(p => p.PageIndex).ToList();
        if (picks.Count == 0) picks = source.Pages.ToList();   // rien de sélectionné : tout le PDF

        // Après la dernière page sélectionnée de la piste, sinon à la fin
        int index = _track.Count;
        var selected = TrackList.SelectedItems.OfType<PagePick>().Select(p => _track.IndexOf(p)).Where(i => i >= 0).ToList();
        if (selected.Count > 0) index = selected.Max() + 1;

        InsertIntoTrack(picks, index);
    }

    private void RemoveFromTrack_Click(object sender, RoutedEventArgs e) => RemoveSelectedFromTrack();

    private void Track_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == Windows.System.VirtualKey.Delete)
        {
            RemoveSelectedFromTrack();
            e.Handled = true;
        }
    }

    private void RemoveSelectedFromTrack()
    {
        var selected = TrackList.SelectedItems.OfType<PagePick>().ToList();
        if (selected.Count == 0) return;

        int first = selected.Min(p => _track.IndexOf(p));
        foreach (var p in selected) _track.Remove(p);
        RenumberTrack();
        if (_track.Count > 0) TrackList.SelectedIndex = Math.Min(first, _track.Count - 1);
    }

    private void InsertIntoTrack(IEnumerable<PagePick> picks, int index)
    {
        index = Math.Clamp(index, 0, _track.Count);
        var created = new List<PagePick>();
        foreach (var p in picks)
        {
            var copy = new PagePick(p.Source, p.PageIndex);
            _track.Insert(index++, copy);
            created.Add(copy);
        }
        RenumberTrack();
        SelectInTrack(created);
        if (created.Count > 0) TrackList.ScrollIntoView(created[0]);
    }

    private void MoveInTrack(IEnumerable<PagePick> items, int index)
    {
        var moving = items.Where(i => _track.Contains(i)).OrderBy(i => _track.IndexOf(i)).ToList();
        if (moving.Count == 0) return;

        int shift = moving.Count(m => _track.IndexOf(m) < index);   // les pages déplacées situées avant le point d'insertion
        foreach (var m in moving) _track.Remove(m);
        index = Math.Clamp(index - shift, 0, _track.Count);
        foreach (var m in moving) _track.Insert(index++, m);

        RenumberTrack();
        SelectInTrack(moving);
    }

    private void SelectInTrack(IEnumerable<PagePick> items)
    {
        TrackList.SelectedItems.Clear();
        foreach (var item in items) TrackList.SelectedItems.Add(item);
    }

    private void RenumberTrack()
    {
        for (int i = 0; i < _track.Count; i++) _track[i].Position = i + 1;
        TrackCountText.Text = _track.Count == 0 ? "" : $"{_track.Count} page(s)";
        TrackHint.Visibility = _track.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    // ── Glisser-déposer ──

    private void SourcePages_DragItemsStarting(object sender, DragItemsStartingEventArgs e)
    {
        _dragItems = e.Items.OfType<PagePick>().OrderBy(p => p.PageIndex).ToList();
        _dragFromTrack = false;
        e.Data.SetText("pages");
        e.Data.RequestedOperation = DataPackageOperation.Copy;
    }

    private void Track_DragItemsStarting(object sender, DragItemsStartingEventArgs e)
    {
        _dragItems = e.Items.OfType<PagePick>().OrderBy(p => _track.IndexOf(p)).ToList();
        _dragFromTrack = true;
        e.Data.SetText("pages");
        e.Data.RequestedOperation = DataPackageOperation.Move;
    }

    private void Drag_ItemsCompleted(ListViewBase sender, DragItemsCompletedEventArgs args)
    {
        _dragItems = null;
        HideDropIndicator();
    }

    private void Track_DragOver(object sender, DragEventArgs e)
    {
        if (_dragItems == null) return;
        e.AcceptedOperation = _dragFromTrack ? DataPackageOperation.Move : DataPackageOperation.Copy;
        e.DragUIOverride.IsCaptionVisible = false;
        e.DragUIOverride.IsGlyphVisible = false;

        var pos = e.GetPosition(TrackList);
        var (_, x) = GetInsertPoint(pos);
        TrackDropIndicator.Margin = new Thickness(Math.Max(x - 2, 0), 8, 0, 8);
        TrackDropIndicator.Visibility = Visibility.Visible;
        AutoScrollTrack(pos);
        e.Handled = true;
    }

    private void Track_DragLeave(object sender, DragEventArgs e) => HideDropIndicator();

    private void Track_Drop(object sender, DragEventArgs e)
    {
        if (_dragItems == null) return;
        var (index, _) = GetInsertPoint(e.GetPosition(TrackList));
        HideDropIndicator();

        if (_dragFromTrack) MoveInTrack(_dragItems, index);
        else InsertIntoTrack(_dragItems, index);
        e.Handled = true;
    }

    private void HideDropIndicator() => TrackDropIndicator.Visibility = Visibility.Collapsed;

    /// <summary>Position d'insertion (index dans la piste + abscisse du repère) d'après la position du pointeur.</summary>
    private (int Index, double X) GetInsertPoint(Point pointer)
    {
        int lastRealized = -1;
        double lastRight = 0;
        for (int i = 0; i < _track.Count; i++)
        {
            if (TrackList.ContainerFromIndex(i) is not FrameworkElement container) continue;
            double left = container.TransformToVisual(TrackList).TransformPoint(new Point(0, 0)).X;
            double right = left + container.ActualWidth;
            if (pointer.X < (left + right) / 2) return (i, left);
            lastRealized = i;
            lastRight = right;
        }
        return (lastRealized >= 0 ? lastRealized + 1 : 0, lastRight);
    }

    // Défilement automatique de la piste quand on approche des bords pendant un glisser
    private void AutoScrollTrack(Point pointer)
    {
        _trackScroll ??= FindDescendant<ScrollViewer>(TrackList);
        if (_trackScroll == null) return;

        const double edge = 56;
        if (pointer.X < edge)
            _trackScroll.ChangeView(Math.Max(0, _trackScroll.HorizontalOffset - 40), null, null, true);
        else if (pointer.X > TrackList.ActualWidth - edge)
            _trackScroll.ChangeView(_trackScroll.HorizontalOffset + 40, null, null, true);
    }

    private static T? FindDescendant<T>(DependencyObject root) where T : DependencyObject
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match) return match;
            var found = FindDescendant<T>(child);
            if (found != null) return found;
        }
        return null;
    }

    // ── Enregistrer sous ──

    private async void SaveAs_Click(object sender, RoutedEventArgs e)
    {
        if (_track.Count == 0)
        {
            await ShowDialogAsync("Enregistrer sous", "La piste est vide : ajoutez des pages avant d'enregistrer.");
            return;
        }

        var picker = new FileSavePicker();
        InitializeWithWindow.Initialize(picker, _hwnd);
        picker.FileTypeChoices.Add("PDF", new List<string> { ".pdf" });
        picker.SuggestedFileName = _sources.Count > 0
            ? System.IO.Path.GetFileNameWithoutExtension(_sources[0].Path) + "_modifié"
            : "document";
        var file = await picker.PickSaveFileAsync();
        if (file == null) return;

        // On ne réécrit jamais un PDF source (il est encore ouvert et sert à construire le résultat)
        if (_sources.Any(s => string.Equals(s.Path, file.Path, StringComparison.OrdinalIgnoreCase)))
        {
            await ShowDialogAsync("Enregistrer sous",
                "Ce fichier est l'une des sources du montage : choisissez un autre nom ou un autre dossier.");
            return;
        }

        var pages = _track.Select(t => (t.Source.Path, t.PageIndex)).ToList();
        string target = file.Path;

        BusyOverlay.Visibility = Visibility.Visible;
        try
        {
            await Task.Run(() => PdfMerger.Save(pages, target));
        }
        catch (Exception ex)
        {
            BusyOverlay.Visibility = Visibility.Collapsed;
            await ShowDialogAsync("Enregistrer sous", $"L'enregistrement a échoué :\n{ex.Message}");
            return;
        }
        BusyOverlay.Visibility = Visibility.Collapsed;

        var answer = await ShowDialogAsync("Enregistré",
            $"{pages.Count} page(s) enregistrée(s) dans :\n{target}\n\nOuvrir ce PDF dans la visionneuse ?",
            primary: "Oui", close: "Non");
        if (answer == ContentDialogResult.Primary)
        {
            SetEditorVisible(false);
            AddFiles(new[] { target });
        }
    }

    // ───────────── Impression (interface d'impression Windows, avec aperçu) ─────────────

    private sealed record PrintPageData(BitmapImage Image, double Width, double Height);

    private bool _printRegistered;
    private PrintDocument? _printDoc;
    private IPrintDocumentSource? _printSource;
    private List<PrintPageData> _printData = new();
    private readonly List<UIElement> _printPages = new();
    private string _printTitle = AppTitle;

    private async void Print_Click(object sender, RoutedEventArgs e) => await StartPrintAsync();

    private async void PrintAccel_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        await StartPrintAsync();
    }

    private async Task StartPrintAsync()
    {
        if (_doc == null || _current == null) return;

        try
        {
            if (!PrintManager.IsSupported())
            {
                await ShowDialogAsync("Impression", "L'impression n'est pas prise en charge sur cet appareil.");
                return;
            }

            // 1) Pré-rendu des pages : l'interface d'impression a besoin d'images déjà chargées
            BusyOverlay.Visibility = Visibility.Visible;
            int count = (int)_doc.PageCount;
            double dpi = count <= 20 ? 200 : count <= 60 ? 150 : 100;   // résolution réduite pour les gros documents
            var data = new List<PrintPageData>(count);
            for (uint i = 0; i < count; i++)
            {
                var (pw, ph) = PdfService.GetPageSize(_doc, i);
                var image = await PdfService.RenderBitmapAsync(_doc, i, dpi / 96.0);
                data.Add(new PrintPageData(image, pw, ph));
            }
            _printData = data;
            _printTitle = _current.Name;
            BusyOverlay.Visibility = Visibility.Collapsed;

            // 2) Interface d'impression de Windows (aperçu, imprimante, plage de pages…)
            RegisterPrinting();
            await PrintManagerInterop.ShowPrintUIForWindowAsync(_hwnd);
        }
        catch (Exception ex)
        {
            BusyOverlay.Visibility = Visibility.Collapsed;
            await ShowDialogAsync("Impression", $"L'impression a échoué :\n{ex.Message}");
        }
    }

    private void RegisterPrinting()
    {
        if (!_printRegistered)
        {
            var manager = PrintManagerInterop.GetForWindow(_hwnd);
            manager.PrintTaskRequested += PrintTask_Requested;
            _printRegistered = true;
        }

        if (_printDoc != null)
        {
            _printDoc.Paginate -= PrintDocument_Paginate;
            _printDoc.GetPreviewPage -= PrintDocument_GetPreviewPage;
            _printDoc.AddPages -= PrintDocument_AddPages;
        }

        _printDoc = new PrintDocument();
        _printSource = _printDoc.DocumentSource;
        _printDoc.Paginate += PrintDocument_Paginate;
        _printDoc.GetPreviewPage += PrintDocument_GetPreviewPage;
        _printDoc.AddPages += PrintDocument_AddPages;
    }

    private void PrintTask_Requested(PrintManager sender, PrintTaskRequestedEventArgs args)
    {
        var source = _printSource;
        var task = args.Request.CreatePrintTask(_printTitle, request => request.SetSource(source));

        // Autoriser le choix d'une plage de pages dans l'interface d'impression
        try
        {
            task.Options.PageRangeOptions.AllowAllPages = true;
            task.Options.PageRangeOptions.AllowCustomSetOfPages = true;
        }
        catch { /* option non disponible : on imprime tout */ }

        task.Completed += (_, _) => DispatcherQueue.TryEnqueue(() =>
        {
            _printPages.Clear();
            _printData = new List<PrintPageData>();
        });
    }

    private void PrintDocument_Paginate(object sender, PaginateEventArgs e)
    {
        _printPages.Clear();
        var options = (PrintTaskOptions)e.PrintTaskOptions;
        PrintPageDescription description = options.GetPageDescription(0);

        foreach (var page in _printData)
            _printPages.Add(BuildPrintPage(description, page));

        ((PrintDocument)sender).SetPreviewPageCount(_printPages.Count, PreviewPageCountType.Final);
    }

    private void PrintDocument_GetPreviewPage(object sender, GetPreviewPageEventArgs e)
    {
        var doc = (PrintDocument)sender;
        if (e.PageNumber >= 1 && e.PageNumber <= _printPages.Count)
            doc.SetPreviewPage(e.PageNumber, _printPages[e.PageNumber - 1]);
    }

    private void PrintDocument_AddPages(object sender, AddPagesEventArgs e)
    {
        var doc = (PrintDocument)sender;
        var options = (PrintTaskOptions)e.PrintTaskOptions;
        var ranges = options.CustomPageRanges;

        if (ranges != null && ranges.Count > 0)
        {
            // L'utilisateur a choisi des pages précises
            foreach (var range in ranges)
                for (int n = range.FirstPageNumber; n <= range.LastPageNumber; n++)
                    if (n >= 1 && n <= _printPages.Count)
                        doc.AddPage(_printPages[n - 1]);
        }
        else
        {
            foreach (var page in _printPages) doc.AddPage(page);
        }
        doc.AddPagesComplete();
    }

    /// <summary>Page imprimée : image ajustée à la zone imprimable, centrée, pivotée si elle tient mieux ainsi.</summary>
    private static UIElement BuildPrintPage(PrintPageDescription d, PrintPageData p)
    {
        Rect area = d.ImageableRect;

        double fNormal = Math.Min(area.Width / p.Width, area.Height / p.Height);
        double fRotated = Math.Min(area.Width / p.Height, area.Height / p.Width);
        bool rotate = fRotated > fNormal * 1.01;
        double f = rotate ? fRotated : fNormal;

        var image = new Image
        {
            Source = p.Image,
            Width = p.Width * f,
            Height = p.Height * f,
            Stretch = Stretch.Fill,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            RenderTransformOrigin = new Point(0.5, 0.5)
        };
        if (rotate) image.RenderTransform = new RotateTransform { Angle = 90 };

        var imageable = new Grid
        {
            Width = area.Width,
            Height = area.Height,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(area.X, area.Y, 0, 0)
        };
        imageable.Children.Add(image);

        var page = new Grid { Width = d.PageSize.Width, Height = d.PageSize.Height };
        page.Children.Add(imageable);
        return page;
    }
}
