using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Sextant;
using Sextant.Git.Parsing;
using Sextant.ViewModels;
using System.Windows.Input;

namespace Sextant.Views;

public partial class DiffDocumentView : UserControl
{
    private RepositoryViewModel? _watched;
    private Dispatcher? _fontDispatcher;

    public DiffDocumentView()
    {
        InitializeComponent();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _fontDispatcher = Dispatcher.UIThread;
        DiffFont.Changed += OnFontChanged;
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        DiffFont.Changed -= OnFontChanged;
        base.OnDetachedFromVisualTree(e);
    }

    private void OnFontChanged()
    {
        // A view left attached by a torn-down headless session must not post into the
        // current session's dispatcher; its jobs would run on the wrong thread at teardown.
        if (!ReferenceEquals(Dispatcher.UIThread, _fontDispatcher))
            return;
        Dispatcher.UIThread.Post(RefreshFontLayout, DispatcherPriority.Background);
    }

    private void RefreshFontLayout()
    {
        if (!Dispatcher.UIThread.CheckAccess())
            return;
        foreach (var panel in DiffList.GetVisualDescendants().OfType<DiffVirtualizingPanel>())
            panel.ResetHeights();
    }

    protected override void OnLoaded(RoutedEventArgs e)
    {
        base.OnLoaded(e);
        Watch();
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (IsLoaded)
            Watch();
    }

    protected override void OnUnloaded(RoutedEventArgs e)
    {
        Unwatch();
        base.OnUnloaded(e);
    }

    private void Watch()
    {
        var next = DataContext as RepositoryViewModel;
        if (ReferenceEquals(_watched, next))
            return;
        Unwatch();
        _watched = next;
        if (_watched is null)
            return;
        _watched.JumpToFile += OnJumpToFile;
    }

    private void Unwatch()
    {
        if (_watched is null)
            return;
        _watched.JumpToFile -= OnJumpToFile;
        _watched = null;
    }

    private void OnDiffHeaderPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is not Border border || !e.GetCurrentPoint(border).Properties.IsLeftButtonPressed)
            return;
        if (e.Source is Visual source && source.FindAncestorOfType<Button>(includeSelf: true) is not null)
            return;
        ICommand? command = border.DataContext switch
        {
            DiffFileRow { CanFold: true } row => row.ToggleCommand,
            _ => null,
        };
        if (command is null || !command.CanExecute(null))
            return;
        command.Execute(null);
        e.Handled = true;
    }

    private void OnJumpToFile(string path, string? original) => ScrollDiffTo(path, original);

    private void ScrollDiffTo(string path, string? original)
    {
        if (FindHeader(path, original) is not { } row)
            return;
        DiffList.ScrollIntoView(row);
        Dispatcher.UIThread.Post(() => AlignDiff(row, 0), DispatcherPriority.Loaded);
    }

    private void AlignDiff(DiffFileRow row, int pass)
    {
        var scroll = DiffList.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault();
        var container = DiffList.ContainerFromItem(row) as Control;
        if (scroll is null || container is null)
        {
            if (pass < 6)
                Dispatcher.UIThread.Post(() => AlignDiff(row, pass + 1), DispatcherPriority.Loaded);
            return;
        }

        var point = container.TranslatePoint(default, scroll);
        if (point is null)
            return;
        var y = Math.Max(0, scroll.Offset.Y + point.Value.Y);
        if (Math.Abs(scroll.Offset.Y - y) > 0.5)
            scroll.Offset = new Vector(scroll.Offset.X, y);
        if (pass < 2)
            Dispatcher.UIThread.Post(() => AlignDiff(row, pass + 1), DispatcherPriority.Background);
    }

    private DiffFileRow? FindHeader(string path, string? original)
    {
        foreach (var item in DiffList.Items)
        {
            if (item is DiffFileRow row && MatchesFile(row.Path.Length > 0 ? row.Path : row.Label, path, original)
                && (row.StagingFile is null || DataContext is not RepositoryViewModel { SelectedFile: { } selected }
                    || row.StagingFile.FromStagedList == selected.FromStagedList))
                return row;
        }

        return null;
    }

    private static bool MatchesFile(string candidate, string path, string? original) =>
        DiffParser.SameFile(candidate, path)
        || (original is { Length: > 0 } old && DiffParser.SameFile(candidate, old));

    private void OnMenuOpening(object? sender, CancelEventArgs e) => MenuOpen.OnOpening(sender, e);
}
