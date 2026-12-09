using System.Windows;
using System.Windows.Documents;
using System.Windows.Media;
using Windows.Data.Pdf;

namespace PdfToolbox;

/// <summary>Pagination pour l'impression : chaque page PDF est rendue à la demande, ajustée à la zone imprimable.</summary>
public class PdfPaginator : DocumentPaginator
{
    private const double PrintDpi = 300;

    private readonly PdfDocument _doc;
    private readonly IReadOnlyList<int> _pages; // index (base 0) des pages à imprimer

    public PdfPaginator(PdfDocument doc, IReadOnlyList<int> pages, Size pageSize)
    {
        _doc = doc;
        _pages = pages;
        PageSize = pageSize;
    }

    public override bool IsPageCountValid => true;
    public override int PageCount => _pages.Count;
    public override Size PageSize { get; set; }
    public override IDocumentPaginatorSource? Source => null;

    public override DocumentPage GetPage(int pageNumber)
    {
        uint index = (uint)_pages[pageNumber];

        double pw, ph;
        using (var page = _doc.GetPage(index)) { pw = page.Size.Width; ph = page.Size.Height; }

        double W = PageSize.Width, H = PageSize.Height;

        // Orientation : on pivote la page de 90° si elle tient mieux ainsi sur le papier
        double fNormal = Math.Min(W / pw, H / ph);
        double fRotated = Math.Min(W / ph, H / pw);
        bool rotate = fRotated > fNormal * 1.01;
        double f = rotate ? fRotated : fNormal;
        double w = pw * f, h = ph * f;

        // Rendu sur un thread du pool pour ne pas bloquer le contexte UI en attendant l'API WinRT
        var bmp = Task.Run(() => PdfService.RenderAsync(_doc, index, f * PrintDpi / 96.0)).GetAwaiter().GetResult();

        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            dc.PushTransform(new TranslateTransform(W / 2, H / 2));
            if (rotate) dc.PushTransform(new RotateTransform(90));
            dc.DrawImage(bmp, new Rect(-w / 2, -h / 2, w, h));
        }

        var area = new Rect(PageSize);
        return new DocumentPage(visual, PageSize, area, area);
    }
}
