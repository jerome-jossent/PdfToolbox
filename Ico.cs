using System.Windows;
using System.Windows.Media;

namespace PdfToolbox;

/// <summary>Propriété attachée : image PNG affichée par un bouton "icône".</summary>
public static class Ico
{
    public static readonly DependencyProperty SourceProperty =
        DependencyProperty.RegisterAttached("Source", typeof(ImageSource), typeof(Ico), new PropertyMetadata(null));

    public static ImageSource? GetSource(DependencyObject d) => (ImageSource?)d.GetValue(SourceProperty);
    public static void SetSource(DependencyObject d, ImageSource? v) => d.SetValue(SourceProperty, v);
}
