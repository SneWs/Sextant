using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using AvaloniaEdit;
using AvaloniaEdit.Document;
using AvaloniaEdit.Editing;
using AvaloniaEdit.Rendering;
using AvaloniaEdit.TextMate;
using Sextant;
using Sextant.ViewModels;
using TextMateSharp.Grammars;

namespace Sextant.Views;

/// <summary>
/// One read-only AvaloniaEdit for a diff hunk or a blame file.
/// The editor draws and highlights the text, and it owns the horizontal scrollbar.
/// The list around it owns the vertical scroll, so a picture stays in that same scroll.
/// </summary>
public sealed class DiffTextHost : Grid
{
    public static readonly StyledProperty<DiffEditorRow?> EditorProperty =
        AvaloniaProperty.Register<DiffTextHost, DiffEditorRow?>(nameof(Editor));

    public static readonly StyledProperty<double> WindowOffsetProperty =
        AvaloniaProperty.Register<DiffTextHost, double>(nameof(WindowOffset));

    private readonly List<TextEditor> _editors = [];
    private readonly List<TextMate.Installation> _grammars = [];
    private Dispatcher? _fontDispatcher;
    private DiffEditorRow? _built;
    private bool _scrollPosted;
    private double _barHeight = -1;

    public DiffTextHost()
    {
        Margin = new Thickness(4, 0);
        HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch;
        VerticalAlignment = Avalonia.Layout.VerticalAlignment.Stretch;
        AddHandler(PointerWheelChangedEvent, OnWheel, RoutingStrategies.Tunnel);
    }

    public DiffEditorRow? Editor
    {
        get => GetValue(EditorProperty);
        set => SetValue(EditorProperty, value);
    }

    /// <summary>How far into this document the visible slice begins.</summary>
    public double WindowOffset
    {
        get => GetValue(WindowOffsetProperty);
        set => SetValue(WindowOffsetProperty, value);
    }

    public double LineHeight
    {
        get
        {
            foreach (var editor in _editors)
            {
                var height = editor.TextArea.TextView.DefaultLineHeight;
                if (height >= 1)
                    return height;
            }

            return 0;
        }
    }

    public double ContentHeight
    {
        get
        {
            var height = 0.0;
            foreach (var editor in _editors)
            {
                var document = editor.TextArea.TextView.DocumentHeight;
                if (document > height)
                    height = document;
            }

            return height;
        }
    }

