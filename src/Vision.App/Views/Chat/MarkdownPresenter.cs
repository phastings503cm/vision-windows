using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Threading;
using Vision.App.Infrastructure;
using Vision.Core;

namespace Vision.App.Views.Chat;

/// <summary>Renders markdown into a read-only, selectable document: paragraphs, headings, lists,
/// quotes, tables, rules, and fenced code blocks with a copy button. While a reply streams in, its text is
/// parsed off the UI thread at most every <see cref="MarkdownParsePacer.Interval"/>, and only the blocks
/// that changed are rebuilt: a code block, a table or a selection above the growing paragraph stays as it is.</summary>
public sealed class MarkdownPresenter : RichTextBox
{
    public static readonly DependencyProperty MarkdownProperty = DependencyProperty.Register(
        nameof(Markdown), typeof(string), typeof(MarkdownPresenter), new PropertyMetadata("", OnMarkdownChanged));

    public string Markdown
    {
        get => (string)GetValue(MarkdownProperty);
        set => SetValue(MarkdownProperty, value);
    }

    private readonly MarkdownParsePacer _pacer = new();
    /// <summary>The text the document shows.</summary>
    private string? _rendered;
    /// <summary>The blocks the document shows, and what each was built into (in the same order; null for one that builds nothing).</summary>
    private IReadOnlyList<MarkdownBlock> _shownBlocks = [];
    private readonly List<Block?> _built = [];
    /// <summary>The last block, whose bottom margin is taken away, and the margin it was built with.</summary>
    private (Block Block, Thickness Margin)? _trimmed;

    public MarkdownPresenter()
    {
        SetResourceReference(StyleProperty, "SelectableDocument");
        Document = new FlowDocument { PagePadding = new Thickness(0), TextAlignment = TextAlignment.Left };
        Document.SetResourceReference(FlowDocument.ForegroundProperty, "TextFillColorPrimaryBrush");
        Loaded += (_, _) =>
        {
            Document.FontFamily = FontFamily;
            Document.FontSize = FontSize;
            if (_rendered != Markdown) Render();
        };
        // Off screen, a parse still to come is dropped (shown afresh when it is back).
        Unloaded += (_, _) => _pacer.Cancel();
        // A recycled control now shows another row: a parse of the previous row's text must not land on it, and the new row's
        // text is drawn at once even when it happens to start with the previous row's (it is not more of the same reply).
        DataContextChanged += (_, e) =>
        {
            if (_pacer.Pending) Render();
            if (e.OldValue is not null) _rendered = null;
        };
    }

