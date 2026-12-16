using System.ComponentModel;
using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Sextant.ViewModels;
using Sextant;

namespace Sextant.Views;

public partial class StagingToolView : UserControl
{
    private readonly record struct FileAnchor(bool Header, string Key, bool FromStaged, double Top);

    private RepositoryViewModel? _scrollVm;
    private bool _fromList;

    public StagingToolView()
    {
        InitializeComponent();
    }

    protected override void OnLoaded(RoutedEventArgs e)
    {
        base.OnLoaded(e);
        HookFileScroll();
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (IsLoaded)
            HookFileScroll();
    }

    protected override void OnUnloaded(RoutedEventArgs e)
    {
        UnhookFileScroll();
        base.OnUnloaded(e);
    }

    private void OnFileSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (DataContext is not RepositoryViewModel vm || sender is not ListBox list)
            return;
        var rows = new List<FileRowViewModel>();
        if (list.SelectedItems is not null)
        {
            foreach (var item in list.SelectedItems)
            {
                if (item is FileRowViewModel row)
                    rows.Add(row);
            }
        }

        _fromList = true;
        try
        {
            vm.NoteFileSelection(list.SelectedItem as FileRowViewModel, rows);
        }
        finally
        {
            _fromList = false;
        }

        // A section title puts the last file back. That correction must reach the list,
        // and a file that is no longer in the list must not be pushed in during a rebuild.
        if (vm.SelectedFile is null)
        {
            if (list.SelectedItem is not null)
                list.SelectedItem = null;
        }
        else if (!ReferenceEquals(list.SelectedItem, vm.SelectedFile) && vm.Files.Contains(vm.SelectedFile)
            && (list.SelectedItems is not { Count: > 1 } selected || !selected.Contains(vm.SelectedFile)))
        {
            // SelectedItem replaces the selection. A multi-selection that already contains the open file stays.
            list.SelectedItem = vm.SelectedFile;
        }
    }

    private async void OnFilePointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (e.InitialPressMouseButton != MouseButton.Left)
            return;
        if (e.Source is not Visual source)
            return;
        if (source.FindAncestorOfType<ListBoxItem>(includeSelf: true) is null)
            return;
        if (source.FindAncestorOfType<Button>(includeSelf: true) is not null)
            return;
        if (DataContext is RepositoryViewModel vm)
            await vm.RevealSelectedFile();
    }

    private void HookFileScroll()
    {
        UnhookFileScroll();
        if (DataContext is not RepositoryViewModel vm)
            return;
        _scrollVm = vm;
        vm.PropertyChanged += OnRepositoryPropertyChanged;
        vm.PreserveFileScroll += OnPreserveFileScroll;
        ApplySelectedFile(vm.SelectedFile);
    }

    private void UnhookFileScroll()
    {
        if (_scrollVm is null)
            return;
        _scrollVm.PropertyChanged -= OnRepositoryPropertyChanged;
        _scrollVm.PreserveFileScroll -= OnPreserveFileScroll;
        _scrollVm = null;
    }

    private void OnRepositoryPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_fromList || e.PropertyName != nameof(RepositoryViewModel.SelectedFile))
            return;
        if (sender is RepositoryViewModel vm)
            ApplySelectedFile(vm.SelectedFile);
    }

    private void ApplySelectedFile(FileRowViewModel? file)
    {
        if (ReferenceEquals(FileList.SelectedItem, file))
            return;
        if (file is not null && FileList.SelectedItems is { Count: > 1 } selected && selected.Contains(file))
            return;
        FileList.SelectedItem = file;
    }

    private void OnPreserveFileScroll(Action update)
    {
        var scroll = FileScroll();
        var anchors = CaptureFileAnchors(scroll);
        var offset = scroll?.Offset ?? default;
        var restoreAutoScroll = FileList.AutoScrollToSelectedItem;
        FileList.AutoScrollToSelectedItem = false;
        try
        {
            update();
        }
        finally
        {
            Dispatcher.UIThread.Post(
                () => FinishFileScroll(anchors, offset, restoreAutoScroll, pass: 0),
                DispatcherPriority.Loaded);
        }
    }

    private void FinishFileScroll(List<FileAnchor> anchors, Vector offset, bool restoreAutoScroll, int pass)
    {
        var scroll = FileScroll();
        if (scroll is null)
        {
            FileList.AutoScrollToSelectedItem = restoreAutoScroll;
            return;
        }

        if (pass == 0)
        {
            scroll.Offset = offset;
            Dispatcher.UIThread.Post(
                () => FinishFileScroll(anchors, offset, restoreAutoScroll, pass: 1),
                DispatcherPriority.Loaded);
            return;
        }

        var corrected = scroll.Offset;
        foreach (var anchor in anchors)
        {
            if (FindContainer(anchor) is not { } container)
                continue;
            var point = container.TranslatePoint(default, scroll);
            if (point is null)
                continue;
            var delta = point.Value.Y - anchor.Top;
            corrected = new Vector(scroll.Offset.X, Math.Max(0, scroll.Offset.Y + delta));
            if (Math.Abs(delta) > 0.5)
                scroll.Offset = corrected;
            else
                corrected = scroll.Offset;
            break;
        }

        FileList.AutoScrollToSelectedItem = restoreAutoScroll;
        var hold = corrected;
        Dispatcher.UIThread.Post(() =>
        {
            var later = FileScroll();
            if (later is not null)
                later.Offset = hold;
        }, DispatcherPriority.Background);
    }

    private List<FileAnchor> CaptureFileAnchors(ScrollViewer? scroll)
    {
        var anchors = new List<FileAnchor>();
        if (scroll is null)
            return anchors;
        foreach (var container in FileList.GetRealizedContainers().OfType<Control>())
        {
            if (FileList.ItemFromContainer(container) is not FileRowViewModel row)
                continue;
            var point = container.TranslatePoint(default, scroll);
            if (point is null)
                continue;
            var top = point.Value.Y;
            if (top + container.Bounds.Height <= 0 || top >= scroll.Bounds.Height)
                continue;
            anchors.Add(new FileAnchor(row.IsHeader, row.IsHeader ? row.Label : row.Path, row.FromStagedList, top));
        }

        anchors.Sort(static (left, right) => left.Top.CompareTo(right.Top));
        return anchors;
    }

    private Control? FindContainer(FileAnchor anchor)
    {
        foreach (var container in FileList.GetRealizedContainers().OfType<Control>())
        {
            if (FileList.ItemFromContainer(container) is not FileRowViewModel row)
                continue;
            if (row.IsHeader)
            {
                if (anchor.Header && row.Label == anchor.Key)
                    return container;
                continue;
            }

            if (!anchor.Header && row.Path == anchor.Key && row.FromStagedList == anchor.FromStaged)
                return container;
        }

        return null;
    }

    private ScrollViewer? FileScroll() =>
        FileList.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault();

    private void OnMenuOpening(object? sender, CancelEventArgs e)
    {
        MenuOpen.OnOpening(sender, e);
        if (sender is not ContextMenu menu)
            return;
        // Avalonia raises Opening before the menu has a placement target. The row is the
        // border that owns this menu, which is already on screen.
        if (MenuRow(menu) is not { IsHeader: false } row)
            return;
        if (DataContext is not RepositoryViewModel vm)
            return;

        // The highlight on screen is the selection these items act on.
        var shown = new List<FileRowViewModel>();
        if (FileList.SelectedItems is not null)
        {
            foreach (var item in FileList.SelectedItems)
            {
                if (item is FileRowViewModel selected && !selected.IsHeader)
                    shown.Add(selected);
            }
        }

        vm.NoteFileSelection(vm.SelectedFile, shown);

        // Stage, Unstage, Discard, and Delete stay on the clicked file. The selected
        // items appear when more than one selected file can take that action.
        if (Item(menu, "stage-selected") is { } stageSelected)
            stageSelected.Header = vm.StageSelectionLabel(row);
        Show(menu, "stage-selected", vm.StageSelectionCommand, row);
        Show(menu, "unstage-selected", vm.UnstageSelectionCommand, row);
        Show(menu, "discard-selected", vm.DiscardSelectedChangesCommand, row);
        Show(menu, "delete-selected", vm.DeleteSelectedFilesCommand, row);

        var copiesSelection = vm.CopyUsesSelection(row);
        ShowCopy(menu, "copy-path", vm.CopyPathsLabel(row), vm.CopyPathsCommand, row, shortcut: false);
        ShowCopy(menu, "copy-full-path", vm.CopyFullPathsLabel(row), vm.CopyFullPathsCommand, row, copiesSelection);
        if (menu.Items.OfType<Separator>().FirstOrDefault(item => item.Tag as string == "copy-separator") is { } separator)
        {
            var path = Item(menu, "copy-path");
            var full = Item(menu, "copy-full-path");
            separator.IsVisible = path is { IsVisible: true } || full is { IsVisible: true };
        }
    }

    private void OnFileListGotFocus(object? sender, FocusChangedEventArgs e)
    {
        if (DataContext is RepositoryViewModel vm)
            vm.NoteCopySurface(files: false);
    }

    private void OnFileKeyDown(object? sender, KeyEventArgs e)
    {
        if (!AppGestures.Matches(e, Key.C) || DataContext is not RepositoryViewModel vm)
            return;
        vm.NoteCopySurface(files: false);
        if (!vm.CopyFullPathsCommand.CanExecute(null))
            return;
        e.Handled = true;
        vm.CopyFullPathsCommand.Execute(null);
    }

    private FileRowViewModel? MenuRow(ContextMenu menu)
    {
        if (menu.PlacementTarget?.DataContext is FileRowViewModel placed)
            return placed;
        if (menu.DataContext is FileRowViewModel current)
            return current;
        foreach (var border in FileList.GetVisualDescendants().OfType<Border>())
        {
            if (ReferenceEquals(border.ContextMenu, menu))
                return border.DataContext as FileRowViewModel;
        }

        return null;
    }

    private static void Show(ContextMenu menu, string tag, ICommand command, FileRowViewModel row)
    {
        if (Item(menu, tag) is not { } item)
            return;
        item.CommandParameter = row;
        item.Command = command;
        item.IsVisible = command.CanExecute(row);
    }

    private static void ShowCopy(ContextMenu menu, string tag, string header, ICommand command, object parameter, bool shortcut)
    {
        if (Item(menu, tag) is not { } item)
            return;
        item.Header = header;
        item.CommandParameter = parameter;
        item.Command = command;
        item.IsVisible = command.CanExecute(parameter);
        item.InputGesture = shortcut ? AppGestures.CommandKey(Key.C) : null;
    }

    private static MenuItem? Item(ContextMenu menu, string tag) =>
        menu.Items.OfType<MenuItem>().FirstOrDefault(item => item.Tag as string == tag);
}