    /// <summary>Height of a visible horizontal scrollbar. The row grows by this so the bar does not cover the last line.</summary>
    public double BarHeight
    {
        get
        {
            var height = 0.0;
            foreach (var editor in _editors)
            {
                if (editor.ViewportWidth <= 1 || editor.ExtentWidth <= editor.ViewportWidth + 1)
                    continue;
                var bar = HorizontalBar(editor);
                var measured = bar is { Bounds.Height: > 1 } ? bar.Bounds.Height : 12;
                if (measured > height)
                    height = measured;
            }

            return height;
        }
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == EditorProperty)
            Rebuild();
        else if (change.Property == WindowOffsetProperty)
            ApplyOffset();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _fontDispatcher = Dispatcher.UIThread;
        ActualThemeVariantChanged += OnTheme;
        DiffFont.Changed += OnFontChanged;
        if (_editors.Count == 0)
            Rebuild();
        foreach (var editor in _editors)
            PinScrollBars(editor);
        ApplyTheme();
        Dispatcher.UIThread.Post(InvalidateMeasure, DispatcherPriority.Background);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        ActualThemeVariantChanged -= OnTheme;
        DiffFont.Changed -= OnFontChanged;
        ClearEditors();
        _built = null;
        base.OnDetachedFromVisualTree(e);
    }

    private void OnTheme(object? sender, EventArgs e) => ApplyTheme();

    private void OnFontChanged()
    {
        // Ignore changes raised while a different (torn-down) session's dispatcher is current.
        if (!ReferenceEquals(Dispatcher.UIThread, _fontDispatcher))
            return;
        var family = DiffFont.Current;
        foreach (var editor in _editors)
        {
            editor.FontFamily = family;
            editor.FontSize = DiffFont.Size;
        }
        InvalidateMeasure();
    }

    private void Rebuild()
    {
        var row = Editor;
        if (ReferenceEquals(row, _built))
            return;
        _barHeight = -1;
        ClearEditors();
        _built = row;
        if (row is null || row.LineCount == 0)
            return;

        if (row.SideBySide)
        {
            ColumnDefinitions.Add(new ColumnDefinition(new GridLength(1, GridUnitType.Star)));
            ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto));
            ColumnDefinitions.Add(new ColumnDefinition(new GridLength(1, GridUnitType.Star)));
            var left = CreateEditor(row, row.Lines, NumberMode.Old);
            var rule = new Border
            {
                Width = 1,
                Background = new SolidColorBrush(Color.FromArgb(80, 205, 214, 244)),
            };
            var right = CreateEditor(row, row.RightLines, NumberMode.New);
            SetColumn(rule, 1);
            SetColumn(right, 2);
            Children.Add(left);
            Children.Add(rule);
            Children.Add(right);
        }
        else
        {
            Children.Add(CreateEditor(row, row.Lines, row.Blame ? NumberMode.Blame : NumberMode.Both));
        }

        ApplyOffset();
        InvalidateMeasure();
    }

    private TextEditor CreateEditor(DiffEditorRow row, IReadOnlyList<EditorLine> lines, NumberMode numbers)
    {
        var editor = new TextEditor
        {
            IsReadOnly = true,
            ShowLineNumbers = false,
            FontFamily = DiffFont.Current,
            FontSize = DiffFont.Size,
            Background = Brushes.Transparent,
            Foreground = this.TryFindResource("SystemControlForegroundBaseHighBrush", ActualThemeVariant, out var foreground) && foreground is IBrush brush
                ? brush
                : Brushes.White,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Hidden,
            WordWrap = false,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Stretch,
        };
        editor.Options.HighlightCurrentLine = false;
        editor.Options.EnableHyperlinks = false;
        editor.Options.EnableEmailHyperlinks = false;
        editor.Options.EnableTextDragDrop = false;
        editor.TextArea.TextView.BackgroundRenderers.Add(new LineBackground(lines));
        editor.TextArea.LeftMargins.Add(new NumberMargin(lines, NumberColumns(numbers, lines)));
        if (row.Blame)
            editor.TextArea.LeftMargins.Add(new MetaMargin(lines));
        else
            editor.TextArea.LeftMargins.Add(new MarkerMargin(lines));
        if (!row.Blame && lines.Any(line => line.ShowAction))
            editor.TextArea.LeftMargins.Add(new ActionMargin(lines));

        AttachMenu(editor, row, lines);
        editor.TemplateApplied += (_, _) => PinScrollBars(editor);
        editor.TextArea.TextView.VisualLinesChanged += (_, _) => NoteBarHeight();
        editor.ApplyTemplate();
        PinScrollBars(editor);

        TryInstallGrammar(editor, row.Path);
        editor.Document = new TextDocument(DiffEditorRow.Document(lines));
        _editors.Add(editor);
        return editor;
    }

    private static void AttachMenu(TextEditor editor, DiffEditorRow row, IReadOnlyList<EditorLine> lines)
    {
        var copy = new MenuItem { Header = "Copy" };
        copy.Click += (_, _) => editor.Copy();
        var all = new MenuItem { Header = "Select all" };
        all.Click += (_, _) =>
        {
            editor.Focus();
            editor.SelectAll();
        };

        // The gutter stages the line it sits on. This menu stages each chosen change, including one line.
        // A blank line has no characters to drag, so an empty selection uses the line under the pointer.
        // Side by side uses the same actions on the column that holds the change.
        if (row.Blame || !lines.Any(line => line.ShowAction))
        {
            editor.ContextMenu = new ContextMenu { Items = { copy, all } };
            return;
        }

        var stage = new MenuItem { Header = "Stage line", IsVisible = false };
        var rule = new Separator { IsVisible = false };
        var menu = new ContextMenu { Items = { stage, rule, copy, all } };
        int? requestedLine = null;
        editor.AddHandler(InputElement.ContextRequestedEvent, (_, request) =>
        {
            requestedLine = LineUnderRequest(editor, request);
        }, RoutingStrategies.Tunnel);
        menu.Opening += (_, _) =>
        {
            var index = requestedLine ?? editor.TextArea.Caret.Line - 1;
            PrepareStageItem(editor, row, lines, stage, rule, index);
            requestedLine = null;
        };
        editor.ContextMenu = menu;
    }

    private static int LineUnderRequest(TextEditor editor, ContextRequestedEventArgs request)
    {
        var view = editor.TextArea.TextView;
        if (request.TryGetPosition(view, out var point))
        {
            var documentLine = view.GetDocumentLineByVisualTop(point.Y + view.VerticalOffset);
            return documentLine is null ? -1 : documentLine.LineNumber - 1;
        }

        return editor.TextArea.Caret.Line - 1;
    }

    private static void PrepareStageItem(
        TextEditor editor,
        DiffEditorRow row,
        IReadOnlyList<EditorLine> lines,
        MenuItem stage,
        Separator rule,
        int requestedLine)
    {
        var selection = ReadSelection(editor, lines);
        if (selection.DocumentLines == 0)
            selection = RequestedLine(lines, requestedLine);
        var show = selection.PatchLines.Count > 0;
        stage.IsVisible = show;
        rule.IsVisible = show;
        if (!show)
        {
            stage.Command = null;
            stage.CommandParameter = null;
            return;
        }

        stage.Header = StageHeader(lines, selection.PatchLines[0], selection.PatchLines.Count);
        stage.CommandParameter = selection.PatchLines.ToArray();
        stage.Command = row.ApplyLinesCommand;
    }

    private static SelectedLines RequestedLine(IReadOnlyList<EditorLine> lines, int index)
    {
        if ((uint)index >= (uint)lines.Count)
            return new SelectedLines([], 0);
        var patchLine = lines[index].PatchLine;
        if (patchLine < 0)
            return new SelectedLines([], 0);
        return new SelectedLines([patchLine], 1);
    }

    private static string StageHeader(IReadOnlyList<EditorLine> lines, int patchLine, int count)
    {
        var several = count > 1;
        foreach (var line in lines)
        {
            if (line.PatchLine != patchLine || line.ActionLabel.Length == 0)
                continue;
            if (!several)
                return line.ActionLabel;
            return line.ActionLabel == "Unstage line" ? "Unstage selected lines" : "Stage selected lines";
        }

        return several ? "Stage selected lines" : "Stage line";
    }

    private readonly record struct SelectedLines(List<int> PatchLines, int DocumentLines);

    private static SelectedLines ReadSelection(TextEditor editor, IReadOnlyList<EditorLine> lines)
    {
        var picked = new List<int>();
        var seen = new HashSet<int>();
        var documents = new HashSet<int>();
        if (editor.Document is not { } document || editor.TextArea.Selection.IsEmpty)
            return new SelectedLines(picked, 0);

        foreach (var segment in editor.TextArea.Selection.Segments)
        {
            if (segment.Length <= 0)
                continue;
            var startOffset = Math.Min(segment.StartOffset, segment.EndOffset);
            var endOffset = Math.Max(segment.StartOffset, segment.EndOffset);
            var start = document.GetLineByOffset(startOffset).LineNumber - 1;
            var end = document.GetLineByOffset(endOffset - 1).LineNumber - 1;
            for (var index = start; index <= end; index++)
            {
                documents.Add(index);
                if ((uint)index >= (uint)lines.Count)
                    continue;
                var patchLine = lines[index].PatchLine;
                if (patchLine >= 0 && seen.Add(patchLine))
                    picked.Add(patchLine);
            }
        }

        return new SelectedLines(picked, documents.Count);
    }

    private void TryInstallGrammar(TextEditor editor, string? path)
    {
        try
        {
            var options = DiffGrammar.Options(IsDark);
            var install = editor.InstallTextMate(options, false, static _ => { });
            _grammars.Add(install);
            var scope = DiffGrammar.ScopeFor(options, path);
            if (!string.IsNullOrEmpty(scope))
                install.SetGrammar(scope);
        }
        catch (Exception)
        {
            // The lines still show. A missing grammar leaves them one color.
        }
    }

    private void ApplyTheme()
    {
        if (_grammars.Count == 0)
            return;
        try
        {
            var dark = IsDark;
            var theme = DiffGrammar.Options(dark).LoadTheme(dark ? ThemeName.DarkPlus : ThemeName.LightPlus);
            foreach (var install in _grammars)
                install.SetTheme(theme);
        }
        catch (Exception)
        {
            // Keep the theme the grammar was created with.
        }
    }

    private void ApplyOffset() => ScrollEditors();

    /// <summary>
    /// The theme draws an auto-hiding bar over the text. Turning that off puts the bar in its own row,
    /// so the last line stays readable. ApplyTemplate raises this again, so do not call it from here.
    /// </summary>
    private static void PinScrollBars(TextEditor editor)
    {
        if (editor.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault() is { AllowAutoHide: true } viewer)
            viewer.AllowAutoHide = false;
    }

    private void NoteBarHeight()
    {
        var height = BarHeight;
        if (_barHeight >= 0 && Math.Abs(_barHeight - height) < 0.5)
            return;
        _barHeight = height;
        this.FindAncestorOfType<DiffVirtualizingPanel>()?.InvalidateMeasure();
    }

    private static ScrollBar? HorizontalBar(TextEditor editor) =>
        editor.GetVisualDescendants().OfType<ScrollBar>()
            .FirstOrDefault(bar => bar.Orientation == Avalonia.Layout.Orientation.Horizontal && bar.IsVisible);

    private void ScrollEditors()
    {
        foreach (var editor in _editors)
            MoveVertical(editor, WindowOffset);
        if (_scrollPosted)
            return;
        _scrollPosted = true;
        Dispatcher.UIThread.Post(() =>
        {
            _scrollPosted = false;
            foreach (var editor in _editors)
                MoveVertical(editor, WindowOffset);
        }, DispatcherPriority.Render);
    }

    /// <summary>Moves the visible slice. The editor keeps whatever horizontal offset its own scrollbar has.</summary>
    private static void MoveVertical(TextEditor editor, double y)
    {
        var x = editor.HorizontalOffset;
        editor.ScrollToVerticalOffset(y);
        if (editor.TextArea.TextView is IScrollable scrollable
            && Math.Abs(scrollable.Offset.Y - y) > 0.5)
            scrollable.Offset = new Vector(scrollable.Offset.X, y);
        if (editor.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault() is { } inner
            && Math.Abs(inner.Offset.Y - y) > 0.5)
            inner.Offset = new Vector(inner.Offset.X, y);
        if (x > 0.5 && editor.HorizontalOffset + 0.5 < x)
            editor.ScrollToHorizontalOffset(x);
    }

    private void OnWheel(object? sender, PointerWheelEventArgs e)
    {
        if (e.Handled)
            return;
        if (e.KeyModifiers.HasFlag(KeyModifiers.Shift) || Math.Abs(e.Delta.X) > Math.Abs(e.Delta.Y))
            return;
        var outer = this.FindAncestorOfType<ScrollViewer>();
        if (outer is null)
            return;
        var line = LineHeight >= 1 ? LineHeight : 18;
        var next = outer.Offset.Y - e.Delta.Y * line * 3;
        var max = Math.Max(0, outer.Extent.Height - outer.Viewport.Height);
        outer.Offset = new Vector(outer.Offset.X, Math.Clamp(next, 0, max));
        e.Handled = true;
    }

    private void ClearEditors()
    {
        foreach (var install in _grammars)
            install.Dispose();
        _grammars.Clear();
        _editors.Clear();
        Children.Clear();
        ColumnDefinitions.Clear();
    }

    private bool IsDark =>
        (ActualThemeVariant ?? Application.Current?.ActualThemeVariant) == ThemeVariant.Dark;

    private static NumberMode NumberColumns(NumberMode mode, IReadOnlyList<EditorLine> lines)
    {
        if (mode != NumberMode.Both)
            return mode;
        var anyOld = false;
        var anyNew = false;
        foreach (var line in lines)
        {
            anyOld |= line.OldNumber.Length > 0;
            anyNew |= line.NewNumber.Length > 0;
        }

        if (anyOld && !anyNew)
            return NumberMode.Old;
        if (anyNew && !anyOld)
            return NumberMode.New;
        return NumberMode.Both;
    }

    private enum NumberMode
    {
        Both,
        Old,
        New,
        Blame,
    }

    private static IBrush Ink(byte alpha)
    {
        var dark = Application.Current?.ActualThemeVariant == ThemeVariant.Dark;
        return new SolidColorBrush(dark
            ? Color.FromArgb(alpha, 205, 214, 244)
            : Color.FromArgb(alpha, 76, 79, 105));
    }

    private static IBrush? KindBrush(EditorLineKind kind) => kind switch
    {
        EditorLineKind.Added => DiffColors.Added,
        EditorLineKind.Removed => DiffColors.Removed,
        _ => null,
    };

    private static FormattedText Format(string text, IBrush brush, double size = 0)
    {
        if (size < 1)
            size = DiffFont.Size;
        return new FormattedText(
            text,
            System.Globalization.CultureInfo.InvariantCulture,
            FlowDirection.LeftToRight,
            new Typeface(DiffFont.Current),
            size,
            brush);
    }

    private sealed class LineBackground : IBackgroundRenderer
    {
        private readonly IReadOnlyList<EditorLine> _lines;

        public LineBackground(IReadOnlyList<EditorLine> lines) => _lines = lines;

        public KnownLayer Layer => KnownLayer.Background;

        public void Draw(TextView textView, DrawingContext drawingContext)
        {
            if (!textView.VisualLinesValid || textView.VisualLines.Count == 0)
                return;
            var width = textView.Bounds.Width;
            foreach (var visualLine in textView.VisualLines)
            {
                var index = visualLine.FirstDocumentLine.LineNumber - 1;
                if ((uint)index >= (uint)_lines.Count)
                    continue;
                var brush = KindBrush(_lines[index].Kind);
                if (brush is null)
                    continue;
                var y = visualLine.VisualTop - textView.VerticalOffset;
                drawingContext.DrawRectangle(brush, null, new Rect(0, y, Math.Max(width, 1), visualLine.Height));
            }
        }
    }

    private sealed class NumberMargin : AbstractMargin
    {
        private readonly IReadOnlyList<EditorLine> _lines;
        private readonly NumberMode _mode;

        public NumberMargin(IReadOnlyList<EditorLine> lines, NumberMode mode)
        {
            _lines = lines;
            _mode = mode;
            IsHitTestVisible = false;
        }

        protected override Size MeasureOverride(Size available) => new(WidthOf(_mode), 0);

        public override void Render(DrawingContext context)
        {
            var view = TextView;
            if (view is null)
                return;
            var ink = Ink(140);
            foreach (var visualLine in view.VisualLines)
            {
                var index = visualLine.FirstDocumentLine.LineNumber - 1;
                if ((uint)index >= (uint)_lines.Count)
                    continue;
                var line = _lines[index];
                var y = visualLine.VisualTop - view.VerticalOffset;
                var textHeight = view.DefaultLineHeight;
                if (_mode is NumberMode.Both or NumberMode.Old)
                    Draw(context, line.OldNumber, 0, ink, y, textHeight);
                if (_mode is NumberMode.Both)
                    Draw(context, line.NewNumber, 56, ink, y, textHeight);
                if (_mode is NumberMode.New or NumberMode.Blame)
                    Draw(context, line.NewNumber, 0, ink, y, textHeight);
            }
        }

        protected override void OnTextViewVisualLinesChanged() => InvalidateVisual();

        private static void Draw(DrawingContext context, string text, double x, IBrush brush, double y, double height)
        {
            if (text.Length == 0)
                return;
            var formatted = Format(text, brush);
            var top = y + Math.Max(0, (height - formatted.Height) / 2);
            context.DrawText(formatted, new Point(x + 48 - formatted.Width, top));
        }

        private static double WidthOf(NumberMode mode) => mode == NumberMode.Both ? 112 : 56;
    }

    private sealed class MetaMargin : AbstractMargin
    {
        private readonly IReadOnlyList<EditorLine> _lines;

        public MetaMargin(IReadOnlyList<EditorLine> lines)
        {
            _lines = lines;
            IsHitTestVisible = false;
        }

        protected override Size MeasureOverride(Size available) => new(180, 0);

        public override void Render(DrawingContext context)
        {
            var view = TextView;
            if (view is null)
                return;
            var ink = Ink(190);
            foreach (var visualLine in view.VisualLines)
            {
                var index = visualLine.FirstDocumentLine.LineNumber - 1;
                if ((uint)index >= (uint)_lines.Count)
                    continue;
                var text = _lines[index].Meta;
                if (text.Length == 0)
                    continue;
                var formatted = Format(text, ink);
                if (formatted.Width > 172)
                {
                    var keep = Math.Max(1, (int)(text.Length * 172 / formatted.Width));
                    formatted = Format(text[..Math.Min(text.Length, keep)], ink);
                }

                var y = visualLine.VisualTop - view.VerticalOffset;
                var top = y + Math.Max(0, (view.DefaultLineHeight - formatted.Height) / 2);
                context.DrawText(formatted, new Point(0, top));
            }
        }

        protected override void OnTextViewVisualLinesChanged() => InvalidateVisual();
    }

    private sealed class MarkerMargin : AbstractMargin
    {
        private readonly IReadOnlyList<EditorLine> _lines;

        public MarkerMargin(IReadOnlyList<EditorLine> lines)
        {
            _lines = lines;
            IsHitTestVisible = false;
        }

        protected override Size MeasureOverride(Size available) => new(16, 0);

        public override void Render(DrawingContext context)
        {
            var view = TextView;
            if (view is null)
                return;
            foreach (var visualLine in view.VisualLines)
            {
                var index = visualLine.FirstDocumentLine.LineNumber - 1;
                if ((uint)index >= (uint)_lines.Count)
                    continue;
                var kind = _lines[index].Kind;
                var mark = kind switch
                {
                    EditorLineKind.Added => "+",
                    EditorLineKind.Removed => "-",
                    _ => "",
                };
                if (mark.Length == 0)
                    continue;
                var brush = kind == EditorLineKind.Added
                    ? new SolidColorBrush(Color.Parse("#A6E3A1"))
                    : new SolidColorBrush(Color.Parse("#F38BA8"));
                var formatted = Format(mark, brush);
                var y = visualLine.VisualTop - view.VerticalOffset;
                var top = y + Math.Max(0, (view.DefaultLineHeight - formatted.Height) / 2);
                context.DrawText(formatted, new Point(2, top));
            }
        }

        protected override void OnTextViewVisualLinesChanged() => InvalidateVisual();
    }

    private sealed class ActionMargin : AbstractMargin
    {
        private readonly IReadOnlyList<EditorLine> _lines;

        public ActionMargin(IReadOnlyList<EditorLine> lines)
        {
            _lines = lines;
            Cursor = new Cursor(StandardCursorType.Hand);
        }

        protected override Size MeasureOverride(Size available) => new(96, 0);

        public override void Render(DrawingContext context)
        {
            var view = TextView;
            if (view is null)
                return;
            var brush = new SolidColorBrush(Color.Parse("#89B4FA"));
            foreach (var visualLine in view.VisualLines)
            {
                var index = visualLine.FirstDocumentLine.LineNumber - 1;
                if ((uint)index >= (uint)_lines.Count || !_lines[index].ShowAction)
                    continue;
                var label = _lines[index].ActionLabel;
                if (label.Length == 0)
                    continue;
                var formatted = Format(label, brush, 11);
                var y = visualLine.VisualTop - view.VerticalOffset;
                var top = y + Math.Max(0, (view.DefaultLineHeight - formatted.Height) / 2);
                context.DrawText(formatted, new Point(4, top));
            }
        }

        protected override void OnPointerPressed(PointerPressedEventArgs e)
        {
            base.OnPointerPressed(e);
            var view = TextView;
            if (view is null)
                return;
            var y = e.GetPosition(this).Y + view.VerticalOffset;
            var documentLine = view.GetDocumentLineByVisualTop(y);
            if (documentLine is null)
                return;
            var index = documentLine.LineNumber - 1;
            if ((uint)index >= (uint)_lines.Count)
                return;
            var command = _lines[index].ActionCommand;
            if (command.CanExecute(null))
                command.Execute(null);
            e.Handled = true;
        }

        protected override void OnTextViewVisualLinesChanged() => InvalidateVisual();
    }

    private static class DiffGrammar
    {
        private static RegistryOptions? _dark;
        private static RegistryOptions? _light;

        public static RegistryOptions Options(bool dark) =>
            dark
                ? _dark ??= new RegistryOptions(ThemeName.DarkPlus)
                : _light ??= new RegistryOptions(ThemeName.LightPlus);

        internal static string? ScopeFor(RegistryOptions options, string? path)
        {
            var extension = DiffSyntax.GrammarExtension(path);
            if (string.IsNullOrEmpty(extension))
                return null;
            var language = options.GetLanguageByExtension(extension);
            var byLanguage = language is null ? null : options.GetScopeByLanguageId(language.Id);
            return string.IsNullOrEmpty(byLanguage) ? options.GetScopeByExtension(extension) : byLanguage;
        }
    }
}