    private static void OnMarkdownChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var presenter = (MarkdownPresenter)d;
        var text = (string?)e.NewValue ?? "";
        // First paint immediately (a recycled container must not show the previous message), and any change that isn't
        // more of the same reply; more of a streaming reply is parsed off the UI thread, a few times a second.
        if (presenter._rendered is null || !presenter.IsLoaded || !text.StartsWith(presenter._rendered, StringComparison.Ordinal))
            presenter.Render();
        else
            presenter.Schedule(text);
    }

    /// <summary>The whole document, built afresh now.</summary>
    private void Render()
    {
        _pacer.Cancel();
        var source = Markdown ?? "";
        var blocks = Vision.Core.Markdown.Parse(source);
        Document.Blocks.Clear();
        _built.Clear();
        _shownBlocks = [];
        _trimmed = null;
        Apply(source, blocks);
        _pacer.LastParsedAt = DateTimeOffset.UtcNow;
    }

    /// <summary>More of a streaming reply: parsed once the pacer allows, off the UI thread.</summary>
    private void Schedule(string text)
    {
        _pacer.Latest = text;
        if (_pacer.Pending) return;
        _pacer.Pending = true;
        var generation = _pacer.Generation;
        Task.Delay(_pacer.Delay(DateTimeOffset.UtcNow)).ContinueWith(
            _ => Dispatcher.BeginInvoke(DispatcherPriority.Background, () => StartParse(generation)), TaskScheduler.Default);
    }

    private void StartParse(int generation)
    {
        if (generation != _pacer.Generation) return;
        var text = _pacer.Latest;
        Task.Run(() => Vision.Core.Markdown.Parse(text)).ContinueWith(parse => Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            if (generation != _pacer.Generation) return;
            if (parse.IsFaulted)
            {
                // (The parser takes any text; should it ever not, the reply is still shown.)
                Render();
                return;
            }
            Apply(text, parse.Result);
            _pacer.LastParsedAt = DateTimeOffset.UtcNow;
            _pacer.Pending = false;
            // More text came while that parse ran: it gets its turn (the stream may have paused, sending no more).
            if (_pacer.Latest == text) return;
            if (_pacer.Latest.StartsWith(text, StringComparison.Ordinal)) Schedule(_pacer.Latest);
            else Render();
        }), TaskScheduler.Default);
    }

    /// <summary>Show <paramref name="blocks"/>: the blocks already on screen that are the same stay as they are (their layout,
    /// a selection, a code block's copied tick); the first that differs and everything after it are built afresh.</summary>
    private void Apply(string source, IReadOnlyList<MarkdownBlock> blocks)
    {
        var document = Document;
        var keep = 0;
        while (keep < _shownBlocks.Count && keep < blocks.Count && keep < _built.Count && blocks[keep].Equals(_shownBlocks[keep])) keep++;
        for (var i = _built.Count - 1; i >= keep; i--)
        {
            if (_built[i] is { } gone) document.Blocks.Remove(gone);
            _built.RemoveAt(i);
        }
        for (var i = keep; i < blocks.Count; i++)
        {
            var built = Build(blocks[i]);
            if (built is not null) document.Blocks.Add(built);
            _built.Add(built);
        }
        _shownBlocks = blocks;
        _rendered = source;
        // The last block sits flush with the bottom; one that is no longer last gets its own margin back.
        var last = document.Blocks.LastBlock;
        if (_trimmed is { } trimmed && !ReferenceEquals(trimmed.Block, last))
        {
            if (trimmed.Block.Parent is not null) trimmed.Block.Margin = trimmed.Margin;
            _trimmed = null;
        }
        if (last is not null && _trimmed is null)
        {
            _trimmed = (last, last.Margin);
            last.Margin = new Thickness(last.Margin.Left, last.Margin.Top, last.Margin.Right, 0);
        }
    }

    /// <summary>The blocks the document is built from now, for tests.</summary>
    internal IReadOnlyList<MarkdownBlock> ShownBlocks => _shownBlocks;

    private Block? Build(MarkdownBlock block)
    {
        switch (block)
        {
            case MarkdownBlock.Paragraph p:
                return Inlines(new Paragraph { Margin = new Thickness(0, 0, 0, 8), LineHeight = FontSize * 1.45 }, p.Text);

            case MarkdownBlock.Heading h:
            {
                var size = h.Level switch { 1 => FontSize + 7, 2 => FontSize + 4, 3 => FontSize + 2, _ => FontSize + 1 };
                var paragraph = new Paragraph { FontSize = size, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, h.Level <= 2 ? 8 : 4, 0, 6) };
                return Inlines(paragraph, h.Text);
            }

            case MarkdownBlock.Code c:
                return new BlockUIContainer(new CodeBlockView(c.Language, c.Text)) { Margin = new Thickness(0, 2, 0, 10) };

            case MarkdownBlock.ListItem item:
            {
                var indent = 18 + item.Depth * 18;
                var paragraph = new Paragraph
                {
                    Margin = new Thickness(indent, 0, 0, 4),
                    TextIndent = -14,
                    LineHeight = FontSize * 1.45,
                };
                var marker = new Run(item.Marker.Length <= 1 ? "•  " : item.Marker + " ");
                marker.SetResourceReference(TextElement.ForegroundProperty, "TextFillColorSecondaryBrush");
                paragraph.Inlines.Add(marker);
                return Inlines(paragraph, item.Text);
            }

            case MarkdownBlock.Quote q:
            {
                var section = new Section { BorderThickness = new Thickness(3, 0, 0, 0), Padding = new Thickness(10, 2, 0, 2), Margin = new Thickness(0, 0, 0, 8) };
                section.SetResourceReference(Block.BorderBrushProperty, "ControlStrongStrokeColorDefaultBrush");
                section.SetResourceReference(TextElement.ForegroundProperty, "TextFillColorSecondaryBrush");
                section.Blocks.Add(Inlines(new Paragraph { Margin = new Thickness(0) }, q.Text));
                return section;
            }

            case MarkdownBlock.Table t:
                return BuildTable(t);

            case MarkdownBlock.Rule:
            {
                var rule = new Paragraph { Margin = new Thickness(0, 4, 0, 10), BorderThickness = new Thickness(0, 0, 0, 1), FontSize = 2 };
                rule.SetResourceReference(Block.BorderBrushProperty, "DividerStrokeColorDefaultBrush");
                return rule;
            }
        }
        return null;
    }

    private Table BuildTable(MarkdownBlock.Table t)
    {
        var columns = Math.Max(t.Header.Count, t.Rows.Count == 0 ? 0 : t.Rows.Max(r => r.Count));
        var table = new Table { CellSpacing = 0, Margin = new Thickness(0, 2, 0, 10), BorderThickness = new Thickness(1) };
        table.SetResourceReference(Block.BorderBrushProperty, "CardStrokeColorDefaultBrush");
        for (var i = 0; i < columns; i++) table.Columns.Add(new TableColumn { Width = GridLength.Auto });
        var group = new TableRowGroup();

        TableRow Row(IReadOnlyList<string> cells, bool header)
        {
            var row = new TableRow();
            if (header) row.SetResourceReference(TableRow.BackgroundProperty, "SubtleFillColorSecondaryBrush");
            for (var i = 0; i < columns; i++)
            {
                var paragraph = Inlines(new Paragraph { Margin = new Thickness(0) }, i < cells.Count ? cells[i] : "");
                if (header) paragraph.FontWeight = FontWeights.SemiBold;
                var cell = new TableCell(paragraph) { Padding = new Thickness(8, 4, 8, 4), BorderThickness = new Thickness(0, 0, 0, 1) };
                cell.SetResourceReference(TableCell.BorderBrushProperty, "DividerStrokeColorDefaultBrush");
                row.Cells.Add(cell);
            }
            return row;
        }

        group.Rows.Add(Row(t.Header, header: true));
        foreach (var row in t.Rows) group.Rows.Add(Row(row, header: false));
        table.RowGroups.Add(group);
        return table;
    }

    /// <summary>Append inline markdown (bold, italic, code, strike, links) to a paragraph.</summary>
    private Paragraph Inlines(Paragraph paragraph, string text)
    {
        foreach (var run in MarkdownInline.Parse(text)) paragraph.Inlines.Add(BuildInline(run));
        return paragraph;
    }

    private Inline BuildInline(InlineRun run)
    {
        Inline inline;
        if (run.Style.HasFlag(InlineStyle.Link) && run.Url is { } url && IsSafeLink(url))
        {
            var link = new Hyperlink(new Run(run.Text)) { ToolTip = url };
            link.SetResourceReference(TextElement.ForegroundProperty, "AccentTextFillColorPrimaryBrush");
            link.Click += (_, _) => ShellIntegration.Open(url);
            inline = link;
        }
        else
        {
            var r = new Run(run.Text);
            if (run.Style.HasFlag(InlineStyle.Code))
            {
                r.FontFamily = (FontFamily)FindResource("MonoFont");
                r.FontSize = FontSize - 1;
                r.SetResourceReference(TextElement.BackgroundProperty, "SubtleFillColorSecondaryBrush");
            }
            inline = r;
        }
        if (run.Style.HasFlag(InlineStyle.Bold)) inline.FontWeight = FontWeights.SemiBold;
        if (run.Style.HasFlag(InlineStyle.Italic)) inline.FontStyle = FontStyles.Italic;
        if (run.Style.HasFlag(InlineStyle.Strike)) inline.TextDecorations = TextDecorations.Strikethrough;
        return inline;
    }

    /// <summary>Only web and mail links open from the transcript; a model-written link must not
    /// launch a local program.</summary>
    private static bool IsSafeLink(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" or "mailto";
}

