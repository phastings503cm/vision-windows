using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Media;
using Vision.App.Infrastructure;

namespace Vision.App.Views.Chat;

/// <summary>A file's tile on an attachment card (Vision for macOS 0.22: DocumentTile): a sheet of paper with its top right
/// corner folded down and the file's type in capitals at its bottom left ("PDF", "DOCX", "JSON"), a folder glyph for a folder,
/// or a question mark for a file that isn't there. As wide as 0.8 of its height.</summary>
public sealed class DocumentTile : FrameworkElement
{
    public static readonly DependencyProperty FillProperty =
        DependencyProperty.Register(nameof(Fill), typeof(Brush), typeof(DocumentTile), new FrameworkPropertyMetadata(Brushes.White, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty StrokeProperty =
        DependencyProperty.Register(nameof(Stroke), typeof(Brush), typeof(DocumentTile), new FrameworkPropertyMetadata(Brushes.Gray, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty LabelBrushProperty =
        DependencyProperty.Register(nameof(LabelBrush), typeof(Brush), typeof(DocumentTile), new FrameworkPropertyMetadata(Brushes.Gray, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty FolderBrushProperty =
        DependencyProperty.Register(nameof(FolderBrush), typeof(Brush), typeof(DocumentTile), new FrameworkPropertyMetadata(Brushes.SteelBlue, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty IconFontProperty =
        DependencyProperty.Register(nameof(IconFont), typeof(FontFamily), typeof(DocumentTile), new FrameworkPropertyMetadata(new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), FrameworkPropertyMetadataOptions.AffectsRender));

    private string _label = "";
    private bool _isFolder;
    private bool _isMissing;

    public DocumentTile(double height)
    {
        TileHeight = height;
        Width = Math.Round(height * 0.8);
        Height = height;
        IsHitTestVisible = false;
        SetResourceReference(FillProperty, "SolidBackgroundFillColorTertiaryBrush");
        SetResourceReference(StrokeProperty, "TextFillColorTertiaryBrush");
        SetResourceReference(LabelBrushProperty, "TextFillColorSecondaryBrush");
        SetResourceReference(FolderBrushProperty, "AccentTextFillColorPrimaryBrush");
        SetResourceReference(IconFontProperty, "IconFont");
    }

    public double TileHeight { get; }

    public Brush Fill { get => (Brush)GetValue(FillProperty); set => SetValue(FillProperty, value); }
    public Brush Stroke { get => (Brush)GetValue(StrokeProperty); set => SetValue(StrokeProperty, value); }
    public Brush LabelBrush { get => (Brush)GetValue(LabelBrushProperty); set => SetValue(LabelBrushProperty, value); }
    public Brush FolderBrush { get => (Brush)GetValue(FolderBrushProperty); set => SetValue(FolderBrushProperty, value); }
    public FontFamily IconFont { get => (FontFamily)GetValue(IconFontProperty); set => SetValue(IconFontProperty, value); }

    /// <summary>The type in capitals on the tile ("PDF"); empty for none.</summary>
    public string Label
    {
        get => _label;
        set { _label = value; InvalidateVisual(); }
    }

    public bool IsFolder
    {
        get => _isFolder;
        set { _isFolder = value; InvalidateVisual(); }
    }

    public bool IsMissing
    {
        get => _isMissing;
        set { _isMissing = value; InvalidateVisual(); }
    }

    /// <summary>The type a file's name shows on its tile: its extension in capitals when it has at most five letters, else its
    /// first four ("report.pdf" → "PDF", "notes.markdown" → "MARK"); a name without one shows nothing.</summary>
    public static string LabelFor(string name)
    {
        var ext = Path.GetExtension(name).TrimStart('.');
        return ext.Length <= 5 ? ext.ToUpperInvariant() : ext[..4].ToUpperInvariant();
    }

    protected override void OnRender(DrawingContext dc)
    {
        var width = ActualWidth > 0 ? ActualWidth : Width;
        var height = ActualHeight > 0 ? ActualHeight : Height;
        var dip = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        if (_isFolder)
        {
            var glyph = Text(Icons.Folder, IconFont, FontWeights.Normal, height * 0.6, FolderBrush, dip);
            dc.PushOpacity(0.85);
            dc.DrawText(glyph, new Point((width - glyph.Width) / 2, (height - glyph.Height) / 2));
            dc.Pop();
            return;
        }
        var sheet = Sheet(new Rect(0.5, 0.5, width - 1, height - 1), width * 0.3);
        dc.DrawGeometry(Fill, null, sheet.Outline);
        var pen = new Pen(Stroke, 1) { LineJoin = PenLineJoin.Round };
        dc.DrawGeometry(null, pen, sheet.Outline);
        dc.DrawGeometry(null, pen, sheet.Fold);
        if (_isMissing)
        {
            var mark = Text("?", SystemFonts.MessageFontFamily, FontWeights.SemiBold, height * 0.3, LabelBrush, dip);
            dc.DrawText(mark, new Point((width - mark.Width) / 2, (height - mark.Height) / 2));
            return;
        }
        if (_label.Length == 0) return;
        var size = Math.Max(7.5, height * 0.2);
        var label = Text(_label, SystemFonts.MessageFontFamily, FontWeights.Black, size, LabelBrush, dip);
        // Shrunk (to 60% at most) rather than cut when it is wider than the tile.
        var room = width - 6;
        if (label.Width > room) label.SetFontSize(Math.Max(size * 0.6, size * room / label.Width));
        dc.DrawText(label, new Point(4, height - 4 - label.Height));
    }

    private static FormattedText Text(string text, FontFamily family, FontWeight weight, double size, Brush brush, double dip) =>
        new(text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, new Typeface(family, FontStyles.Normal, weight, FontStretches.Normal),
            size, brush, dip);

    /// <summary>A sheet of paper with its top right corner folded down (corners rounded 3), and the fold.</summary>
    private static (Geometry Outline, Geometry Fold) Sheet(Rect rect, double fold)
    {
        const double r = 3;
        var outline = new StreamGeometry();
        using (var g = outline.Open())
        {
            g.BeginFigure(new Point(rect.Left + r, rect.Top), isFilled: true, isClosed: true);
            g.LineTo(new Point(rect.Right - fold, rect.Top), true, true);
            g.LineTo(new Point(rect.Right, rect.Top + fold), true, true);
            g.LineTo(new Point(rect.Right, rect.Bottom - r), true, true);
            g.QuadraticBezierTo(new Point(rect.Right, rect.Bottom), new Point(rect.Right - r, rect.Bottom), true, true);
            g.LineTo(new Point(rect.Left + r, rect.Bottom), true, true);
            g.QuadraticBezierTo(new Point(rect.Left, rect.Bottom), new Point(rect.Left, rect.Bottom - r), true, true);
            g.LineTo(new Point(rect.Left, rect.Top + r), true, true);
            g.QuadraticBezierTo(new Point(rect.Left, rect.Top), new Point(rect.Left + r, rect.Top), true, true);
        }
        outline.Freeze();
        var corner = new StreamGeometry();
        using (var g = corner.Open())
        {
            g.BeginFigure(new Point(rect.Right - fold, rect.Top), isFilled: false, isClosed: false);
            g.LineTo(new Point(rect.Right - fold, rect.Top + fold), true, true);
            g.LineTo(new Point(rect.Right, rect.Top + fold), true, true);
        }
        corner.Freeze();
        return (outline, corner);
    }
}
