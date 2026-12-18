using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Threading;
using Avalonia.VisualTree;
using AvaloniaEdit;
using AvaloniaEdit.Document;
using AvaloniaEdit.Rendering;
using Sextant.Git;
using Sextant.Services;
using Sextant.ViewModels;
using Sextant.Views;

namespace Sextant.Git.Tests;

[Collection(HeadlessCollection.Name)]
public class DiffScrollTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_wide_diff_line_stays_whole(bool sideBySide)
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(App));
        using var repo = new TempRepo();
        var body = new string('x', 400) + "TAIL";
        repo.WriteFile("wide.txt", "short\n");
        repo.CommitAll("first");
        repo.WriteFile("wide.txt", body + "\n");

        await session.Dispatch(async () =>
        {
            var vm = new RepositoryViewModel(new ScrollHost(repo.Git), repo.Directory);
            try
            {
                await vm.EnsureLoadedAsync();
                await vm.ApplyDiffPreferences(sideBySide, ignoreWhitespace: false);
                var file = vm.Files.Single(row => row.Path == "wide.txt" && !row.FromStagedList);
                vm.SelectedFile = file;
                await vm.LoadSelectedFileCommand.ExecuteAsync(file);
                var lines = vm.DiffRows.OfType<DiffEditorRow>().SelectMany(row => row.Lines.Concat(row.RightLines)).ToList();
                Assert.Equal(body, lines.Single(line => line.Text.Contains('T')).Text);
                Assert.DoesNotContain(lines, line => line.Continues);
            }
            finally
            {
                await vm.DisposeAsync();
            }

            return 0;
        }, CancellationToken.None);
    }

    [Fact]
    public async Task Each_wide_editor_has_its_own_scrollbar_and_a_short_one_does_not()
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(App));
        await session.Dispatch(async () =>
        {
            var body = new string('a', 360) + "TAIL";
            var vm = new RepositoryViewModel(new ScrollHost(), "C:\\repo");
            var wide = new DiffEditorRow
            {
                Path = "wide.txt",
                Lines = [new EditorLine { Text = body, OldNumber = "1", NewNumber = "1" }],
            };
            var narrow = new DiffEditorRow
            {
                Path = "short.txt",
                Lines = [new EditorLine { Text = "hi", OldNumber = "1", NewNumber = "1" }],
            };
            vm.DiffRows.Add(wide);
            vm.DiffRows.Add(narrow);
            var view = new RepositoryView { DataContext = vm, Width = 1100, Height = 700 };
            var window = new Window { Content = view, Width = 1100, Height = 700 };
            window.Show();
            try
            {
                var editor = Show(view, wide);
                var bar = HorizontalBar(editor);
                Assert.NotNull(bar);
                Assert.Null(view.FindControl<ScrollBar>("SideBar"));
                Assert.Equal(ScrollBarVisibility.Disabled, ScrollViewer.GetHorizontalScrollBarVisibility(view.FindControl<CopyListBox>("DiffList")!));
                Assert.Equal(ScrollBarVisibility.Auto, editor.HorizontalScrollBarVisibility);
                Assert.True(bar.IsEffectivelyVisible, "bar hidden");
                Assert.True(bar.Bounds.Height > 4, "bar height " + bar.Bounds.Height);
                var document = editor.Document;
                Assert.NotNull(document);
                Assert.Equal(1, document.LineCount);
                Assert.Equal(body, document.Text);

                var textBottom = Bottom(editor.TextArea.TextView, view);
                var barTop = Top(bar, view);
                Assert.True(barTop >= textBottom - 1, $"bar {barTop} covers text ending at {textBottom}");

                var marginX = X(editor.TextArea.LeftMargins[0], view);
                bar.Value = bar.Maximum;
                Settle(view);
                Assert.True(editor.HorizontalOffset > 20, Describe(editor));
                Assert.InRange(X(editor.TextArea.LeftMargins[0], view), marginX - 1, marginX + 1);

                var tail = document.GetLineByNumber(1);
                var point = editor.TextArea.TextView.GetVisualPosition(
                    new TextViewPosition(tail.LineNumber, tail.Length + 1),
                    VisualYPosition.TextMiddle);
                var visibleX = point.X - editor.HorizontalOffset;
                Assert.InRange(visibleX, 0, editor.ViewportWidth + 4);

                var kept = editor.HorizontalOffset;
                editor.Select(document.TextLength - 4, 4);
                Settle(view);
                Assert.Equal("TAIL", editor.SelectedText);
                Assert.True(editor.HorizontalOffset > 20, Describe(editor));
                Assert.True(editor.HorizontalOffset + 1 >= kept, Describe(editor));

                var shortEditor = Show(view, narrow);
                Assert.Null(HorizontalBar(shortEditor));
            }
            finally
            {
                window.Close();
                await vm.DisposeAsync();
            }

            return 0;
        }, CancellationToken.None);
    }

    [Fact]
    public async Task Side_by_side_columns_scroll_on_their_own()
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(App));
        await session.Dispatch(async () =>
        {
            var left = new string('L', 280) + "LEFT";
            var right = new string('R', 280) + "RIGHT";
            var vm = new RepositoryViewModel(new ScrollHost(), "C:\\repo");
            var row = new DiffEditorRow
            {
                Path = "wide.txt",
                SideBySide = true,
                Lines = [new EditorLine { Text = left, OldNumber = "1" }],
                RightLines = [new EditorLine { Text = right, NewNumber = "1" }],
            };
            vm.DiffRows.Add(row);
            var view = new RepositoryView { DataContext = vm, Width = 1100, Height = 700 };
            var window = new Window { Content = view, Width = 1100, Height = 700 };
            window.Show();
            try
            {
                Settle(view);
                var host = view.GetVisualDescendants().OfType<DiffTextHost>().Single(item => ReferenceEquals(item.Editor, row));
                var editors = host.GetVisualDescendants().OfType<TextEditor>().ToArray();
                Assert.Equal(2, editors.Length);
                var leftBar = HorizontalBar(editors[0]);
                var rightBar = HorizontalBar(editors[1]);
                Assert.NotNull(leftBar);
                Assert.NotNull(rightBar);
                Assert.False(ReferenceEquals(leftBar, rightBar));
                leftBar.Value = leftBar.Maximum;
                Settle(view);
                Assert.True(editors[0].HorizontalOffset > 20, Describe(editors[0]));
                Assert.True(editors[1].HorizontalOffset < 1, Describe(editors[1]));
                rightBar.Value = rightBar.Maximum;
                Settle(view);
                Assert.True(editors[1].HorizontalOffset > 20, Describe(editors[1]));
                Assert.True(editors[0].HorizontalOffset > 20, Describe(editors[0]));
                editors[1].Select(editors[1].Document!.TextLength - 5, 5);
                Assert.Equal("RIGHT", editors[1].SelectedText);
            }
            finally
            {
                window.Close();
                await vm.DisposeAsync();
            }

            return 0;
        }, CancellationToken.None);
    }

    private static TextEditor Show(RepositoryView view, DiffEditorRow row)
    {
        TextEditor? editor = null;
        for (var pass = 0; pass < 20 && editor is null; pass++)
        {
            view.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
            editor = view.GetVisualDescendants().OfType<DiffTextHost>()
                .FirstOrDefault(host => ReferenceEquals(host.Editor, row))
                ?.GetVisualDescendants().OfType<TextEditor>().FirstOrDefault();
        }

        Assert.NotNull(editor);
        Settle(view);
        return editor;
    }

    private static ScrollBar? HorizontalBar(TextEditor editor) =>
        editor.GetVisualDescendants().OfType<ScrollBar>()
            .FirstOrDefault(bar => bar.Orientation == Avalonia.Layout.Orientation.Horizontal && bar.IsVisible);

    private static void Settle(Control view)
    {
        for (var pass = 0; pass < 8; pass++)
        {
            view.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
        }
    }

    private static double X(Visual visual, Visual relative) =>
        visual.TranslatePoint(default, relative)!.Value.X;

    private static double Top(Visual visual, Visual relative) =>
        visual.TranslatePoint(default, relative)!.Value.Y;

    private static double Bottom(Visual visual, Visual relative) =>
        visual.TranslatePoint(new Point(0, visual.Bounds.Height), relative)!.Value.Y;

    private static string Describe(TextEditor editor) =>
        $"offset={editor.HorizontalOffset} extent={editor.ExtentWidth} viewport={editor.ViewportWidth}";

    private sealed class ScrollHost(string? git = null) : IWorkspaceHost
    {
        public IDialogService? Dialogs => null;

        public GitProcessRunner Runner { get; } = new();

        public string? GitExecutable => git;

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
