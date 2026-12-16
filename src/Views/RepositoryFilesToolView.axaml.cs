using System.ComponentModel;
using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Sextant.ViewModels;
using Sextant;

namespace Sextant.Views;

public partial class RepositoryFilesToolView : UserControl
{
    public RepositoryFilesToolView()
    {
        InitializeComponent();
    }

    private void OnRepositoryDirectoryExpand(object? sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is Button { DataContext: RepositoryFileTreeItem item } && DataContext is RepositoryViewModel vm)
            vm.ToggleRepositoryDirectory(item);
    }

    private void OnLocationExpandDoubleTapped(object? sender, TappedEventArgs e) => e.Handled = true;

    /// <summary>A click on a changed file opens its section in the diff and focuses that dock.</summary>
    private async void OnRepositoryFilePointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (e.InitialPressMouseButton != MouseButton.Left)
            return;
        if (e.KeyModifiers != KeyModifiers.None)
            return;
        // A press on the expand arrow or context menu is not a request to reveal the file.
        if (e.Source is Visual source && source.FindAncestorOfType<Button>(includeSelf: true) is not null)
            return;
        if (DataContext is not RepositoryViewModel vm || !vm.RepositoryFilesChangesOnly)
            return;
        if (vm.SelectedRepositoryFile is { IsDirectory: false } item)
            await vm.RevealChangedFileInDiffAsync(item.Path);
    }

    private void OnRepositoryFileDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (e.Source is Visual source && source.FindAncestorOfType<Button>(includeSelf: true) is not null)
            return;
        if (DataContext is RepositoryViewModel vm && vm.SelectedRepositoryFile is { IsDirectory: true } item)
        {
            vm.ToggleRepositoryDirectory(item);
            e.Handled = true;
        }
    }

    private void OnRepositoryFilesGotFocus(object? sender, FocusChangedEventArgs e)
    {
        if (DataContext is RepositoryViewModel vm)
            vm.NoteCopySurface(files: true);
    }

    private async void OnRepositoryFileKeyDown(object? sender, KeyEventArgs e)
    {
        if (DataContext is not RepositoryViewModel vm)
            return;
        if (AppGestures.Matches(e, Key.C))
        {
            vm.NoteCopySurface(files: true);
            if (!vm.CopyRepositoryFullPathsCommand.CanExecute(null))
                return;
            e.Handled = true;
            vm.CopyRepositoryFullPathsCommand.Execute(null);
            return;
        }

        if (vm.SelectedRepositoryFile is not { } item)
            return;
        if (e.Key == Key.Delete && e.KeyModifiers == KeyModifiers.None)
        {
            e.Handled = true;
            await vm.RemoveSelectedRepositoryFilesAsync();
        }
        else if (e.Key == Key.Right && item.IsDirectory && !item.IsExpanded
            || e.Key == Key.Left && item.IsDirectory && item.IsExpanded)
        {
            vm.ToggleRepositoryDirectory(item);
            e.Handled = true;
        }
        else if (e.Key == Key.Left && item.Depth > 0)
        {
            var parent = item.Path[..item.Path.LastIndexOf('/')];
            vm.SelectedRepositoryFile = vm.RepositoryFileTree.FirstOrDefault(row => row.IsDirectory && row.Path == parent);
            e.Handled = true;
        }
    }

    private void OnMenuOpening(object? sender, CancelEventArgs e)
    {
        MenuOpen.OnOpening(sender, e);
        if (e.Cancel || sender is not ContextMenu menu || DataContext is not RepositoryViewModel vm)
            return;
        if (MenuRow(menu) is not { } row)
            return;
        ShowCopy(menu, "copy-path", vm.CopyRepositoryPathsLabel(row), vm.CopyRepositoryPathsCommand, row, shortcut: false);
        ShowCopy(menu, "copy-full-path", vm.CopyRepositoryFullPathsLabel(row), vm.CopyRepositoryFullPathsCommand, row, vm.RepositoryCopyUsesSelection(row));
    }

    private RepositoryFileTreeItem? MenuRow(ContextMenu menu)
    {
        if (menu.PlacementTarget?.DataContext is RepositoryFileTreeItem placed)
            return placed;
        if (menu.DataContext is RepositoryFileTreeItem current)
            return current;
        foreach (var border in RepositoryFileList.GetVisualDescendants().OfType<Border>())
        {
            if (ReferenceEquals(border.ContextMenu, menu))
                return border.DataContext as RepositoryFileTreeItem;
        }

        return null;
    }

    private static void ShowCopy(ContextMenu menu, string tag, string header, ICommand command, object parameter, bool shortcut)
    {
        var item = menu.Items.OfType<MenuItem>().FirstOrDefault(candidate => candidate.Tag as string == tag);
        if (item is null)
            return;
        item.Header = header;
        item.CommandParameter = parameter;
        item.Command = command;
        item.IsVisible = command.CanExecute(parameter);
        item.InputGesture = shortcut ? AppGestures.CommandKey(Key.C) : null;
    }
}
