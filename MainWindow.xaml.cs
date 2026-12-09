using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using Microsoft.Win32;
using Windows.Data.Pdf;

namespace PdfToolbox;

public partial class MainWindow : Window
{
    private const string AppTitle = "PDF Toolbox";

    private enum FitMode { None, Width, Height }

    private readonly ObservableCollection<PdfFile> _files = new();
    private readonly ObservableCollection<PageItem> _pages = new();
    private PdfFile? _current;
    private PdfDocument? _doc;
    private double _zoom = 1.0;
    private bool _updatingSlider;
    private FitMode _fit = FitMode.None;
    private double _panelWidth = 300;
    private CancellationTokenSource? _exportCts;

    public MainWindow()
    {
        InitializeComponent();
        FileList.ItemsSource = _files;
        PageList.ItemsSource = _pages;

        // Ajustement à la largeur activé par défaut
        _fit = FitMode.Width;
        FitWidthBtn.IsChecked = true;
    }

    private void Window_Loaded(object sender, RoutedEventArgs e)
    {
        PdfService.DisplayScale = VisualTreeHelper.GetDpi(this).DpiScaleX;
        OutDirBox.Text = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures);
        ShowTopBar(IsMouseOver);

        // Ouverture depuis l'Explorateur (double-clic, « Ouvrir avec »…) : les fichiers arrivent en arguments
        var args = Environment.GetCommandLineArgs().Skip(1)
            .Where(a => a.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase) && File.Exists(a))
            .ToList();
        if (args.Count > 0) AddFiles(args);
    }

    // ───────────── Barre d'outils : visible seulement si la souris est sur la fenêtre ─────────────

    private void Window_MouseEnter(object sender, MouseEventArgs e) => ShowTopBar(true);
    private void Window_MouseLeave(object sender, MouseEventArgs e) => ShowTopBar(false);

    private void ShowTopBar(bool show)
    {
        TopBar.IsHitTestVisible = show;
        TopBar.BeginAnimation(OpacityProperty,
            new DoubleAnimation(show ? 1 : 0, TimeSpan.FromMilliseconds(show ? 120 : 250)));
    }

    // ───────────── Panneau de gauche (masqué par défaut) ─────────────

    private void PanelToggle_Changed(object sender, RoutedEventArgs e) =>
        SetPanelVisible(PanelToggle.IsChecked == true);

    private void SetPanelVisible(bool visible)
    {
        if (visible)
        {
            LeftPanel.Visibility = Visibility.Visible;
            Splitter.Visibility = Visibility.Visible;
            LeftCol.MinWidth = 220;
            LeftCol.Width = new GridLength(_panelWidth);
            SplitCol.Width = new GridLength(5);
        }
        else
        {
            if (LeftCol.ActualWidth > 0) _panelWidth = LeftCol.ActualWidth;
            LeftCol.MinWidth = 0;
            LeftCol.Width = new GridLength(0);
            SplitCol.Width = new GridLength(0);
            LeftPanel.Visibility = Visibility.Collapsed;
            Splitter.Visibility = Visibility.Collapsed;
        }
        if (PanelToggle.IsChecked != visible) PanelToggle.IsChecked = visible;
    }

    // ───────────── Gestion de la liste de fichiers ─────────────

    private void AddFiles_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog { Filter = "Fichiers PDF (*.pdf)|*.pdf", Multiselect = true };
        if (dlg.ShowDialog(this) == true) AddFiles(dlg.FileNames);
    }

    private void Window_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is string[] paths)
            AddFiles(paths.Where(p => p.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase)));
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
        if (first != null) FileList.SelectedItem = first;
        // Plusieurs fichiers : on montre le panneau pour pouvoir naviguer / exporter
        if (list.Count > 1) SetPanelVisible(true);
    }

    private void Remove_Click(object sender, RoutedEventArgs e)
    {
        foreach (var f in FileList.SelectedItems.Cast<PdfFile>().ToList()) _files.Remove(f);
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
            _current = file;
            _doc = doc;
            _pages.Clear();
            for (uint i = 0; i < doc.PageCount; i++)
                _pages.Add(new PageItem(doc, i, _zoom));
            Title = $"{file.Name} — {AppTitle}"; // le nom du fichier est dans l'en-tête de la fenêtre
            ApplyFit(); // si un mode d'ajustement est actif, on l'applique au nouveau document
        }
        catch (Exception ex)
        {
            CloseViewer();
            MessageBox.Show(this,
                $"Impossible d'ouvrir « {file.Name} ».\n(PDF protégé par mot de passe ou corrompu ?)\n\n{ex.Message}",
                "Erreur", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void CloseViewer()
    {
        _current = null;
        _doc = null;
        _pages.Clear();
        Title = AppTitle;
    }

    // Zoom "technique" : ne modifie pas le mode d'ajustement
    private void SetZoom(double zoom)
    {
        zoom = Math.Clamp(zoom, 0.1, 6.0);
        if (Math.Abs(zoom - _zoom) < 0.0005) return;
        _zoom = zoom;
        _updatingSlider = true;
        ZoomSlider.Value = _zoom;
        _updatingSlider = false;
        ZoomSlider.ToolTip = $"{_zoom * 100:0} %";
        foreach (var p in _pages) p.SetZoom(_zoom);
    }

    // Zoom manuel : désactive l'ajustement automatique
    private void ApplyZoom(double zoom)
    {
        SetFit(FitMode.None);
        SetZoom(zoom);
    }

    private void ZoomSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!IsLoaded || _updatingSlider) return;
        ApplyZoom(e.NewValue);
    }

    private void ZoomIn_Click(object sender, RoutedEventArgs e) => ApplyZoom(_zoom * 1.2);
    private void ZoomOut_Click(object sender, RoutedEventArgs e) => ApplyZoom(_zoom / 1.2);
    private void Zoom100_Click(object sender, RoutedEventArgs e) => ApplyZoom(1.0);

    // ───────────── Ajustement automatique largeur / hauteur ─────────────

    private void FitWidth_Click(object sender, RoutedEventArgs e) =>
        SetFit(FitWidthBtn.IsChecked == true ? FitMode.Width : FitMode.None);

    private void FitHeight_Click(object sender, RoutedEventArgs e) =>
        SetFit(FitHeightBtn.IsChecked == true ? FitMode.Height : FitMode.None);

    private void SetFit(FitMode mode)
    {
        _fit = mode;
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
            double avail = PageList.ActualWidth - SystemParameters.VerticalScrollBarWidth - 24;
            if (avail <= 0) return;
            zoom = avail / _pages.Max(p => p.BaseWidth);
        }
        else
        {
            double avail = PageList.ActualHeight - 16 - 12; // marges haut/bas des pages
            if (avail <= 0) return;
            zoom = avail / _pages.Max(p => p.BaseHeight);
        }
        SetZoom(zoom);
    }

    // Le mode d'ajustement suit le redimensionnement de la fenêtre / du panneau
    private void PageList_SizeChanged(object sender, SizeChangedEventArgs e) => ApplyFit();

    // Ctrl + molette = zoom
    private void PageList_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (Keyboard.Modifiers != ModifierKeys.Control) return;
        ApplyZoom(e.Delta > 0 ? _zoom * 1.1 : _zoom / 1.1);
        e.Handled = true;
    }

    // ───────────── Impression ─────────────

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.P && Keyboard.Modifiers == ModifierKeys.Control)
        {
            Print_Click(sender, e);
            e.Handled = true;
        }
    }

    private void Print_Click(object sender, RoutedEventArgs e)
    {
        if (_doc == null || _current == null) return;

        int count = (int)_doc.PageCount;
        var dlg = new PrintDialog
        {
            UserPageRangeEnabled = true,
            MinPage = 1,
            MaxPage = (uint)count,
            PageRange = new PageRange(1, count)
        };
        if (dlg.ShowDialog() != true) return;

        int from = 1, to = count;
        if (dlg.PageRangeSelection == PageRangeSelection.UserPages)
        {
            from = Math.Clamp(dlg.PageRange.PageFrom, 1, count);
            to = Math.Clamp(dlg.PageRange.PageTo, from, count);
        }
        var indices = Enumerable.Range(from - 1, to - from + 1).ToList();

        var paginator = new PdfPaginator(_doc, indices, new Size(dlg.PrintableAreaWidth, dlg.PrintableAreaHeight));
        Mouse.OverrideCursor = Cursors.Wait;
        try
        {
            dlg.PrintDocument(paginator, _current.Name);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Échec de l'impression :\n{ex.Message}", "Impression",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            Mouse.OverrideCursor = null;
        }
    }

    // ───────────── Export en masse ─────────────

    private void BrowseOut_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = "Dossier de sortie" };
        if (dlg.ShowDialog(this) == true) OutDirBox.Text = dlg.FolderName;
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => _exportCts?.Cancel();

    private async void Export_Click(object sender, RoutedEventArgs e)
    {
        var targets = FileList.SelectedItems.Count > 0
            ? FileList.SelectedItems.Cast<PdfFile>().ToList()
            : _files.ToList();

        if (targets.Count == 0)
        {
            MessageBox.Show(this, "Ajoutez d'abord des fichiers PDF.", "Export");
            return;
        }
        if (string.IsNullOrWhiteSpace(OutDirBox.Text))
        {
            MessageBox.Show(this, "Choisissez un dossier de sortie.", "Export");
            return;
        }

        int dpi = int.Parse(((ComboBoxItem)DpiBox.SelectedItem).Content.ToString()!);
        int quality = (int)QualitySlider.Value;
        bool subFolders = SubFolderBox.IsChecked == true;
        string outRoot = OutDirBox.Text;

        _exportCts = new CancellationTokenSource();
        ExportBtn.IsEnabled = false;
        CancelBtn.IsEnabled = true;
        Progress.Value = 0;

        var progress = new Progress<PdfService.ExportProgress>(p =>
        {
            double fraction = (p.FileIndex + (p.PageCount == 0 ? 1.0 : (double)p.Page / p.PageCount)) / p.FileCount;
            Progress.Value = fraction * 100;
            Progress.ToolTip = $"{p.FileIndex + 1}/{p.FileCount} : {p.FileName} — {Math.Min(p.Page + 1, p.PageCount)}/{p.PageCount}";
        });

        int total = 0;
        bool cancelled = false;
        var errors = new List<string>();
        var outputDirs = new List<string>(); // dossiers dans lesquels des images ont réellement été écrites
        try
        {
            for (int i = 0; i < targets.Count; i++)
            {
                _exportCts.Token.ThrowIfCancellationRequested();
                var f = targets[i];
                string dir = subFolders
                    ? Path.Combine(outRoot, Path.GetFileNameWithoutExtension(f.Path))
                    : outRoot;
                try
                {
                    int n = await PdfService.ExportToJpgAsync(
                        f.Path, dir, dpi, quality, i, targets.Count, progress, _exportCts.Token);
                    total += n;
                    if (n > 0) outputDirs.Add(dir);
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex) { errors.Add($"{f.Name} : {ex.Message}"); }
            }
            Progress.ToolTip = $"{total} image(s)";
            Progress.Value = 100;
        }
        catch (OperationCanceledException)
        {
            cancelled = true;
            Progress.ToolTip = $"{total} image(s)";
        }
        finally
        {
            ExportBtn.IsEnabled = true;
            CancelBtn.IsEnabled = false;
            _exportCts = null;
        }

        if (cancelled) return;

        string errorText = errors.Count > 0
            ? "\n\nFichiers non exportés :\n" + string.Join("\n", errors)
            : "";

        if (total == 0)
        {
            if (errors.Count > 0)
                MessageBox.Show(this, "Aucune image créée." + errorText, "Export",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var answer = MessageBox.Show(this,
            $"Export terminé : {total} image(s) créée(s).{errorText}\n\nOuvrir le dossier contenant les images ?",
            "Export terminé", MessageBoxButton.YesNo,
            errors.Count > 0 ? MessageBoxImage.Warning : MessageBoxImage.Question);

        if (answer == MessageBoxResult.Yes)
        {
            // Un seul dossier de destination (ex. un seul sous-dossier) => on l'ouvre directement ; sinon le dossier racine
            var distinct = outputDirs.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            string target = distinct.Count == 1 ? distinct[0] : outRoot;
            try
            {
                Process.Start(new ProcessStartInfo { FileName = target, UseShellExecute = true });
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, $"Impossible d'ouvrir le dossier :\n{ex.Message}", "Erreur");
            }
        }
    }
}