/// <summary>A fenced code block: language tag, copy button, and a horizontally scrolling body.</summary>
public sealed class CodeBlockView : Border
{
    public CodeBlockView(string? language, string text)
    {
        CornerRadius = new CornerRadius(6);
        SetResourceReference(BackgroundProperty, "SubtleFillColorSecondaryBrush");
        SetResourceReference(BorderBrushProperty, "CardStrokeColorDefaultBrush");
        BorderThickness = new Thickness(1);

        var grid = new Grid();
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var header = new DockPanel { Margin = new Thickness(10, 4, 4, 0) };
        var copy = new Button
        {
            Content = Icons.Copy,
            ToolTip = "Copy",
            FontSize = 11,
            MinWidth = 24,
            MinHeight = 22,
            Padding = new Thickness(4),
        };
        copy.SetResourceReference(StyleProperty, "IconButton");
        copy.Click += async (_, _) =>
        {
            try { Clipboard.SetText(text); } catch (Exception) { return; }
            copy.Content = Icons.CheckMark;
            await Task.Delay(1200);
            copy.Content = Icons.Copy;
        };
        DockPanel.SetDock(copy, Dock.Right);
        header.Children.Add(copy);
        var label = new TextBlock { Text = language ?? "", FontSize = 11, VerticalAlignment = VerticalAlignment.Center };
        label.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");
        header.Children.Add(label);
        grid.Children.Add(header);

        var body = new TextBox
        {
            Text = text,
            TextWrapping = TextWrapping.NoWrap,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Margin = new Thickness(10, 0, 10, 8),
            FontSize = 12.5,
        };
        body.SetResourceReference(StyleProperty, "SelectableText");
        body.SetResourceReference(TextBox.FontFamilyProperty, "MonoFont");
        body.TextWrapping = TextWrapping.NoWrap;
        Grid.SetRow(body, 1);
        grid.Children.Add(body);
        Child = grid;
    }
}
