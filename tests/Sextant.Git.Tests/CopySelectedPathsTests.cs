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
using Sextant.Git.Workspace;
using Sextant.Services;
using Sextant.ViewModels;
using Sextant.Views;

namespace Sextant.Git.Tests;

[Collection(HeadlessCollection.Name)]
public class CopySelectedPathsTests
{
    [Fact]
    public async Task Changes_list_copies_one_absolute_path_per_selected_row()
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(App));
        using var repo = new TempRepo();
        repo.WriteFile("a.txt", "one\n");
        repo.WriteFile("b.txt", "one\n");
        repo.WriteFile("old.txt", "one\n");
        repo.CommitAll("first");
        repo.WriteFile("a.txt", "staged\n");
        repo.Run("add", "a.txt");
        repo.WriteFile("a.txt", "unstaged\n");
        repo.WriteFile("b.txt", "dirty\n");
        repo.Run("mv", "old.txt", "renamed.txt");
        repo.WriteFile("new.txt", "new\n");
        var dialogs = new ClipboardDialogs();

        await session.Dispatch(async () =>
        {
            var vm = new RepositoryViewModel(new CopyHost(repo.Git, dialogs), repo.Directory);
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
                var hotkeys = ToRaw(ApplicationHotkeys());

                var stagedA = Row(vm, "a.txt", staged: true);
                var unstagedA = Row(vm, "a.txt");
                var unstagedB = Row(vm, "b.txt");
                var untracked = Row(vm, "new.txt");
                Click(window, list, untracked, RawInputModifiers.None);
                Click(window, list, unstagedB, hotkeys);
                Click(window, list, unstagedA, hotkeys);
                Click(window, list, stagedA, hotkeys);

                Assert.True(list.Focus());
                window.KeyPress(Key.C, CommandModifier(), PhysicalKey.C, null);
                Dispatcher.UIThread.RunJobs();
                await Await(vm.CopyFullPathsCommand.ExecutionTask);

                var fullA = DesktopOpen.FullPath(repo.Directory, "a.txt");
                var fullB = DesktopOpen.FullPath(repo.Directory, "b.txt");
                var fullNew = DesktopOpen.FullPath(repo.Directory, "new.txt");
                Assert.NotNull(fullA);
                Assert.NotNull(fullB);
                Assert.NotNull(fullNew);
                Assert.Equal(string.Join(Environment.NewLine, [fullA, fullA, fullB, fullNew]), dialogs.Text);

                var menu = OpenMenu(list, stagedA);
                Assert.Contains("Copy paths", Headers(menu));
                Assert.Contains("Copy full paths", Headers(menu));
                Assert.Equal(AppGestures.CommandKey(Key.C), Item(menu, "Copy full paths").InputGesture);
                await Run(menu, "Copy paths");
                Assert.Equal(string.Join(Environment.NewLine, ["a.txt", "a.txt", "b.txt", "new.txt"]), dialogs.Text);

                var renamed = Row(vm, "renamed.txt", staged: true);
                var outside = OpenMenu(list, renamed);
                Assert.Contains("Copy path", Headers(outside));
                Assert.Contains("Copy full path", Headers(outside));
                Assert.DoesNotContain("Copy paths", Headers(outside));
                Assert.DoesNotContain("Copy full paths", Headers(outside));
                Assert.Null(Item(outside, "Copy full path").InputGesture);
                await Run(outside, "Copy path");
                Assert.Equal("renamed.txt", dialogs.Text);
                await vm.CopyFullPathsCommand.ExecuteAsync(renamed);
                var fullRenamed = DesktopOpen.FullPath(repo.Directory, "renamed.txt");
                Assert.Equal(fullRenamed, dialogs.Text);
                Assert.DoesNotContain("old.txt", dialogs.Text, StringComparison.Ordinal);

                Click(window, list, unstagedB, RawInputModifiers.None);
                window.KeyPress(Key.C, CommandModifier(), PhysicalKey.C, null);
                Dispatcher.UIThread.RunJobs();
                await Await(vm.CopyFullPathsCommand.ExecutionTask);
                Assert.Equal(fullB, dialogs.Text);
                Assert.DoesNotContain('\n', dialogs.Text);
                Assert.DoesNotContain('\r', dialogs.Text);

                list.SelectedItems!.Clear();
                Dispatcher.UIThread.RunJobs();
                var kept = dialogs.Text;
                window.KeyPress(Key.C, CommandModifier(), PhysicalKey.C, null);
                Dispatcher.UIThread.RunJobs();
                await Await(vm.CopyFullPathsCommand.ExecutionTask);
                Assert.Equal(kept, dialogs.Text);

                var commit = view.GetVisualDescendants().OfType<TextBox>().Single(box => box.Name == "CommitMessageInput");
                commit.Text = "hello";
                Assert.True(commit.Focus());
                commit.SelectionStart = 0;
                commit.SelectionEnd = commit.Text.Length;
                window.KeyPress(Key.C, CommandModifier(), PhysicalKey.C, null);
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(kept, dialogs.Text);
            }
            finally
            {
                window?.Close();
                await vm.DisposeAsync();
            }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task Command_palette_copies_the_same_absolute_paths()
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(App));
        using var repo = new TempRepo();
        repo.WriteFile("a.txt", "one\n");
        repo.WriteFile("b.txt", "one\n");
        repo.CommitAll("first");
        repo.WriteFile("a.txt", "staged\n");
        repo.Run("add", "a.txt");
        repo.WriteFile("a.txt", "unstaged\n");
        repo.WriteFile("b.txt", "dirty\n");
        repo.WriteFile("new.txt", "new\n");
        var dialogs = new ClipboardDialogs();
        var store = new WorkspaceStore(Path.Combine(repo.Directory, ".git", "sextant-workspace"));
        var main = new MainViewModel(store, store.LoadWorkspace(), new AppSettings { GitExecutable = repo.Git, ReopenTabs = false }, new GitProcessRunner())
        {
            GitExecutable = repo.Git,
            GitReady = true,
        };
        main.Attach(dialogs);

        await session.Dispatch(async () =>
        {
            var tab = new RepositoryViewModel(main, repo.Directory);
            main.Tabs.Add(tab);
            main.ActiveTab = tab;
            try
            {
                await tab.EnsureLoadedAsync();
                tab.NoteFileSelection(null, []);
                main.TogglePalette();
                Assert.DoesNotContain(main.PaletteMatches, item => item.Title == "Copy absolute paths");
                main.ClosePalette();

                var stagedA = tab.Files.Single(row => row.Path == "a.txt" && row.FromStagedList);
                var unstagedA = tab.Files.Single(row => row.Path == "a.txt" && !row.FromStagedList);
                var unstagedB = tab.Files.Single(row => row.Path == "b.txt" && !row.IsHeader);
                var untracked = tab.Files.Single(row => row.Path == "new.txt");
                tab.NoteFileSelection(untracked, [untracked, unstagedB, unstagedA, stagedA]);
                main.TogglePalette();
                var command = main.PaletteMatches.Single(item => item.Title == "Copy absolute paths");
                await command.Run();
                var fullA = DesktopOpen.FullPath(repo.Directory, "a.txt");
                var fullB = DesktopOpen.FullPath(repo.Directory, "b.txt");
                var fullNew = DesktopOpen.FullPath(repo.Directory, "new.txt");
                Assert.Equal(string.Join(Environment.NewLine, [fullA, fullA, fullB, fullNew]), dialogs.Text);
            }
            finally
            {
                await tab.DisposeAsync();
                await main.Shutdown();
            }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task Files_tree_copies_selected_rows_without_expanding_directories()
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(App));
        using var repo = new TempRepo();
        repo.WriteFile("a.txt", "a\n");
        repo.WriteFile("b.txt", "b\n");
        repo.WriteFile("docs/keep.txt", "keep\n");
        repo.CommitAll("first");
        var dialogs = new ClipboardDialogs();

        await session.Dispatch(async () =>
        {
            var vm = new RepositoryViewModel(new CopyHost(repo.Git, dialogs), repo.Directory);
            Window? window = null;
            try
            {
                await vm.EnsureLoadedAsync();
                await vm.ShowRepositoryFilesTabCommand.ExecuteAsync(null);
                var view = new RepositoryView { DataContext = vm, Width = 1600, Height = 800 };
                window = new Window { Content = view, Width = 1600, Height = 800 };
                window.Show();
                view.UpdateLayout();
                Dispatcher.UIThread.RunJobs();

                var docs = vm.RepositoryFileTree.Single(item => item.IsDirectory && item.Path == "docs");
                var a = vm.RepositoryFileTree.Single(item => item.Path == "a.txt");
                var b = vm.RepositoryFileTree.Single(item => item.Path == "b.txt");
                vm.SelectedRepositoryFiles.Clear();
                vm.SelectedRepositoryFiles.Add(b);
                vm.SelectedRepositoryFiles.Add(a);
                vm.SelectedRepositoryFiles.Add(docs);
                vm.NoteCopySurface(files: true);

                var list = view.GetVisualDescendants().OfType<RepositoryFilesToolView>().Single()
                    .FindControl<ListBox>("RepositoryFileList");
                Assert.NotNull(list);
                Assert.True(list.Focus());
                window.KeyPress(Key.C, CommandModifier(), PhysicalKey.C, null);
                Dispatcher.UIThread.RunJobs();
                await Await(vm.CopyRepositoryFullPathsCommand.ExecutionTask);

                var fullDocs = DesktopOpen.FullPath(repo.Directory, "docs");
                var fullA = DesktopOpen.FullPath(repo.Directory, "a.txt");
                var fullB = DesktopOpen.FullPath(repo.Directory, "b.txt");
                Assert.Equal(string.Join(Environment.NewLine, [fullDocs, fullA, fullB]), dialogs.Text);
                Assert.DoesNotContain("keep.txt", dialogs.Text, StringComparison.Ordinal);

                list.ScrollIntoView(a);
                list.UpdateLayout();
                Dispatcher.UIThread.RunJobs();
                var container = list.ContainerFromItem(a) as ListBoxItem;
                Assert.NotNull(container);
                var border = container.GetVisualDescendants().OfType<Border>().Single(item => item.ContextMenu is not null);
                border.RaiseEvent(new ContextRequestedEventArgs());
                Dispatcher.UIThread.RunJobs();
                var menu = border.ContextMenu!;
                Assert.True(menu.IsOpen);
                Assert.Contains("Copy paths", Headers(menu));
                Assert.Contains("Copy full paths", Headers(menu));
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

    private static ContextMenu OpenMenu(ListBox list, FileRowViewModel row)
    {
        list.ScrollIntoView(row);
        list.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
        var container = list.ContainerFromItem(row) as ListBoxItem;
        Assert.NotNull(container);
        var border = container.GetVisualDescendants().OfType<Border>().Single(item => item.ContextMenu is not null);
        border.RaiseEvent(new ContextRequestedEventArgs());
        Dispatcher.UIThread.RunJobs();
        Assert.True(border.ContextMenu!.IsOpen);
        return border.ContextMenu;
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

    private static Task Await(Task? task) => task ?? Task.CompletedTask;

    private static KeyModifiers ApplicationHotkeys()
    {
        var hotkeys = Application.Current?.PlatformSettings?.HotkeyConfiguration;
        Assert.NotNull(hotkeys);
        return hotkeys.CommandModifiers;
    }

    private static RawInputModifiers CommandModifier() =>
        AppGestures.Command == KeyModifiers.Meta ? RawInputModifiers.Meta : RawInputModifiers.Control;

    private static void Click(Window window, ListBox list, object item, RawInputModifiers modifiers)
    {
        list.ScrollIntoView(item);
        Dispatcher.UIThread.RunJobs();
        var row = list.ContainerFromItem(item) as ListBoxItem;
        Assert.NotNull(row);
        var point = row.TranslatePoint(new Point(36, row.Bounds.Height / 2), window);
        Assert.NotNull(point);
        window.MouseDown(point.Value, MouseButton.Left, modifiers);
        window.MouseUp(point.Value, MouseButton.Left, modifiers);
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

    private sealed class ClipboardDialogs : IDialogService
    {
        public string Text { get; private set; } = "";

        public Task CopyAsync(string text)
        {
            Text = text;
            return Task.CompletedTask;
        }

        public Task<bool> ConfirmAsync(string title, string message, string confirm = "OK") => Task.FromResult(false);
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
    }

    private sealed class CopyHost(string git, IDialogService dialogs) : IWorkspaceHost
    {
        public IDialogService? Dialogs { get; } = dialogs;
        public GitProcessRunner Runner { get; } = new();
        public string? GitExecutable { get; } = git;
        public string? MergeTool => null;
        public bool GitReady => true;
        public Task Activate(RepositoryViewModel tab) => Task.CompletedTask;
        public Task Close(RepositoryViewModel tab) => Task.CompletedTask;
        public void NoteLoaded(RepositoryViewModel tab) { }
        public void Save() { }
        public Task OpenRepositoryAsync(string path) => Task.CompletedTask;
    }
}
