using PdfSharp.Pdf;
using PdfSharp.Pdf.IO;

namespace PdfToolbox;

/// <summary>Assemble des pages de plusieurs PDF dans un nouveau fichier (bibliothèque PDFsharp).</summary>
public static class PdfMerger
{
    /// <param name="pages">Pages dans l'ordre final : chemin du PDF source + index de page (base 0).</param>
    public static void Save(IReadOnlyList<(string Path, int PageIndex)> pages, string outputPath)
    {
        var inputs = new Dictionary<string, PdfDocument>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var output = new PdfDocument();
            foreach (var (path, index) in pages)
            {
                if (!inputs.TryGetValue(path, out var input))
                {
                    input = PdfReader.Open(path, PdfDocumentOpenMode.Import);
                    inputs[path] = input;
                }
                output.AddPage(input.Pages[index]);
            }
            output.Save(outputPath);
        }
        finally
        {
            foreach (var doc in inputs.Values) doc.Dispose();
        }
    }
}
