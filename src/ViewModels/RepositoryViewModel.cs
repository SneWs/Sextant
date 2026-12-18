using Avalonia.Media;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Sextant;
using Sextant.Git;
using Sextant.Git.Parsing;
using Sextant.Services;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Text;
using System.Windows.Input;
using Sextant.Git.Diff;
using Sextant.Git.Models;
using Sextant.Git.Repo;
using Sextant.Git.Workspace;
using Sextant.Git.Wsl;

namespace Sextant.ViewModels;

public partial class RepositoryViewModel : ViewModelBase
{
    private readonly IWorkspaceHost _host;
    private readonly CancellationTokenSource _lifetime = new();
    private RepositorySession? _session;
    private GitDirectoryWatcher? _watcher;
    private CancellationTokenSource? _operation;
    private CancellationTokenSource? _details;
    private Task? _load;
    private Task? _dispose;
    private readonly HashSet<Task> _pendingRepositoryWork = [];
    private readonly object _pendingGate = new();
    private bool _applying;
    private bool _askedPerformance;
    private int _holdFocusRefresh;
    private bool _watcherFailed;
    private int _watcherRefs;
    private int _watcherGate;
    private int _watcherAgain;
    private int _watcherEpoch;
    private DispatcherPriority _uiPriority = DispatcherPriority.Background;
    private bool _loadingMore;
    private int _historyGeneration;
    private int _seenCommits;
    private string _entrySignature = "";
    private bool _inAppMerge = true;
    private readonly List<FileRowViewModel> _workingFiles = [];
    private readonly HashSet<string> _worktreeLfs = new(StringComparer.Ordinal);
    private readonly HashSet<string> _viewLfs = new(StringComparer.Ordinal);
    private bool _showingCommitFiles;
    private string _refSignature = "";
    private string _commandSignature = "";
    private string? _rawPatch;
    private FileRowViewModel? _keptFile;
    private readonly List<FileRowViewModel> _chosenFiles = [];
    private bool _fileSelectionFromView;
    private bool _copyFromFiles;
    private bool _branchUnborn;
    private bool _diffReady;
    private bool _allFilesShown;
    private bool _armJump;
    private string? _jumpPath;
    private string? _jumpOriginal;
    private readonly List<DiffSection> _sections = [];
    private readonly Queue<DiffSection> _blameQueue = [];
    private bool _blamePump;
    private Task _blameLoad = Task.CompletedTask;
    private int _blameGeneration;
    private string? _blameRevision;
    // A loaded changelist starts collapsed. Exceptions are the files the user opened, or closed after Expand all.
    private readonly HashSet<string> _foldExceptions = new(StringComparer.Ordinal);
    private bool _foldsOpen;
    private string? _foldScope;
    private List<DiffRow>? _rowSink;

    private bool AllDiffFiles => AllFiles || (!ShowingBlame && ShowingWorkingCopy);

    /// <summary>Rows for the diff that is being built. Published with one reset instead of one notification per line.</summary>
    private List<DiffRow>? _deferredDiffRows;

    public bool ShowSectionFolds => AllDiffFiles && ShowingDiff && _sections.Count > 0;

    /// <summary>The diff command bar holds working-copy actions on the left and fold actions on the right.</summary>
    public bool ShowDiffCommandBar => ShowSectionFolds || ShowBulkActions;

    private void NoteSectionFolds()
    {
        OnPropertyChanged(nameof(ShowSectionFolds));
        OnPropertyChanged(nameof(ShowDiffCommandBar));
        ExpandAllSectionsCommand.NotifyCanExecuteChanged();
        CollapseAllSectionsCommand.NotifyCanExecuteChanged();
    }

    /// <summary>The all-files diff should move this file's header to the top of the diff.</summary>
    public event Action<string, string?>? JumpToFile;
    private bool _wasMerge;
    private SequencerKind _sequencer = SequencerKind.None;
    private string? _shownSha;

    private WslGit? _wsl;

    private string? _wslDistribution;

    // One instance of each history action. The menu passes the row, which carries the commit.
    internal ICommand GraphCheckoutCommand { get; }
    internal ICommand GraphCreateBranchAtCommand { get; }
    internal ICommand GraphPatchCommand { get; }
    internal ICommand GraphCopyShaCommand { get; }
    internal ICommand GraphResetSoftCommand { get; }
    internal ICommand GraphRestoreFileCommand { get; }
    internal ICommand GraphResetMixedCommand { get; }
    internal ICommand GraphResetHardCommand { get; }
    internal ICommand GraphCherryPickCommand { get; }
    internal ICommand GraphRevertCommand { get; }
    internal ICommand GraphRebaseCommand { get; }
    internal ICommand GraphRewordCommand { get; }
    internal ICommand GraphTagCommand { get; }

    public RepositoryViewModel(IWorkspaceHost host, string requestedPath, WslGit? wsl = null, string? distribution = null)
    {
        _host = host;
        RequestedPath = requestedPath;
        _wsl = wsl is { Distribution.Length: > 0 } ? wsl : null;
        _wslDistribution = _wsl?.Distribution ?? SavedTab.NormalizeDistribution(distribution);
        if (string.IsNullOrWhiteSpace(_wslDistribution) && WslPath.TryParseUnc(requestedPath, out var fromPath, out _))
            _wslDistribution = fromPath;
        Title = TabTitle(FolderName(requestedPath));
        GraphCheckoutCommand = new AsyncRelayCommand<GraphRowViewModel>(CheckoutRowAsync);
        GraphCreateBranchAtCommand = new AsyncRelayCommand<GraphRowViewModel>(CreateBranchAtRowAsync);
        GraphPatchCommand = new AsyncRelayCommand<GraphRowViewModel>(PatchRowAsync);
        GraphCopyShaCommand = new AsyncRelayCommand<GraphRowViewModel>(CopyShaRowAsync);
        GraphResetSoftCommand = new AsyncRelayCommand<GraphRowViewModel>(ResetSoftRowAsync);
        GraphRestoreFileCommand = new AsyncRelayCommand<GraphRowViewModel>(RestoreFileRowAsync);
        GraphResetMixedCommand = new AsyncRelayCommand<GraphRowViewModel>(ResetMixedRowAsync);
        GraphResetHardCommand = new AsyncRelayCommand<GraphRowViewModel>(ResetHardRowAsync);
        GraphCherryPickCommand = new AsyncRelayCommand<GraphRowViewModel>(CherryPickRowAsync);
        GraphRevertCommand = new AsyncRelayCommand<GraphRowViewModel>(RevertRowAsync);
        GraphRebaseCommand = new AsyncRelayCommand<GraphRowViewModel>(RebaseRowAsync);
        GraphRewordCommand = new AsyncRelayCommand<GraphRowViewModel>(RewordRowAsync);
        GraphTagCommand = new AsyncRelayCommand<GraphRowViewModel>(TagRowAsync);
    }

    public WslGit? Wsl => _wsl;

    /// <summary>Distribution shown on the tab. Set before git inside that distribution is bound.</summary>
    public string? WslDistribution =>
        _wsl is { Distribution: { Length: > 0 } distribution } ? distribution : _wslDistribution;

    /// <summary>
    /// Binds git for a saved tab once its distribution is known. A session that
    /// has already opened keeps the git it started with. The label still gains
    /// the distribution when the tab was not tagged yet.
    /// </summary>
    internal void UseWsl(WslGit wsl)
    {
        if (wsl.Distribution.Length == 0)
            return;
        if (_wsl is null && _session is null)
        {
            _wsl = wsl;
            _wslDistribution = wsl.Distribution;
        }
        else if (string.IsNullOrWhiteSpace(_wslDistribution))
            _wslDistribution = wsl.Distribution;

        var name = _session is { DisplayName: { Length: > 0 } display }
            ? display
            : FolderName(RequestedPath);
        Title = TabTitle(name);
    }

    private static string FolderName(string path)
    {
        var name = System.IO.Path.GetFileName(path.TrimEnd(System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar));
        return string.IsNullOrWhiteSpace(name) ? path : name;
    }

    private string TabTitle(string name)
    {
        var distribution = WslDistribution;
        if (string.IsNullOrWhiteSpace(distribution) || string.IsNullOrWhiteSpace(name))
            return name;
        return name + " (" + distribution + ")";
    }

    public string RequestedPath { get; }

    public void UseHiddenBranches(IEnumerable<string>? names)
    {
        _hiddenBranches.Clear();
        if (names is null)
            return;
        foreach (var name in names)
        {
            if (BranchVisibility.IsRemembered(name))
                _hiddenBranches.Add(name);
        }
    }

    public IReadOnlyList<string> HiddenBranchNames =>
        _hiddenBranches.OrderBy(name => name, StringComparer.Ordinal).ToArray();

    public void UseCollapsedLocations(IEnumerable<string>? keys)
    {
        _collapsedLocations.Clear();
        if (keys is null)
            return;
        foreach (var key in keys)
        {
            if (!string.IsNullOrWhiteSpace(key))
                _collapsedLocations.Add(key.Trim());
        }
    }

    public IReadOnlyList<string> CollapsedLocationNames =>
        _collapsedLocations.OrderBy(name => name, StringComparer.Ordinal).ToArray();

    public void UseFavoriteBranches(IEnumerable<string>? names)
    {
        _favoriteBranches.Clear();
        if (names is null)
            return;
        foreach (var name in names)
        {
            if (BranchVisibility.IsGraphBranch(name))
                _favoriteBranches.Add(name);
        }
    }

    public IReadOnlyList<string> FavoriteBranchNames =>
        _favoriteBranches.OrderBy(name => name, StringComparer.Ordinal).ToArray();

    private double _locationsWidth = 220;

    private double _graphWidth = 520;

    private double _filesHeight = 180;

    public double LocationsWidth
    {
        get => _locationsWidth;
        set
        {
            if (_locationsWidth == value)
                return;
            _locationsWidth = value;
            OnPropertyChanged();
        }
    }

    public double GraphWidth
    {
        get => _graphWidth;
        set
        {
            if (_graphWidth == value)
                return;
            _graphWidth = value;
            OnPropertyChanged();
        }
    }

    public double FilesHeight
    {
        get => _filesHeight;
        set
        {
            if (_filesHeight == value)
                return;
            _filesHeight = value;
            OnPropertyChanged();
        }
    }

    public bool PanesEdited { get; private set; }

    public void NotePaneEdit() => PanesEdited = true;

    /// <summary>The locations column: branches, remotes, tags, and stashes.</summary>
    [ObservableProperty]
    public partial bool ShowLocations { get; set; } = true;

    [ObservableProperty]
    public partial bool LocationFilterOpen { get; set; }

    [ObservableProperty]
    public partial string LocationFilter { get; set; } = "";

    [RelayCommand]
    private void ToggleLocations()
    {
        ShowLocations = !ShowLocations;
        NotePaneEdit();
        _host.Save();
    }

    [RelayCommand]
    private void ToggleLocationFilter()
    {
        if (LocationFilterOpen)
        {
            LocationFilterOpen = false;
            if (LocationFilter.Length > 0)
                LocationFilter = "";
        }
        else
        {
            LocationFilterOpen = true;
        }
    }

    partial void OnLocationFilterChanged(string value) => PublishLocations(SelectedLocation?.Key);

    public ResetCollection<GraphRowViewModel> Rows { get; } = new();

    public ResetCollection<LocationItem> Locations { get; } = [];

    private readonly List<LocationItem> _locationRoots = [];

    private readonly HashSet<string> _collapsedLocations = new(StringComparer.Ordinal);

    private readonly HashSet<string> _hiddenBranches = new(StringComparer.Ordinal);

    private readonly HashSet<string> _favoriteBranches = new(StringComparer.Ordinal);

    public ResetCollection<FileRowViewModel> Files { get; } = [];

    public ResetCollection<DiffRow> DiffRows { get; } = new();

    [ObservableProperty]
    public partial string Title { get; set; }

    [ObservableProperty]
    public partial string? ShortcutHint { get; set; }

    [ObservableProperty]
    public partial string? Toplevel { get; set; }

    [ObservableProperty]
    public partial string BranchText { get; set; } = "";

    [ObservableProperty]
    public partial string AheadBehindText { get; set; } = "";

    [ObservableProperty]
    public partial bool ShowAheadBehind { get; set; }

    public bool ShowBranchStatus => ShowAheadBehind || IsBusy;

    [ObservableProperty]
    public partial bool IsDirty { get; set; }

    [ObservableProperty]
    public partial bool IsConflicted { get; set; }

    [ObservableProperty]
    public partial bool IsActive { get; set; }

    [ObservableProperty]
    public partial bool IsBusy { get; set; }

    [ObservableProperty]
    public partial bool CanCancel { get; set; }

    /// <summary>True while the history graph is (re)loading; drives the spinner overlay.</summary>
    [ObservableProperty]
    public partial bool IsLoadingHistory { get; set; }

    [ObservableProperty]
    public partial string BusyText { get; set; } = "";

    /// <summary>The command that started the work, shown above the progress lines. It stays until the next command.</summary>
    [ObservableProperty]
    public partial string ProgressHeadline { get; set; } = "";

    /// <summary>Progress lines for the branch-bar flyout. The current step is first and each step keeps several lines. The log stays after the command finishes until the next one starts.</summary>
    [ObservableProperty]
    public partial string ProgressDetail { get; set; } = "";

    private readonly List<(string Phase, List<string> Lines)> _progressSteps = [];

    /// <summary>The log belongs to a finished command. The next progress line starts a new one.</summary>
    private bool _progressHeld;

    [ObservableProperty]
    public partial string Banner { get; set; } = "";

    [ObservableProperty]
    public partial bool HasBanner { get; set; }

    [ObservableProperty]
    public partial string CommitMessage { get; set; } = "";

    [ObservableProperty]
    public partial bool ShowingWorkingCopy { get; set; } = true;

    [ObservableProperty]
    public partial bool ShowingCommit { get; set; }

    /// <summary>Full message of the selected commit, or the two subjects of a range.</summary>
    [ObservableProperty]
    public partial string CommitMessageText { get; set; } = "";

    /// <summary>Full sha of the selected commit, or <c>older..newer</c> for a range.</summary>
    [ObservableProperty]
    public partial string CommitShaText { get; set; } = "";

    [ObservableProperty]
    public partial string CommitAuthorText { get; set; } = "";

    [ObservableProperty]
    public partial string CommitDateText { get; set; } = "";

    /// <summary>Author and date apply to one commit. A range only has the message and the two hashes.</summary>
    [ObservableProperty]
    public partial bool ShowCommitIdentity { get; set; }

    [ObservableProperty]
    public partial bool ShowCommitStats { get; set; }

    [ObservableProperty]
    public partial string CommitStatsFiles { get; set; } = "";

    [ObservableProperty]
    public partial string CommitStatsRemoved { get; set; } = "";

    [ObservableProperty]
    public partial string CommitStatsAdded { get; set; } = "";

    [ObservableProperty]
    public partial bool NothingStaged { get; set; } = true;

    [ObservableProperty]
    public partial bool ShowLoadMore { get; set; }

    [ObservableProperty]
    public partial string LoadMoreText { get; set; } = "Load more";

    [ObservableProperty]
    public partial bool ShowLoadDiff { get; set; }

    [ObservableProperty]
    public partial string DiffNotice { get; set; } = "";

    [ObservableProperty]
    public partial bool HasDiffNotice { get; set; }

    [ObservableProperty]
    public partial bool CommandsOpen { get; set; }

    [ObservableProperty]
    public partial string CommandLog { get; private set; } = "";

    [ObservableProperty]
    public partial GraphRowViewModel? SelectedGraphRow { get; set; }

    [ObservableProperty]
    public partial FileRowViewModel? SelectedFile { get; set; }

    [ObservableProperty]
    public partial LocationItem? SelectedLocation { get; set; }

    [ObservableProperty]
    public partial string CommitterName { get; set; } = "";

    [ObservableProperty]
    public partial string CommitterEmail { get; set; } = "";

    /// <summary>The identity row under the commit box. Clicking it opens the committer dialog.</summary>
    public string CommitterText => (CommitterName, CommitterEmail) switch
    {
        ("", "") => "Set committer",
        ("", var email) => email,
        (var name, "") => name,
        (var name, var email) => $"{name} <{email}>",
    };

    partial void OnCommitterNameChanged(string value)
    {
        OnPropertyChanged(nameof(CommitterText));
        OnPropertyChanged(nameof(HasCommitter));
        OnPropertyChanged(nameof(CanCommit));
        OnPropertyChanged(nameof(CanCommitOrAmend));
        OnPropertyChanged(nameof(CanAmend));
    }

    partial void OnCommitterEmailChanged(string value)
    {
        OnPropertyChanged(nameof(CommitterText));
        OnPropertyChanged(nameof(HasCommitter));
        OnPropertyChanged(nameof(CanCommit));
        OnPropertyChanged(nameof(CanCommitOrAmend));
        OnPropertyChanged(nameof(CanAmend));
    }

    /// <summary>Git refuses to commit without both a name and an email, so the commit commands require them.</summary>
    public bool HasCommitter =>
        CommitterName.Trim().Length > 0 && CommitterEmail.Trim().Length > 0;

    public bool IsReady => _session is not null;

    public bool CanCommit =>
        !IsBusy && ShowingWorkingCopy && HasCommitter && !string.IsNullOrWhiteSpace(CommitMessage)
        && (!NothingStaged || StageAllOnCommit);

    /// <summary>
    /// An empty index on an ordinary commit. Commit then stages every change.
    /// A rebase, merge, cherry-pick, or revert keeps the index as it is.
    /// </summary>
    private bool StageAllOnCommit =>
        NothingStaged && _hasUnstagedWork && _sequencer == SequencerKind.None && !_hasUnmergedFiles;

    /// <summary>Shown beside Commit while the index is empty.</summary>
    public string NothingStagedText =>
        StageAllOnCommit ? "Commit stages all changes." : "Nothing staged.";

    public bool CanStageAll => !IsBusy && ShowingWorkingCopy && _hasUnstagedWork;

    public bool CanUnstageAll => !IsBusy && ShowingWorkingCopy && _hasStagedWork;

    public bool CanDiscardAll => !IsBusy && ShowingWorkingCopy && (_hasUnstagedWork || _hasStagedWork);

    /// <summary>Selected unstaged or untracked files, not conflicted ones.</summary>
    public bool CanStageSelected => !IsBusy && ShowingWorkingCopy && ChosenPaths(row => row.ShowStage && row.Kind != ChangeKind.Unmerged).Count > 0;

    /// <summary>Selected staged files.</summary>
    public bool CanUnstageSelected => !IsBusy && ShowingWorkingCopy && ChosenPaths(row => row.ShowUnstage).Count > 0;

    /// <summary>Stage all, unstage all, and discard all are on the left of the Changes and diff command bars while the working copy is open and that list has files. Stage selected, unstage selected, and stash selected sit with them on the Changes bar.</summary>
    public bool ShowBulkActions => ShowingWorkingCopy && !ShowingBlame && IsDirty;

    private bool _hasUnstagedWork;

    private bool _hasStagedWork;

    public bool CanRunCommands => !IsBusy;

    /// <summary>
    /// Push runs only when this branch has commits the remote does not.
    /// Ahead is that count once an upstream exists, including when the upstream is origin.
    /// </summary>
    public bool CanPush => !IsBusy && _canPush;

    private bool _canPush;

    private int _pushGate;

    public bool ShowDirtyDot => IsDirty && !IsConflicted;

    public bool ShowCleanDot => !IsDirty && !IsConflicted;

    public Task EnsureLoadedAsync() => _lifetime.IsCancellationRequested
        ? Task.CompletedTask
        : _load ??= LoadCoreAsync();

    public ValueTask DisposeAsync() => new(_dispose ??= DisposeCoreAsync());

    private async Task DisposeCoreAsync()
    {
        _lifetime.Cancel();
        NotifyStashCommands();
        _operation?.Cancel();
        _details?.Cancel();
        _watcher?.Dispose();
        _watcher = null;
        ResetBlameQueue();
        try
        {
            if (_load is { } load)
                await load;
        }
        finally
        {
            // Canceled reads must leave the scheduler before its semaphores are disposed.
            while (true)
            {
                Task[] pending;
                lock (_pendingGate)
                {
                    if (_pendingRepositoryWork.Count == 0)
                        break;
                    pending = _pendingRepositoryWork.ToArray();
                }

                await Task.WhenAll(pending);
            }
            ClearPreview();
            var session = _session;
            _session = null;
            try
            {
                if (session is not null)
                    await session.DisposeAsync();
            }
            finally
            {
                _operation?.Dispose();
                _operation = null;
                _details?.Dispose();
                _details = null;
                _lifetime.Dispose();
            }
        }
    }

    public Task ActivateLocation(LocationItem item)
    {
        var command = item.ShowCheckout ? item.CheckoutCommand
            : item.ShowOpen ? item.OpenCommand
            : item.ShowReveal || item.ShowTag ? item.RevealCommand
            : null;
        if (command is IAsyncRelayCommand asyncCommand)
            return asyncCommand.ExecuteAsync(null);
        command?.Execute(null);
        return Task.CompletedTask;
    }

    /// <summary>
    /// A merge, rebase, cherry-pick, or revert is in progress. The open diff and merge
    /// editor stay as they are until the user refreshes or finishes a step.
    /// </summary>
    private bool HoldsOpenViews => _sequencer != SequencerKind.None;

    [RelayCommand]
    public Task Refresh() => RunAsync("Refreshing…", async ct =>
    {
        await Session.RefreshRefsAndStatusAsync(ct);
        // Opening Files or LFS locks asks the lock server. A refresh does not.
        if (RepositoryFilesTabOn)
            await LoadRepositoryFilesAsync(ct, refreshLocks: false);
    }, refreshRepositoryFiles: false);

    public Task RefreshFromFocusAsync()
    {
        // A dialog closes by activating this window. HoldFocus keeps that
        // activation from starting a refresh that takes IsBusy and drops the
        // command the dialog just confirmed. An open merge or rebase keeps its
        // views, and still re-reads the tab's ahead/behind.
        if (_session is null || IsBusy || _holdFocusRefresh > 0)
            return Task.CompletedTask;
        if (HoldsOpenViews)
            return RefreshAheadBehindAsync();
        return Refresh();
    }

