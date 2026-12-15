using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CommunityToolkit.Mvvm.Input;
using Sextant;
using Sextant.Git;
using Sextant.Git.Models;
using Sextant.Services;
using Sextant.ViewModels;
using Sextant.Views;

namespace Sextant.Git.Tests;

[Collection(HeadlessCollection.Name)]
public class SelectedFileMenuTests
{
    [Fact]
    public async Task File_menu_stages_one_file_or_every_selected_file()
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(App));
        using var repo = new TempRepo();
        repo.WriteFile("a.txt", "one\n");
        repo.WriteFile("b.txt", "one\n");
        repo.WriteFile("c.txt", "one\n");
        repo.WriteFile("d.txt", "one\n");
        repo.WriteFile("old.txt", "one\n");
        repo.CommitAll("first");
        repo.WriteFile("a.txt", "A\n");
        repo.WriteFile("b.txt", "B\n");
        repo.WriteFile("c.txt", "C\n");
        repo.WriteFile("d.txt", "D\n");
        repo.Run("add", "d.txt");
        repo.Run("mv", "old.txt", "renamed.txt");
        repo.WriteFile("new.txt", "new\n");
        var dialogs = new MenuDialogs();

        await session.Dispatch(async () =>
        {
            var vm = new RepositoryViewModel(new MenuHost(repo.Git, dialogs), repo.Directory);
            Window? window = null;
            try
            {
                await vm.EnsureLoadedAsync();
                var view = new RepositoryView { DataContext = vm, Width = 1600, Height = 800 };
                window = new Window { Content = view, Width = 1600, Height = 800 };
                window.Show();
                view.UpdateLayout();
                Dispatcher.UIThread.RunJobs();
                var staging = view.GetVisualDescendants().OfType<StagingToolView>().Single();
                var list = staging.FindControl<ListBox>("FileList");
                Assert.NotNull(list);
                var hotkeys = ApplicationHotkeys();

                var a = Row(vm, "a.txt");
                var b = Row(vm, "b.txt");
                var c = Row(vm, "c.txt");
                Click(window, list, a, RawInputModifiers.None);
                Click(window, list, b, ToRaw(hotkeys));
                Assert.Equal(["a.txt", "b.txt"], SelectedPaths(list));

                var selected = OpenMenu(list, a);
                Assert.Contains("Stage", Headers(selected));
                Assert.Contains("Stage selected", Headers(selected));
                Assert.Contains("Discard", Headers(selected));
                Assert.Contains("Discard selected", Headers(selected));
                Assert.DoesNotContain(Headers(selected), header => header is "Add" or "Add selected" or "Unstage selected" or "Delete selected");
                Assert.Same(a.StageCommand, Item(selected, "Stage").Command);
                Assert.Same(vm.StageSelectionCommand, Item(selected, "Stage selected").Command);
                Assert.Same(a, Item(selected, "Stage selected").CommandParameter);
                await Run(selected, "Stage");
                Assert.False(vm.HasBanner, vm.Banner);
                Assert.Contains(vm.Files, row => row.Path == "a.txt" && row.FromStagedList);
                Assert.Contains(vm.Files, row => row.Path == "b.txt" && !row.FromStagedList);
                Assert.Contains(vm.Files, row => row.Path == "c.txt" && !row.FromStagedList);

                b = Row(vm, "b.txt");
                c = Row(vm, "c.txt");
                Click(window, list, b, RawInputModifiers.None);
                Click(window, list, c, ToRaw(hotkeys));
                Click(window, list, b, RawInputModifiers.None, MouseButton.Right);
                Assert.Equal(["b.txt", "c.txt"], SelectedPaths(list));
                var staged = OpenMenu(list, b);
                Assert.Contains("Stage", Headers(staged));
                Assert.Contains("Stage selected", Headers(staged));
                await Run(staged, "Stage selected");
                Assert.False(vm.HasBanner, vm.Banner);
                Assert.Contains(vm.Files, row => row.Path == "b.txt" && row.FromStagedList);
                Assert.Contains(vm.Files, row => row.Path == "c.txt" && row.FromStagedList);
                Assert.Contains(vm.Files, row => row.Path == "new.txt" && row.Untracked);
                Assert.Equal("C\n", Read(repo, "c.txt"));

                var outside = OpenMenu(list, Row(vm, "new.txt"));
                Assert.Contains("Add", Headers(outside));
                Assert.DoesNotContain("Add selected", Headers(outside));
                Assert.DoesNotContain("Stage selected", Headers(outside));
                await Run(outside, "Add");
                Assert.Contains(vm.Files, row => row.Path == "new.txt" && row.FromStagedList);
                Assert.Contains(vm.Files, row => row.Path == "b.txt" && row.FromStagedList);
                Assert.Contains(vm.Files, row => row.Path == "c.txt" && row.FromStagedList);

                var kept = Row(vm, "d.txt", staged: true);
                var renamedRow = Row(vm, "renamed.txt", staged: true);
                Click(window, list, kept, RawInputModifiers.None);
                Click(window, list, renamedRow, ToRaw(hotkeys));
                dialogs.Accept = false;
                var declined = OpenMenu(list, kept);
                Assert.Contains("Unstage", Headers(declined));
                Assert.Contains("Unstage selected", Headers(declined));
                Assert.Contains("Discard selected", Headers(declined));
                Assert.DoesNotContain("Stage selected", Headers(declined));
                await Run(declined, "Discard selected");
                Assert.Equal("Discard selected", dialogs.Confirms[0].Title);
                Assert.Equal("Discard selected", dialogs.Confirms[0].Label);
                Assert.Contains("d.txt", dialogs.Confirms[0].Message, StringComparison.Ordinal);
                Assert.Contains("old.txt → renamed.txt", dialogs.Confirms[0].Message, StringComparison.Ordinal);
                Assert.DoesNotContain("a.txt", dialogs.Confirms[0].Message, StringComparison.Ordinal);
                Assert.Equal("D\n", Read(repo, "d.txt"));
                Assert.True(File.Exists(Path.Combine(repo.Directory, "renamed.txt")));

                dialogs.Accept = true;
                kept = Row(vm, "d.txt", staged: true);
                renamedRow = Row(vm, "renamed.txt", staged: true);
                Assert.Equal("old.txt → renamed.txt", renamedRow.Label);
                Click(window, list, kept, RawInputModifiers.None);
                Click(window, list, renamedRow, ToRaw(hotkeys));
                var discard = OpenMenu(list, renamedRow);
                await Run(discard, "Discard selected");
                Assert.False(vm.HasBanner, vm.Banner);
                Assert.Equal("one\n", Read(repo, "d.txt"));
                Assert.Equal("one\n", Read(repo, "old.txt"));
                Assert.False(File.Exists(Path.Combine(repo.Directory, "renamed.txt")));
                Assert.DoesNotContain(vm.Files, row => row.Path is "d.txt" or "renamed.txt");
                Assert.Equal("A\n", Read(repo, "a.txt"));

                a = Row(vm, "a.txt", staged: true);
                b = Row(vm, "b.txt", staged: true);
                Click(window, list, a, RawInputModifiers.None);
                Click(window, list, b, ToRaw(hotkeys));
                var unstage = OpenMenu(list, a);
                Assert.Contains("Unstage", Headers(unstage));
                Assert.Contains("Unstage selected", Headers(unstage));
                Assert.Same(vm.UnstageSelectionCommand, Item(unstage, "Unstage selected").Command);
                await Run(unstage, "Unstage selected");
                Assert.False(vm.HasBanner, vm.Banner);
                Assert.Contains(vm.Files, row => row.Path == "a.txt" && !row.FromStagedList);
                Assert.Contains(vm.Files, row => row.Path == "b.txt" && !row.FromStagedList);
                Assert.Equal("A\n", Read(repo, "a.txt"));
                Assert.Equal("B\n", Read(repo, "b.txt"));
                Assert.Contains(vm.Files, row => row.Path == "c.txt" && row.FromStagedList);

                var alone = OpenMenu(list, Row(vm, "c.txt", staged: true));
                Assert.Contains("Unstage", Headers(alone));
                Assert.Contains("Discard", Headers(alone));
                Assert.DoesNotContain("Unstage selected", Headers(alone));
                Assert.DoesNotContain("Stage selected", Headers(alone));
            }
            finally
            {
                window?.Close();
                await vm.DisposeAsync();
            }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task File_menu_deletes_or_stages_selected_untracked_files()
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(App));
        using var repo = new TempRepo();
        repo.WriteFile("tracked.txt", "one\n");
        repo.CommitAll("first");
        repo.WriteFile("tracked.txt", "changed\n");
        repo.WriteFile("extra.txt", "extra\n");
        repo.WriteFile("new.txt", "new\n");
        repo.WriteFile("notes/readme.txt", "inside\n");
        var dialogs = new MenuDialogs();

        await session.Dispatch(async () =>
        {
            var vm = new RepositoryViewModel(new MenuHost(repo.Git, dialogs), repo.Directory);
            Window? window = null;
            try
            {
                await vm.EnsureLoadedAsync();
                var view = new RepositoryView { DataContext = vm, Width = 1600, Height = 800 };
                window = new Window { Content = view, Width = 1600, Height = 800 };
                window.Show();
                view.UpdateLayout();
                Dispatcher.UIThread.RunJobs();
                var list = view.GetVisualDescendants().OfType<StagingToolView>().Single().FindControl<ListBox>("FileList");
                Assert.NotNull(list);
                var hotkeys = ApplicationHotkeys();

                var extra = Row(vm, "extra.txt");
                var added = Row(vm, "new.txt");
                Click(window, list, extra, RawInputModifiers.None);
                Click(window, list, added, ToRaw(hotkeys));
                var menu = OpenMenu(list, extra);
                Assert.Contains("Add", Headers(menu));
                Assert.Contains("Add selected", Headers(menu));
                Assert.Contains("Delete", Headers(menu));
                Assert.Contains("Delete selected", Headers(menu));
                Assert.DoesNotContain(Headers(menu), header => header is "Stage" or "Stage selected" or "Discard" or "Discard selected");
                Assert.Same(extra.StageCommand, Item(menu, "Add").Command);
                Assert.Same(vm.StageSelectionCommand, Item(menu, "Add selected").Command);

                dialogs.Accept = false;
                await Run(menu, "Delete selected");
                Assert.Equal("Delete selected", dialogs.Confirms[0].Title);
                Assert.Equal("Delete selected", dialogs.Confirms[0].Label);
                Assert.Contains("extra.txt", dialogs.Confirms[0].Message, StringComparison.Ordinal);
                Assert.Contains("new.txt", dialogs.Confirms[0].Message, StringComparison.Ordinal);
                Assert.DoesNotContain("notes/", dialogs.Confirms[0].Message, StringComparison.Ordinal);
                Assert.DoesNotContain("tracked.txt", dialogs.Confirms[0].Message, StringComparison.Ordinal);
                Assert.True(File.Exists(Path.Combine(repo.Directory, "extra.txt")));
                Assert.True(File.Exists(Path.Combine(repo.Directory, "new.txt")));

                menu = OpenMenu(list, Row(vm, "extra.txt"));
                await Run(menu, "Add");
                Assert.False(vm.HasBanner, vm.Banner);
                Assert.Contains(vm.Files, row => row.Path == "extra.txt" && row.FromStagedList && !row.Untracked);
                Assert.Contains(vm.Files, row => row.Path == "new.txt" && row.Untracked);
                Assert.Contains(vm.Files, row => row.Path == "notes/" && row.Untracked);

                added = Row(vm, "new.txt");
                var notesRow = Row(vm, "notes/");
                Click(window, list, added, RawInputModifiers.None);
                Click(window, list, notesRow, ToRaw(hotkeys));
                menu = OpenMenu(list, added);
                Assert.Contains("Add selected", Headers(menu));
                await Run(menu, "Add selected");
                Assert.False(vm.HasBanner, vm.Banner);
                Assert.Contains(vm.Files, row => row.Path == "new.txt" && row.FromStagedList && !row.Untracked);
                Assert.Contains(vm.Files, row => row.Path == "notes/readme.txt" && row.FromStagedList && !row.Untracked);
                Assert.DoesNotContain(vm.Files, row => row.Path == "notes/" && row.Untracked);
                Assert.Contains(vm.Files, row => row.Path == "extra.txt" && row.FromStagedList);
                Assert.DoesNotContain(vm.Files, row => row.Path == "tracked.txt" && row.FromStagedList);
                Assert.Equal("changed\n", Read(repo, "tracked.txt"));

                var tracked = Row(vm, "tracked.txt");
                repo.WriteFile("later.txt", "later\n");
                await vm.RefreshCommand.ExecuteAsync(null);
                tracked = Row(vm, "tracked.txt");
                var later = Row(vm, "later.txt");
                Click(window, list, tracked, RawInputModifiers.None);
                Click(window, list, later, ToRaw(hotkeys));
                var mixed = OpenMenu(list, later);
                Assert.Contains("Add", Headers(mixed));
                Assert.Contains("Stage selected", Headers(mixed));
                Assert.DoesNotContain("Add selected", Headers(mixed));
                await Run(mixed, "Stage selected");
                Assert.False(vm.HasBanner, vm.Banner);
                Assert.Contains(vm.Files, row => row.Path == "tracked.txt" && row.FromStagedList);
                Assert.Contains(vm.Files, row => row.Path == "later.txt" && row.FromStagedList && !row.Untracked);
                Assert.Equal("changed\n", Read(repo, "tracked.txt"));
                Assert.Equal("later\n", Read(repo, "later.txt"));
            }
            finally
            {
                window?.Close();
                await vm.DisposeAsync();
            }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task File_menu_discard_restores_a_partly_staged_file_from_head()
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(App));
        using var repo = new TempRepo();
        repo.WriteFile("both.txt", "one\n");
        repo.WriteFile("plain.txt", "base\n");
        repo.WriteFile("keep.txt", "keep\n");
        repo.CommitAll("first");
        repo.WriteFile("both.txt", "staged\n");
        repo.Run("add", "both.txt");
        repo.WriteFile("both.txt", "unstaged\n");
        repo.WriteFile("plain.txt", "changed\n");
        repo.WriteFile("keep.txt", "stay\n");
        var dialogs = new MenuDialogs { Accept = true };

        await session.Dispatch(async () =>
        {
            var vm = new RepositoryViewModel(new MenuHost(repo.Git, dialogs), repo.Directory);
            Window? window = null;
            try
            {
                await vm.EnsureLoadedAsync();
                var view = new RepositoryView { DataContext = vm, Width = 1600, Height = 800 };
                window = new Window { Content = view, Width = 1600, Height = 800 };
                window.Show();
                view.UpdateLayout();
                Dispatcher.UIThread.RunJobs();
                var list = view.GetVisualDescendants().OfType<StagingToolView>().Single().FindControl<ListBox>("FileList");
                Assert.NotNull(list);
                var hotkeys = ApplicationHotkeys();
                var both = Row(vm, "both.txt");
                var plain = Row(vm, "plain.txt");
                Click(window, list, both, RawInputModifiers.None);
                Click(window, list, plain, ToRaw(hotkeys));
                var menu = OpenMenu(list, both);
                Assert.Contains("Discard", Headers(menu));
                Assert.Contains("Discard selected", Headers(menu));
                await Run(menu, "Discard selected");
                Assert.False(vm.HasBanner, vm.Banner);
                Assert.Equal("one\n", Read(repo, "both.txt"));
                Assert.Equal("base\n", Read(repo, "plain.txt"));
                Assert.Equal("stay\n", Read(repo, "keep.txt"));
                Assert.DoesNotContain(vm.Files, row => row.Path is "both.txt" or "plain.txt");
                Assert.Contains(vm.Files, row => row.Path == "keep.txt" && !row.FromStagedList);
            }
            finally
            {
                window?.Close();
                await vm.DisposeAsync();
            }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task Conflict_menu_keeps_stage_and_does_not_offer_discard()
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(App));
        using var repo = new TempRepo();
        repo.WriteFile("a.txt", "base\n");
        repo.CommitAll("base");
        var trunk = repo.CurrentBranch();
        repo.Run("switch", "-c", "other");
        repo.WriteFile("a.txt", "other\n");
        repo.CommitAll("other");
        repo.Run("switch", trunk);
        repo.WriteFile("a.txt", "ours\n");
        repo.CommitAll("ours");
        try
        {
            repo.Run("merge", "--no-commit", "other");
        }
        catch (InvalidOperationException exception) when (exception.Message.Contains("exited 1", StringComparison.Ordinal))
        {
        }

        await session.Dispatch(async () =>
        {
            var vm = new RepositoryViewModel(new MenuHost(repo.Git, new MenuDialogs()), repo.Directory);
            Window? window = null;
            try
            {
                await vm.EnsureLoadedAsync();
                var conflict = vm.Files.Single(row => row.Path == "a.txt" && row.Kind == ChangeKind.Unmerged);
                var view = new RepositoryView { DataContext = vm, Width = 1600, Height = 800 };
                window = new Window { Content = view, Width = 1600, Height = 800 };
                window.Show();
                view.UpdateLayout();
                Dispatcher.UIThread.RunJobs();
                var list = view.GetVisualDescendants().OfType<StagingToolView>().Single().FindControl<ListBox>("FileList");
                Assert.NotNull(list);
                var menu = OpenMenu(list, conflict);
                Assert.Contains("Stage", Headers(menu));
                Assert.Contains("Resolve in editor", Headers(menu));
                Assert.DoesNotContain("Discard selected", Headers(menu));
                Assert.DoesNotContain("Stage selected", Headers(menu));
                Assert.DoesNotContain("Delete selected", Headers(menu));
                Assert.DoesNotContain("Unstage selected", Headers(menu));
            }
            finally
            {
                window?.Close();
                await vm.DisposeAsync();
            }
        }, CancellationToken.None);
    }

    private static FileRowViewModel Row(RepositoryViewModel vm, string path, bool staged = false) =>
        vm.Files.Single(row => row.Path == path && row.FromStagedList == staged && !row.IsHeader);

    private static string[] SelectedPaths(ListBox list) =>
        list.SelectedItems?.OfType<FileRowViewModel>().Where(row => !row.IsHeader).Select(row => row.Path).Order(StringComparer.Ordinal).ToArray()
        ?? [];

    private static ContextMenu OpenMenu(ListBox list, FileRowViewModel row)
    {
        list.ScrollIntoView(row);
        list.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
        var container = list.ContainerFromItem(row) as ListBoxItem;
        Assert.NotNull(container);
        var border = container.GetVisualDescendants().OfType<Border>().Single(item => item.ContextMenu is not null);
        var menu = border.ContextMenu!;
        // A real right-click raises ContextRequested. Opening runs before the menu has a placement target.
        border.RaiseEvent(new ContextRequestedEventArgs());
        Dispatcher.UIThread.RunJobs();
        Assert.True(menu.IsOpen);
        return menu;
    }

    private static string[] Headers(ContextMenu menu) =>
        menu.Items.OfType<MenuItem>().Where(item => item.IsVisible).Select(item => item.Header as string ?? "").ToArray();

    private static MenuItem Item(ContextMenu menu, string header) =>
        menu.Items.OfType<MenuItem>().Single(item => item.IsVisible && item.Header as string == header);

    private static async Task Run(ContextMenu menu, string header)
    {
        var item = Item(menu, header);
        var command = Assert.IsAssignableFrom<IAsyncRelayCommand>(item.Command);
        menu.Close();
        await command.ExecuteAsync(item.CommandParameter);
        Dispatcher.UIThread.RunJobs();
    }

    private static string Read(TempRepo repo, string name) =>
        File.ReadAllText(Path.Combine(repo.Directory, name)).Replace("\r\n", "\n", StringComparison.Ordinal);

    private static KeyModifiers ApplicationHotkeys()
    {
        var hotkeys = Application.Current?.PlatformSettings?.HotkeyConfiguration;
        Assert.NotNull(hotkeys);
        return hotkeys.CommandModifiers;
    }

    private static void Click(Window window, ListBox list, object item, RawInputModifiers modifiers, MouseButton button = MouseButton.Left)
    {
        list.ScrollIntoView(item);
        Dispatcher.UIThread.RunJobs();
        var row = list.ContainerFromItem(item) as ListBoxItem;
        Assert.NotNull(row);
        var point = row.TranslatePoint(new Point(36, row.Bounds.Height / 2), window);
        Assert.NotNull(point);
        window.MouseDown(point.Value, button, modifiers);
        window.MouseUp(point.Value, button, modifiers);
        Dispatcher.UIThread.RunJobs();
    }

    private static RawInputModifiers ToRaw(KeyModifiers modifiers)
    {
        var raw = RawInputModifiers.None;
        if (modifiers.HasFlag(KeyModifiers.Alt))
            raw |= RawInputModifiers.Alt;
        if (modifiers.HasFlag(KeyModifiers.Control))
            raw |= RawInputModifiers.Control;
        if (modifiers.HasFlag(KeyModifiers.Shift))
            raw |= RawInputModifiers.Shift;
        if (modifiers.HasFlag(KeyModifiers.Meta))
            raw |= RawInputModifiers.Meta;
        return raw;
    }

    private sealed class MenuDialogs : IDialogService
    {
        public bool Accept { get; set; }

        public List<(string Title, string Message, string Label)> Confirms { get; } = [];

        public Task<bool> ConfirmAsync(string title, string message, string confirm = "OK")
        {
            Confirms.Add((title, message, confirm));
            return Task.FromResult(Accept);
        }

        public Task<string?> PromptAsync(string title, string prompt, string initial = "", bool allowEmpty = false) => Task.FromResult<string?>(null);
        public Task<string?> PickFolderAsync(string title, string? startDirectory = null) => Task.FromResult<string?>(null);
        public Task<string?> PickGitExecutableAsync() => Task.FromResult<string?>(null);
        public Task<string?> PromptSecretAsync(string title, string prompt) => Task.FromResult<string?>(null);
        public Task<string?> SaveFileAsync(string title, string suggestedName) => Task.FromResult<string?>(null);
        public Task<string?> PickFileAsync(string title, string typeName, IReadOnlyList<string> patterns) => Task.FromResult<string?>(null);
        public Task<CloneRequest?> PromptCloneAsync() => Task.FromResult<CloneRequest?>(null);
        public Task<string?> PickAsync(string title, string prompt, IReadOnlyList<string> options) => Task.FromResult<string?>(null);
        public Task<PerformanceChoice?> ConfirmPerformanceAsync(PerformanceSuggestion suggestion) => Task.FromResult<PerformanceChoice?>(null);
        public Task<IReadOnlyList<RebaseStep>?> EditRebaseAsync(IReadOnlyList<RebaseStep> steps) => Task.FromResult<IReadOnlyList<RebaseStep>?>(null);
        public Task<SettingsDraft?> EditSettingsAsync(SettingsDraft current) => Task.FromResult<SettingsDraft?>(null);
        public Task ShowAboutAsync() => Task.CompletedTask;
        public Task CopyAsync(string text) => Task.CompletedTask;
    }

    private sealed class MenuHost(string git, IDialogService dialogs) : IWorkspaceHost
    {
        public IDialogService? Dialogs { get; } = dialogs;

        public GitProcessRunner Runner { get; } = new();

        public string? GitExecutable { get; } = git;

        public string? MergeTool => null;

        public bool GitReady => true;

        public Task Activate(RepositoryViewModel tab) => Task.CompletedTask;

        public Task Close(RepositoryViewModel tab) => Task.CompletedTask;

        public void NoteLoaded(RepositoryViewModel tab)
        {
        }

        public void Save()
        {
        }

        public Task OpenRepositoryAsync(string path) => Task.CompletedTask;
    }
}