    /// <summary>
    /// Reads the checked-out branch's ahead/behind into the tab title.
    /// Does not take IsBusy, and does not reload the diff, history, or file list.
    /// A command that already owns the tab publishes its own result.
    /// </summary>
    internal async Task RefreshAheadBehindAsync()
    {
        if (_session is null || IsBusy || _lifetime.IsCancellationRequested || _holdFocusRefresh > 0)
            return;
        using var pending = new PendingRepositoryWork(this);
        int generation;
        try
        {
            generation = await _session.RefreshAheadBehindAsync(_lifetime.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (GitCommandFailedException)
        {
            return;
        }

        await OnUi(() =>
        {
            if (_session is null || IsBusy || _lifetime.IsCancellationRequested || _holdFocusRefresh > 0)
                return;
            if (_session.StatusGeneration != generation)
                return;
            PublishAheadBehind(_session.Snapshot().Branch);
        }).ConfigureAwait(false);
    }

    private async Task HoldFocus(Func<Task> action)
    {
        _holdFocusRefresh++;
        try
        {
            await action();
        }
        finally
        {
            _holdFocusRefresh--;
        }
    }

    [RelayCommand]
    public Task Fetch()
    {
        var progress = Progress();
        return RunAsync("Fetching…", ct => Session.FetchAsync(progress, ct));
    }

    /// <summary>Periodic fetch. A repository with no remote, or one that is already busy, is left alone.</summary>
    public Task FetchInBackground()
    {
        // Fetch publishes a new snapshot and reloads the open views. Leave that
        // until the merge or rebase is finished.
        if (_session is null || IsBusy || HoldsOpenViews || _session.Snapshot().Remotes.Count == 0)
            return Task.CompletedTask;
        return Fetch();
    }

    [RelayCommand]
    public Task FetchAll()
    {
        var progress = Progress();
        return RunAsync("Fetching all…", ct => Session.FetchAllAsync(progress, ct));
    }

    [RelayCommand]
    public Task FetchAllAndCleanUp()
    {
        var progress = Progress();
        return RunAsync("Fetching all and cleaning up…", ct => Session.FetchAllPruneAsync(progress, ct));
    }

    [RelayCommand]
    public Task Pull()
    {
        var progress = Progress();
        var rebase = !PullPreference.IsMerge(_host.PullMode);
        return RunAsync(rebase ? "Pulling…" : "Pulling with merge…", ct => Session.PullAsync(progress, ct, rebase));
    }

    [RelayCommand]
    public Task PullRebase()
    {
        var progress = Progress();
        return RunAsync("Pulling with rebase…", ct => Session.PullRebaseAsync(progress, ct));
    }

    [RelayCommand]
    public Task Push() => PushCoreAsync(noVerify: false);

    [RelayCommand]
    private Task PushIgnoringLocalChecks() => PushCoreAsync(noVerify: true);

    [RelayCommand]
    public Task Commit() => CommitCoreAsync(noVerify: false);

    [RelayCommand]
    private Task EditCommitter()
    {
        if (_host.Dialogs is not { } dialogs || _session is null || IsBusy)
            return Task.CompletedTask;
        // HoldFocus keeps the activation that closes the dialog from starting
        // a refresh that takes IsBusy and drops the save below.
        return HoldFocus(async () =>
        {
            var edit = await dialogs.PromptCommitterAsync(CommitterName, CommitterEmail);
            if (edit is null || _session is null)
                return;
            await RunAsync("Saving committer…", ct => _session.SetCommitterAsync(edit.Name, edit.Email, edit.Global, ct));
        });
    }

    [RelayCommand]
    private Task CommitWithoutHooks() => CommitCoreAsync(noVerify: true);

    private async Task CommitCoreAsync(bool noVerify)
    {
        if (_session is null || IsBusy || !ShowingWorkingCopy)
            return;
        // Staged files commit as they are. An empty index stages everything only for an ordinary commit.
        if (NothingStaged && !StageAllOnCommit)
            return;
        if (!HasCommitter)
        {
            Fail("Set the committer name and email before committing. Click the committer row under the commit box.");
            return;
        }
        if (string.IsNullOrWhiteSpace(CommitMessage))
        {
            Fail("Enter a commit message. Amend, in the commit menu, can keep the current message.");
            return;
        }

        var session = _session;
        var stageAll = StageAllOnCommit;
        var message = CommitMessage;
        var label = noVerify ? "Committing without hooks…" : "Committing…";
        var ok = await RunAsync(label, async ct =>
        {
            if (stageAll)
                await session.StageAllAsync(ct);
            await session.CommitAsync(message, ct, noVerify);
        });
        if (ok)
            CommitMessage = "";
    }

    [RelayCommand]
    private Task StageAll() => RunAsync("Staging all…", ct => Session.StageAllAsync(ct));

    [RelayCommand]
    private Task UnstageAll() => RunAsync("Unstaging all…", ct => Session.UnstageAllAsync(ct));

    [RelayCommand(CanExecute = nameof(CanStageSelected))]
    private Task StageSelected()
    {
        var paths = ChosenPaths(row => row.ShowStage && row.Kind != ChangeKind.Unmerged);
        if (paths.Count == 0 || !CanStageSelected)
            return Task.CompletedTask;
        return RunAsync("Staging selected…", ct => Session.StagePathsAsync(paths, ct));
    }

    [RelayCommand(CanExecute = nameof(CanUnstageSelected))]
    private Task UnstageSelected()
    {
        var paths = ChosenPaths(row => row.ShowUnstage);
        if (paths.Count == 0 || !CanUnstageSelected)
            return Task.CompletedTask;
        return RunAsync("Unstaging selected…", ct => Session.UnstagePathsAsync(paths, ct));
    }

    /// <summary>
    /// The file-list menu passes the row that was right-clicked.
    /// A row inside the selection acts on every selected file that command can change.
    /// A row outside the selection acts on that file alone.
    /// The selection items are offered only when more than one file would change.
    /// </summary>
    private static bool MenuCanStage(FileRowViewModel row) =>
        row.ShowStage && row.Kind != ChangeKind.Unmerged;

    private bool CanStageSelection(FileRowViewModel? clicked) =>
        !IsBusy && ShowingWorkingCopy && MenuRows(clicked, MenuCanStage).Count > 1;

    [RelayCommand(CanExecute = nameof(CanStageSelection))]
    private Task StageSelection(FileRowViewModel? clicked)
    {
        var rows = MenuRows(clicked, MenuCanStage);
        if (rows.Count < 2 || IsBusy || !ShowingWorkingCopy)
            return Task.CompletedTask;
        var adding = true;
        foreach (var row in rows)
        {
            if (!row.Untracked)
                adding = false;
        }

        var paths = MenuPaths(rows);
        return RunAsync(adding ? "Adding untracked…" : "Staging selected…", ct => Session.StagePathsAsync(paths, ct));
    }

    /// <summary>Add selected when every file the command would stage is untracked. Otherwise Stage selected.</summary>
    internal string StageSelectionLabel(FileRowViewModel clicked)
    {
        var rows = MenuRows(clicked, MenuCanStage);
        foreach (var row in rows)
        {
            if (!row.Untracked)
                return "Stage selected";
        }

        return rows.Count > 0 ? "Add selected" : "Stage selected";
    }

    private bool CanUnstageSelection(FileRowViewModel? clicked) =>
        !IsBusy && ShowingWorkingCopy && MenuRows(clicked, static row => row.ShowUnstage).Count > 1;

    [RelayCommand(CanExecute = nameof(CanUnstageSelection))]
    private Task UnstageSelection(FileRowViewModel? clicked)
    {
        var paths = MenuPaths(clicked, static row => row.ShowUnstage);
        if (paths.Count < 2 || IsBusy || !ShowingWorkingCopy)
            return Task.CompletedTask;
        return RunAsync("Unstaging selected…", ct => Session.UnstagePathsAsync(paths, ct));
    }

    private bool CanDiscardSelectedChanges(FileRowViewModel? clicked) =>
        !IsBusy && ShowingWorkingCopy && MenuRows(clicked, static row => row.ShowDiscard && !row.Untracked).Count > 1;

    [RelayCommand(CanExecute = nameof(CanDiscardSelectedChanges))]
    private Task DiscardSelectedChanges(FileRowViewModel? clicked)
    {
        var rows = MenuRows(clicked, static row => row.ShowDiscard && !row.Untracked);
        if (rows.Count == 0 || _host.Dialogs is not { } dialogs || _session is null || IsBusy || !ShowingWorkingCopy)
            return Task.CompletedTask;
        var listed = MenuLabels(rows);
        var paths = MenuGitPaths(rows);
        return HoldFocus(async () =>
        {
            var single = listed.Count == 1;
            var ok = await dialogs.ConfirmAsync(
                single ? "Discard" : "Discard selected",
                single
                    ? $"Discard changes to {listed[0]}? This cannot be undone."
                    : Listed("Discard changes to these files? This cannot be undone.", listed),
                single ? "Discard" : "Discard selected");
            if (!ok || _session is null)
                return;
            await RunAsync("Discarding…", ct => _session.DiscardTrackedPathsAsync(paths, ct));
        });
    }

    private bool CanDeleteSelectedFiles(FileRowViewModel? clicked) =>
        !IsBusy && ShowingWorkingCopy && MenuRows(clicked, static row => row.Untracked && row.ShowDiscard).Count > 1;

    [RelayCommand(CanExecute = nameof(CanDeleteSelectedFiles))]
    private Task DeleteSelectedFiles(FileRowViewModel? clicked)
    {
        var paths = MenuPaths(clicked, static row => row.Untracked && row.ShowDiscard);
        if (paths.Count == 0 || _host.Dialogs is not { } dialogs || _session is null || IsBusy || !ShowingWorkingCopy)
            return Task.CompletedTask;
        return HoldFocus(async () =>
        {
            var single = paths.Count == 1;
            var ok = await dialogs.ConfirmAsync(
                single ? "Delete" : "Delete selected",
                single
                    ? $"Delete {paths[0]}? This cannot be undone."
                    : Listed("Delete these untracked files? This cannot be undone.", paths),
                single ? "Delete" : "Delete selected");
            if (!ok || _session is null)
                return;
            await RunAsync("Deleting untracked…", ct => _session.DiscardUntrackedPathsAsync(paths, ct));
        });
    }

    [RelayCommand]
    private Task DiscardAll()
    {
        if (_host.Dialogs is not { } dialogs || _session is null || IsBusy || !CanDiscardAll)
            return Task.CompletedTask;
        return HoldFocus(async () =>
        {
            var conflicts = _session.Snapshot().Entries.Any(entry => entry.Kind == ChangeKind.Unmerged);
            var message = conflicts
                ? "Discard every change except conflicted files? Staged and unstaged edits are restored, and untracked files are removed. This cannot be undone."
                : "Discard all changes? Staged and unstaged edits are restored, and untracked files are removed. This cannot be undone.";
            var ok = await dialogs.ConfirmAsync("Discard all", message, "Discard all");
            if (!ok || _session is null)
                return;
            await RunAsync("Discarding all…", ct => _session.DiscardAllAsync(ct));
        });
    }

    [RelayCommand]
    private void Cancel() => _operation?.Cancel();

    [RelayCommand]
    public Task CreateBranch()
    {
        if (_host.Dialogs is not { } dialogs || _session is null || IsBusy)
            return Task.CompletedTask;
        return HoldFocus(async () =>
        {
            var name = await dialogs.PromptAsync("Create branch", "Branch name");
            if (string.IsNullOrWhiteSpace(name) || _session is null)
                return;
            await RunAsync("Creating branch…", ct => _session.CreateBranchAsync(name, ct));
        });
    }

    [RelayCommand]
    public Task AbortMerge()
    {
        if (_host.Dialogs is not { } dialogs || _session is null || IsBusy)
            return Task.CompletedTask;
        var kind = _session.Snapshot().Sequencer;
        var noun = kind switch
        {
            SequencerKind.Rebase => "rebase",
            SequencerKind.CherryPick => "cherry-pick",
            SequencerKind.Revert => "revert",
            _ => "merge",
        };
        return HoldFocus(async () =>
        {
            var ok = await dialogs.ConfirmAsync("Abort", $"Abort the current {noun} and return to HEAD?", "Abort");
            if (!ok || _session is null)
                return;
            await RunAsync("Aborting…", ct => _session.AbortSequencerAsync(ct));
        });
    }

    [RelayCommand]
    public async Task ContinueSequencer()
    {
        if (_session is null || IsBusy)
            return;
        await RunAsync("Continuing…", ct => _session.ContinueSequencerAsync(ct));
    }

    [RelayCommand]
    public Task CheckoutFromPalette()
    {
        if (_host.Dialogs is null || _session is null || IsBusy)
            return Task.CompletedTask;
        return HoldFocus(async () =>
        {
            var pick = await PickRefAsync("Checkout", "Checkout a branch.");
            if (pick is null || _session is null)
                return;
            if (pick.StartsWith("refs/heads/", StringComparison.Ordinal))
                await RunAsync("Checking out…", ct => _session.SwitchAsync(ShortHead(pick), ct));
            else if (pick.StartsWith("refs/remotes/", StringComparison.Ordinal))
                await RunAsync("Checking out…", ct => _session.SwitchTrackAsync(ShortRemote(pick), ct));
        });
    }

    [RelayCommand]
    public Task MergeFromPalette()
    {
        if (_host.Dialogs is null || _session is null || IsBusy)
            return Task.CompletedTask;
        return HoldFocus(async () =>
        {
            var pick = await PickRefAsync("Merge", "Merge a branch into HEAD.");
            if (pick is null)
                return;
            var name = pick.StartsWith("refs/heads/", StringComparison.Ordinal) ? ShortHead(pick) : ShortRemote(pick);
            await MergeNamedAsync(name);
        });
    }

    [RelayCommand]
    private void ToggleCommands() => CommandsOpen = !CommandsOpen;

    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task ActivateTab() => _host.Activate(this);

    [RelayCommand]
    private Task CloseTab() => _host.Close(this);

    [RelayCommand]
    private Task LoadMore()
    {
        var past = _session?.Snapshot().HistoryCapped == true;
        return LoadMoreAsync(past);
    }

    public Task LoadMoreFromScrollAsync()
    {
        if (_session is null)
            return Task.CompletedTask;
        var state = _session.Snapshot();
        if (state.HistoryEnded || state.HistoryCapped)
            return Task.CompletedTask;
        return LoadMoreAsync(false);
    }

    [RelayCommand]
    private Task LoadLargeDiff()
    {
        _allowLarge = true;
        return LoadDiffAsync();
    }

    [RelayCommand]
    private void DismissBanner() => HasBanner = false;

    [RelayCommand]
    private async Task CopyBanner()
    {
        if (_host.Dialogs is not null)
            await _host.Dialogs.CopyAsync(Banner);
    }

    private bool _allowLarge;

    private RepositorySession Session => _session ?? throw new InvalidOperationException("Repository is not open.");

    partial void OnCommitMessageChanged(string value)
    {
        OnPropertyChanged(nameof(CanCommit));
        OnPropertyChanged(nameof(CanCommitOrAmend));
    }

    partial void OnBusyTextChanged(string value) => NoteProgress(value);

    partial void OnIsBusyChanged(bool value)
    {
        OnPropertyChanged(nameof(CanCommit));
        OnPropertyChanged(nameof(CanAmend));
        OnPropertyChanged(nameof(CanCommitOrAmend));
        OnPropertyChanged(nameof(CanRunCommands));
        OnPropertyChanged(nameof(ShowBranchStatus));
        NotePush();
        NotifyBulkStage();
        NotifyRepositoryFileCommands();
        NotifyLfsLockCommands();
        NotifyStashCommands();
        if (!value)
            _progressHeld = _progressSteps.Count > 0;
    }

    partial void OnShowAheadBehindChanged(bool value) => OnPropertyChanged(nameof(ShowBranchStatus));

    partial void OnShowingWorkingCopyChanged(bool value)
    {
        OnPropertyChanged(nameof(CanCommit));
        OnPropertyChanged(nameof(CanAmend));
        OnPropertyChanged(nameof(CanCommitOrAmend));
        NotifyBulkStage();
        OnPropertyChanged(nameof(ShowBulkActions));
        NoteSectionFolds();
    }

    partial void OnNothingStagedChanged(bool value)
    {
        OnPropertyChanged(nameof(CanCommit));
        OnPropertyChanged(nameof(CanAmend));
        OnPropertyChanged(nameof(CanCommitOrAmend));
        OnPropertyChanged(nameof(NothingStagedText));
    }

    partial void OnIsDirtyChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowDirtyDot));
        OnPropertyChanged(nameof(ShowCleanDot));
        OnPropertyChanged(nameof(ShowBulkActions));
        NoteSectionFolds();
    }

    partial void OnIsConflictedChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowDirtyDot));
        OnPropertyChanged(nameof(ShowCleanDot));
    }

    partial void OnSelectedGraphRowChanged(GraphRowViewModel? value)
    {
        if (_applying || _rangeOlder is not null)
            return;
        // The graph SelectionChanged handler records a multi-select range in this same turn.
        Dispatcher.UIThread.Post(() =>
        {
            if (_applying || _rangeOlder is not null || !ReferenceEquals(SelectedGraphRow, value))
                return;
            LoadDetailsCommand.Execute(null);
        }, DispatcherPriority.Background);
    }

    partial void OnSelectedFileChanged(FileRowViewModel? value)
    {
        if (value is { IsHeader: false })
            _keptFile = value;
        if (_applying)
            return;
        // A section title is not a file. Leave the open file selected so the bar does not take the row highlight.
        if (value is { IsHeader: true })
        {
            if (_keptFile is not null && Files.Contains(_keptFile))
            {
                _applying = true;
                try
                {
                    SelectedFile = _keptFile;
                }
                finally
                {
                    _applying = false;
                }
            }

            return;
        }
        LoadSelectedFileCommand.Execute(value);
    }

    /// <summary>
    /// The Changes list reports its selection. A plain click still selects one file and opens it.
    /// Command-click or Shift-click adds files. Section titles are ignored.
    /// </summary>
    public void NoteFileSelection(FileRowViewModel? primary, IReadOnlyList<FileRowViewModel> rows)
    {
        _fileSelectionFromView = true;
        _chosenFiles.Clear();
        foreach (var row in rows)
        {
            if (!row.IsHeader)
                _chosenFiles.Add(row);
        }

        NotifySelectionCommands();
        if (_applying || ReferenceEquals(SelectedFile, primary))
            return;
        SelectedFile = primary;
    }

    private List<FileRowViewModel> ChosenFiles()
    {
        if (!_fileSelectionFromView)
            return SelectedFile is { IsHeader: false } file ? [file] : [];

        var chosen = new List<FileRowViewModel>(_chosenFiles.Count);
        foreach (var row in _chosenFiles)
        {
            if (!row.IsHeader && Files.Contains(row))
                chosen.Add(row);
        }

        return chosen;
    }

    private List<string> ChosenPaths(Func<FileRowViewModel, bool> include)
    {
        var paths = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in ChosenFiles())
        {
            if (!include(row) || row.Path.Length == 0 || !seen.Add(row.Path))
                continue;
            paths.Add(row.Path);
        }

        return paths;
    }

    private void NotifySelectionCommands()
    {
        OnPropertyChanged(nameof(CanStageSelected));
        OnPropertyChanged(nameof(CanUnstageSelected));
        OnPropertyChanged(nameof(CanStashSelected));
        StageSelectedCommand.NotifyCanExecuteChanged();
        UnstageSelectedCommand.NotifyCanExecuteChanged();
        StashSelectedCommand.NotifyCanExecuteChanged();
        StageSelectionCommand.NotifyCanExecuteChanged();
        UnstageSelectionCommand.NotifyCanExecuteChanged();
        DiscardSelectedChangesCommand.NotifyCanExecuteChanged();
        DeleteSelectedFilesCommand.NotifyCanExecuteChanged();
        CopyPathsCommand.NotifyCanExecuteChanged();
        CopyFullPathsCommand.NotifyCanExecuteChanged();
    }

    /// <summary>
    /// The list that last had focus. The command palette copies that selection.
    /// </summary>
    public void NoteCopySurface(bool files) => _copyFromFiles = files;

    public bool CanCopyFocusedFullPaths =>
        _copyFromFiles ? CanCopyRepositoryFullPaths(null) : CanCopyFullPaths(null);

    public Task CopyFocusedFullPaths() =>
        _copyFromFiles ? CopyRepositoryFullPaths(null) : CopyFullPaths(null);

    /// <summary>
    /// Selected file rows in the order the Changes list shows them. Each row keeps its own line,
    /// so a path selected in both Staged and Unstaged is copied twice.
    /// </summary>
    private List<FileRowViewModel> CopyTargets(FileRowViewModel? clicked)
    {
        var wanted = new HashSet<FileRowViewModel>(MenuTargets(clicked));
        var rows = new List<FileRowViewModel>();
        foreach (var row in Files)
        {
            if (!row.IsHeader && row.Path.Length > 0 && wanted.Contains(row))
                rows.Add(row);
        }

        return rows;
    }

    private bool CanCopyPaths(FileRowViewModel? clicked) => CopyTargets(clicked).Count > 0;

    private bool CanCopyFullPaths(FileRowViewModel? clicked)
    {
        if (string.IsNullOrEmpty(Toplevel))
            return false;
        foreach (var row in CopyTargets(clicked))
        {
            if (AbsolutePath(row.Path) is not null)
                return true;
        }

        return false;
    }

    [RelayCommand(CanExecute = nameof(CanCopyPaths))]
    private Task CopyPaths(FileRowViewModel? clicked)
    {
        var lines = new List<string>();
        foreach (var row in CopyTargets(clicked))
            lines.Add(row.Path);
        return lines.Count == 0 ? Task.CompletedTask : CopyText(JoinLines(lines));
    }

    [RelayCommand(CanExecute = nameof(CanCopyFullPaths))]
    private Task CopyFullPaths(FileRowViewModel? clicked)
    {
        var lines = AbsoluteLines(CopyTargets(clicked));
        return lines.Count == 0 ? Task.CompletedTask : CopyText(JoinLines(lines));
    }

    internal string CopyPathsLabel(FileRowViewModel clicked) =>
        CopyTargets(clicked).Count > 1 ? "Copy paths" : "Copy path";

    internal string CopyFullPathsLabel(FileRowViewModel clicked) =>
        CopyTargets(clicked).Count > 1 ? "Copy full paths" : "Copy full path";

    internal bool CopyUsesSelection(FileRowViewModel clicked) =>
        ChosenFiles().Exists(row => ReferenceEquals(row, clicked));

    private string? AbsolutePath(string relative) =>
        string.IsNullOrEmpty(Toplevel) ? null : DesktopOpen.FullPath(Toplevel, relative);

    private List<string> AbsoluteLines(IReadOnlyList<FileRowViewModel> rows)
    {
        var lines = new List<string>(rows.Count);
        foreach (var row in rows)
        {
            var full = AbsolutePath(row.Path);
            if (full is not null)
                lines.Add(full);
        }

        return lines;
    }

    private static string JoinLines(IReadOnlyList<string> lines) =>
        string.Join(Environment.NewLine, lines);

    /// <summary>
    /// Files a right-click acts on. The clicked row is included when it is already selected.
    /// Otherwise the click applies to that row and leaves the selection as it is.
    /// </summary>
    private List<FileRowViewModel> MenuTargets(FileRowViewModel? clicked)
    {
        var chosen = ChosenFiles();
        if (clicked is { IsHeader: false } && !chosen.Exists(row => ReferenceEquals(row, clicked)))
            return [clicked];
        return chosen;
    }

    private List<FileRowViewModel> MenuRows(FileRowViewModel? clicked, Func<FileRowViewModel, bool> include)
    {
        var rows = new List<FileRowViewModel>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in MenuTargets(clicked))
        {
            if (!include(row) || row.Path.Length == 0 || !seen.Add(row.Path))
                continue;
            rows.Add(row);
        }

        return rows;
    }

    private static List<string> MenuPaths(IReadOnlyList<FileRowViewModel> rows)
    {
        var paths = new List<string>(rows.Count);
        foreach (var row in rows)
            paths.Add(row.Path);
        return paths;
    }

    private List<string> MenuPaths(FileRowViewModel? clicked, Func<FileRowViewModel, bool> include) =>
        MenuPaths(MenuRows(clicked, include));

    private static List<string> MenuLabels(IReadOnlyList<FileRowViewModel> rows)
    {
        var labels = new List<string>(rows.Count);
        foreach (var row in rows)
            labels.Add(row.Label.Length > 0 ? row.Label : row.Path);
        return labels;
    }

    /// <summary>The path git restores. A rename also names the old path, so that file comes back.</summary>
    private static List<string> MenuGitPaths(IReadOnlyList<FileRowViewModel> rows)
    {
        var paths = new List<string>(rows.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            if (!string.IsNullOrEmpty(row.OriginalPath) && seen.Add(row.OriginalPath))
                paths.Add(row.OriginalPath);
            if (row.Path.Length > 0 && seen.Add(row.Path))
                paths.Add(row.Path);
        }

        return paths;
    }

    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task LoadSelectedFileAsync(FileRowViewModel? value)
    {
        if (await TryRevealOpenFile(value))
            return;
        _allowLarge = false;
        if (AllDiffFiles && value is not null)
        {
            _armJump = true;
            _jumpPath = value.Path;
            _jumpOriginal = value.OriginalPath;
        }
        else
        {
            _armJump = false;
        }

        await LoadDiffAsync();
    }

    /// <summary>A click on the file that is already selected. The selection does not change, so scroll from here.</summary>
    public async Task RevealSelectedFile()
    {
        await TryRevealOpenFile(SelectedFile);
    }

    private async Task<bool> TryRevealOpenFile(FileRowViewModel? value)
    {
        if (!AllDiffFiles || !_diffReady || !_allFilesShown || value is not { IsHeader: false } file)
            return false;
        if (!DiffHasFile(file) && !ImageHasFile(file))
            return false;
        var opening = OpenForJump(file.Path, file.OriginalPath);
        JumpToFile?.Invoke(file.Path, file.OriginalPath);
        await opening;
        return true;
    }

    private bool DiffHasFile(FileRowViewModel file)
    {
        foreach (var row in DiffRows)
        {
            if (row is DiffFileRow header && HeaderMatches(header, file)
                && (header.StagingFile is null || header.StagingFile.FromStagedList == file.FromStagedList))
                return true;
        }

        return false;
    }

    private bool ImageHasFile(FileRowViewModel file)
    {
        foreach (var row in ImageCompares)
        {
            if (HeaderMatches(row.Path, file)
                && (row.StagingFile is null || row.StagingFile.FromStagedList == file.FromStagedList))
                return true;
        }

        return false;
    }

    private static bool HeaderMatches(DiffFileRow header, FileRowViewModel file) =>
        HeaderMatches(header.Path.Length > 0 ? header.Path : header.Label, file);

    private static bool HeaderMatches(string header, FileRowViewModel file) =>
        DiffParser.SameFile(header, file.Path)
        || (file.OriginalPath is { Length: > 0 } original && DiffParser.SameFile(header, original));

    private async Task LoadCoreAsync()
    {
        if (_lifetime.IsCancellationRequested)
            return;
        using var pending = new PendingRepositoryWork(this);
        if (_wsl is null && (!_host.GitReady || _host.GitExecutable is null))
        {
            Fail("Git is not ready.");
            _load = null;
            return;
        }

        if (_wsl is { Problem: { Length: > 0 } problem })
        {
            Fail(problem);
            _load = null;
            return;
        }

        BusyText = "Opening…";
        IsBusy = true;
        // Status fills the shell. History, tags, and the other ref queries keep running,
        // and the diff and file tree overlap that remainder. Callers of EnsureLoaded
        // still wait until the finished snapshot, the diff, and the file tree are in.
        var shell = new TaskCompletionSource<RepositorySession>(TaskCreationOptions.RunContinuationsAsynchronously);
        var openTask = OpenSessionAsync(RequestedPath, shell);
        var publishEarly = false;
        try
        {
            await Task.WhenAny((Task)shell.Task, openTask);
            ObserveShell(shell);
            if (_lifetime.IsCancellationRequested)
            {
                await ObserveOpen(openTask);
                return;
            }

            if (!openTask.IsCompleted && shell.Task.IsCompletedSuccessfully)
            {
                publishEarly = true;
                _session = shell.Task.Result;
                PublishOpened(_session);
            }
            else
            {
                _session = await openTask;
                if (_session is null || _lifetime.IsCancellationRequested)
                    return;
                PublishOpened(_session);
            }
        }
        catch (Exception exception)
        {
            await ObserveOpen(openTask);
            if (exception is OperationCanceledException)
                return;
            throw;
        }
        finally
        {
            // Stay busy until the open writes history. A command in that gap would
            // refresh the session, and the late snapshot would paint over it.
            if (!publishEarly)
            {
                IsBusy = false;
                BusyText = "";
            }
        }

        if (_session is null || _lifetime.IsCancellationRequested)
        {
            IsBusy = false;
            BusyText = "";
            await ObserveOpen(openTask);
            return;
        }

        // The branch and the file list are published. Present them before the diff
        // render. The watcher stays off until this load finishes: git status touches
        // the index, and a tick during this load used to start a second diff that
        // cancelled the first and kept the dispatcher busy.
        await LetPaintAsync();
        if (_lifetime.IsCancellationRequested)
        {
            IsBusy = false;
            BusyText = "";
            await ObserveOpen(openTask);
            return;
        }

        try
        {
            if (!publishEarly)
            {
                await LoadDetailsAsync();
                if (!await LoadStartupFilesAsync())
                    return;
            }
            else
            {
                var details = LoadDetailsAsync();
                var files = LoadStartupFilesAsync();
                try
                {
                    var opened = await openTask;
                    if (opened is not null && ReferenceEquals(opened, _session) && !_lifetime.IsCancellationRequested)
                        Apply(opened.Snapshot());
                }
                catch (OperationCanceledException)
                {
                }
                finally
                {
                    IsBusy = false;
                    BusyText = "";
                    await Drain(details, files);
                }

                if (_lifetime.IsCancellationRequested)
                    return;
            }
        }
        finally
        {
            if (_session is not null && _watcher is null && !_lifetime.IsCancellationRequested)
                StartWatcher();
        }

        await MaybeSuggestAsync();
    }

    private void PublishOpened(RepositorySession session)
    {
        session.UseDiffFormats(_host.DiffFormats);
        Toplevel = session.Toplevel;
        Title = TabTitle(session.DisplayName);
        Apply(session.Snapshot());
        _host.NoteLoaded(this);
    }

    private static void ObserveShell(TaskCompletionSource<RepositorySession> shell)
    {
        if (shell.Task.IsFaulted)
            _ = shell.Task.Exception;
    }

    private static async Task ObserveOpen(Task openTask)
    {
        try
        {
            await openTask.ConfigureAwait(false);
        }
        catch (Exception)
        {
        }
    }

    private static async Task Drain(Task details, Task files)
    {
        try
        {
            await Task.WhenAll(details, files);
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task<bool> LoadStartupFilesAsync()
    {
        // The files pane can already be open when this session is created. The
        // refresh started then finds no session and does not run again.
        // Lock lookup talks to the LFS server. A missing or unauthorized
        // endpoint must not escape this startup load and tear the process down.
        if (RepositoryFilesTabOn)
        {
            try
            {
                await LoadRepositoryFilesAsync(_lifetime.Token, refreshLocks: true);
            }
            catch (OperationCanceledException)
            {
                return false;
            }
            catch (GitCommandFailedException exception)
            {
                Fail(exception.Message);
            }
            catch (RepositoryActionException exception)
            {
                Fail(exception.Message);
            }
            finally
            {
                if (BusyText == "Loading LFS locks…")
                    BusyText = "";
            }
        }

        if (_lifetime.IsCancellationRequested || _session is null)
            return false;
        if (LfsLocksVisible)
            await RefreshLfsLocks();
        return !_lifetime.IsCancellationRequested;
    }

    private async Task<RepositorySession?> OpenSessionAsync(string path, TaskCompletionSource<RepositorySession>? shell = null)
    {
        var executable = _wsl?.Launcher ?? _host.GitExecutable;
        if (string.IsNullOrEmpty(executable))
        {
            Fail(_wsl is null ? "Git is not ready." : "Git was not found in " + _wsl.Distribution + ".");
            _load = null;
            return null;
        }

        try
        {
            return await RepositorySession.OpenAsync(_host.Runner, executable, path, _lifetime.Token, _hiddenBranches, _wsl, shell);
        }
        catch (GitCommandFailedException exception) when (exception.IsDubiousOwnership)
        {
            if (_lifetime.IsCancellationRequested)
                return null;
            var dialogs = _host.Dialogs;
            var trust = dialogs is not null && await dialogs.ConfirmAsync(
                "Trust this repository?",
                exception.Message + Environment.NewLine + Environment.NewLine
                    + "Trusting adds this path to the global safe.directory list.",
                "Trust").WaitAsync(_lifetime.Token);
            if (!trust)
            {
                Fail(exception.Message);
                _load = null;
                return null;
            }

            try
            {
                await RepositoryAdmin.AddSafeDirectoryAsync(_host.Runner, executable, path, _lifetime.Token, _wsl);
                return await RepositorySession.OpenAsync(_host.Runner, executable, path, _lifetime.Token, _hiddenBranches, _wsl);
            }
            catch (GitCommandFailedException again)
            {
                Fail(again.Message);
                _load = null;
                return null;
            }
        }
        catch (GitCommandFailedException exception)
        {
            Fail(exception.Message);
            _load = null;
            return null;
        }
    }

    /// <summary>Test hook. External commits then stay out of the tab until a switch or a command reads them.</summary>
    internal void QuietWatcher()
    {
        _watcher?.Dispose();
        _watcher = null;
    }

    private void StartWatcher()
    {
        if (_session is null)
            return;
        _watcher?.Dispose();
        _watcher = null;
        try
        {
            _watcher = new GitDirectoryWatcher(
                _session.GitDirectory,
                refsChanged =>
                {
                    if (refsChanged)
                        Interlocked.Exchange(ref _watcherRefs, 1);
                    // Render still runs while this window is not the foreground window.
                    // Background work does not: Windows keeps reporting input, and the
                    // dispatcher holds it until the window is activated. Use Background
                    // so minimized or background refreshes do not burn CPU.
                    Dispatcher.UIThread.Post(
                        () => RefreshFromWatcherCommand.Execute(null),
                        DispatcherPriority.Background);
                },
                _session.Toplevel);
            _watcher.Failed += () => Dispatcher.UIThread.Post(OnWatcherFailed);
        }
        catch (Exception) when (_wsl is not null)
        {
            // The 9P share does not always support a watcher. Focus still refreshes the tab.
            _watcherFailed = true;
        }
    }

    /// <summary>Even while a watcher reload is idle, odd while one is in progress.</summary>
    internal int WatcherEpoch => Volatile.Read(ref _watcherEpoch);

    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task RefreshFromWatcherAsync()
    {
        if (_session is null || IsBusy || _lifetime.IsCancellationRequested || HoldsOpenViews)
            return;
        // Overlapping watcher ticks share one refresh. A tick dropped because a
        // command owns IsBusy is left alone: that command publishes its own result.
        if (Interlocked.CompareExchange(ref _watcherGate, 1, 0) != 0)
        {
            Interlocked.Exchange(ref _watcherAgain, 1);
            return;
        }

        Interlocked.Increment(ref _watcherEpoch);
        var previous = _uiPriority;
        // Keep Background so UI posts from OnUi stay deferred when the app is not active.
        _uiPriority = DispatcherPriority.Background;
        try
        {
            using var pending = new PendingRepositoryWork(this);
            var refsChanged = Interlocked.Exchange(ref _watcherRefs, 0) == 1;
            if (refsChanged)
                await _session.RefreshRefsAndStatusAsync(_lifetime.Token).ConfigureAwait(false);
            else
                await _session.RefreshStatusAsync(_lifetime.Token).ConfigureAwait(false);
            if (_lifetime.IsCancellationRequested || _session is null || IsBusy)
                return;
            // Status ran on a pool thread. Bindings are published on the UI thread.
            // Diff parsing and the file tree stay off this hop so a watcher tick cannot freeze the window.
            await OnUi(() =>
            {
                if (_session is null || _lifetime.IsCancellationRequested || IsBusy)
                    return;
                Apply(_session.Snapshot());
                PresentOpenWindows();
            }).ConfigureAwait(false);
            if (_lifetime.IsCancellationRequested || _session is null)
                return;
            await OnUi(PresentOpenWindows).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (GitCommandFailedException exception) when (exception.IsMissingWorkTree)
        {
            // The folder can disappear while this refresh is waiting to start git.
            // A background refresh stays quiet. Opening the repository still reports it.
        }
        catch (GitCommandFailedException exception)
        {
            var message = exception.Message;
            await OnUi(() =>
            {
                Fail(message);
                if (_session is not null && !_lifetime.IsCancellationRequested)
                    Apply(_session.Snapshot());
                PresentOpenWindows();
            }).ConfigureAwait(false);
        }
        catch (Win32Exception)
        {
            // Windows can still fail CreateProcess with a missing directory before the check above.
        }
        finally
        {
            _uiPriority = previous;
            Interlocked.Exchange(ref _watcherGate, 0);
            Interlocked.Increment(ref _watcherEpoch);
            if (Interlocked.Exchange(ref _watcherAgain, 0) == 1
                && _session is not null
                && !IsBusy
                && !_lifetime.IsCancellationRequested)
            {
                Dispatcher.UIThread.Post(
                    () => RefreshFromWatcherCommand.Execute(null),
                    DispatcherPriority.Background);
            }
        }
    }

    private void OnWatcherFailed()
    {
        if (_watcherFailed)
            return;
        _watcherFailed = true;
        _watcher?.Dispose();
        _watcher = null;
        Fail("The repository watcher stopped. Refresh with F5. Sextant will still offer local performance settings when status is slow.");
    }

    private async Task MaybeSuggestAsync()
    {
        if (_askedPerformance || _session is null || _host.Dialogs is null || _lifetime.IsCancellationRequested)
            return;
        var suggestion = _session.Snapshot().Suggestion;
        if (suggestion is null)
            return;
        _askedPerformance = true;
        _holdFocusRefresh++;
        try
        {
            var choice = await _host.Dialogs.ConfirmPerformanceAsync(suggestion.Value).WaitAsync(_lifetime.Token);
            if (choice is null || _session is null)
                return;
            if (!choice.ManyFiles && !choice.FileSystemMonitor)
                return;
            var settings = new List<(string Key, string Value)>(2);
            if (choice.ManyFiles)
                settings.Add(("feature.manyFiles", "true"));
            if (choice.FileSystemMonitor)
                settings.Add(("core.fsmonitor", "true"));
            await ApplyPerformanceAsync(settings);
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            _holdFocusRefresh--;
        }
    }

    private async Task ApplyPerformanceAsync(List<(string Key, string Value)> settings)
    {
        if (_session is null || _lifetime.IsCancellationRequested)
            return;
        using var pending = new PendingRepositoryWork(this);

        // RunAsync refuses to start while a refresh owns IsBusy. The accepted
        // keys still have to reach this repository's local config.
        if (!IsBusy)
        {
            await RunAsync("Writing config…", ct => _session.SetLocalConfigsAsync(settings, ct));
            return;
        }

        try
        {
            await _session.SetLocalConfigsAsync(settings, _lifetime.Token);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (GitCommandFailedException exception)
        {
            Fail(exception.Message);
        }

        if (_session is null || _lifetime.IsCancellationRequested || IsBusy)
            return;
        Apply(_session.Snapshot());
        await LoadDetailsAsync();
    }

    private async Task<bool> RunAsync(string label, Func<CancellationToken, Task> action, bool refreshRepositoryFiles = true)
    {
        if (_session is null || IsBusy || _lifetime.IsCancellationRequested)
            return false;
        using var pending = new PendingRepositoryWork(this);
        _operation?.Dispose();
        _operation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        IsBusy = true;
        CanCancel = true;
        BusyText = label;
        var ok = false;
        try
        {
            await action(_operation.Token);
            if (refreshRepositoryFiles && RepositoryFilesTabOn)
                await LoadRepositoryFilesAsync(_operation.Token, refreshLocks: false);
            HasBanner = false;
            Banner = "";
            ok = true;
        }
        catch (OperationCanceledException)
        {
        }
        catch (GitCommandFailedException exception)
        {
            Fail(exception.Message);
        }
        catch (RepositoryActionException exception)
        {
            Fail(exception.Message);
        }
        finally
        {
            IsBusy = false;
            CanCancel = false;
            BusyText = "";
        }

        if (_session is not null && !_lifetime.IsCancellationRequested)
        {
            Apply(_session.Snapshot());
            await LoadDetailsAsync();
        }

        return ok;
    }

    private async Task PushCoreAsync(bool noVerify)
    {
        if (_session is null || IsBusy || _pushGate > 0)
            return;
        var state = _session.Snapshot();
        if (!HasCommitsToPush(state))
            return;

        _pushGate++;
        try
        {
            var label = noVerify ? "Pushing without local checks…" : "Pushing…";
            if (state.Branch.Upstream is null && !state.Branch.Detached && state.Branch.HeadName is { } branch)
            {
                if (state.Remotes.Count == 0)
                {
                    Fail("This branch has no upstream, and this repository has no remotes. Add a remote, then push.");
                    return;
                }

                IReadOnlyList<string> pending;
                try
                {
                    pending = await RemotesMissingCommitsAsync(state.Remotes);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (GitCommandFailedException exception)
                {
                    Fail(exception.Message);
                    return;
                }
                catch (RepositoryActionException exception)
                {
                    Fail(exception.Message);
                    return;
                }

                if (_session is null)
                    return;
                if (pending.Count == 0)
                {
                    Fail(AlreadyPublished(state.Remotes));
                    return;
                }

                // The only remote is the only place this branch can go.
                if (state.Remotes.Count == 1)
                {
                    var remote = state.Remotes[0];
                    var progress = Progress();
                    await RunAsync(label, ct => _session.PushUpstreamAsync(remote, branch, progress, ct, noVerify));
                    return;
                }

                if (_host.Dialogs is not { } dialogs)
                    return;
                await HoldFocus(async () =>
                {
                    var remote = await dialogs.PickAsync("Push", $"Push {branch} and set its upstream.", pending);
                    if (remote is null || _session is null || !pending.Contains(remote))
                        return;
                    var progress = Progress();
                    await RunAsync(label, ct => _session.PushUpstreamAsync(remote, branch, progress, ct, noVerify));
                });
                return;
            }

            var pushProgress = Progress();
            await RunAsync(label, ct => _session.PushAsync(pushProgress, ct, noVerify));
        }
        finally
        {
            _pushGate--;
        }
    }

    /// <summary>
    /// A branch with an upstream can push only its ahead commits. That upstream may be origin.
    /// With no upstream, a remote-tracking tip at HEAD means origin, or that other remote, already has these commits.
    /// </summary>
    private static bool HasCommitsToPush(SessionState state)
    {
        var branch = state.Branch;
        if (branch.Detached || branch.Unborn || branch.HeadName is null || branch.Oid is null)
            return false;
        if (branch.Upstream is not null)
            return branch.Ahead > 0;
        if (state.Remotes.Count == 0)
            return true;

        var head = branch.Oid;
        foreach (var remote in state.Remotes)
        {
            var prefix = "refs/remotes/" + remote + "/";
            var tracked = false;
            var published = false;
            foreach (var reference in state.Refs)
            {
                if (!reference.Name.StartsWith(prefix, StringComparison.Ordinal))
                    continue;
                tracked = true;
                if (string.Equals(reference.Oid, head, StringComparison.OrdinalIgnoreCase))
                    published = true;
            }

            if (!tracked || !published)
                return true;
        }

        return false;
    }

    private async Task<IReadOnlyList<string>> RemotesMissingCommitsAsync(IReadOnlyList<string> remotes)
    {
        var missing = new List<string>();
        foreach (var remote in remotes)
        {
            if (_session is null)
                break;
            var count = await _session.CountCommitsNotOnRemoteAsync(remote, _lifetime.Token);
            if (count > 0)
                missing.Add(remote);
        }

        return missing;
    }

    private static string AlreadyPublished(IReadOnlyList<string> remotes) =>
        remotes.Count == 1
            ? $"Nothing to push. {remotes[0]} already has these commits."
            : "Nothing to push. The remotes already have these commits.";

    private void NotePush() => OnPropertyChanged(nameof(CanPush));

    private IProgress<string> Progress() => new Progress<string>(text =>
    {
        if (!string.IsNullOrWhiteSpace(text))
            BusyText = text;
    });

    private void NoteProgress(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return;

        var text = value.Trim();
        if (_progressHeld || ProgressHeadline.Length == 0)
        {
            _progressSteps.Clear();
            _progressHeld = false;
            ProgressHeadline = text;
            ProgressDetail = "";
            return;
        }

        var phase = ProgressPhase(text);
        if (_progressSteps.Count == 0 || _progressSteps[^1].Phase != phase)
        {
            _progressSteps.Add((phase, []));
            while (_progressSteps.Count > 24)
                _progressSteps.RemoveAt(0);
        }

        var lines = _progressSteps[^1].Lines;
        if (lines.Contains(text))
            return;
        lines.Add(text);
        while (lines.Count > 6)
            lines.RemoveAt(0);
        ProgressDetail = FormatProgress();
    }

    /// <summary>Current step first. Within a step the newest line is first, and a blank line separates steps.</summary>
    private string FormatProgress()
    {
        var blocks = new string[_progressSteps.Count];
        for (var step = 0; step < _progressSteps.Count; step++)
        {
            var lines = _progressSteps[_progressSteps.Count - 1 - step].Lines;
            var ordered = new string[lines.Count];
            for (var line = 0; line < lines.Count; line++)
                ordered[line] = lines[lines.Count - 1 - line];
            blocks[step] = string.Join(Environment.NewLine, ordered);
        }

        return string.Join(Environment.NewLine + Environment.NewLine, blocks);
    }

    /// <summary>
    /// Groups "Receiving objects: 12%" with later lines of that same step.
    /// A <c>remote:</c> prefix stays distinct from the local step of the same name.
    /// </summary>
    private static string ProgressPhase(string text)
    {
        var remote = text.StartsWith("remote:", StringComparison.Ordinal);
        var body = remote ? text["remote:".Length..].TrimStart() : text;
        var colon = body.IndexOf(':');
        var name = colon > 0 ? body[..colon] : body;
        return remote ? "remote:" + name : name;
    }

    private void NotifyBulkStage()
    {
        OnPropertyChanged(nameof(CanStageAll));
        OnPropertyChanged(nameof(CanUnstageAll));
        OnPropertyChanged(nameof(CanDiscardAll));
        NotifySelectionCommands();
    }

    private void Fail(string message)
    {
        Banner = message;
        HasBanner = true;
    }

    private void PublishAheadBehind(BranchHeader branch)
    {
        ShowAheadBehind = branch.Ahead != 0 || branch.Behind != 0;
        AheadBehindText = ShowAheadBehind ? $"↑{branch.Ahead}  ↓{branch.Behind}" : "";
    }

    private void Apply(SessionState state)
    {
        _rangeOlder = null;
        _rangeNewer = null;
        var wantWork = SelectedGraphRow is null || SelectedGraphRow.IsWorkingCopy;
        var enteringOperation = state.Sequencer != SequencerKind.None && !_wasMerge;
        if (enteringOperation)
            wantWork = true;
        var wantSha = SelectedGraphRow?.Sha;
        var wantPath = SelectedFile is { IsHeader: false } file ? file.Path : null;
        var wantStaged = SelectedFile?.FromStagedList ?? false;
        var rememberHidden = false;

        _applying = true;
        try
        {
            Toplevel = _session?.Toplevel ?? Toplevel;
            if (_session is not null && !string.IsNullOrEmpty(_session.DisplayName))
                Title = TabTitle(_session.DisplayName);
            BranchText = DescribeBranch(state.Branch);
            PublishAheadBehind(state.Branch);
            var canPush = HasCommitsToPush(state);
            if (canPush != _canPush)
            {
                _canPush = canPush;
                NotePush();
            }
            IsDirty = state.Entries.Count > 0;
            SparseCheckout = state.SparseCheckout;
            IsConflicted = state.Sequencer != SequencerKind.None;
            var unmerged = state.Entries.Any(entry => entry.Kind == ChangeKind.Unmerged);
            _hasUnmergedFiles = unmerged;
            _branchUnborn = state.Branch.Unborn;
            _hasStashableChanges = !state.Branch.Unborn
                && state.Entries.Any(entry => entry.Kind != ChangeKind.Untracked && (entry.Staged || entry.Unstaged));
            _latestStash = state.Stashes.FirstOrDefault();
            NotifyStashCommands();
            _amendAllowed = !state.Branch.Unborn
                && (state.Sequencer == SequencerKind.None || (state.Sequencer == SequencerKind.Rebase && !unmerged));
            ConflictText = state.Sequencer switch
            {
                SequencerKind.Rebase when !unmerged && RebaseStoppedToEdit(_session?.GitDirectory) =>
                    "Rebase stopped to edit this commit. Change the files, stage them, and continue to keep the new contents. Amend first if you also want a new message. Abort returns to where the rebase started.",
                SequencerKind.Rebase => "Rebase in progress. Resolve each file in the editor, save and stage, then continue, or abort the rebase.",
                SequencerKind.CherryPick => "Cherry-pick in progress. Resolve each file in the editor, save and stage, then continue, or abort the cherry-pick.",
                SequencerKind.Revert => "Revert in progress. Resolve each file in the editor, save and stage, then continue, or abort the revert.",
                _ => "Merge in progress. Resolve each file in the editor, save and stage, then continue, or abort the merge.",
            };
            HistoryCaption = state.HistoryLabel ?? "";
            HasHistoryFilter = state.HistoryLabel is { Length: > 0 };
            HasHistoryQuery = state.HasHistoryQuery;
            HasHiddenBranches = HidesABranch(state.HiddenBranches);
            if (_session is not null && !SameHidden(_hiddenBranches, state.HiddenBranches))
            {
                UseHiddenBranches(state.HiddenBranches);
                rememberHidden = true;
            }
            CommitterName = state.Config.GetValueOrDefault("user.name", "");
            CommitterEmail = state.Config.GetValueOrDefault("user.email", "");
            if (state.Sequencer != SequencerKind.None && !_wasMerge && string.IsNullOrWhiteSpace(CommitMessage) && !string.IsNullOrWhiteSpace(state.MergeMessage))
                CommitMessage = state.MergeMessage.Trim();
            _wasMerge = state.Sequencer != SequencerKind.None;
            _sequencer = state.Sequencer;
            var hasUnstaged = state.Entries.Any(entry => entry.Kind != ChangeKind.Unmerged && (entry.Unstaged || entry.Kind == ChangeKind.Untracked));
            var hasStaged = state.Entries.Any(entry => entry.Staged && entry.Kind != ChangeKind.Unmerged);
            if (hasUnstaged != _hasUnstagedWork || hasStaged != _hasStagedWork)
            {
                _hasUnstagedWork = hasUnstaged;
                _hasStagedWork = hasStaged;
                NotifyBulkStage();
            }

            NothingStaged = !state.Entries.Any(entry => entry.Staged);
            ShowLoadMore = !state.HistoryEnded;
            LoadMoreText = state.HistoryCapped ? "Load more (past 50,000)" : "Load more";

            var entrySignature = EntrySignature(state.Entries);
            var inApp = MergeToolCommand.UseInAppEditor(_host.MergeTool, state.Config);
            if (entrySignature != _entrySignature || inApp != _inAppMerge)
            {
                _entrySignature = entrySignature;
                _inAppMerge = inApp;
                RebuildFiles(state);
            }

            // The files pane may be filtered to the staging area. A status change adds or
            // removes files from that view, so re-compose the cached tree.
            RefreshRepositoryFilesFilter();

            var refSignature = RefSignature(state);
            if (refSignature != _refSignature)
            {
                _refSignature = refSignature;
                RebuildLocations(state);
            }

            if (state.HistoryGeneration != _historyGeneration)
            {
                _historyGeneration = state.HistoryGeneration;
                _seenCommits = state.Commits.Count;
                RebuildGraph(state);
            }
            else if (state.Commits.Count > _seenCommits)
            {
                AppendGraph(state);
                _seenCommits = state.Commits.Count;
            }
            else if (Rows.Count > 0 && Rows[0].IsWorkingCopy)
            {
                Rows[0].Subject = "Working copy";
                Rows[0].Detail = WorkingDetail(state);
            }

            UpdateCommands(state);
            if (enteringOperation && unmerged && _inAppMerge)
            {
                wantPath = state.Entries.First(entry => entry.Kind == ChangeKind.Unmerged).Path;
                wantStaged = false;
            }

            RememberSelection(wantWork, wantSha, wantPath, wantStaged);
        }
        finally
        {
            _applying = false;
        }

        if (rememberHidden)
            _host.Save();

        OnPropertyChanged(nameof(CanCommit));
        OnPropertyChanged(nameof(CanAmend));
        OnPropertyChanged(nameof(CanCommitOrAmend));
        OnPropertyChanged(nameof(NothingStagedText));
    }

    private void RememberSelection(bool wantWork, string? wantSha, string? wantPath, bool wantStaged)
    {
        GraphRowViewModel? row = wantWork
            ? Rows.FirstOrDefault(candidate => candidate.IsWorkingCopy)
            : Rows.FirstOrDefault(candidate => string.Equals(candidate.Sha, wantSha, StringComparison.OrdinalIgnoreCase))
                ?? Rows.FirstOrDefault(candidate => candidate.IsWorkingCopy);
        SelectedGraphRow = row;
        if (row is null || row.IsWorkingCopy)
        {
            SelectedFile = Files.FirstOrDefault(candidate => !candidate.IsHeader && candidate.Path == wantPath && candidate.FromStagedList == wantStaged)
                ?? Files.FirstOrDefault(candidate => !candidate.IsHeader && candidate.Path == wantPath)
                ?? Files.FirstOrDefault(candidate => !candidate.IsHeader);
        }
    }

    private void RebuildGraph(SessionState state)
    {
        var index = RefIndex.Build(state.Refs);
        var rows = new List<GraphRowViewModel>(state.Commits.Count + 1) { WorkingRow(state) };
        foreach (var commit in state.Commits)
            rows.Add(CommitRow(commit, state, index));
        _fileCountsLoaded.Clear();
        Rows.Reset(rows);
    }

    private void AppendGraph(SessionState state)
    {
        if (Rows.Count == 0)
        {
            RebuildGraph(state);
            return;
        }

        var index = RefIndex.Build(state.Refs);
        for (var i = _seenCommits; i < state.Commits.Count; i++)
            Rows.Add(CommitRow(state.Commits[i], state, index));
    }

    // Row file counts load on demand, one batched git log per set of rows. A sha is asked for once
    // per history generation so scrolling back and forth does not start the same walk again.
    private readonly HashSet<string> _fileCountsLoaded = new(StringComparer.OrdinalIgnoreCase);

    public void RequestFileCounts(IReadOnlyList<GraphRowViewModel?> rows)
    {
        if (_session is null)
            return;
        var missing = new List<string>();
        foreach (var row in rows)
        {
            if (row is null || row.IsWorkingCopy || row.Sha is not { Length: > 0 } sha)
                continue;
            if (row.FileCountText.Length > 0 || !_fileCountsLoaded.Add(sha))
                continue;
            missing.Add(sha);
        }

        if (missing.Count == 0)
            return;
        _ = LoadFileCountsAsync(missing, _lifetime.Token);
    }

    private async Task LoadFileCountsAsync(List<string> shas, CancellationToken token)
    {
        var session = _session;
        if (session is null)
            return;
        try
        {
            var counts = await session.FileCountsAsync(shas, token);
            if (token.IsCancellationRequested || counts.Count == 0)
            {
                foreach (var sha in shas)
                    _fileCountsLoaded.Remove(sha);
                return;
            }

            foreach (var row in Rows)
            {
                if (row.Sha is { Length: > 0 } sha && counts.TryGetValue(sha, out var files) && files > 0)
                {
                    row.FileCountText = files.ToString(CultureInfo.InvariantCulture);
                    row.FileCountTooltip = files == 1 ? "1 file changed" : $"{files} files changed";
                }
            }
        }
        catch (GitCommandFailedException)
        {
        }
        catch (OperationCanceledException)
        {
        }
    }

    private GraphRowViewModel WorkingRow(SessionState state) => new()
    {
        IsWorkingCopy = true,
        ShowLanes = false,
        Subject = "Working copy",
        Detail = WorkingDetail(state),
        CreateBranchCommand = CreateBranchCommand,
    };

    /// <summary>Refs grouped by commit id so a history page does not scan every ref for every row.</summary>
    private sealed class RefIndex
    {
        private readonly Dictionary<string, GitRef[]> _byOid;

        private RefIndex(Dictionary<string, GitRef[]> byOid) => _byOid = byOid;

        public static RefIndex Build(IReadOnlyList<GitRef> refs)
        {
            var groups = new Dictionary<string, List<GitRef>>(refs.Count, StringComparer.OrdinalIgnoreCase);
            foreach (var reference in refs)
            {
                if (reference.Oid.Length == 0)
                    continue;
                if (!groups.TryGetValue(reference.Oid, out var list))
                {
                    list = [];
                    groups.Add(reference.Oid, list);
                }

                list.Add(reference);
            }

            var byOid = new Dictionary<string, GitRef[]>(groups.Count, StringComparer.OrdinalIgnoreCase);
            foreach (var (oid, list) in groups)
                byOid.Add(oid, list.ToArray());
            return new RefIndex(byOid);
        }

        public IReadOnlyList<GitRef> For(string sha) =>
            sha.Length > 0 && _byOid.TryGetValue(sha, out var list) ? list : [];
    }

    private GraphRowViewModel CommitRow(GraphCommit commit, SessionState state, RefIndex index)
    {
        var mine = index.For(commit.Commit.Sha);
        var locals = new List<GitRef>();
        foreach (var reference in mine)
        {
            if (reference.Name.StartsWith("refs/heads/", StringComparison.Ordinal))
                locals.Add(reference);
        }

        var checkout = locals.Count == 1 && !locals[0].IsHead;
        var name = checkout ? ShortHead(locals[0].Name) : "";
        var head = !string.IsNullOrEmpty(state.Branch.Oid)
            && string.Equals(state.Branch.Oid, commit.Commit.Sha, StringComparison.OrdinalIgnoreCase);
        return new GraphRowViewModel
        {
            Sha = commit.Commit.Sha,
            Commit = commit.Commit,
            Lanes = commit.Lanes,
            ShowLanes = true,
            DrawLanes = !state.FlatHistory,
            IsHead = head,
            Refs = RefNames(mine, state.HiddenBranches, head),
            Tags = TagNames(mine, state.HiddenBranches),
            ShowCheckout = checkout,
            ShowRewrite = true,
            HistoryFilePath = state.HistoryFilePath,
            CommandOwner = this,
            CheckoutBranch = checkout ? name : null,
        };
    }

    private Task CheckoutRowAsync(GraphRowViewModel? row) =>
        row?.CheckoutBranch is { Length: > 0 } name
            ? RunAsync("Checking out…", ct => Session.SwitchAsync(name, ct))
            : Task.CompletedTask;

    private Task RestoreFileRowAsync(GraphRowViewModel? row) =>
        row is { Commit: { } commit, HistoryFilePath: { } path }
            ? ConfirmRun("Restore file", $"Restore {path} from {Short(commit.Sha)}? This replaces its working-tree contents, including uncommitted changes. The index and branch history will not change.",
                "Restore file", "Restoring file…", ct => _session!.RestoreFileAsync(commit.Sha, path, ct))
            : Task.CompletedTask;

    private Task CreateBranchAtRowAsync(GraphRowViewModel? row) =>
        row?.Commit is { } commit ? CreateBranchAtAsync(commit) : Task.CompletedTask;

    private Task CopyShaRowAsync(GraphRowViewModel? row) =>
        row?.Sha is { Length: > 0 } sha ? CopyText(sha) : Task.CompletedTask;

    private Task PatchRowAsync(GraphRowViewModel? row) =>
        row?.Commit is { } commit ? SavePatchAsync(commit) : Task.CompletedTask;

    private Task ResetSoftRowAsync(GraphRowViewModel? row) =>
        row?.Commit is { } commit ? ResetAsync(commit, "--soft") : Task.CompletedTask;

    private Task ResetMixedRowAsync(GraphRowViewModel? row) =>
        row?.Commit is { } commit ? ResetAsync(commit, "--mixed") : Task.CompletedTask;

    private Task ResetHardRowAsync(GraphRowViewModel? row) =>
        row?.Commit is { } commit ? ResetAsync(commit, "--hard") : Task.CompletedTask;

    private Task CherryPickRowAsync(GraphRowViewModel? row) =>
        row?.Commit is { } commit ? CherryPickAsync(commit) : Task.CompletedTask;

    private Task RevertRowAsync(GraphRowViewModel? row) =>
        row?.Commit is { } commit ? RevertAsync(commit) : Task.CompletedTask;

    private Task RebaseRowAsync(GraphRowViewModel? row) =>
        row?.Commit is { } commit ? RebaseFromRowAsync(commit.Sha, reword: false) : Task.CompletedTask;

    private Task RewordRowAsync(GraphRowViewModel? row) =>
        row?.Commit is { } commit ? RebaseFromRowAsync(commit.Sha, reword: true) : Task.CompletedTask;

    private Task TagRowAsync(GraphRowViewModel? row) =>
        row?.Commit is { } commit ? TagAsync(commit) : Task.CompletedTask;

    private void RebuildFiles(SessionState state)
    {
        _worktreeLfs.Clear();
        foreach (var path in state.LfsPaths)
            _worktreeLfs.Add(path);
        if (!_showingCommitFiles)
            UseViewLfs(_worktreeLfs);
        _workingFiles.Clear();
        var conflicts = state.Entries.Where(entry => entry.Kind == ChangeKind.Unmerged).ToList();
        var staged = state.Entries.Where(entry => entry.Staged && entry.Kind != ChangeKind.Unmerged).ToList();
        var unstaged = state.Entries.Where(entry =>
            entry.Kind != ChangeKind.Unmerged && entry.Kind != ChangeKind.Untracked && entry.Unstaged).ToList();
        var untracked = state.Entries.Where(entry => entry.Kind == ChangeKind.Untracked).ToList();
        AddFileSection("Conflicts", conflicts, stagedList: false, conflict: true);
        AddFileSection("Staged", staged, stagedList: true, conflict: false);
        AddFileSection("Unstaged", unstaged, stagedList: false, conflict: false);
        AddUntrackedSection(untracked);
        if (!_showingCommitFiles)
            CopyFiles(_workingFiles);
    }

    private void AddFileSection(string title, List<StatusEntry> entries, bool stagedList, bool conflict)
    {
        if (entries.Count == 0)
            return;
        var unstagedPaths = title == "Unstaged" ? entries.Select(entry => entry.Path).ToList() : null;
        _workingFiles.Add(new FileRowViewModel
        {
            IsHeader = true,
            Label = title,
            BulkLabel = title switch
            {
                "Staged" => "Unstage all",
                "Unstaged" => "Stage all",
                _ => "",
            },
            BulkCommand = title switch
            {
                "Staged" => UnstageAllCommand,
                "Unstaged" => StageAllCommand,
                _ => UiCommands.Disabled,
            },
            DiscardAllLabel = unstagedPaths is null ? "" : "Discard all",
            DiscardAllCommand = unstagedPaths is null
                ? UiCommands.Disabled
                : new AsyncRelayCommand(() => DiscardUnstagedAsync(unstagedPaths)),
        });
        foreach (var entry in entries)
            _workingFiles.Add(FileRow(entry, stagedList, conflict));
    }

    private void AddUntrackedSection(List<StatusEntry> entries)
    {
        if (entries.Count == 0)
            return;
        var paths = entries.Select(entry => entry.Path).ToList();
        _workingFiles.Add(new FileRowViewModel
        {
            IsHeader = true,
            Label = "Untracked",
            ShowUntrackedActions = true,
            StageCommand = new AsyncRelayCommand(() => AddUntrackedAsync(paths)),
            DiscardCommand = new AsyncRelayCommand(() => DeleteUntrackedAsync(paths, all: true)),
        });
        foreach (var entry in entries)
            _workingFiles.Add(FileRow(entry, stagedList: false, conflict: false));
    }

    private FileRowViewModel FileRow(StatusEntry entry, bool stagedList, bool conflict)
    {
        var path = entry.Path;
        var untracked = entry.Kind == ChangeKind.Untracked;
        var lfs = CheckAttrParser.IsTracked(_worktreeLfs, path, entry.OriginalPath);
        return new FileRowViewModel
        {
            Path = path,
            OriginalPath = entry.OriginalPath,
            Label = entry.OriginalPath is { Length: > 0 } original ? original + " → " + path : path,
            StatusText = conflict ? "U" : untracked ? "?" : (stagedList ? entry.IndexStatus : entry.WorkTreeStatus).ToString(),
            Kind = entry.Kind,
            FromStagedList = stagedList,
            Untracked = untracked,
            LfsTracked = lfs,
            ShowStage = conflict || !stagedList,
            ShowUnstage = stagedList && !conflict,
            ShowDiscard = !conflict,
            ShowMergetool = conflict,
            MergetoolLabel = _inAppMerge ? "Resolve" : "Merge tool",
            MergetoolMenu = _inAppMerge ? "Resolve in editor" : "Open in merge tool",
            ShowHistory = true,
            ShowLfsTrack = !conflict && !lfs,
            ShowLfsUntrack = !conflict && lfs,
            ShowLfsDownload = !conflict && lfs && !untracked,
            StageLabel = untracked ? "Add" : "Stage",
            DiscardLabel = untracked ? "Delete" : "Discard",
            StageCommand = new AsyncRelayCommand(() => RunAsync(
                conflict ? "Staging resolution…" : untracked ? "Adding…" : "Staging…",
                ct => Session.StageFileAsync(path, ct))),
            UnstageCommand = new AsyncRelayCommand(() => RunAsync("Unstaging…", ct => Session.UnstageFileAsync(path, ct))),
            DiscardCommand = new AsyncRelayCommand(() => untracked
                ? DeleteUntrackedAsync([path], all: false)
                : DiscardAsync(path, untracked: false)),
            MergetoolCommand = new AsyncRelayCommand(() => OpenMergeToolAsync(path)),
            HistoryCommand = new AsyncRelayCommand(() => ShowFileHistoryAsync(path)),
            LfsTrackCommand = new AsyncRelayCommand(() => TrackWithLfs(path)),
            LfsUntrackCommand = new AsyncRelayCommand(() => UntrackLfs(path)),
            LfsDownloadCommand = new AsyncRelayCommand(() => DownloadLfs(path)),
        };
    }

    private bool UseInAppMerge() =>
        MergeToolCommand.UseInAppEditor(_host.MergeTool, _session?.Snapshot().Config);

    private Task OpenMergeToolAsync(string path)
    {
        if (_session is null)
            return Task.CompletedTask;
        if (UseInAppMerge())
            return OpenInAppMerge(path);

        return RunAsync("Opening merge tool…", ct => _session.MergetoolAsync(path, _host.MergeTool, ct));
    }

    private Task OpenInAppMerge(string path)
    {
        IEnumerable<FileRowViewModel> files = _showingCommitFiles ? _workingFiles : Files;
        var file = files.FirstOrDefault(candidate =>
            !candidate.IsHeader && candidate.Kind == ChangeKind.Unmerged && candidate.Path == path);
        if (file is null)
            return Task.CompletedTask;
        _applying = true;
        try
        {
            var working = Rows.FirstOrDefault(row => row.IsWorkingCopy);
            if (working is not null && !ReferenceEquals(SelectedGraphRow, working))
                SelectedGraphRow = working;
            if (_showingCommitFiles)
            {
                RestoreWorkingFiles();
                _applying = true;
            }
            SelectedFile = file;
        }
        finally
        {
            _applying = false;
        }

        _allowLarge = false;
        return LoadDetailsAsync();
    }

    public Task ApplyMergePreference()
    {
        if (_session is null)
            return Task.CompletedTask;
        var state = _session.Snapshot();
        var inApp = MergeToolCommand.UseInAppEditor(_host.MergeTool, state.Config);
        if (inApp == _inAppMerge)
            return Task.CompletedTask;

        _inAppMerge = inApp;
        var path = SelectedFile is { IsHeader: false } selected ? selected.Path : null;
        var staged = SelectedFile?.FromStagedList ?? false;
        RebuildFiles(state);
        if (_showingCommitFiles)
            return Task.CompletedTask;

        _applying = true;
        try
        {
            SelectedFile = Files.FirstOrDefault(candidate => !candidate.IsHeader && candidate.Path == path && candidate.FromStagedList == staged)
                ?? Files.FirstOrDefault(candidate => !candidate.IsHeader && candidate.Path == path)
                ?? Files.FirstOrDefault(candidate => !candidate.IsHeader);
        }
        finally
        {
            _applying = false;
        }

        return ShowingWorkingCopy ? LoadDiffAsync() : Task.CompletedTask;
    }

    private Task DiscardAsync(string path, bool untracked)
    {
        if (_host.Dialogs is not { } dialogs || _session is null)
            return Task.CompletedTask;
        return HoldFocus(async () =>
        {
            var ok = await dialogs.ConfirmAsync(
                "Discard",
                $"Discard changes to {path}? This cannot be undone.",
                "Discard");
            if (!ok || _session is null)
                return;
            if (untracked)
                await RunAsync("Discarding…", ct => _session.DiscardUntrackedAsync(path, ct));
            else
                await RunAsync("Discarding…", ct => _session.DiscardTrackedAsync(path, ct));
        });
    }

    /// <summary>
    /// Asks, then restores the unstaged paths captured when the row was built.
    /// The index is the source, so staged changes and untracked files stay.
    /// </summary>
    private Task DiscardUnstagedAsync(IReadOnlyList<string> paths)
    {
        if (_host.Dialogs is not { } dialogs || _session is null || paths.Count == 0)
            return Task.CompletedTask;
        return HoldFocus(async () =>
        {
            var ok = await dialogs.ConfirmAsync(
                "Discard unstaged",
                Listed("Discard unstaged changes in these files? Staged changes and untracked files stay. This cannot be undone.", paths),
                "Discard all");
            if (!ok || _session is null)
                return;
            await RunAsync("Discarding unstaged…", ct => _session.DiscardWorktreePathsAsync(paths, ct));
        });
    }

    private Task AddUntrackedAsync(IReadOnlyList<string> paths)
    {
        if (_session is null || paths.Count == 0)
            return Task.CompletedTask;
        return RunAsync("Adding untracked…", ct => _session.StagePathsAsync(paths, ct));
    }

    /// <summary>
    /// Asks, then removes the untracked paths captured when the row was built.
    /// <c>git clean -fd</c> also removes a directory that status listed once.
    /// </summary>
    private Task DeleteUntrackedAsync(IReadOnlyList<string> paths, bool all)
    {
        if (_host.Dialogs is not { } dialogs || _session is null || paths.Count == 0)
            return Task.CompletedTask;
        return HoldFocus(async () =>
        {
            var message = paths.Count == 1 && !all
                ? $"Delete {paths[0]}? This cannot be undone."
                : Listed("Delete these untracked files? This cannot be undone.", paths);
            var ok = await dialogs.ConfirmAsync(
                all ? "Delete untracked" : "Delete",
                message,
                all ? "Delete all" : "Delete");
            if (!ok || _session is null)
                return;
            await RunAsync("Deleting untracked…", ct => _session.DiscardUntrackedPathsAsync(paths, ct));
        });
    }

    private void RebuildLocations(SessionState state)
    {
        var selected = SelectedLocation?.Key;
        RememberCollapsed();
        PruneFavorites(state);
        _locationRoots.Clear();

        var head = HeadLabel(state.Branch);
        var anyBranchHidden = state.HiddenBranches.Any(BranchVisibility.IsGraphBranch);
        var branches = new List<LocationItem>();
        foreach (var branch in state.Refs.Where(reference => reference.Name.StartsWith("refs/heads/", StringComparison.Ordinal))
                     .OrderBy(reference => reference.Name, StringComparer.Ordinal))
        {
            var name = ShortHead(branch.Name);
            var current = branch.IsHead;
            var hidden = state.HiddenBranches.Contains(branch.Name);
            branches.Add(new LocationItem
            {
                Key = "b:" + name,
                Label = name + UpstreamTrackParser.Suffix(branch.Ahead, branch.Behind),
                SearchText = name,
                IsCurrent = current,
                Oid = branch.Oid,
                ShowCheckout = !current,
                ShowMerge = !current,
                ShowRebase = !current,
                MergeLabel = $"Merge {name} into {head}",
                RebaseLabel = $"Rebase {head} onto {name}",
                ShowDelete = !current,
                ShowSetUpstream = true,
                ShowReveal = true,
                ShowHide = true,
                ShowHideOthers = true,
                ShowEye = true,
                ShowFavorite = true,
                IsFavorite = _favoriteBranches.Contains(branch.Name),
                FavoriteLabel = _favoriteBranches.Contains(branch.Name) ? "Unfavorite" : "Favorite",
                EyeHidden = hidden,
                EyeOpen = !hidden,
                HideLabel = hidden ? "Show branch" : "Hide branch",
                ShowAllBranches = anyBranchHidden,
                LabelOpacity = hidden ? 0.45 : 1,
                FavoriteCommand = new RelayCommand(() => ToggleFavorite(branch.Name)),
                CheckoutCommand = new AsyncRelayCommand(() => RunAsync("Checking out…", ct => Session.SwitchAsync(name, ct))),
                MergeCommand = new AsyncRelayCommand(() => MergeNamedAsync(name)),
                RebaseCommand = new AsyncRelayCommand(() => RebaseOntoAsync(name)),
                DeleteCommand = new AsyncRelayCommand(() => DeleteNamedAsync(name)),
                SetUpstreamCommand = new AsyncRelayCommand(() => SetUpstreamNamedAsync(name)),
                RevealCommand = new AsyncRelayCommand(() => RevealAsync(branch.Oid, name)),
                HideCommand = new AsyncRelayCommand(() => ToggleHiddenAsync(branch.Name)),
                HideOthersCommand = new AsyncRelayCommand(() => HideOthersAsync(branch.Name)),
                ShowAllBranchesCommand = new AsyncRelayCommand(ShowAllBranchesAsync),
            });
        }

        _locationRoots.Add(Section("h:branches", "Branches", GroupLocations(branches, "b", splitEverySlash: true), branches.Count));

        var trackedRefs = state.Refs.Where(reference =>
            reference.Name.StartsWith("refs/remotes/", StringComparison.Ordinal)
            && !reference.Name.EndsWith("/HEAD", StringComparison.Ordinal)).ToList();
        foreach (var group in trackedRefs.GroupBy(reference => RemoteGroup(reference.Name)).OrderBy(group => group.Key, StringComparer.Ordinal))
        {
            var tracked = new List<LocationItem>();
            var remoteName = group.Key;
            foreach (var remote in group.OrderBy(reference => reference.Name, StringComparer.Ordinal))
            {
                var name = ShortRemote(remote.Name);
                var branchName = name.Length > remoteName.Length + 1 ? name[(remoteName.Length + 1)..] : name;
                var hidden = state.HiddenBranches.Contains(remote.Name);
                tracked.Add(new LocationItem
                {
                    Key = "r:" + name,
                    Label = branchName,
                    SearchText = name,
                    Oid = remote.Oid,
                    ShowCheckout = true,
                    ShowDelete = true,
                    ShowReveal = true,
                    ShowHide = true,
                    ShowHideOthers = true,
                    ShowEye = true,
                    ShowFavorite = true,
                    IsFavorite = _favoriteBranches.Contains(remote.Name),
                    FavoriteLabel = _favoriteBranches.Contains(remote.Name) ? "Unfavorite" : "Favorite",
                    EyeHidden = hidden,
                    EyeOpen = !hidden,
                    HideLabel = hidden ? "Show branch" : "Hide branch",
                    ShowAllBranches = anyBranchHidden,
                    LabelOpacity = hidden ? 0.45 : 1,
                    FavoriteCommand = new RelayCommand(() => ToggleFavorite(remote.Name)),
                    CheckoutCommand = new AsyncRelayCommand(() => RunAsync("Checking out…", ct => Session.SwitchTrackAsync(name, ct))),
                    DeleteCommand = new AsyncRelayCommand(() => DeleteRemoteBranchAsync(remoteName, branchName)),
                    RevealCommand = new AsyncRelayCommand(() => RevealAsync(remote.Oid, name)),
                    HideCommand = new AsyncRelayCommand(() => ToggleHiddenAsync(remote.Name)),
                    HideOthersCommand = new AsyncRelayCommand(() => HideOthersAsync(remote.Name)),
                    ShowAllBranchesCommand = new AsyncRelayCommand(ShowAllBranchesAsync),
                });
            }

            _locationRoots.Add(Section("h:remote:" + group.Key, group.Key, GroupLocations(tracked, "r:" + group.Key, splitEverySlash: true), tracked.Count));
        }

        var tags = new List<LocationItem>();
        foreach (var tag in state.Refs.Where(reference => reference.Name.StartsWith("refs/tags/", StringComparison.Ordinal))
                     .OrderBy(reference => reference.Name, StringComparer.Ordinal))
        {
            var name = tag.Name["refs/tags/".Length..];
            tags.Add(new LocationItem
            {
                Key = "t:" + name,
                Label = name,
                SearchText = name,
                Oid = tag.Oid,
                ShowTag = true,
                RevealCommand = new AsyncRelayCommand(() => RevealAsync(tag.Oid, name)),
                CreateBranchFromTagCommand = new AsyncRelayCommand(() => CreateBranchFromTagAsync(name)),
                CheckoutTagCommand = new AsyncRelayCommand(() => CheckoutTagAsync(name)),
                PushTagCommand = new AsyncRelayCommand(() => PushTagAsync(name)),
                DeleteCommand = new AsyncRelayCommand(() => DeleteTagAsync(name)),
                DeleteRemoteTagCommand = new AsyncRelayCommand(() => DeleteRemoteTagAsync(name)),
            });
        }

        _locationRoots.Add(Section("h:tags", "Tags", GroupLocations(tags, "t"), tags.Count));

        var remotes = new List<LocationItem>();
        foreach (var remote in state.Remotes.OrderBy(name => name, StringComparer.Ordinal))
        {
            remotes.Add(new LocationItem
            {
                Key = "m:" + remote,
                Label = remote,
                SearchText = remote,
                ShowDelete = true,
                ShowRename = true,
                DeleteCommand = new AsyncRelayCommand(() => RemoveRemoteAsync(remote)),
                RenameCommand = new AsyncRelayCommand(() => RenameRemoteAsync(remote)),
            });
        }

        _locationRoots.Add(Section("h:remotes", "Remotes", remotes, remotes.Count));

        var stashes = new List<LocationItem>();
        foreach (var stash in state.Stashes)
        {
            var hidden = state.HiddenBranches.Contains(BranchVisibility.StashToken(stash.Sha));
            var label = stash.Ref + "  " + stash.Subject;
            stashes.Add(new LocationItem
            {
                Key = "s:" + stash.Ref,
                Label = label,
                SearchText = label,
                ShowPop = true,
                ShowApply = true,
                ShowDrop = true,
                ShowReveal = true,
                Oid = stash.Sha,
                ShowEye = true,
                EyeHidden = hidden,
                EyeOpen = !hidden,
                HideLabel = hidden ? "Show stash" : "Hide stash",
                LabelOpacity = hidden ? 0.45 : 1,
                PopCommand = new AsyncRelayCommand(() => PopStashAsync(stash)),
                ApplyCommand = new AsyncRelayCommand(() => ApplyStashAsync(stash)),
                DropCommand = new AsyncRelayCommand(() => DropStashAsync(stash)),
                RevealCommand = new AsyncRelayCommand(() => RevealAsync(stash.Sha, stash.Ref)),
                HideCommand = new AsyncRelayCommand(() => ToggleHiddenAsync(BranchVisibility.StashToken(stash.Sha))),
            });
        }

        _locationRoots.Add(Section("h:stashes", "Stashes", stashes, stashes.Count));

        var modules = new List<LocationItem>();
        foreach (var module in state.Submodules)
        {
            var suffix = module.State switch
            {
                SubmoduleState.Uninitialized => "not checked out",
                SubmoduleState.Modified => "modified",
                SubmoduleState.Conflict => "conflict",
                _ => string.IsNullOrEmpty(module.Describe) ? Short(module.Sha) : module.Describe,
            };
            modules.Add(new LocationItem
            {
                Key = "u:" + module.Path,
                Label = module.Path + "  " + suffix,
                SearchText = module.Path,
                ShowOpen = module.State != SubmoduleState.Uninitialized,
                OpenCommand = new AsyncRelayCommand(() => OpenSubmoduleAsync(module)),
            });
        }

        _locationRoots.Add(Section("h:submodules", "Submodules", modules, modules.Count));

        if (state.Worktrees.Count > 0)
        {
            var trees = new List<LocationItem>();
            foreach (var tree in state.Worktrees.OrderBy(tree => tree.Path, StringComparer.Ordinal))
            {
                var current = Toplevel is not null && RepoPath.Same(tree.Path, Toplevel);
                var shown = WslPath.TryParseUnc(tree.Path, out _, out var linux) ? linux : tree.Path;
                var tracked = tree.Branch is null
                    ? null
                    : state.Refs.FirstOrDefault(reference => reference.Name == tree.Branch);
                var name = tree.Bare
                    ? "bare"
                    : tree.Detached ? "detached " + Short(tree.Head) : ShortHead(tree.Branch ?? "");
                if (tree.Locked)
                    name += string.IsNullOrEmpty(tree.LockReason) ? " locked" : " locked: " + tree.LockReason;
                var pending = tracked is null ? "" : UpstreamTrackParser.Suffix(tracked.Ahead, tracked.Behind);
                var linked = !tree.Main && !tree.Bare;
                trees.Add(new LocationItem
                {
                    Key = "w:" + tree.Path,
                    Label = name + pending + "  " + shown,
                    SearchText = shown + " " + tree.Path,
                    IsCurrent = current,
                    ShowOpen = !current,
                    ShowRemove = linked && !current,
                    ShowLock = linked && !tree.Locked,
                    ShowUnlock = linked && tree.Locked,
                    ShowMove = linked && !current && !tree.Locked,
                    OpenCommand = new AsyncRelayCommand(() => _host.OpenRepositoryAsync(tree.Path)),
                    RemoveCommand = new AsyncRelayCommand(() => RemoveWorktreeAsync(tree)),
                    LockCommand = new AsyncRelayCommand(() => LockWorktreeAsync(tree)),
                    UnlockCommand = new AsyncRelayCommand(() => UnlockWorktreeAsync(tree)),
                    MoveCommand = new AsyncRelayCommand(() => MoveWorktreeAsync(tree)),
                });
            }

            _locationRoots.Add(Section("h:worktrees", "Worktrees", trees, trees.Count));
        }

        PublishLocations(selected);
    }

    public void ToggleLocation(LocationItem item)
    {
        if (item.Children.Count == 0)
            return;
        item.IsExpanded = !item.IsExpanded;
        if (item.CollapseKey.Length > 0)
        {
            if (item.IsExpanded)
                _collapsedLocations.Remove(item.CollapseKey);
            else
                _collapsedLocations.Add(item.CollapseKey);
        }

        PublishLocations(SelectedLocation?.Key);
        _host.Save();
    }

    [RelayCommand]
    private void ExpandAllLocations() => SetEveryLocationExpanded(true);

    [RelayCommand]
    private void CollapseAllLocations() => SetEveryLocationExpanded(false);

    private void SetEveryLocationExpanded(bool expanded)
    {
        FoldLocations(_locationRoots, expanded);
        _collapsedLocations.Clear();
        if (!expanded)
            RememberCollapsed();
        PublishLocations(SelectedLocation?.Key);
        _host.Save();
    }

    private static void FoldLocations(IEnumerable<LocationItem> items, bool expanded)
    {
        foreach (var item in items)
        {
            if (item.Children.Count > 0)
                item.IsExpanded = expanded;
            FoldLocations(item.Children, expanded);
        }
    }

    private void PublishLocations(string? selectedKey)
    {
        var flat = new List<LocationItem>();
        var filter = LocationFilter.Trim();
        foreach (var root in _locationRoots)
        {
            if (filter.Length == 0)
                AppendVisible(root, 0, flat);
            else
                AppendFiltered(root, 0, filter, flat);
        }

        Locations.Reset(flat);
        SelectedLocation = selectedKey is null ? null : flat.FirstOrDefault(item => item.Key == selectedKey);
    }

    private static bool AppendFiltered(LocationItem item, int depth, string filter, List<LocationItem> flat)
    {
        if (Matches(item, filter))
        {
            AppendAll(item, depth, flat);
            return true;
        }

        if (item.Children.Count == 0)
            return false;

        var start = flat.Count;
        item.Depth = depth;
        flat.Add(item);
        var any = false;
        foreach (var child in item.Children)
        {
            if (AppendFiltered(child, depth + 1, filter, flat))
                any = true;
        }

        if (any)
            return true;
        flat.RemoveRange(start, flat.Count - start);
        return false;
    }

    private static void AppendAll(LocationItem item, int depth, List<LocationItem> flat)
    {
        item.Depth = depth;
        flat.Add(item);
        foreach (var child in item.Children)
            AppendAll(child, depth + 1, flat);
    }

    private static bool Matches(LocationItem item, string filter)
    {
        if (item.SearchText.Contains(filter, StringComparison.OrdinalIgnoreCase))
            return true;
        return !item.IsHeader && item.Label.Contains(filter, StringComparison.OrdinalIgnoreCase);
    }

    private static void AppendVisible(LocationItem item, int depth, List<LocationItem> flat)
    {
        item.Depth = depth;
        flat.Add(item);
        if (!item.IsExpanded)
            return;
        foreach (var child in item.Children)
            AppendVisible(child, depth + 1, flat);
    }

    private void RememberCollapsed() => RememberCollapsed(_locationRoots);

    private void RememberCollapsed(IEnumerable<LocationItem> items)
    {
        foreach (var item in items)
        {
            if (item.Children.Count > 0 && item.CollapseKey.Length > 0)
            {
                if (item.IsExpanded)
                    _collapsedLocations.Remove(item.CollapseKey);
                else
                    _collapsedLocations.Add(item.CollapseKey);
            }

            RememberCollapsed(item.Children);
        }
    }

    /// <summary>
    /// A favorite whose ref is gone, locally or as a remote-tracking branch, leaves the saved set.
    /// The opening snapshot can paint before refs are read, with an empty list and history generation 0.
    /// That list is not "every favorite is gone".
    /// </summary>
    private void PruneFavorites(SessionState state)
    {
        if (state.HistoryGeneration == 0 || _favoriteBranches.Count == 0)
            return;
        var live = new HashSet<string>(StringComparer.Ordinal);
        foreach (var reference in state.Refs)
        {
            if (BranchVisibility.IsGraphBranch(reference.Name))
                live.Add(reference.Name);
        }

        if (_favoriteBranches.RemoveWhere(name => !live.Contains(name)) > 0)
            _host.Save();
    }

    private void ToggleFavorite(string refName)
    {
        if (!BranchVisibility.IsGraphBranch(refName))
            return;
        if (!_favoriteBranches.Add(refName))
            _favoriteBranches.Remove(refName);
        if (_session is not null)
            RebuildLocations(_session.Snapshot());
        _host.Save();
    }

    private List<LocationItem> GroupLocations(IReadOnlyList<LocationItem> leaves, string scope, bool splitEverySlash = false)
    {
        var byPath = new Dictionary<string, LocationItem>(StringComparer.Ordinal);
        foreach (var leaf in leaves)
            byPath[leaf.Label] = leaf;
        return MapNodes(PathGrouping.Group(byPath.Keys, splitEverySlash), byPath, scope);
    }

    private List<LocationItem> MapNodes(
        IReadOnlyList<PathGrouping.Node> nodes,
        Dictionary<string, LocationItem> byPath,
        string scope)
    {
        var list = new List<LocationItem>();
        foreach (var node in nodes)
        {
            var children = MapNodes(node.Children, byPath, scope);
            var refs = (node.RefPath is null ? 0 : 1) + children.Sum(RefCount);
            var label = node.Children.Count == 0 ? node.Label : $"{node.Label} ({refs})";
            if (node.RefPath is { } path && byPath.TryGetValue(path, out var leaf))
            {
                leaf.Label = label;
                leaf.SortName = node.Label;
                foreach (var child in children)
                    leaf.Children.Add(child);
                if (children.Count > 0)
                {
                    ApplyFold(leaf, scope + ":" + node.FullName);
                    leaf.IconName = LocationIcons.Folder;
                }

                list.Add(leaf);
                continue;
            }

            var folder = new LocationItem
            {
                Key = "g:" + scope + ":" + node.FullName,
                Label = label,
                SortName = node.Label,
                IconName = children.Count > 0 ? LocationIcons.Folder : "",
            };
            ApplyFold(folder, scope + ":" + node.FullName);
            foreach (var child in children)
                folder.Children.Add(child);
            list.Add(folder);
        }

        // Favorites, and folders that contain one, stay in this grouped tree and sort ahead of the rest.
        // The same path still builds the same parent folders. Name breaks ties.
        if (list.Exists(ContainsFavorite))
            list.Sort(CompareFavorites);
        return list;
    }

    private static int CompareFavorites(LocationItem left, LocationItem right)
    {
        var leftFavorite = ContainsFavorite(left);
        var rightFavorite = ContainsFavorite(right);
        if (leftFavorite != rightFavorite)
            return leftFavorite ? -1 : 1;
        return StringComparer.Ordinal.Compare(left.SortName, right.SortName);
    }

    private static bool ContainsFavorite(LocationItem item)
    {
        if (item.IsFavorite)
            return true;
        foreach (var child in item.Children)
        {
            if (ContainsFavorite(child))
                return true;
        }

        return false;
    }

    private void ApplyFold(LocationItem item, string collapseKey)
    {
        item.CollapseKey = collapseKey;
        item.IsExpanded = !_collapsedLocations.Contains(collapseKey);
    }

    private static int RefCount(LocationItem item) =>
        (item.Key.StartsWith("g:", StringComparison.Ordinal) ? 0 : 1) + item.Children.Sum(RefCount);

    private LocationItem Section(string key, string title, IReadOnlyList<LocationItem> children, int count)
    {
        var section = new LocationItem
        {
            IsHeader = true,
            Key = key,
            Label = $"{title} ({count})",
            SearchText = title,
            IsExpanded = !_collapsedLocations.Contains(key),
            CollapseKey = key,
            IconName = LocationIcons.ForSection(key),
        };
        foreach (var child in children)
            section.Children.Add(child);
        return section;
    }

    private Task MergeNamedAsync(string name)
    {
        if (_host.Dialogs is not { } dialogs || _session is null || IsBusy)
            return Task.CompletedTask;
        var current = HeadLabel(_session.Snapshot().Branch);
        return HoldFocus(async () =>
        {
            var ok = await dialogs.ConfirmAsync("Merge", $"Merge {name} into {current}?", "Merge");
            if (!ok || _session is null)
                return;
            await RunAsync("Merging…", ct => _session.MergeAsync(name, ct));
        });
    }

    private Task RebaseOntoAsync(string name)
    {
        if (_host.Dialogs is not { } dialogs || _session is null || IsBusy)
            return Task.CompletedTask;
        var current = HeadLabel(_session.Snapshot().Branch);
        return HoldFocus(async () =>
        {
            var ok = await dialogs.ConfirmAsync("Rebase", $"Rebase {current} onto {name}?", "Rebase");
            if (!ok || _session is null)
                return;
            await RunAsync("Rebasing…", ct => _session.RebaseAsync(name, ct));
        });
    }

    private Task DeleteNamedAsync(string name)
    {
        if (_host.Dialogs is not { } dialogs || _session is null || IsBusy)
            return Task.CompletedTask;
        return HoldFocus(async () =>
        {
            var ok = await dialogs.ConfirmAsync("Delete branch", $"Delete {name}?", "Delete");
            if (!ok || _session is null)
                return;
            var unmerged = false;
            await RunAsync("Deleting branch…", async ct =>
            {
                try
                {
                    await _session.DeleteBranchAsync(name, ct);
                }
                catch (GitCommandFailedException exception) when (IsNotFullyMerged(exception))
                {
                    unmerged = true;
                }
            });
            if (!unmerged || _session is null)
                return;
            var force = await dialogs.ConfirmAsync(
                "Force delete branch",
                $"{name} is not fully merged. Force delete removes it anyway.",
                "Force delete");
            if (!force || _session is null)
                return;
            await RunAsync("Deleting branch…", ct => _session.ForceDeleteBranchAsync(name, ct));
        });
    }

    private Task DeleteRemoteBranchAsync(string remote, string branch)
    {
        if (_host.Dialogs is not { } dialogs || _session is null || IsBusy)
            return Task.CompletedTask;
        var shown = remote + "/" + branch;
        return HoldFocus(async () =>
        {
            var ok = await dialogs.ConfirmAsync("Delete branch", $"Delete {shown} from {remote}?", "Delete");
            if (!ok || _session is null)
                return;
            bool merged;
            try
            {
                using var pending = new PendingRepositoryWork(this);
                merged = await _session.IsMergedIntoHeadAsync(shown, _lifetime.Token);
            }
            catch (GitCommandFailedException exception)
            {
                Fail(exception.Message);
                return;
            }
            catch (OperationCanceledException)
            {
                return;
            }

            if (_lifetime.IsCancellationRequested)
                return;
            if (!merged)
            {
                var force = await dialogs.ConfirmAsync(
                    "Force delete branch",
                    $"{shown} is not fully merged. Force delete removes it from {remote} anyway.",
                    "Force delete");
                if (!force || _session is null)
                    return;
            }

            var progress = Progress();
            await RunAsync("Deleting branch…", ct => _session.DeleteRemoteBranchAsync(remote, branch, progress, ct));
        });
    }

    private static bool IsNotFullyMerged(GitCommandFailedException exception) =>
        exception.StandardError.Contains("not fully merged", StringComparison.OrdinalIgnoreCase);

    private Task SetUpstreamNamedAsync(string branch)
    {
        if (_host.Dialogs is not { } dialogs || _session is null || IsBusy)
            return Task.CompletedTask;
        var options = _session.Snapshot().Refs
            .Where(reference => reference.Name.StartsWith("refs/remotes/", StringComparison.Ordinal)
                && !reference.Name.EndsWith("/HEAD", StringComparison.Ordinal))
            .Select(reference => ShortRemote(reference.Name))
            .ToList();
        if (options.Count == 0)
        {
            Fail("There is no remote-tracking branch to use as upstream.");
            return Task.CompletedTask;
        }

        return HoldFocus(async () =>
        {
            var pick = await dialogs.PickAsync("Set upstream", $"Upstream for {branch}", options);
            if (pick is null || _session is null)
                return;
            await RunAsync("Setting upstream…", ct => _session.SetUpstreamAsync(branch, pick, ct));
        });
    }

    /// <summary>The graph row a branch, tag, or stash click asked History to show. The history list scrolls to it.</summary>
    public GraphRowViewModel? GraphScrollRow { get; private set; }

    private void ShowInHistory(GraphRowViewModel row)
    {
        _host.FocusDock(DockIds.History);
        SelectedGraphRow = row;
        GraphScrollRow = row;
        OnPropertyChanged(nameof(GraphScrollRow));
    }

    private async Task RevealAsync(string oid, string? revision = null)
    {
        if (_session is null || _lifetime.IsCancellationRequested)
            return;
        using var pending = new PendingRepositoryWork(this);
        _host.FocusDock(DockIds.History);
        RepositoryFilesTabOn = false;
        IsLoadingHistory = true;
        try
        {
            for (var attempt = 0; attempt < 12; attempt++)
            {
                var found = Rows.FirstOrDefault(row => string.Equals(row.Sha, oid, StringComparison.OrdinalIgnoreCase));
                if (found is not null)
                {
                    ShowInHistory(found);
                    return;
                }

                var state = _session.Snapshot();
                if (state.HistoryEnded || HiddenTipOutsideGraph(state, oid))
                    break;
                var pastCap = state.HistoryCapped;
                var loaded = await _session.LoadMoreHistoryAsync(pastCap, _lifetime.Token);
                Apply(_session.Snapshot());
                if (!loaded)
                {
                    if (!pastCap && _session.Snapshot().HistoryCapped)
                        continue;
                    break;
                }
            }

            var row = Rows.FirstOrDefault(candidate => string.Equals(candidate.Sha, oid, StringComparison.OrdinalIgnoreCase));
            if (row is null)
            {
                // The commit sits outside the loaded graph, for example on a hidden branch.
                // Load history up to it instead of failing, the way a revision search would.
                await _session.SetHistoryAsync(new HistoryQuery(string.IsNullOrEmpty(revision) ? oid : revision, null, null, null, false, false), _lifetime.Token);
                Apply(_session.Snapshot());
                row = Rows.FirstOrDefault(candidate => string.Equals(candidate.Sha, oid, StringComparison.OrdinalIgnoreCase));
            }

            if (row is null)
                Fail("That commit is not in the loaded history.");
            else
                ShowInHistory(row);
        }
        // A write evicts in-flight reads through the scheduler epoch, not _lifetime.
        catch (OperationCanceledException)
        {
        }
        catch (GitCommandFailedException exception)
        {
            Fail(exception.Message);
        }
        catch (RepositoryActionException exception)
        {
            Fail(exception.Message);
        }
        finally
        {
            IsLoadingHistory = false;
        }
    }

    /// <summary>
    /// A hidden branch tip is not in the filtered walk, so paging will not find it.
    /// A visible branch or a visible stash at the same commit still belongs in the graph.
    /// </summary>
    private static bool HiddenTipOutsideGraph(SessionState state, string oid)
    {
        var hiddenTip = false;
        foreach (var reference in state.Refs)
        {
            if (!string.Equals(reference.Oid, oid, StringComparison.OrdinalIgnoreCase))
                continue;
            if (!BranchVisibility.IsGraphBranch(reference.Name))
                continue;
            if (state.HiddenBranches.Contains(reference.Name))
                hiddenTip = true;
            else
                return false;
        }

        foreach (var stash in state.Stashes)
        {
            if (!string.Equals(stash.Sha, oid, StringComparison.OrdinalIgnoreCase))
                continue;
            if (state.HiddenBranches.Contains(BranchVisibility.StashToken(stash.Sha)))
                hiddenTip = true;
            else
                return false;
        }

        return hiddenTip;
    }

    private async Task<string?> PickRefAsync(string title, string message)
    {
        if (_host.Dialogs is null || _session is null)
            return null;
        var options = _session.Snapshot().Refs
            .Where(reference => reference.Name.StartsWith("refs/heads/", StringComparison.Ordinal)
                || (reference.Name.StartsWith("refs/remotes/", StringComparison.Ordinal)
                    && !reference.Name.EndsWith("/HEAD", StringComparison.Ordinal)))
            .Select(reference => reference.Name.StartsWith("refs/heads/", StringComparison.Ordinal)
                ? ShortHead(reference.Name)
                : ShortRemote(reference.Name))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        var pick = await _host.Dialogs.PickAsync(title, message, options);
        if (pick is null)
            return null;
        var match = _session.Snapshot().Refs.FirstOrDefault(reference =>
            ShortHead(reference.Name) == pick || ShortRemote(reference.Name) == pick);
        return match?.Name;
    }

    private async Task LoadMoreAsync(bool pastCap)
    {
        if (_session is null || _loadingMore || IsBusy || _lifetime.IsCancellationRequested)
            return;
        using var pending = new PendingRepositoryWork(this);
        _loadingMore = true;
        IsLoadingHistory = true;
        try
        {
            await _session.LoadMoreHistoryAsync(pastCap, _lifetime.Token);
            Apply(_session.Snapshot());
        }
        catch (OperationCanceledException)
        {
        }
        catch (GitCommandFailedException exception)
        {
            Fail(exception.Message);
        }
        finally
        {
            _loadingMore = false;
            IsLoadingHistory = false;
        }
    }

    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task LoadDetailsAsync()
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            await OnUi(LoadDetailsAsync).ConfigureAwait(false);
            return;
        }

        if (_applying || _lifetime.IsCancellationRequested)
            return;
        using var pending = new PendingRepositoryWork(this);
        var row = SelectedGraphRow;
        if (row is null || row.IsWorkingCopy)
        {
            ShowingWorkingCopy = true;
            ShowingCommit = false;
            ClearCommitFields();
            _shownSha = null;
            _stashRef = null;
            if (_showingCommitFiles)
                RestoreWorkingFiles();
            await LoadDiffAsync();
            return;
        }

        ShowingWorkingCopy = false;
        ShowingCommit = true;
        var sha = row.Sha ?? "";
        var same = _shownSha == sha && _showingCommitFiles;
        CommitShaText = sha;
        CommitAuthorText = AuthorLine(row.Commit);
        CommitDateText = row.Commit is null ? "" : CommitStamp(row.Commit.AuthorUnixSeconds);
        ShowCommitIdentity = CommitAuthorText.Length > 0 || CommitDateText.Length > 0;
        // The body arrives after the subject. Selecting this commit again must not drop it.
        if (!same)
        {
            CommitMessageText = row.Subject;
            ShowCommitStats = false;
        }

        if (_session is null || sha.Length == 0 || same)
            return;
        ReplaceDetails();
        var token = _details!.Token;
        try
        {
            var parent = row.Commit?.Parents.Count > 0 ? row.Commit.Parents[0] : null;
            var stash = _session.Snapshot().Stashes.FirstOrDefault(entry =>
                string.Equals(entry.Sha, sha, StringComparison.OrdinalIgnoreCase));
            _diffParent = parent;
            _stashRef = stash?.Ref;
            var files = stash is null
                ? await _session.CommitFilesAsync(sha, parent, token)
                : await _session.StashFilesAsync(stash.Ref, token);
            if (files is null || token.IsCancellationRequested)
                return;
            var tracked = await LfsMarksAsync(files, sha, token);
            if (token.IsCancellationRequested)
                return;
            ShowCommitFiles(files, tracked);
            _shownSha = sha;
            if (stash is null)
                await ApplyCommitStatsAsync(parent, sha, token);
            else
                await ApplyStashStatsAsync(stash.Ref, token);
            try
            {
                var message = await _session.CommitMessageAsync(sha, token);
                if (!token.IsCancellationRequested && message.Length > 0)
                    CommitMessageText = message;
            }
            catch (GitCommandFailedException)
            {
            }

            await LoadDiffAsync();
        }
        catch (OperationCanceledException)
        {
        }
        catch (GitCommandFailedException exception)
        {
            Fail(exception.Message);
        }
    }

    private string? _diffParent;

    // Set while the selected commit is a stash, so the file list and diff include its untracked files.
    private string? _stashRef;

    private void RestoreWorkingFiles()
    {
        var previous = SelectedFile;
        _showingCommitFiles = false;
        UseViewLfs(_worktreeLfs);
        _applying = true;
        try
        {
            CopyFiles(_workingFiles);
            SelectedFile = Files.FirstOrDefault(candidate => !candidate.IsHeader && candidate.Path == previous?.Path && candidate.FromStagedList == (previous?.FromStagedList ?? false))
                ?? Files.FirstOrDefault(candidate => !candidate.IsHeader);
        }
        finally
        {
            _applying = false;
        }
    }

    /// <summary>
    /// The file list view runs the replacement while holding the working-copy scroll position.
    /// </summary>
    public event Action<Action>? PreserveFileScroll;

    private void CopyFiles(IReadOnlyList<FileRowViewModel> rows)
    {
        void Apply()
        {
            Files.Clear();
            foreach (var row in rows)
                Files.Add(row);
        }

        var preserve = PreserveFileScroll;
        if (preserve is null)
            Apply();
        else
            preserve(Apply);
    }

    private void ShowCommitFiles(IReadOnlyList<CommitFileChange> files, IReadOnlySet<string> tracked)
    {
        var previous = SelectedFile?.Path;
        _showingCommitFiles = true;
        UseViewLfs(tracked);
        _applying = true;
        try
        {
            var rows = new List<FileRowViewModel>(files.Count + 1);
            if (files.Count > 0)
                rows.Add(new FileRowViewModel { IsHeader = true, Label = $"Changes ({files.Count})" });
            foreach (var change in files)
            {
                rows.Add(new FileRowViewModel
                {
                    Path = change.Path,
                    OriginalPath = change.OriginalPath,
                    Label = change.OriginalPath is { Length: > 0 } original ? original + " → " + change.Path : change.Path,
                    StatusText = Letter(change.Kind),
                    Kind = change.Kind,
                    LfsTracked = CheckAttrParser.IsTracked(tracked, change.Path, change.OriginalPath),
                    ShowHistory = true,
                    HistoryCommand = new AsyncRelayCommand(() => ShowFileHistoryAsync(change.Path)),
                });
            }

            Files.Reset(rows);
            SelectedFile = rows.FirstOrDefault(candidate => !candidate.IsHeader && candidate.Path == previous)
                ?? rows.FirstOrDefault(candidate => !candidate.IsHeader);
        }
        finally
        {
            _applying = false;
        }
    }

    private async Task LoadDiffAsync()
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            await OnUi(LoadDiffAsync).ConfigureAwait(false);
            return;
        }

        if (_lifetime.IsCancellationRequested)
            return;
        using var pending = new PendingRepositoryWork(this);
        var armJump = _armJump;
        var jumpPath = _jumpPath;
        var jumpOriginal = _jumpOriginal;
        _armJump = false;
        if (ShowingBlame)
        {
            await LoadBlameAsync(armJump, jumpPath, jumpOriginal);
            return;
        }

        var file = SelectedFile is { IsHeader: false } selected ? selected : null;
        var row = SelectedGraphRow;
        var range = _rangeOlder is not null && _rangeNewer is not null;
        var workingCopy = !range && (row is null || row.IsWorkingCopy);
        if (_session is null || (!AllDiffFiles && file is null))
        {
            ClearDiff(workingCopy ? "Select a file." : "");
            _diffReady = true;
            _allFilesShown = false;
            return;
        }

        var merge = workingCopy
            && file is { Kind: ChangeKind.Unmerged }
            && (!AllDiffFiles || UseInAppMerge());
        if (!merge)
            ClearMerge();

        _diffReady = false;
        ReplaceDetails();
        var token = _details!.Token;
        var allowLarge = _allowLarge;
        var ignoreWhitespace = IgnoreWhitespace;
        try
        {
            if (merge)
            {
                await LoadMergeAsync(file!, allowLarge, token);
                return;
            }

            DiffDocument? document;
            DiffDocument? stagedDocument = null;
            if (range)
            {
                document = await _session.RangeDiffAsync(
                    _rangeOlder!,
                    _rangeNewer!,
                    AllDiffFiles ? null : file!.Path,
                    allowLarge,
                    ignoreWhitespace,
                    token).ConfigureAwait(false);
            }
            else if (workingCopy)
            {
                stagedDocument = await _session.WorktreeDiffAsync(true, allowLarge, ignoreWhitespace, token).ConfigureAwait(false);
                if (stagedDocument is null || token.IsCancellationRequested)
                    return;
                document = await _session.WorktreeDiffAsync(false, allowLarge, ignoreWhitespace, token).ConfigureAwait(false);
            }
            else if (_stashRef is { Length: > 0 } stashRef)
            {
                document = await _session.StashDiffAsync(
                    stashRef,
                    AllDiffFiles ? null : file!.Path,
                    allowLarge,
                    token,
                    ignoreWhitespace).ConfigureAwait(false);
            }
            else
            {
                var parent = _diffParent ?? (row?.Commit?.Parents.Count > 0 ? row.Commit.Parents[0] : null);
                document = await _session.CommitDiffAsync(row!.Sha!, parent, AllDiffFiles ? null : file!.Path, allowLarge, token, ignoreWhitespace).ConfigureAwait(false);
            }

            if (document is null || token.IsCancellationRequested)
                return;
            await OnUi(async () =>
            {
                if (token.IsCancellationRequested || _session is null)
                    return;
                RememberObjects(range, workingCopy);
                RenderDiff(document, file, workingCopy, stagedDocument);
                if (armJump && AllDiffFiles && jumpPath is { Length: > 0 })
                {
                    var opening = OpenForJump(jumpPath, jumpOriginal);
                    JumpToFile?.Invoke(jumpPath, jumpOriginal);
                    await opening;
                }

                await LoadImageAsync(file, workingCopy, range, token);
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (GitCommandFailedException exception)
        {
            var message = exception.Message;
            await OnUi(() => Fail(message)).ConfigureAwait(false);
        }
        catch (RepositoryActionException exception)
        {
            var message = exception.Message;
            await OnUi(() => Fail(message)).ConfigureAwait(false);
        }
    }

    private async Task LoadMergeAsync(FileRowViewModel file, bool allowLarge, CancellationToken token)
    {
        var document = await _session!.ConflictAsync(file.Path, allowLarge, token);
        if (document is null || token.IsCancellationRequested)
            return;
        if (document.IsTooLarge)
        {
            ClearDiff("This diff is large. Load it only if you need the whole file.");
            ShowLoadDiff = true;
            return;
        }

        if (document.IsBinary)
        {
            ClearDiff(UseInAppMerge()
                ? "This conflict is binary, so the editor cannot open it."
                : "This conflict is binary. Open it in the external merge tool.");
            return;
        }

        ClearPreview();
        MergePath = file.Path;
        MergeEdit = MergeSession.FromPieces(document.Pieces);
        DiffRows.Clear();
        _rawPatch = null;
        ShowLoadDiff = false;
        HasDiffNotice = false;
        DiffNotice = "";
        ShowingMerge = true;
        _allFilesShown = false;
        _diffReady = true;
        if (document.Formatted && document.FormatNotice.Length > 0)
        {
            HasDiffNotice = true;
            DiffNotice = document.FormatNotice;
        }
    }

    private void ClearMerge()
    {
        ShowingMerge = false;
        MergeEdit = null;
        MergePath = "";
    }

    private void RenderDiff(DiffDocument document, FileRowViewModel? file, bool workingCopy, DiffDocument? stagedDocument = null)
    {
        ClearSections();
        ClearMerge();
        ClearPreview();
        _rawPatch = (stagedDocument?.RawPatch ?? "") + document.RawPatch;
        NoteLfs(stagedDocument is null ? document : document with
        {
            LfsFiles = stagedDocument.LfsFiles.Concat(document.LfsFiles).ToArray(),
        }, !AllDiffFiles);
        ShowLoadDiff = document.IsTooLarge || stagedDocument?.IsTooLarge == true;
        if (ShowLoadDiff)
        {
            DiffRows.Reset([]);
            HasDiffNotice = true;
            DiffNotice = "This diff is large. Load it only if you need the whole file.";
            _allFilesShown = false;
            _diffReady = true;
            return;
        }

        var rows = new List<DiffRow>();
        _deferredDiffRows = rows;
        try
        {
            if (AllDiffFiles)
            {
                NoteChangelist();
                _allFilesShown = true;
                if (workingCopy)
                {
                    AppendDiffSections(document, workingCopy, staged: false, onlyGroup: "Conflicts");
                    if (stagedDocument is not null)
                        AppendDiffSections(stagedDocument, workingCopy, staged: true, onlyGroup: "Staged");
                    AppendDiffSections(document, workingCopy, staged: false, onlyGroup: "Unstaged");
                    AppendDiffSections(document, workingCopy, staged: false, onlyGroup: "Untracked");
                }
                else
                {
                    if (stagedDocument is not null)
                        AppendDiffSections(stagedDocument, workingCopy, staged: true);
                    AppendDiffSections(document, workingCopy, staged: false);
                }
            }
            else
            {
                _allFilesShown = false;
                AppendFileDiff(
                    document,
                    workingCopy,
                    file?.Kind ?? ChangeKind.Modified,
                    notice: true,
                    path: file?.Path,
                    notes: document.LfsFiles,
                    formatted: IsFormatted(document, file?.Path));
            }
        }
        finally
        {
            _deferredDiffRows = null;
        }

        DiffRows.Reset(rows);
        if (AllDiffFiles)
        {
            if (_sections.Count == 0)
            {
                HasDiffNotice = true;
                DiffNotice = "No textual changes.";
                _diffReady = true;
                return;
            }

            HasDiffNotice = false;
            DiffNotice = "";
            _diffReady = true;
            NoteSectionFolds();
            return;
        }

        NoteFormat(document, file?.Path, banner: true);
        _diffReady = true;
    }

    private void AppendDiffSections(DiffDocument document, bool workingCopy, bool staged, string? onlyGroup = null)
    {
        foreach (var entry in DiffParser.Slices(document))
        {
            if (onlyGroup is not null && WorkingGroup(entry.Path, staged) != onlyGroup)
                continue;
            var label = string.IsNullOrEmpty(entry.Path) ? "Diff" : entry.Path;
            var stagingFile = workingCopy ? StagingFileForDiff(entry.Path, staged) : null;
            var key = FileSectionKey(entry.Path.Length > 0 ? entry.Path : label, stagingFile?.FromStagedList);
            var trackedFile = MarkedLfs(entry.Path);
            var header = new DiffFileRow
            {
                Path = entry.Path,
                Label = label,
                LfsTracked = trackedFile,
                CanFold = true,
                Expanded = IsFoldOpen(key),
                FileMenu = FileMenuFor(entry.Path, trackedFile, CommitRevertFor(entry.Path, RenameSource(entry.Document.RawPatch))),
                StagingFile = stagingFile,
            };
            var groupRow = onlyGroup is null || _sections.Any(section => section.GroupName == onlyGroup)
                ? null
                : CreateGroupRow(onlyGroup);
            var section = new DiffSection(key, header)
            {
                BeforePath = RenameSource(entry.Document.RawPatch),
                GroupName = onlyGroup,
                GroupHeader = groupRow,
                Pending = new DiffPending
                {
                    File = entry.Document,
                    Source = document,
                    WorkingCopy = workingCopy,
                    Staged = staged,
                    Path = entry.Path,
                },
            };
            header.ToggleCommand = new AsyncRelayCommand(() => SetExpanded(section, !header.Expanded), AsyncRelayCommandOptions.AllowConcurrentExecutions);
            // The changelist starts collapsed. The hunks and pictures for this file wait until it is opened.
            if (header.Expanded)
                LoadSection(section);
            InsertSection(section);
        }
    }

    private string WorkingGroup(string path, bool staged)
    {
        if (staged)
            return "Staged";
        var file = StagingFileForDiff(path, staged: false);
        if (file is { Kind: ChangeKind.Unmerged })
            return "Conflicts";
        if (file is { Untracked: true } || IsUntrackedPath(path))
            return "Untracked";
        return "Unstaged";
    }

    private bool IsUntrackedPath(string path)
    {
        foreach (var file in _workingFiles)
        {
            if (file.IsHeader || !file.Untracked)
                continue;
            if (HeaderMatches(path, file))
                return true;
            if (!file.Path.EndsWith('/') && !file.Path.EndsWith('\\'))
                continue;
            var directory = file.Path.TrimEnd('/', '\\');
            if (path.StartsWith(directory + "/", StringComparison.Ordinal)
                || path.StartsWith(directory + "\\", StringComparison.Ordinal))
                return true;
        }

        return false;
    }

    private DiffGroupRow CreateGroupRow(string group)
    {
        if (group == "Staged")
            return new DiffGroupRow { Label = group, BulkLabel = "Unstage all", BulkCommand = UnstageAllCommand };
        if (group == "Unstaged")
        {
            var header = _workingFiles.FirstOrDefault(row => row.IsHeader && row.Label == "Unstaged");
            return new DiffGroupRow
            {
                Label = group,
                BulkLabel = "Stage all",
                BulkCommand = StageAllCommand,
                DiscardAllLabel = header?.DiscardAllLabel ?? "",
                DiscardAllCommand = header?.DiscardAllCommand ?? UiCommands.Disabled,
            };
        }
        if (group != "Untracked")
            return new DiffGroupRow { Label = group };
        var actions = _workingFiles.FirstOrDefault(row => row.IsHeader && row.ShowUntrackedActions);
        return new DiffGroupRow
        {
            Label = group,
            ShowUntrackedActions = actions is not null,
            StageCommand = actions?.StageCommand ?? UiCommands.Disabled,
            DiscardCommand = actions?.DiscardCommand ?? UiCommands.Disabled,
        };
    }

    private static int GroupRank(string? group) => group switch
    {
        "Conflicts" => 0,
        "Staged" => 1,
        "Unstaged" => 2,
        "Untracked" => 3,
        _ => 4,
    };

    private int SectionInsertIndex(string? group)
    {
        if (group is null)
            return _sections.Count;
        var rank = GroupRank(group);
        var index = _sections.Count;
        for (var i = 0; i < _sections.Count; i++)
        {
            var other = _sections[i].GroupName;
            if (other is null)
                continue;
            if (GroupRank(other) > rank)
                return i;
            index = i + 1;
        }

        return index;
    }

    private int VisibleCountBefore(int sectionIndex)
    {
        var count = 0;
        for (var i = 0; i < sectionIndex; i++)
        {
            var prior = _sections[i];
            if (prior.GroupHeader is not null)
                count++;
            count++;
            if (prior.Header.Expanded)
                count += prior.Body.Count;
        }

        return count;
    }

    private void InsertSection(DiffSection section)
    {
        var index = SectionInsertIndex(section.GroupName);
        _sections.Insert(index, section);
        if (_deferredDiffRows is not null)
        {
            if (index == _sections.Count - 1)
            {
                if (section.GroupHeader is not null)
                    _deferredDiffRows.Add(section.GroupHeader);
                _deferredDiffRows.Add(section.Header);
                if (section.Header.Expanded)
                    _deferredDiffRows.AddRange(section.Body);
            }
            else
            {
                _deferredDiffRows.Clear();
                foreach (var item in _sections)
                {
                    if (item.GroupHeader is not null)
                        _deferredDiffRows.Add(item.GroupHeader);
                    _deferredDiffRows.Add(item.Header);
                    if (item.Header.Expanded)
                        _deferredDiffRows.AddRange(item.Body);
                }
            }

            return;
        }

        var cursor = VisibleCountBefore(index);
        if (section.GroupHeader is not null)
            DiffRows.Insert(cursor++, section.GroupHeader);
        DiffRows.Insert(cursor++, section.Header);
        if (section.Header.Expanded)
        {
            foreach (var row in section.Body)
                DiffRows.Insert(cursor++, row);
        }
    }

    private FileRowViewModel? StagingFileForDiff(string path, bool staged = false)
    {
        if (!ShowingDiff || _rangeOlder is not null || _rangeNewer is not null || SelectedGraphRow is { IsWorkingCopy: false })
            return null;
        return _workingFiles.FirstOrDefault(file =>
            !file.IsHeader && file.FromStagedList == staged && HeaderMatches(path, file));
    }

    private static string FileSectionKey(string path, bool? staged) =>
        staged is null ? path : (staged.Value ? "staged\n" : "unstaged\n") + path;

    private void AppendFileDiff(
        DiffDocument document,
        bool workingCopy,
        ChangeKind kind,
        bool notice = false,
        string? path = null,
        IReadOnlyList<LfsFileNote>? notes = null,
        bool formatted = false,
        bool staged = false)
    {
        _linePath = path;
        if (document.IsBinary)
        {
            if (notes is not null && notes.Any(note => note.Path == (path ?? "")))
                return;
            // The preview is a row in this file, in order with the text around it.
            if (PreviewPath(path))
                return;
            NoteFile(notice, "Binary file.");
            return;
        }

        if (document.Hunks.Count == 0)
        {
            NoteFile(notice, document.IsNewFile ? "New file." : "No textual changes.");
            return;
        }

        if (notice)
        {
            HasDiffNotice = false;
            DiffNotice = "";
        }

        var parts = !formatted && CanStageParts(workingCopy, kind, document);
        var patch = formatted ? "" : document.RawPatch;
        var hunkLabel = staged ? "Unstage hunk" : "Stage hunk";
        var lineLabel = staged ? "Unstage line" : "Stage line";
        for (var index = 0; index < document.Hunks.Count; index++)
        {
            var hunk = document.Hunks[index];
            var hunkIndex = index;
            var discard = parts && !staged;
            AddRow(new DiffHunkRow
            {
                Header = hunk.Header,
                ShowAction = parts,
                ActionLabel = hunkLabel,
                ActionCommand = parts
                    ? new AsyncRelayCommand(() => ApplyShownHunkAsync(patch, hunkIndex, staged))
                    : UiCommands.Disabled,
                ShowDiscard = discard,
                DiscardCommand = discard
                    ? new AsyncRelayCommand(() => DiscardShownHunkAsync(patch, hunkIndex, path))
                    : UiCommands.Disabled,
            });
            if (SideBySide)
                AppendSideBySide(hunk, parts, patch, hunkIndex, lineLabel, staged);
            else
                AppendInline(hunk, parts, patch, hunkIndex, lineLabel, staged);
        }
    }

    private void NoteFormat(DiffDocument document, string? path, bool banner)
    {
        var message = FormatMessage(document, path);
        if (message is null)
            return;
        if (banner)
        {
            HasDiffNotice = true;
            DiffNotice = message;
            return;
        }

        AddRow(new DiffLineRow { Text = message, Background = DiffColors.Clear });
    }

    private static string? FormatMessage(DiffDocument document, string? path)
    {
        foreach (var note in document.FormatNotes)
        {
            if (string.IsNullOrEmpty(path) || string.IsNullOrEmpty(note.Path) || DiffParser.SameFile(note.Path, path))
                return note.Message;
        }

        return null;
    }

    private static bool IsFormatted(DiffDocument document, string? path)
    {
        if (document.FormattedPaths.Count == 0)
            return false;
        if (string.IsNullOrEmpty(path))
            return true;
        foreach (var formatted in document.FormattedPaths)
        {
            if (DiffParser.SameFile(formatted, path) || string.Equals(formatted, path, StringComparison.Ordinal))
                return true;
        }

        return false;
    }

    private void NoteFile(bool notice, string message)
    {
        if (notice)
        {
            HasDiffNotice = true;
            DiffNotice = message;
            return;
        }

        AddRow(new DiffLineRow { Text = message, Background = DiffColors.Clear });
    }

    private void AppendInline(DiffHunk hunk, bool parts, string patch, int hunkIndex, string lineLabel, bool staged)
    {
        var oldLine = hunk.OldStart;
        var newLine = hunk.NewStart;
        var lines = new List<EditorLine>(hunk.Lines.Count);
        for (var lineIndex = 0; lineIndex < hunk.Lines.Count; lineIndex++)
        {
            var line = hunk.Lines[lineIndex];
            var kind = line.Kind switch
            {
                DiffLineKind.Added => EditorLineKind.Added,
                DiffLineKind.Removed => EditorLineKind.Removed,
                _ => EditorLineKind.Context,
            };
            var show = parts && line.Kind is DiffLineKind.Added or DiffLineKind.Removed;
            var captured = lineIndex;
            var command = show
                ? new AsyncRelayCommand(() => ApplyShownLineAsync(patch, hunkIndex, captured, staged))
                : UiCommands.Disabled;
            var number = DiffLineNumbers.For(line.Kind, ref oldLine, ref newLine);
            lines.AddRange(FoldEditorLines(line.Text, number.Old, number.New, "", kind, show, lineLabel, command, patchLine: captured));
        }

        var applyLines = parts
            ? new AsyncRelayCommand<IReadOnlyList<int>>(indexes => ApplyShownLinesAsync(patch, hunkIndex, indexes, staged))
            : UiCommands.Disabled;
        AddEditor(_linePath, lines, [], applyLines);
    }

    private void AppendSideBySide(DiffHunk hunk, bool parts, string patch, int hunkIndex, string lineLabel, bool staged)
    {
        // Removals stay on the left and additions on the right. Each side stages its own lines.
        var left = new List<EditorLine>();
        var right = new List<EditorLine>();
        foreach (var line in DiffLineNumbers.SideBySide(hunk))
        {
            var leftKind = line.LeftText is null
                ? EditorLineKind.Empty
                : line.LeftRemoved ? EditorLineKind.Removed : EditorLineKind.Context;
            var rightKind = line.RightText is null
                ? EditorLineKind.Empty
                : line.RightAdded ? EditorLineKind.Added : EditorLineKind.Context;
            var leftShow = parts && line.LeftPatch >= 0;
            var rightShow = parts && line.RightPatch >= 0;
            var leftCommand = leftShow
                ? new AsyncRelayCommand(() => ApplyShownLineAsync(patch, hunkIndex, line.LeftPatch, staged))
                : UiCommands.Disabled;
            var rightCommand = rightShow
                ? new AsyncRelayCommand(() => ApplyShownLineAsync(patch, hunkIndex, line.RightPatch, staged))
                : UiCommands.Disabled;
            var leftLines = FoldEditorLines(line.LeftText, line.LeftNumber, "", "", leftKind, leftShow, lineLabel, leftCommand, line.LeftText is null, line.LeftPatch);
            var rightLines = FoldEditorLines(line.RightText, "", line.RightNumber, "", rightKind, rightShow, lineLabel, rightCommand, line.RightText is null, line.RightPatch);
            var count = Math.Max(leftLines.Count, rightLines.Count);
            PadEditorLines(leftLines, count);
            PadEditorLines(rightLines, count);
            left.AddRange(leftLines);
            right.AddRange(rightLines);
        }

        var applyLines = parts
            ? new AsyncRelayCommand<IReadOnlyList<int>>(indexes => ApplyShownLinesAsync(patch, hunkIndex, indexes, staged))
            : UiCommands.Disabled;
        AddEditor(_linePath, left, right, applyLines);
    }

    private void AddEditor(string? path, List<EditorLine> lines, List<EditorLine> right, ICommand? applyLines = null)
    {
        if (lines.Count == 0 && right.Count == 0)
            return;
        AddRow(new DiffEditorRow
        {
            Path = path,
            SideBySide = right.Count > 0,
            Lines = lines,
            RightLines = right,
            ApplyLinesCommand = applyLines ?? UiCommands.Disabled,
        });
    }

    private static List<EditorLine> FoldEditorLines(
        string? text,
        string oldNumber,
        string newNumber,
        string meta,
        EditorLineKind kind,
        bool showAction,
        string actionLabel,
        ICommand command,
        bool skip = false,
        int patchLine = -1)
    {
        if (text is null || skip)
            return [new EditorLine { Kind = EditorLineKind.Empty, SkipCopy = true }];

        var pieces = LineFold.EditorPieces(text);
        var lines = new List<EditorLine>(pieces.Count);
        for (var index = 0; index < pieces.Count; index++)
        {
            lines.Add(new EditorLine
            {
                Text = pieces[index],
                OldNumber = index == 0 ? oldNumber : "",
                NewNumber = index == 0 ? newNumber : "",
                Meta = index == 0 ? meta : "",
                Kind = kind,
                Continues = index > 0,
                ShowAction = index == 0 && showAction,
                ActionLabel = index == 0 ? actionLabel : "",
                ActionCommand = index == 0 ? command : UiCommands.Disabled,
                PatchLine = showAction ? patchLine : -1,
            });
        }

        return lines;
    }

    private static void PadEditorLines(List<EditorLine> lines, int count)
    {
        while (lines.Count < count)
            lines.Add(new EditorLine { Kind = EditorLineKind.Empty, SkipCopy = true, Continues = true });
    }

    private static bool CanStageParts(bool workingCopy, ChangeKind kind, DiffDocument document) =>
        workingCopy
        && !document.IsRename
        && !document.IsBinary
        && !string.IsNullOrEmpty(document.RawPatch)
        && kind is ChangeKind.Modified or ChangeKind.Added or ChangeKind.Untracked or ChangeKind.Deleted;

    private static ChangeKind KindForDiff(DiffDocument document)
    {
        if (document.IsNewFile)
            return ChangeKind.Added;
        if (document.IsDeleted)
            return ChangeKind.Deleted;
        return ChangeKind.Modified;
    }

    private async Task ApplyShownHunkAsync(string patch, int index, bool reverse)
    {
        if (_session is null || string.IsNullOrEmpty(patch))
            return;
        await RunAsync(reverse ? "Unstaging hunk…" : "Staging hunk…", ct => _session.ApplyHunkAsync(patch, index, reverse, ct));
    }

    private Task DiscardShownHunkAsync(string patch, int index, string? path)
    {
        if (_host.Dialogs is not { } dialogs || _session is null || string.IsNullOrEmpty(patch))
            return Task.CompletedTask;
        var which = string.IsNullOrEmpty(path) ? "this hunk" : $"this hunk of {path}";
        return HoldFocus(async () =>
        {
            var ok = await dialogs.ConfirmAsync(
                "Discard hunk",
                $"Discard {which}? This cannot be undone.",
                "Discard hunk");
            if (!ok || _session is null)
                return;
            await RunAsync("Discarding hunk…", ct => _session.DiscardHunkAsync(patch, index, ct));
        });
    }

    private Task ApplyShownLineAsync(string patch, int hunkIndex, int lineIndex, bool reverse) =>
        ApplyShownLinesAsync(patch, hunkIndex, [lineIndex], reverse);

    private async Task ApplyShownLinesAsync(string patch, int hunkIndex, IReadOnlyList<int>? lineIndexes, bool reverse)
    {
        if (_session is null || string.IsNullOrEmpty(patch) || lineIndexes is null || lineIndexes.Count == 0)
            return;
        string label;
        if (lineIndexes.Count > 1)
            label = reverse ? "Unstaging lines…" : "Staging lines…";
        else
            label = reverse ? "Unstaging line…" : "Staging line…";
        try
        {
            await RunAsync(label, ct => _session.ApplyLinesAsync(patch, hunkIndex, lineIndexes, reverse, ct));
        }
        catch (InvalidOperationException exception)
        {
            Fail(exception.Message);
        }
    }

    private void AddRow(DiffRow row)
    {
        if (_rowSink is not null)
            _rowSink.Add(row);
        else if (_deferredDiffRows is not null)
            _deferredDiffRows.Add(row);
        else
            DiffRows.Add(row);
    }

    private Task SetExpanded(DiffSection section, bool expanded)
    {
        var loaded = false;
        if (expanded && section.Pending is not null)
        {
            LoadSection(section);
            loaded = true;
        }

        if (section.Header.Expanded == expanded)
        {
            // The header was already open, but the hunks were still waiting.
            if (loaded)
                InsertBody(section);
            return expanded ? OpenedSectionAsync(section) : Task.CompletedTask;
        }

        var index = DiffRows.IndexOf(section.Header);
        section.Header.Expanded = expanded;
        SetFold(section.Key, expanded);
        if (index >= 0)
        {
            if (expanded)
                InsertBody(section);
            else
            {
                for (var i = 0; i < section.Body.Count; i++)
                    DiffRows.RemoveAt(index + 1);
            }
        }

        ApplyImageFolds();
        return expanded ? OpenedSectionAsync(section) : Task.CompletedTask;
    }

    private void InsertBody(DiffSection section)
    {
        var index = DiffRows.IndexOf(section.Header);
        if (index < 0)
            return;
        for (var i = 0; i < section.Body.Count; i++)
            DiffRows.Insert(index + 1 + i, section.Body[i]);
    }

    /// <summary>Builds the hunks for a file the first time it is opened. Later opens reuse that body.</summary>
    private void LoadSection(DiffSection section)
    {
        if (section.Pending is not { } pending)
            return;
        section.Pending = null;
        _rowSink = section.Body;
        try
        {
            NoteFormat(pending.Source, pending.Path, banner: false);
            AppendFileDiff(
                pending.File,
                pending.WorkingCopy,
                KindForDiff(pending.File),
                path: pending.Path,
                notes: pending.Source.LfsFiles,
                formatted: IsFormatted(pending.Source, pending.Path),
                staged: pending.Staged);
        }
        finally
        {
            _rowSink = null;
        }
    }

    private Task OpenedSectionAsync(DiffSection section)
    {
        var blame = RequestBlame(section);
        if (ShowingBlame)
            return blame;
        return Task.WhenAll(blame, LoadOpenImagesAsync());
    }

    private Task ToggleFileSection(string path, bool? staged = null)
    {
        foreach (var section in _sections)
        {
            if (!SectionMatches(section, path, null, staged))
                continue;
            return SetExpanded(section, !section.Header.Expanded);
        }

        return Task.CompletedTask;
    }

    private Task OpenForJump(string path, string? original)
    {
        var staged = ShowingDiff && ShowingWorkingCopy ? SelectedFile?.FromStagedList : null;
        SetFold(FileSectionKey(path, staged), true);
        if (original is { Length: > 0 } old)
            SetFold(FileSectionKey(old, staged), true);
        foreach (var section in _sections)
        {
            if (!SectionMatches(section, path, original, staged))
                continue;
            return SetExpanded(section, true);
        }

        ApplyImageFolds();
        return Task.CompletedTask;
    }

    /// <summary>
    /// Opens every diff section for a file across both staging sides. A partially-staged change shows as one row in the changes-only tree but two sections here, so revealing it must open all of them rather than stopping at the first match.
    /// </summary>
    private async Task OpenAllSectionsForPath(string path)
    {
        var tasks = new List<Task>();
        foreach (var section in _sections)
        {
            // staged is null, so SectionMatches matches this path on either side.
            if (!SectionMatches(section, path, null))
                continue;
            SetFold(section.Key, true);
            tasks.Add(SetExpanded(section, true));
        }

        ApplyImageFolds();
        await Task.WhenAll(tasks).ConfigureAwait(false);
    }

    private static bool SectionMatches(DiffSection section, string path, string? original, bool? staged = null) =>
        (staged is null || section.Header.StagingFile?.FromStagedList == staged)
        && (DiffParser.SameFile(section.Key, path)
        || DiffParser.SameFile(section.Header.Path, path)
        || (original is { Length: > 0 } old
            && (DiffParser.SameFile(section.Key, old) || DiffParser.SameFile(section.Header.Path, old))));

    // The hotkey stays registered while the command bar is hidden, so this is what keeps the keys from running.
    private bool CanFoldSections() => ShowSectionFolds;

    [RelayCommand(CanExecute = nameof(CanFoldSections), AllowConcurrentExecutions = true)]
    private async Task ExpandAllSections()
    {
        if (_sections.Count == 0)
            return;
        _foldsOpen = true;
        _foldExceptions.Clear();
        foreach (var section in _sections)
        {
            section.Header.Expanded = true;
            LoadSection(section);
        }

        PublishSections();
        ApplyImageFolds();
        if (ShowingBlame)
        {
            foreach (var section in _sections)
                QueueBlame(section, showLoading: false);
            await RunBlameQueueAsync();
            return;
        }

        await LoadOpenImagesAsync();
    }

    [RelayCommand(CanExecute = nameof(CanFoldSections))]
    private void CollapseAllSections()
    {
        if (_sections.Count == 0)
            return;
        _foldsOpen = false;
        _foldExceptions.Clear();
        foreach (var section in _sections)
            section.Header.Expanded = false;

        PublishSections();
        ApplyImageFolds();
    }

    private void PublishSections()
    {
        var rows = new List<DiffRow>();
        foreach (var section in _sections)
        {
            if (section.GroupHeader is not null)
                rows.Add(section.GroupHeader);
            rows.Add(section.Header);
            if (section.Header.Expanded)
                rows.AddRange(section.Body);
        }

        DiffRows.Clear();
        foreach (var row in rows)
            DiffRows.Add(row);
    }

    private void ClearSections()
    {
        if (_sections.Count == 0)
            return;
        _sections.Clear();
        NoteSectionFolds();
    }

    private void ApplyImageFolds()
    {
        foreach (var row in ImageCompares)
            row.IsOpen = !IsCollapsed(FileSectionKey(row.Path, row.StagingFile?.FromStagedList));
    }

    private void NoteChangelist()
    {
        var scope = FoldScope();
        if (string.Equals(scope, _foldScope, StringComparison.Ordinal))
            return;
        _foldScope = scope;
        _foldsOpen = false;
        _foldExceptions.Clear();
    }

    /// <summary>The working copy, one commit, and a commit range each start collapsed.</summary>
    private string FoldScope()
    {
        if (_rangeOlder is not null && _rangeNewer is not null)
            return "range\n" + _rangeOlder + "\n" + _rangeNewer;
        var row = SelectedGraphRow;
        if (row is null || row.IsWorkingCopy)
            return "working-copy";
        return "commit\n" + (row.Sha ?? "") + "\n" + (_diffParent ?? "");
    }

    private void SetFold(string key, bool open)
    {
        if (key.Length == 0)
            return;
        if (open == _foldsOpen)
            RemoveFold(key);
        else
            _foldExceptions.Add(key);
    }

    private void RemoveFold(string key)
    {
        List<string>? drop = null;
        foreach (var item in _foldExceptions)
        {
            if (string.Equals(item, key, StringComparison.Ordinal) || DiffParser.SameFile(item, key))
                (drop ??= []).Add(item);
        }

        if (drop is null)
            return;
        foreach (var item in drop)
            _foldExceptions.Remove(item);
    }

    private bool IsFoldOpen(string key)
    {
        if (key.Length == 0)
            return true;
        var exception = _foldExceptions.Contains(key);
        if (!exception)
        {
            foreach (var item in _foldExceptions)
            {
                if (DiffParser.SameFile(item, key))
                {
                    exception = true;
                    break;
                }
            }
        }

        return _foldsOpen ? !exception : exception;
    }

    private bool IsCollapsed(string path)
    {
        if (path.Length == 0)
            return false;
        return !IsFoldOpen(path);
    }

    private void ClearDiff(string notice)
    {
        ClearSections();
        ClearMerge();
        ClearPreview();
        ResetBlameQueue();
        DiffRows.Clear();
        _rawPatch = null;
        ShowLoadDiff = false;
        DiffNotice = notice;
        HasDiffNotice = notice.Length > 0;
    }

    private void ReplaceDetails()
    {
        _details?.Cancel();
        _details?.Dispose();
        _details = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
    }

    private void UpdateCommands(SessionState state)
    {
        var signature = state.Commands.Count == 0
            ? ""
            : state.Commands.Count + ":" + state.Commands[^1].At.ToUnixTimeMilliseconds();
        if (signature == _commandSignature)
            return;
        _commandSignature = signature;
        CommandLog = FormatCommandLog(state.Commands);
    }

    private static string FormatCommandLog(IReadOnlyList<CommandLogEntry> commands)
    {
        if (commands.Count == 0)
            return "";
        var builder = new StringBuilder();
        foreach (var entry in commands.TakeLast(40))
        {
            if (builder.Length > 0)
                builder.Append('\n');
            var arguments = string.Join(" ", entry.Arguments);
            builder.Append(entry.At.LocalDateTime.ToString("HH:mm:ss", CultureInfo.CurrentCulture));
            builder.Append("  ");
            builder.Append(entry.Duration.TotalMilliseconds.ToString("0", CultureInfo.InvariantCulture));
            builder.Append("ms  ");
            builder.Append(entry.ExitCode.ToString(CultureInfo.InvariantCulture));
            builder.Append("  ");
            builder.Append(arguments);
            var error = ArgumentRedactor.RedactText(entry.StandardError.Replace("\r\n", "\n").Replace('\r', '\n')).Trim();
            if (error.Length > 0)
            {
                builder.Append('\n');
                builder.Append(error);
            }
        }

        return builder.ToString();
    }

    /// <summary>Author, relative time, date, and short SHA. A history row builds this the first time it is shown.</summary>
    internal static string CommitDetail(CommitRecord commit)
    {
        var parts = new List<string>();
        if (commit.AuthorName.Length > 0)
            parts.Add(commit.AuthorName);
        parts.Add(Relative(commit.AuthorUnixSeconds));
        parts.Add(CommitDate(commit.AuthorUnixSeconds));
        var sha = Short(commit.Sha);
        if (sha.Length > 0)
            parts.Add(sha);
        return string.Join("  ·  ", parts);
    }

    private static string CommitDate(long unixSeconds) =>
        DateTimeOffset.FromUnixTimeSeconds(unixSeconds).LocalDateTime.ToString("d MMM yyyy", CultureInfo.CurrentCulture);

    private static string CommitStamp(long unixSeconds) =>
        DateTimeOffset.FromUnixTimeSeconds(unixSeconds).LocalDateTime.ToString("d MMM yyyy HH:mm", CultureInfo.CurrentCulture);

    private static string AuthorLine(CommitRecord? commit)
    {
        if (commit is null)
            return "";
        if (commit.AuthorName.Length == 0)
            return commit.AuthorEmail;
        if (commit.AuthorEmail.Length == 0)
            return commit.AuthorName;
        return commit.AuthorName + " <" + commit.AuthorEmail + ">";
    }

    private void ShowCommitFields(string message, string sha, string author, string date)
    {
        CommitMessageText = message;
        CommitShaText = sha;
        CommitAuthorText = author;
        CommitDateText = date;
        ShowCommitIdentity = author.Length > 0 || date.Length > 0;
    }

    private void ClearCommitFields()
    {
        CommitMessageText = "";
        CommitShaText = "";
        CommitAuthorText = "";
        CommitDateText = "";
        ShowCommitIdentity = false;
        ShowCommitStats = false;
        CommitStatsFiles = "";
        CommitStatsRemoved = "";
        CommitStatsAdded = "";
    }

    private async Task ApplyCommitStatsAsync(string? older, string newer, CancellationToken token)
    {
        if (_session is null)
            return;
        try
        {
            var stat = await _session.DiffStatAsync(older, newer, token);
            if (!token.IsCancellationRequested)
            {
                CommitStatsFiles = DiffStatText.Files(stat.Files);
                CommitStatsRemoved = DiffStatText.Removed(stat.Removed);
                CommitStatsAdded = DiffStatText.Added(stat.Added);
                ShowCommitStats = true;
            }
        }
        catch (GitCommandFailedException)
        {
        }
    }

    private async Task ApplyStashStatsAsync(string stashRef, CancellationToken token)
    {
        if (_session is null)
            return;
        try
        {
            var stat = await _session.StashStatAsync(stashRef, token);
            if (!token.IsCancellationRequested)
            {
                CommitStatsFiles = DiffStatText.Files(stat.Files);
                CommitStatsRemoved = DiffStatText.Removed(stat.Removed);
                CommitStatsAdded = DiffStatText.Added(stat.Added);
                ShowCommitStats = true;
            }
        }
        catch (GitCommandFailedException)
        {
        }
    }

    private static string WorkingDetail(SessionState state)
    {
        var sequencer = state.Sequencer switch
        {
            SequencerKind.Rebase => "Rebase in progress",
            SequencerKind.CherryPick => "Cherry-pick in progress",
            SequencerKind.Revert => "Revert in progress",
            SequencerKind.Merge => "Merge in progress",
            _ => null,
        };
        if (sequencer is not null)
            return sequencer;
        if (state.Entries.Count == 0)
            return state.Branch.Unborn ? "No commits yet" : "Clean";
        var conflicts = state.Entries.Count(entry => entry.Kind == ChangeKind.Unmerged);
        var staged = state.Entries.Count(entry => entry.Staged && entry.Kind != ChangeKind.Unmerged);
        var unstaged = state.Entries.Count(entry =>
            entry.Kind != ChangeKind.Unmerged && entry.Kind != ChangeKind.Untracked && entry.Unstaged);
        var untracked = state.Entries.Count(entry => entry.Kind == ChangeKind.Untracked);
        var parts = new List<string>();
        if (conflicts > 0)
            parts.Add($"{conflicts} conflicted");
        if (staged > 0)
            parts.Add($"{staged} staged");
        if (unstaged > 0)
            parts.Add($"{unstaged} unstaged");
        if (untracked > 0)
            parts.Add($"{untracked} untracked");
        return string.Join(", ", parts);
    }

    private static string HeadLabel(BranchHeader branch) =>
        branch.Detached || string.IsNullOrEmpty(branch.HeadName) ? "HEAD" : branch.HeadName;

    private static string DescribeBranch(BranchHeader branch)
    {
        if (branch.Detached)
            return "detached " + Short(branch.Oid);
        if (string.IsNullOrEmpty(branch.HeadName))
            return branch.Unborn ? "No branch" : "HEAD";
        return branch.HeadName;
    }

    private Task ToggleHiddenAsync(string refName)
    {
        if (_session is null)
            return Task.CompletedTask;
        var next = new HashSet<string>(_session.Snapshot().HiddenBranches, StringComparer.Ordinal);
        if (!next.Remove(refName))
            next.Add(refName);
        return CommitHiddenAsync(next);
    }

    private Task HideOthersAsync(string refName)
    {
        if (_session is null)
            return Task.CompletedTask;
        var snapshot = _session.Snapshot();
        var next = BranchVisibility.HiddenExcept(snapshot.Refs, refName);
        foreach (var name in snapshot.HiddenBranches)
        {
            if (BranchVisibility.IsStashToken(name))
                next.Add(name);
        }

        return CommitHiddenAsync(next);
    }

    [RelayCommand]
    private Task ShowAllBranchesAsync()
    {
        if (_session is null)
            return Task.CompletedTask;
        var kept = _session.Snapshot().HiddenBranches.Where(BranchVisibility.IsStashToken).ToArray();
        return CommitHiddenAsync(kept);
    }

    private static bool HidesABranch(IReadOnlySet<string> hidden)
    {
        foreach (var name in hidden)
        {
            if (BranchVisibility.IsGraphBranch(name))
                return true;
        }

        return false;
    }

    private static bool SameHidden(IReadOnlySet<string> current, IReadOnlySet<string> next)
    {
        if (current.Count != next.Count)
            return false;
        foreach (var name in next)
        {
            if (!current.Contains(name))
                return false;
        }

        return true;
    }

    private async Task CommitHiddenAsync(IReadOnlyCollection<string> hidden)
    {
        if (_session is null)
            return;
        var ok = await RunAsync("Loading history…", ct => _session.SetHiddenBranchesAsync(hidden, ct));
        if (!ok || _session is null)
            return;
        UseHiddenBranches(_session.Snapshot().HiddenBranches);
        _host.Save();
    }

    private static IReadOnlyList<string> RefNames(IReadOnlyList<GitRef> refs, IReadOnlySet<string> hidden, bool head)
    {
        var names = new List<string>();
        if (head)
            names.Add("HEAD");
        foreach (var reference in refs)
        {
            if (hidden.Contains(reference.Name))
                continue;
            if (reference.Name.StartsWith("refs/tags/", StringComparison.Ordinal))
                continue;
            if (reference.Name.StartsWith("refs/remotes/", StringComparison.Ordinal)
                && reference.Name.EndsWith("/HEAD", StringComparison.Ordinal))
                continue;
            names.Add(ShortRef(reference.Name));
        }

        if (names.Count <= 4)
            return names;
        var shown = names.Take(4).ToList();
        shown.Add($"+{names.Count - 4}");
        return shown;
    }

    private static IReadOnlyList<string> TagNames(IReadOnlyList<GitRef> refs, IReadOnlySet<string> hidden)
    {
        var names = new List<string>();
        foreach (var reference in refs)
        {
            if (!reference.Name.StartsWith("refs/tags/", StringComparison.Ordinal))
                continue;
            if (hidden.Contains(reference.Name))
                continue;
            names.Add(reference.Name["refs/tags/".Length..]);
        }

        if (names.Count <= 4)
            return names;
        var shown = names.Take(4).ToList();
        shown.Add($"+{names.Count - 4}");
        return shown;
    }

    private static string ShortRef(string name)
    {
        if (name.StartsWith("refs/heads/", StringComparison.Ordinal))
            return name["refs/heads/".Length..];
        if (name.StartsWith("refs/remotes/", StringComparison.Ordinal))
            return name["refs/remotes/".Length..];
        if (name.StartsWith("refs/tags/", StringComparison.Ordinal))
            return name["refs/tags/".Length..];
        if (name == "refs/stash")
            return "stash";
        return name;
    }

    private static string ShortHead(string name) =>
        name.StartsWith("refs/heads/", StringComparison.Ordinal) ? name["refs/heads/".Length..] : name;

    private static string ShortRemote(string name) =>
        name.StartsWith("refs/remotes/", StringComparison.Ordinal) ? name["refs/remotes/".Length..] : name;

    private static string RemoteGroup(string name)
    {
        var rest = ShortRemote(name);
        var slash = rest.IndexOf('/');
        return slash < 0 ? rest : rest[..slash];
    }

    private static string Short(string? oid) =>
        string.IsNullOrEmpty(oid) ? "" : oid.Length <= 7 ? oid : oid[..7];

    private static string Letter(ChangeKind kind) => kind switch
    {
        ChangeKind.Added => "A",
        ChangeKind.Deleted => "D",
        ChangeKind.Renamed => "R",
        ChangeKind.Copied => "C",
        ChangeKind.Unmerged => "U",
        ChangeKind.Untracked => "?",
        ChangeKind.TypeChanged => "T",
        _ => "M",
    };

    private static string Relative(long unixSeconds)
    {
        var delta = DateTimeOffset.Now - DateTimeOffset.FromUnixTimeSeconds(unixSeconds);
        if (delta.TotalMinutes < 1)
            return "just now";
        if (delta.TotalHours < 1)
            return $"{(int)delta.TotalMinutes}m";
        if (delta.TotalDays < 1)
            return $"{(int)delta.TotalHours}h";
        if (delta.TotalDays < 30)
            return $"{(int)delta.TotalDays}d";
        if (delta.TotalDays < 365)
            return $"{(int)(delta.TotalDays / 30)}mo";
        return $"{(int)(delta.TotalDays / 365)}y";
    }

    private static string EntrySignature(IReadOnlyList<StatusEntry> entries)
    {
        var builder = new StringBuilder();
        foreach (var entry in entries.OrderBy(entry => entry.Path, StringComparer.Ordinal))
            builder.Append(entry.Path).Append(entry.IndexStatus).Append(entry.WorkTreeStatus).Append((int)entry.Kind).Append('|');
        return builder.ToString();
    }

    private static string RefSignature(SessionState state)
    {
        var builder = new StringBuilder();
        foreach (var reference in state.Refs.OrderBy(reference => reference.Name, StringComparer.Ordinal))
            builder.Append(reference.Name).Append('=').Append(reference.Oid).Append(reference.IsHead ? '*' : ' ').Append(reference.Upstream).Append('|');
        foreach (var remote in state.Remotes)
            builder.Append(remote).Append(';');
        foreach (var stash in state.Stashes)
            builder.Append(stash.Ref).Append('=').Append(stash.Sha).Append('|');
        foreach (var module in state.Submodules)
            builder.Append('u').Append(module.Path).Append(module.Sha).Append((int)module.State).Append(module.Describe).Append('|');
        foreach (var tree in state.Worktrees)
            builder.Append('w').Append(tree.Path).Append(tree.Head).Append(tree.Branch)
                .Append(tree.Detached ? 'd' : ' ')
                .Append(tree.Locked ? 'l' : ' ')
                .Append(tree.Main ? 'm' : ' ')
                .Append(tree.LockReason)
                .Append('|');
        foreach (var name in state.HiddenBranches.OrderBy(name => name, StringComparer.Ordinal))
            builder.Append('h').Append(name).Append('|');
        return builder.ToString();
    }

    private Task CopyText(string text) => _host.Dialogs is null ? Task.CompletedTask : _host.Dialogs.CopyAsync(text);

    private sealed record CommitFileRevert(string Sha, string? Parent, string Path, string? OriginalPath);

    private CommitFileRevert? CommitRevertFor(string path, string? originalPath)
    {
        if (path.Length == 0 || _stashRef is not null || _rangeOlder is not null || _rangeNewer is not null)
            return null;
        if (SelectedGraphRow is not { IsWorkingCopy: false, Sha: { Length: > 0 } sha })
            return null;
        return new CommitFileRevert(sha, _diffParent, path, originalPath);
    }

    private WorktreeFileMenu? FileMenuFor(string relative, bool? lfsTracked = null, CommitFileRevert? revert = null)
    {
        var name = DesktopOpen.FileName(relative);
        if (name is null)
            return null;
        var full = string.IsNullOrEmpty(Toplevel) ? null : DesktopOpen.FullPath(Toplevel, relative);
        var tracked = lfsTracked ?? MarkedLfs(relative);
        var actions = ViewingWorktree();
        return new WorktreeFileMenu
        {
            OpenFolderLabel = DesktopOpen.FolderLabel(DesktopOpen.Current),
            CopyFileNameCommand = new AsyncRelayCommand(() => CopyText(name)),
            CopyPathCommand = new AsyncRelayCommand(() => CopyText(relative)),
            CopyFullPathCommand = full is null ? UiCommands.Disabled : new AsyncRelayCommand(() => CopyText(full)),
            OpenFolderCommand = full is null ? UiCommands.Disabled : new RelayCommand(() => OpenFolder(full)),
            OpenEditorCommand = full is null ? UiCommands.Disabled : new RelayCommand(() => OpenEditor(full)),
            ShowRevertFile = revert is not null,
            RevertFileCommand = revert is null ? UiCommands.Disabled : new AsyncRelayCommand(() => RevertCommitFileAsync(revert)),
            ShowLfsTrack = actions && !tracked,
            ShowLfsUntrack = actions && tracked,
            ShowLfsDownload = actions && tracked,
            LfsTrackCommand = new AsyncRelayCommand(() => TrackWithLfs(relative)),
            LfsUntrackCommand = new AsyncRelayCommand(() => UntrackLfs(relative)),
            LfsDownloadCommand = new AsyncRelayCommand(() => DownloadLfs(relative)),
        };
    }

    private void UseViewLfs(IEnumerable<string> paths)
    {
        _viewLfs.Clear();
        foreach (var path in paths)
            _viewLfs.Add(path);
    }

    private bool PathIsLfs(string? path) => path is { Length: > 0 } && _viewLfs.Contains(path);

    private bool MarkedLfs(string path)
    {
        if (PathIsLfs(path))
            return true;
        
        foreach (var row in Files)
        {
            if (!row.IsHeader && row.LfsTracked && (row.Path == path || row.OriginalPath == path))
                return true;
        }

        return false;
    }

    private bool ViewingWorktree() =>
        _rangeOlder is null && (SelectedGraphRow is null || SelectedGraphRow.IsWorkingCopy);

    private async Task<IReadOnlySet<string>> LfsMarksAsync(IReadOnlyList<CommitFileChange> files, string? source, CancellationToken token)
    {
        if (_session is null || files.Count == 0)
            return new HashSet<string>(StringComparer.Ordinal);
        var paths = new List<string>(files.Count);
        foreach (var change in files)
        {
            if (change.Path.Length > 0)
                paths.Add(change.Path);
            if (change.OriginalPath is { Length: > 0 } original)
                paths.Add(original);
        }

        try
        {
            return await _session.LfsTrackedAsync(paths, source, token);
        }
        catch (GitCommandFailedException exception)
        {
            Fail(exception.Message);
            return new HashSet<string>(StringComparer.Ordinal);
        }
    }

    private void OpenFolder(string fullPath)
    {
        try
        {
            if (File.Exists(fullPath) || Directory.Exists(fullPath))
                DesktopOpen.Start(DesktopOpen.RevealFile(DesktopOpen.Current, fullPath));
            else if (DesktopOpen.NearestDirectory(fullPath) is { } folder)
                DesktopOpen.Start(DesktopOpen.OpenDirectory(DesktopOpen.Current, folder));
            else
                Fail("That file is not in the working tree.");
        }
        catch (Exception exception)
        {
            Fail(exception.Message);
        }
    }

    private void OpenEditor(string fullPath)
    {
        if (!File.Exists(fullPath))
        {
            Fail("That file is not in the working tree.");
            return;
        }

        try
        {
            DesktopOpen.Start(DesktopOpen.EditFile(DesktopOpen.Current, fullPath));
        }
        catch (Exception exception)
        {
            Fail(exception.Message);
        }
    }

    private sealed class PendingRepositoryWork : IDisposable
    {
        private readonly RepositoryViewModel _owner;
        // The command retains its result or exception; this task only signals that cleanup can proceed.
        private readonly TaskCompletionSource _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public PendingRepositoryWork(RepositoryViewModel owner)
        {
            _owner = owner;
            lock (owner._pendingGate)
                owner._pendingRepositoryWork.Add(_completion.Task);
        }

        public void Dispose()
        {
            lock (_owner._pendingGate)
            {
                _owner._pendingRepositoryWork.Remove(_completion.Task);
            }
            _completion.TrySetResult();
        }
    }

    private sealed class DiffSection
    {
        public DiffSection(string key, DiffFileRow header)
        {
            Key = key;
            Header = header;
        }

        public string Key { get; }

        public DiffFileRow Header { get; }

        public string? BeforePath { get; init; }

        public string? GroupName { get; init; }

        /// <summary>Set on the first section of a working-copy group. Folding republishes it with the files.</summary>
        public DiffGroupRow? GroupHeader { get; init; }

        public List<DiffRow> Body { get; } = [];

        /// <summary>Set until the file is opened. The body stays empty while this is set.</summary>
        public DiffPending? Pending { get; set; }

        public bool BlamePending { get; set; }

        public bool BlameReady { get; set; }
    }

    private sealed class DiffPending
    {
        public required DiffDocument File { get; init; }

        public required DiffDocument Source { get; init; }

        public required bool WorkingCopy { get; init; }

        public required bool Staged { get; init; }

        public required string Path { get; init; }
    }
}
