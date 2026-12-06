using System.Collections.ObjectModel;
using System.Windows.Input;
using Avalonia.Threading;
using DshRemote.App.Platform;
using DshRemote.App.Services;
using DshRemote.Core;

namespace DshRemote.App.ViewModels;

public enum AppPage
{
    Connect,
    Sessions,
    Chat,
    Desktops,
    Settings
}

/// <summary>Whether this host offers the worktree plugin's <c>worktreeManager</c> namespace.</summary>
internal enum WorktreeSupport
{
    Unknown,
    Available,
    Unavailable
}

/// <summary>
/// Root view-model: owns the connection, the session list and the currently open conversation.
/// Commands are safe to call from XAML; every failure lands in <see cref="ErrorMessage"/> instead of
/// escaping into the dispatcher.
/// </summary>
public sealed class MainViewModel : ObservableObject, IAsyncDisposable
{
    private readonly InteractionHub _hub = new();
    private readonly HashSet<string> _hiddenSubagentSessionIds = new(StringComparer.Ordinal);
    private readonly HashSet<string> _archivedSessionIds = new(StringComparer.Ordinal);

    /// <summary>
    /// Sessions that already received a prompt from this client. The host's list snapshot may still mark
    /// them blank until the next refresh, and a "blank" row is what 「＋ 新建会话」 reopens — so this set
    /// keeps a just-used session from being reused as the workspace's new session.
    /// </summary>
    private readonly HashSet<string> _sessionsWithSentPrompt = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string?> _workspaceIdBySessionId = new(StringComparer.Ordinal);

    // ---- Worktree plugin (optional desktop plugin; absent hosts degrade to cwd-only labels) ----------
    private readonly Dictionary<string, DshWorkspaceWorktrees?> _worktreeCache = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _worktreeCacheAt = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _worktreeGeneration = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _worktreeRequestIds = new(StringComparer.Ordinal);
    private readonly HashSet<string> _worktreeCreationBlocked = new(StringComparer.Ordinal);
    private WorktreeSupport _worktreeSupport = WorktreeSupport.Unknown;

    // "New Worktree" in-page dialog state.
    private bool _isCreateWorktreeOpen;
    private bool _isLoadingWorktreeBranches;
    private bool _isCreatingWorktree;
    private string _newWorktreeBranchName = string.Empty;
    private string _createWorktreeError = string.Empty;
    private DshBranch? _selectedCreateWorktreeBranch;

    /// <summary>How long a worktree navigation read stays fresh; the list poll runs every 30 s.</summary>
    private static readonly TimeSpan WorktreeCacheTtl = TimeSpan.FromSeconds(20);

    /// <summary>A stuck plugin read must never hold the session list; one workspace is a small payload.</summary>
    private static readonly TimeSpan WorktreeRequestTimeout = TimeSpan.FromSeconds(4);

    /// <summary>
    /// Every row the host listed, including subagent rows hidden from the phone list. Interaction attribution
    /// uses this to map a subagent's <c>agentId</c> to its visible parent.
    /// </summary>
    private readonly Dictionary<string, SessionSummary> _allSessionsById = new(StringComparer.Ordinal);

    /// <summary>Workspace title per session id (null for the ungrouped bucket), for the inbox row.</summary>
    private readonly Dictionary<string, string?> _workspaceTitleBySessionId = new(StringComparer.Ordinal);

    private bool _isPendingInboxExpanded = true;

    /// <summary>Unsent composer text per session, shared across chat switches (see <see cref="SessionDraftStore"/>).</summary>
    private readonly SessionDraftStore _drafts = new();
    private SessionCacheStore? _cacheStore;
    private bool _isShowingCachedSessions;
    private SessionAttentionStore? _attention;
    private DispatcherTimer? _anchorSaveTimer;
    private bool _isUnreadOnly;
    private SessionListSurface _listSurface = SessionListSurface.Content;
    private bool _foregroundHooked;
    private DispatcherTimer? _listPollTimer;
    private string _shapeSignature = string.Empty;

    /// <summary>Cadence of the list-page refresh. One compact list is ~7 KB gzipped over the gateway.</summary>
    private static readonly TimeSpan ListPollInterval = TimeSpan.FromSeconds(30);
    private WorkspaceGroupViewModel? _archivedWorkspaceGroup;
    private WorkspaceGroupViewModel? _selectedWorkspaceGroup;
    private string? _selectedWorkspaceId;

    /// <summary>
    /// A session a notification asked for before the connection was up (cold start). The tap cannot be
    /// honoured yet — there is no list to resolve the session or its workspace — so it is replayed once
    /// <see cref="ConnectAsync"/> has loaded the list instead of being dropped.
    /// </summary>
    private string? _pendingOpenSessionId;
    private bool _isArchivedExpanded = false;
    private string _toastText = string.Empty;
    private int _toastVersion;
    private IDshClient? _client;
    private SessionListViewModel? _selectedSession;
    private bool _showSessionModel = true;
    private AppPage _page = AppPage.Connect;
    private SessionViewModel? _currentSession;
    private bool _isBusy;
    private bool _isConnecting;
    private bool _isReconnecting;
    private bool _isConnected;
    private bool _isListingSessions;
    private bool _hasError;
    private string _errorMessage = string.Empty;
    private string _pairingPreview = string.Empty;
    private string _statusText = "未连接";
    private string _statusDetail = string.Empty;
    private bool _disposed;
    private bool _openingSession;
    private bool _returningToConnect;

    public MainViewModel()
    {
        Settings = new SettingsViewModel();
        Settings.Load();
        Settings.PropertyChanged += (_, _) => OnSettingsChanged();
        Profiles = new ProfilesViewModel(GetLegacyPairing) { ConnectRequested = ConnectFromPairingAsync };
        OpenDesktopsCommand = new AsyncRelayCommand(OpenDesktopsAsync);
        CloseDesktopsCommand = new AsyncRelayCommand(CloseDesktopsAsync);
        OpenSettingsCommand = new RelayCommand(OpenSettings);
        CloseSettingsCommand = new RelayCommand(CloseSettings);
        _hub.InteractionStateChanged += (_, _) => OnPendingStateChanged();
        _hub.PendingChanged += (_, _) => RefreshPendingBadges();
        _hub.OpenSessionRequested = OpenSessionByIdAsync;
        _hub.ShowPendingInboxRequested = ShowPendingInboxAsync;
        _hub.ApprovalReceived += (_, approval) =>
        {
            var visible = Page == AppPage.Chat &&
                          string.Equals(CurrentSession?.SessionId, approval.Session.DisplaySessionId, StringComparison.Ordinal);
            PlatformIntegration.NotifyApprovalNeeded(
                approval.ToolName,
                approval.SessionTitle,
                approval.ReasonText,
                approval.Session.DisplaySessionId,
                visible);
        };
        _hub.QuestionReceived += (_, question) =>
        {
            var visible = Page == AppPage.Chat &&
                          string.Equals(CurrentSession?.SessionId, question.Session.DisplaySessionId, StringComparison.Ordinal);
            PlatformIntegration.NotifyQuestionNeeded(
                question.SessionTitle,
                question.FirstQuestionText,
                question.Session.DisplaySessionId,
                visible);
        };

        ConnectCommand = new AsyncRelayCommand(() => ConnectAsync(demo: false));
        DisconnectCommand = new AsyncRelayCommand(DisconnectAsync);
        RefreshSessionsCommand = new AsyncRelayCommand(RefreshSessionsAsync);
        BackToListCommand = new AsyncRelayCommand(BackToListAsync);
        LoadPairingFromFileCommand = new AsyncRelayCommand(LoadPairingFromFileAsync);
        DemoPreviewCommand = new AsyncRelayCommand(() => ConnectAsync(demo: true));
        OpenSessionCommand = new AsyncRelayCommand(parameter =>
            parameter is SessionListViewModel item ? OpenSessionAsync(item) : Task.CompletedTask);
        ForgetPairingCommand = new RelayCommand(ForgetPairing);

        ArchiveSessionCommand = new AsyncRelayCommand(parameter =>
            parameter is SessionListViewModel item ? ArchiveSessionAsync(item) : Task.CompletedTask);
        UnarchiveSessionCommand = new AsyncRelayCommand(parameter =>
            parameter is SessionListViewModel item ? UnarchiveSessionAsync(item) : Task.CompletedTask);
        CreateSessionCommand = new AsyncRelayCommand(parameter =>
            parameter is WorkspaceGroupViewModel group ? CreateSessionInGroupAsync(group) : Task.CompletedTask);
        OpenCreateWorktreeCommand = new AsyncRelayCommand(OpenCreateWorktreeAsync);
        CloseCreateWorktreeCommand = new RelayCommand(CloseCreateWorktree);
        FetchWorktreeBranchesCommand = new AsyncRelayCommand(() => LoadWorktreeBranchesAsync(fetchRemote: true));
        CreateWorktreeCommand = new AsyncRelayCommand(CreateWorktreeAndSessionAsync);
        ToastCommand = new RelayCommand(() => ToastText = string.Empty);
        ToggleUnreadOnlyCommand = new RelayCommand(ToggleUnreadOnly);

        // Returning to the foreground is the moment "what finished while I was away" becomes relevant: the
        // list is rebuilt from a fresh snapshot then, instead of waiting for a manual refresh.
        if (!_foregroundHooked)
        {
            _foregroundHooked = true;
            PlatformServices.AppForegroundChanged += OnAppForegroundChanged;
        }
        ToggleArchivedCommand = new RelayCommand(() => IsArchivedExpanded = !IsArchivedExpanded);
        TogglePendingInboxCommand = new RelayCommand(() => IsPendingInboxExpanded = !IsPendingInboxExpanded);

        StatusText = Settings.HasDesktopName ? "上次配对已保存 · 未连接" : "未连接";

        if (!string.IsNullOrWhiteSpace(AppHost.StartupPairingUri) &&
            DshPairingInfo.TryParse(AppHost.StartupPairingUri, out var startupPairing) &&
            startupPairing is not null)
        {
            Settings.ApplyPairing(startupPairing);
            var action = AppHost.StartupAction ?? string.Empty;
            _ = StartupConnectRealAsync(
                openFirst: action is "open-first" or "open-first-send",
                sendText: action == "open-first-send");
        }
        else if (!string.IsNullOrWhiteSpace(AppHost.StartupAction))
        {
            _ = RunStartupActionAsync(AppHost.StartupAction!);
        }
    }

    /// <summary>
    /// Called once by the shared <c>App</c> after the view model exists: restores the pairing from the
    /// platform secret store (Android Keystore) and attaches deep-link / notification-tap handlers.
    /// </summary>
    public async Task InitializePlatformAsync()
    {
        // Load saved desktops first: the secure-store probe below can be slow on first use (Keystore), and
        // the management page should not wait for it.
        _ = Profiles.InitializeAsync();

        try
        {
            var readPairing = PlatformIntegration.ReadPairingAsync();
            if (await Task.WhenAny(readPairing, Task.Delay(TimeSpan.FromSeconds(10))).ConfigureAwait(true) ==
                readPairing)
            {
                var stored = await readPairing.ConfigureAwait(true);
                if (!string.IsNullOrWhiteSpace(stored) && Settings.LoadFromSecretJson(stored))
                {
                    Raise(nameof(CanConnect));
                    RefreshPairingPreview();
                }
            }
            else
            {
                System.Diagnostics.Debug.WriteLine("[Platform] secure pairing read timed out; continuing.");
            }
        }
        catch (Exception ex)
        {
            ErrorMessage = "读取安全存储失败: " + ex.Message;
        }

        PlatformIntegration.Wire(this);
        // Preferences (full-screen composer, last workspace) are owned by settings.json and are reloaded
        // after the secure-store pairing restore: that snapshot only carries connection fields, and reading
        // the live file last keeps a restart from rolling the settings page back.
        Settings.ReloadPreferences();
        // Picks up the pairing restored above (the earlier load may have run before the secure read).
        await Profiles.InitializeAsync(forceReload: true).ConfigureAwait(true);

        if (!string.IsNullOrWhiteSpace(AppHost.StartupDeepLink))
        {
            var deepLink = AppHost.StartupDeepLink!;
            AppHost.StartupDeepLink = null;
            PlatformServices.DispatchDeepLink(deepLink, "desktop-smoke");
        }
    }

    /// <summary>Handles a <c>dshremote://pair?...</c> deep link: fill the form and connect immediately.</summary>
    public async Task ConnectFromDeepLinkAsync(string uri)
    {
        if (_disposed || string.IsNullOrWhiteSpace(uri))
        {
            return;
        }

        if (!DshPairingInfo.TryParse(uri, out var pairing, separateToken: Settings.Token) || pairing is null)
        {
            ErrorMessage = "配对链接无法识别，请在配对页手动粘贴。";
            Page = AppPage.Connect;
            return;
        }

        await ConnectFromPairingAsync(pairing).ConfigureAwait(true);
    }

    /// <summary>Connects to a pairing (used by deep links and by switching desktops on the management page).</summary>
    public async Task ConnectFromPairingAsync(DshPairingInfo pairing)
    {
        if (_disposed)
        {
            return;
        }

        await CloseCurrentSessionAsync().ConfigureAwait(true);
        Settings.ApplyPairing(pairing);
        Page = AppPage.Connect;
        await ConnectAsync(demo: false).ConfigureAwait(true);
    }

    private DshPairingInfo? GetLegacyPairing()
        => Settings.TryBuildPairing(out var pairing, out _) ? pairing : null;

    private async Task OpenDesktopsAsync()
    {
        if (Page != AppPage.Desktops)
        {
            _desktopsReturnPage = Page;
        }

        Page = AppPage.Desktops;
        await Profiles.InitializeAsync().ConfigureAwait(true);
    }

    private Task CloseDesktopsAsync()
    {
        Page = _desktopsReturnPage;
        return Task.CompletedTask;
    }

    /// <summary>
    /// Opens the dedicated settings page. Reachable from the session-list header; the page it was
    /// opened from is remembered so the back arrow returns there.
    /// </summary>
    private void OpenSettings()
    {
        if (Page != AppPage.Settings)
        {
            _settingsReturnPage = Page;
        }

        ErrorMessage = string.Empty;
        Settings.AutoApprove.Refresh(WorkspaceGroups);
        Page = AppPage.Settings;
    }

    private void CloseSettings()
    {
        // The remembered chat page can be gone (session closed / disconnected meanwhile); fall back to
        // the session list instead of showing an empty chat shell.
        var target = _settingsReturnPage;
        if (target == AppPage.Settings || (target == AppPage.Chat && CurrentSession is null))
        {
            target = AppPage.Sessions;
        }

        Page = target;
    }

    /// <summary>Opens a session requested by a notification tap or the pending inbox (refreshes the list if needed).</summary>
    public async Task OpenSessionByIdAsync(string sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId) || _disposed || _client is null || !IsConnected)
        {
            // A tap delivered before the connection is up (cold start) has nothing to open against and
            // no workspace list to switch with. Remember it; ConnectAsync replays it, so the tap still
            // ends in the session's own workspace rather than in whatever workspace the app restored.
            if (!string.IsNullOrWhiteSpace(sessionId) && !_disposed)
            {
                _pendingOpenSessionId = sessionId;
            }

            return;
        }

        _pendingOpenSessionId = null;
        var item = FindSessionItem(sessionId);
        if (item is null)
        {
            await LoadSessionsAsync().ConfigureAwait(true);
            item = FindSessionItem(sessionId);
        }

        // A subagent notification/pending row opens its visible parent: the phone hides subagent sessions
        // and the host rejects direct child reads (session/agent-busy).
        if (item is null &&
            _allSessionsById.TryGetValue(sessionId, out var hidden) &&
            !string.IsNullOrWhiteSpace(hidden.ParentSessionId))
        {
            var parentId = hidden.ParentSessionId!;
            item = FindSessionItem(parentId);
            if (item is null)
            {
                await LoadSessionsAsync().ConfigureAwait(true);
                item = FindSessionItem(parentId);
            }

            if (item is not null)
            {
                ShowToast("已打开子代理所属的父会话");
            }
        }

        if (item is null)
        {
            Page = AppPage.Sessions;
            ErrorMessage = _hiddenSubagentSessionIds.Contains(sessionId)
                ? "该会话是子代理（subagent）会话，需从父会话打开查看。"
                : "找不到会话: " + sessionId;
            return;
        }

        await OpenSessionAsync(item).ConfigureAwait(true);
    }

    private SessionListViewModel? FindSessionItem(string sessionId)
        => Sessions.FirstOrDefault(session =>
            string.Equals(session.SessionId, sessionId, StringComparison.Ordinal));

    /// <summary>
    /// Commits the workspace of the session being opened, exactly as picking it in the picker would:
    /// the selection, its persisted <see cref="SettingsViewModel.LastWorkspaceId"/> and the rebuilt list
    /// all move together, so returning from the chat lands on the session's own workspace.
    /// </summary>
    /// <remarks>
    /// An unattributed session (a cached row, or a host that does not report workspaces) does not move
    /// the picker: "switch like a normal pick" means a workspace the user could have picked, never a
    /// guessed bucket.
    /// </remarks>
    private void SelectWorkspaceForSession(string sessionId)
    {
        if (!_workspaceIdBySessionId.TryGetValue(sessionId, out var workspaceId))
        {
            return;
        }

        var group = WorkspaceGroups.FirstOrDefault(item =>
            string.Equals(item.WorkspaceId, workspaceId, StringComparison.Ordinal));
        if (group is not null && !ReferenceEquals(group, SelectedWorkspaceGroup))
        {
            SelectedWorkspaceGroup = group;
        }
    }

    private Task ShowPendingInboxAsync()
    {
        Page = AppPage.Sessions;
        IsPendingInboxExpanded = true;
        return Task.CompletedTask;
    }

    /// <summary>Refreshes the header numbers/inbox and the per-row pending badges after a hub change.</summary>
    private void OnPendingStateChanged()
    {
        RefreshPendingBadges();
        Raise(
            nameof(HasPendingInteractions),
            nameof(PendingInteractionText),
            nameof(HasPendingInbox),
            nameof(PendingInboxHeaderText),
            nameof(PendingInboxChevron),
            nameof(SessionsSummary));
    }

    private void RefreshPendingBadges()
    {
        foreach (var session in Sessions)
        {
            session.UpdatePending(_hub.PendingSummaryFor(session.SessionId));
        }

        // A pending approval/question is the highest-priority marker, so the row states move with it.
        RefreshAttentionStates();
    }

    /// <summary>System back navigation: closes the settings page, is consumed on the chat page, and is
    /// allowed through on the list/connect pages.</summary>
    public bool HandleBackRequest()
    {
        if (Page == AppPage.Settings)
        {
            CloseSettingsCommand.Execute(null);
            return true;
        }

        if (Page != AppPage.Chat)
        {
            return false;
        }

        BackToListCommand.Execute(null);
        return true;
    }

    private async Task StartupConnectRealAsync(bool openFirst, bool sendText)
    {        await ConnectAsync(demo: false);
        if (!openFirst)
        {
            return;
        }

        await OpenFirstSessionAsync();
        if (sendText && CurrentSession is not null)
        {
            await Task.Delay(900);
            CurrentSession.Draft = "hello from the phone";
            CurrentSession.SendCommand.Execute(null);
        }
    }

    /// <summary>Desktop-shell smoke helper (see <see cref="AppHost.StartupAction"/>).</summary>
    private async Task RunStartupActionAsync(string action)
    {
        try
        {
            switch (action)
            {
                case "demo":
                    await ConnectAsync(demo: true);
                    break;
                case "demo-chat":
                    await ConnectAsync(demo: true);
                    await Task.Delay(400);
                    await OpenFirstSessionAsync();
                    break;
                case "demo-chat-send":
                    await ConnectAsync(demo: true);
                    await Task.Delay(400);
                    await OpenFirstSessionAsync();
                    await Task.Delay(900);
                    if (CurrentSession is not null)
                    {
                        CurrentSession.Draft = "帮我把 Android 打包命令跑一遍，确认 APK 输出路径。";
                        CurrentSession.SendCommand.Execute(null);
                    }

                    break;
                case "demo-chat-approval":
                    await ConnectAsync(demo: true);
                    await Task.Delay(400);
                    await OpenFirstSessionAsync();
                    await Task.Delay(900);
                    if (CurrentSession is not null)
                    {
                        CurrentSession.Draft = "approval: 清理一下旧日志文件。";
                        CurrentSession.SendCommand.Execute(null);
                    }

                    break;
                case "demo-chat-question":
                    await ConnectAsync(demo: true);
                    await Task.Delay(400);
                    await OpenFirstSessionAsync();
                    await Task.Delay(900);
                    if (CurrentSession is not null)
                    {
                        CurrentSession.Draft = "question: 接下来用哪个构建配置？";
                        CurrentSession.SendCommand.Execute(null);
                    }

                    break;
                case "demo-chat-steer":
                    await ConnectAsync(demo: true);
                    await Task.Delay(400);
                    await OpenFirstSessionAsync();
                    await Task.Delay(900);
                    if (CurrentSession is not null)
                    {
                        CurrentSession.Draft = "先起一个 turn，用来测试 steer。";
                        CurrentSession.SendCommand.Execute(null);
                        await Task.Delay(1200);
                        CurrentSession.IsSteerMode = true;
                        CurrentSession.Draft = "插话：顺便确认一下 steer 气泡的展示。";
                        CurrentSession.SendCommand.Execute(null);
                    }

                    break;
                case "longshot-probe":
                {
                    // Automation probe (requirement 4/5): open the demo transcript, let layout/markdown/
                    // images settle, then render the long screenshot exactly like the in-app button does.
                    await ConnectAsync(demo: true);
                    await Task.Delay(600);
                    await OpenFirstSessionAsync();
                    await Task.Delay(1200);
                    var probePath = AppHost.LongShotProbeOutputPath;
                    if (string.IsNullOrWhiteSpace(probePath))
                    {
                        probePath = Path.Combine(Path.GetTempPath(), "dshremote-longshot-probe.png");
                    }

                    var exitCode = await LongShotProbe.RunAsync(probePath, AppHost.LongShotProbeLimits)
                        .ConfigureAwait(true);
                    Console.Out.Flush();
                    Environment.Exit(exitCode);
                    break;
                }
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[StartupAction] {action} failed: {ex}");
        }
    }

    private async Task OpenFirstSessionAsync()
    {
        if (Sessions.Count == 0)
        {
            return;
        }

        var index = Math.Clamp(AppHost.StartupOpenIndex, 0, Sessions.Count - 1);
        await OpenSessionAsync(Sessions[index]);
    }

    public SettingsViewModel Settings { get; }

    /// <summary>Saved desktops / connection switching (desktop-management page).</summary>
    public ProfilesViewModel Profiles { get; }

    public ICommand OpenDesktopsCommand { get; }

    public ICommand CloseDesktopsCommand { get; }

    public ICommand OpenSettingsCommand { get; }

    public ICommand CloseSettingsCommand { get; }

    private AppPage _desktopsReturnPage = AppPage.Connect;

    private AppPage _settingsReturnPage = AppPage.Sessions;

    /// <summary>Sessions grouped by DSH workspace (the session list page renders these).</summary>
    public ObservableCollection<WorkspaceGroupViewModel> WorkspaceGroups { get; } = new();

    /// <summary>Workspaces offered by the session-list picker (same group instances as the list page).</summary>
    public ObservableCollection<WorkspaceGroupViewModel> WorkspaceChoices { get; } = new();

    /// <summary>Archived sessions of the selected workspace, shown in the collapsible archived section.</summary>
    public ObservableCollection<SessionListViewModel> SelectedWorkspaceArchivedSessions { get; } = new();

    public WorkspaceGroupViewModel? SelectedWorkspaceGroup
    {
        get => _selectedWorkspaceGroup;
        set
        {
            // A workspace is never deselected by the user, so a null write-back while the picker still
            // has entries is a transient effect of replacing its items. Ignoring it keeps the current
            // workspace from being forgotten (and persisted as null), which otherwise makes the next
            // rebuild fall back to a different workspace. LoadSessionsAsync also snapshots the
            // selection before clearing, because the Clear() write-back arrives when the collection is
            // already empty and therefore reaches the code below.
            if (value is null && WorkspaceChoices.Count > 0)
            {
                return;
            }

            if (!SetProperty(ref _selectedWorkspaceGroup, value))
            {
                return;
            }

            _selectedWorkspaceId = value?.WorkspaceId;
            // Only real selections are remembered; a placeholder null must not erase the preference.
            if (value is not null)
            {
                Settings.LastWorkspaceId = value.WorkspaceId;
            }

            RefreshSelectedWorkspace();
            Raise(nameof(SessionTargets), nameof(SelectedSessionTarget), nameof(HasWorktreeTargets), nameof(CanCreateWorktree));
            UpdateCurrentSessionLocation();
            if (value is not null && _client?.State == DshConnectionState.Connected)
            {
                // Fetch in the background: selecting a workspace must not wait on the plugin, and a slow or
                // missing plugin only costs the worktree labels, never the list.
                _ = RefreshWorktreesAsync(value);
            }

            WorkspaceSelectionChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public string SelectedWorkspaceName => SelectedWorkspaceGroup?.Title ?? "会话";

    public string SelectedWorkspacePath => SelectedWorkspaceGroup?.PathText ?? string.Empty;

    public bool HasSelectedWorkspacePath => !string.IsNullOrWhiteSpace(SelectedWorkspacePath);

    /// <summary>Where 「＋ 新建会话」 will create: the main checkout, or one managed Worktree.</summary>
    public IReadOnlyList<SessionTargetViewModel> SessionTargets =>
        SelectedWorkspaceGroup is { } group ? group.SessionTargets : Array.Empty<SessionTargetViewModel>();

    public SessionTargetViewModel? SelectedSessionTarget
    {
        get => SelectedWorkspaceGroup?.SelectedTarget;
        set
        {
            if (SelectedWorkspaceGroup is not { } group || ReferenceEquals(group.SelectedTarget, value))
            {
                return;
            }

            group.SelectedTarget = value;
            Raise(nameof(SelectedSessionTarget), nameof(HasWorktreeTargets));
        }
    }

    /// <summary>True when the selected workspace has at least one usable Worktree to create in.</summary>
    public bool HasWorktreeTargets => SelectedWorkspaceGroup?.HasWorktreeTargets == true;

    public bool HasSelectedWorkspaceArchived => SelectedWorkspaceArchivedSessions.Count > 0;

    public string ArchivedHeaderText => $"已归档（{SelectedWorkspaceArchivedSessions.Count}）";

    public bool IsArchivedExpanded
    {
        get => _isArchivedExpanded;
        set
        {
            if (SetProperty(ref _isArchivedExpanded, value))
            {
                OnPropertyChanged(nameof(ArchivedChevron));
            }
        }
    }

    public string ArchivedChevron => IsArchivedExpanded ? "▾" : "▸";

    public ICommand ToggleArchivedCommand { get; }

    public event EventHandler? WorkspaceSelectionChanged;

    public ICommand ArchiveSessionCommand { get; }

    public ICommand UnarchiveSessionCommand { get; }

    public ICommand CreateSessionCommand { get; }

    // ---- New Worktree dialog -------------------------------------------------------------------------

    public ICommand OpenCreateWorktreeCommand { get; }

    public ICommand CloseCreateWorktreeCommand { get; }

    public ICommand FetchWorktreeBranchesCommand { get; }

    public ICommand CreateWorktreeCommand { get; }

    /// <summary>Base branches offered by the dialog (local + already-fetched remote branches).</summary>
    public ObservableCollection<DshBranch> CreateWorktreeBranches { get; } = new();

    /// <summary>True when the desktop plugin can create a Worktree for the selected Workspace.</summary>
    public bool CanCreateWorktree =>
        SelectedWorkspaceGroup is { CanCreateSession: true, WorkspaceId: { } workspaceId } &&
        _worktreeSupport == WorktreeSupport.Available &&
        !_worktreeCreationBlocked.Contains(workspaceId) &&
        _client is IWorktreeClient;

    public bool IsCreateWorktreeOpen
    {
        get => _isCreateWorktreeOpen;
        private set
        {
            if (SetProperty(ref _isCreateWorktreeOpen, value))
            {
                Raise(nameof(CanCreateWorktree));
            }
        }
    }

    public DshBranch? SelectedCreateWorktreeBranch
    {
        get => _selectedCreateWorktreeBranch;
        set
        {
            if (SetProperty(ref _selectedCreateWorktreeBranch, value))
            {
                Raise(nameof(CanSubmitWorktree));
            }
        }
    }

    public string NewWorktreeBranchName
    {
        get => _newWorktreeBranchName;
        set
        {
            if (SetProperty(ref _newWorktreeBranchName, value))
            {
                Raise(nameof(CanSubmitWorktree));
            }
        }
    }

    public bool IsLoadingWorktreeBranches
    {
        get => _isLoadingWorktreeBranches;
        private set
        {
            if (SetProperty(ref _isLoadingWorktreeBranches, value))
            {
                Raise(nameof(CanSubmitWorktree));
            }
        }
    }

    public bool IsCreatingWorktree
    {
        get => _isCreatingWorktree;
        private set
        {
            if (SetProperty(ref _isCreatingWorktree, value))
            {
                Raise(nameof(CanSubmitWorktree));
            }
        }
    }

    public string CreateWorktreeError
    {
        get => _createWorktreeError;
        private set
        {
            if (SetProperty(ref _createWorktreeError, value))
            {
                Raise(nameof(HasCreateWorktreeError));
            }
        }
    }

    public bool HasCreateWorktreeError => !string.IsNullOrWhiteSpace(CreateWorktreeError);

    public bool CanSubmitWorktree =>
        !IsCreatingWorktree &&
        !IsLoadingWorktreeBranches &&
        SelectedCreateWorktreeBranch is not null &&
        IsValidNewBranchName(NewWorktreeBranchName);

    public ICommand ToastCommand { get; }

    /// <summary>Short transient message shown at the top of the session list ("已归档" etc.).</summary>
    public string ToastText
    {
        get => _toastText;
        private set
        {
            if (SetProperty(ref _toastText, value))
            {
                OnPropertyChanged(nameof(HasToast));
            }
        }
    }

    public bool HasToast => !string.IsNullOrWhiteSpace(ToastText);

    /// <summary>Approvals / questions live here; chat binds through <see cref="SessionViewModel.Hub"/>.</summary>
    public InteractionHub Hub => _hub;

    public bool HasPendingInteractions => _hub.HasPendingInteractions;

    public string PendingInteractionText => _hub.PendingBadgeText;

    /// <summary>True when the session-list page should render the pending inbox section.</summary>
    public bool HasPendingInbox => _hub.HasPendingInteractions;

    public bool IsPendingInboxExpanded
    {
        get => _isPendingInboxExpanded;
        set
        {
            if (SetProperty(ref _isPendingInboxExpanded, value))
            {
                OnPropertyChanged(nameof(PendingInboxChevron));
            }
        }
    }

    public string PendingInboxChevron => IsPendingInboxExpanded ? "▾" : "▸";

    public string PendingInboxHeaderText
    {
        get
        {
            var count = _hub.PendingApprovalCount + _hub.PendingQuestionCount;
            return count > 0 ? $"待处理（{count}）" : "待处理";
        }
    }

    public ICommand TogglePendingInboxCommand { get; }

    /// <summary>False on narrow phones: the session rows drop the model column (set by SessionsView).</summary>
    public bool ShowSessionModel
    {
        get => _showSessionModel;
        set => SetProperty(ref _showSessionModel, value);
    }

    /// <summary>Bound to the session list's <c>ListBox.SelectedItem</c> (virtualized list).</summary>
    public SessionListViewModel? SelectedSession
    {
        get => _selectedSession;
        set
        {
            if (!SetProperty(ref _selectedSession, value) || value is null)
            {
                return;
            }

            // Clear the highlight before navigating; the chat page owns the screen afterwards.
            _selectedSession = null;
            OnPropertyChanged();
            _ = OpenSessionAsync(value);
        }
    }

    // ---- Commands -----------------------------------------------------------------------------------

    public ICommand ConnectCommand { get; }

    public ICommand DisconnectCommand { get; }

    public ICommand RefreshSessionsCommand { get; }

    public ICommand BackToListCommand { get; }

    public ICommand LoadPairingFromFileCommand { get; }

    public ICommand DemoPreviewCommand { get; }

    public ICommand OpenSessionCommand { get; }

    public ICommand ForgetPairingCommand { get; }

    // ---- Navigation ---------------------------------------------------------------------------------

    public AppPage Page
    {
        get => _page;
        private set
        {
            if (SetProperty(ref _page, value))
            {
                Raise(
                    nameof(IsConnectPage),
                    nameof(IsSessionsPage),
                    nameof(IsChatPage),
                    nameof(IsDesktopsPage),
                    nameof(IsSettingsPage),
                    nameof(ShowConnectionBar));
                UpdateListPolling();
            }
        }
    }

    public bool IsConnectPage => Page == AppPage.Connect;

    public bool IsSessionsPage => Page == AppPage.Sessions;

    public bool IsChatPage => Page == AppPage.Chat;

    public bool IsDesktopsPage => Page == AppPage.Desktops;

    public bool IsSettingsPage => Page == AppPage.Settings;

    public SessionViewModel? CurrentSession
    {
        get => _currentSession;
        private set
        {
            if (SetProperty(ref _currentSession, value))
            {
                Raise(nameof(HasCurrentSession));
            }
        }
    }

    public bool HasCurrentSession => CurrentSession is not null;

    // ---- Connection state ---------------------------------------------------------------------------

    public bool IsConnected
    {
        get => _isConnected;
        private set
        {
            if (SetProperty(ref _isConnected, value))
            {
                Raise(nameof(ShowConnectionBar), nameof(CanDisconnect), nameof(ConnectionTone));
                UpdateListPolling();
            }
        }
    }

    public bool IsConnecting
    {
        get => _isConnecting;
        private set
        {
            if (SetProperty(ref _isConnecting, value))
            {
                Raise(nameof(ShowConnectionBar), nameof(ConnectionTone), nameof(CanConnect), nameof(IsConnectingOrReconnecting));
            }
        }
    }

    public bool IsReconnecting
    {
        get => _isReconnecting;
        private set
        {
            if (SetProperty(ref _isReconnecting, value))
            {
                Raise(nameof(ShowConnectionBar), nameof(ConnectionTone), nameof(IsConnectingOrReconnecting));
            }
        }
    }

    public bool IsConnectingOrReconnecting => IsConnecting || IsReconnecting;

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (SetProperty(ref _isBusy, value))
            {
                Raise(nameof(CanConnect), nameof(ConnectButtonText));
            }
        }
    }

    public bool IsListingSessions
    {
        get => _isListingSessions;
        private set => SetProperty(ref _isListingSessions, value);
    }

    public bool CanDisconnect => IsConnected && !IsBusy;

    public string ConnectionTone => IsConnected
        ? "connected"
        : IsConnecting || IsReconnecting
            ? "connecting"
            : "disconnected";

    public string StatusText
    {
        get => _statusText;
        private set => SetProperty(ref _statusText, value);
    }

    public string StatusDetail
    {
        get => _statusDetail;
        private set
        {
            if (SetProperty(ref _statusDetail, value))
            {
                Raise(nameof(HasStatusDetail));
            }
        }
    }

    public bool HasStatusDetail => !string.IsNullOrWhiteSpace(StatusDetail);

    public bool ShowConnectionBar => Page is AppPage.Sessions or AppPage.Chat &&
                                     (IsConnected || IsConnecting || IsReconnecting);

    // ---- Errors -------------------------------------------------------------------------------------

    public bool HasError
    {
        get => _hasError;
        private set => SetProperty(ref _hasError, value);
    }

    public string ErrorMessage
    {
        get => _errorMessage;
        private set
        {
            if (SetProperty(ref _errorMessage, value))
            {
                HasError = !string.IsNullOrWhiteSpace(value);
            }
        }
    }

    // ---- Pairing form -------------------------------------------------------------------------------

    public bool CanConnect => !IsBusy && !IsConnecting && SettingsHasPairingInput;

    public string ConnectButtonText => IsConnecting ? "连接中…" : "连接";

    public bool CanLoadPairingFile => AppHost.CanLoadPairingFromFile;

    public bool CanReadPairingFileHint => AppHost.CanLoadPairingFromFile;

    public string PairingPreviewText
    {
        get => _pairingPreview;
        private set
        {
            if (SetProperty(ref _pairingPreview, value))
            {
                Raise(nameof(HasPairingPreview));
            }
        }
    }

    public bool HasPairingPreview => !string.IsNullOrWhiteSpace(PairingPreviewText);

    /// <summary>True while the app is running on the built-in fake client (UI work / demo mode).</summary>
    public bool IsDemoClient => !AppHost.IsRealClientAvailable;

    // ---- Sessions -----------------------------------------------------------------------------------

    public ObservableCollection<SessionListViewModel> Sessions { get; } = new();

    public bool HasSessions => Sessions.Count > 0;

    /// <summary>
    /// The rows the list actually renders: the selected workspace's sessions, narrowed to the unread ones
    /// while the "只看待查看" filter is on. <see cref="Sessions"/> keeps every row for lookups.
    /// </summary>
    public ObservableCollection<SessionListViewModel> VisibleSessions { get; } = new();

    /// <summary>
    /// What the row area shows right now — the single source of the three visibility flags below. It is
    /// derived from the rendered rows only (never from <see cref="Page"/>), so switching pages cannot
    /// resurrect a stale empty state and exactly one layer can ever be visible.
    /// </summary>
    public SessionListSurface ListSurface => _listSurface;

    /// <summary>The scroll area renders rows and/or the archived bucket.</summary>
    public bool ShowSessionList => _listSurface == SessionListSurface.Content;

    /// <summary>No active or archived session in the selected workspace.</summary>
    public bool ShowWorkspaceEmpty => _listSurface == SessionListSurface.WorkspaceEmpty;

    /// <summary>The unread filter is on and nothing matches.</summary>
    public bool ShowUnreadFilterEmpty => _listSurface == SessionListSurface.UnreadEmpty;

    /// <summary>Archived rows are workspace-scoped, so the cross-workspace unread view never mixes them in.</summary>
    public bool ShowArchivedBucket => !_isUnreadOnly && HasSelectedWorkspaceArchived;

    public ICommand ToggleUnreadOnlyCommand { get; }

    /// <summary>Narrows the list to sessions finished/failed since this phone last read them.</summary>
    public bool IsUnreadOnly
    {
        get => _isUnreadOnly;
        private set
        {
            if (SetProperty(ref _isUnreadOnly, value))
            {
                // Rebuild owns every derived property (rows, surface, header counters), so entering and
                // leaving the filter cannot leave a stale empty state behind.
                RebuildVisibleSessions();
            }
        }
    }

    /// <summary>
    /// Unread sessions across *every* workspace, not just the one in view: "待查看" is a question about the
    /// whole desktop — the session that finished while I was away is often in another workspace.
    /// </summary>
    public int UnreadCount => Sessions.Count(session => session.IsUnread);

    /// <summary>The header offers the unread entry while anything is unread, or while the filter is on.</summary>
    public bool HasUnreadEntry => _isUnreadOnly || UnreadCount > 0;

    public string UnreadEntryText => _isUnreadOnly ? "显示全部" : $"{UnreadCount} 个待查看 ›";

    private void ToggleUnreadOnly()
    {
        if (!_isUnreadOnly && UnreadCount == 0)
        {
            return;
        }

        IsUnreadOnly = !_isUnreadOnly;
    }

    /// <summary>Rebuilds the rendered list from the selected workspace (+ the unread filter).</summary>
    private void RebuildVisibleSessions()
    {
        VisibleSessions.Clear();
        if (_isUnreadOnly)
        {
            // Cross-workspace on purpose: answering "what did I miss" per workspace would make the user hunt
            // through the picker for the one that happens to hold the unread sessions.
            foreach (var session in Sessions
                         .Where(session => session.IsUnread)
                         .OrderByDescending(session => session.Summary.UpdatedAt))
            {
                VisibleSessions.Add(session);
            }
        }
        else if (SelectedWorkspaceGroup is { } group)
        {
            foreach (var session in group.Sessions)
            {
                VisibleSessions.Add(session);
            }
        }

        RefreshListSurface();
        Raise(nameof(SessionsSummary), nameof(HasUnreadEntry), nameof(UnreadEntryText));
    }

    /// <summary>
    /// Recomputes the row-area surface and publishes it. Called from <see cref="RebuildVisibleSessions"/>
    /// only: <see cref="VisibleSessions"/> is written nowhere else, so there is exactly one recompute point.
    /// </summary>
    private void RefreshListSurface()
    {
        var surface = SessionListSurfacePolicy.Resolve(
            _isUnreadOnly,
            VisibleSessions.Count,
            HasSelectedWorkspaceArchived);

        var changed = surface != _listSurface;
        _listSurface = surface;

        // The archived bucket is hidden while the cross-workspace filter is on, regardless of the surface.
        Raise(nameof(ShowArchivedBucket));
        if (!changed)
        {
            return;
        }

        Raise(
            nameof(ListSurface),
            nameof(ShowSessionList),
            nameof(ShowWorkspaceEmpty),
            nameof(ShowUnreadFilterEmpty));
    }

    /// <summary>
    /// True while the visible list came from the on-disk cache and the network refresh is still pending.
    /// The UI uses it for a subtle "offline copy" hint; the list is usable either way.
    /// </summary>
    public bool IsShowingCachedSessions
    {
        get => _isShowingCachedSessions;
        private set
        {
            if (SetProperty(ref _isShowingCachedSessions, value))
            {
                Raise(nameof(HasCachedSessions));
            }
        }
    }

    public bool HasCachedSessions => IsShowingCachedSessions;

    public string SessionsSummary
    {
        get
        {
            if (_isUnreadOnly)
            {
                return $"{VisibleSessions.Count} 个待查看 · 全部工作区";
            }

            var sessions = SelectedWorkspaceGroup?.Sessions;
            if (sessions is null || sessions.Count == 0)
            {
                return "暂无会话";
            }

            var running = sessions.Count(session => session.Running);
            var pending = _hub.PendingApprovalCount + _hub.PendingQuestionCount;
            var parts = new List<string> { $"{sessions.Count} 个会话" };
            if (running > 0)
            {
                parts.Add($"{running} 个运行中");
            }

            if (pending > 0)
            {
                parts.Add($"{pending} 个待处理");
            }

            return string.Join(" · ", parts);
        }
    }

    private bool SettingsHasPairingInput
        => !string.IsNullOrWhiteSpace(Settings.PairingUri) ||
           (!string.IsNullOrWhiteSpace(Settings.Host) && !string.IsNullOrWhiteSpace(Settings.Token));

    // ---- Connect ------------------------------------------------------------------------------------

    private async Task ConnectAsync(bool demo)
    {
        if (IsBusy || IsConnecting || _returningToConnect)
        {
            // A pending forced return-to-connect owns the client teardown; ignore a concurrent connect tap
            // instead of letting the two paths dispose each other's client.
            return;
        }

        DshPairingInfo? pairing;
        string? error;
        if (demo)
        {
            pairing = new DshPairingInfo("demo", 8443, "demo-token", Name: "演示数据");
            error = null;
        }
        else if (!Settings.TryBuildPairing(out pairing, out error))
        {
            ErrorMessage = error ?? "配对信息不完整。";
            return;
        }

        if (pairing is null)
        {
            ErrorMessage = error ?? "配对信息不完整。";
            return;
        }

        ErrorMessage = string.Empty;
        DiagnosticsLog.Trace($"connect start demo={demo} host={pairing.Host}:{pairing.Port}");
        IsBusy = true;
        IsConnecting = true;
        StatusText = "正在连接…";
        StatusDetail = $"{pairing.Host}:{pairing.Port}";

        // Paint the last known list from disk before the network round-trips; the refresh below replaces
        // it. This is what keeps a cold start from looking like "download everything again".
        _cacheStore = SessionCacheStore.ForPairing(pairing);
        _drafts.Attach(_cacheStore);

        // Reading state is per pairing (same namespace as the list cache): load it before hydrating so the
        // first painted frame already carries "finished, unread" markers instead of them fading in. A
        // reconnect to the same desktop keeps the in-memory records (they are saved on every change).
        var attention = SessionAttentionStore.ForPairing(pairing);
        if (attention is not null &&
            (_attention is null ||
             !string.Equals(_attention.DesktopKey, attention.DesktopKey, StringComparison.Ordinal)))
        {
            _attention = attention;
            _attention.Load();
        }

        HydrateFromCache();

        // 设置页 can reconnect while a conversation is still open behind it: release that session first so
        // the chat page cannot keep a view-model bound to the client that is about to be disposed.
        await CloseCurrentSessionAsync().ConfigureAwait(true);
        await DisposeClientAsync(keepStatus: true);

        try
        {
            var useDemo = demo || string.Equals(pairing.Host, "demo", StringComparison.OrdinalIgnoreCase);
            var client = AppHost.CreateClient(useDemo);
            client.StateChanged += OnClientStateChanged;
            _client = client;
            // Worktree facts belong to the desktop that was just connected; a different one must not inherit
            // another desktop's branches or bindings.
            ResetWorktreeState();
            if (client is IAclGuardClient aclClient)
            {
                Settings.AttachAclClient(aclClient);
            }

            await client.ConnectAsync(pairing).ConfigureAwait(true);
            IsConnected = true;
            DiagnosticsLog.Trace($"connect done demo={demo}");
            StatusText = "已连接";
            StatusDetail = $"{pairing.Host}:{pairing.Port}" +
                           (string.IsNullOrWhiteSpace(pairing.SpkiSha256) ? string.Empty : " · TLS 指纹已固定");
            if (client is IInteractionClient interaction)
            {
                _hub.Attach(interaction);
            }

            if (!useDemo)
            {
                Settings.Save(pairing);
                Settings.Status = "已连接: " + pairing.Host + ":" + pairing.Port;
                _ = PlatformIntegration.PersistPairingAsync(Settings.ToSecretJson());
                await Profiles.RememberConnectedAsync(pairing).ConfigureAwait(true);
            }

            PlatformIntegration.SetConnectionActive(true);

            await LoadSessionsAsync().ConfigureAwait(true);
            if (client is IAutoApproveClient autoApproveClient)
            {
                Settings.AutoApprove.Attach(autoApproveClient, WorkspaceGroups);
            }

            Page = AppPage.Sessions;

            // A notification tap that arrived while the connection was still coming up opens now, with
            // the list ready to resolve the session and its workspace. Clearing first keeps a failed
            // open from looping back into the queue.
            if (_pendingOpenSessionId is { } pendingSession)
            {
                _pendingOpenSessionId = null;
                await OpenSessionByIdAsync(pendingSession).ConfigureAwait(true);
            }
        }
        catch (OperationCanceledException)
        {
            StatusText = "已取消";
        }
        catch (Exception ex)
        {
            ErrorMessage = "连接失败: " + Describe(ex);
            StatusText = "连接失败";
            IsConnected = false;
            _ = Profiles.MarkConnectionFailedAsync(pairing);
        }
        finally
        {
            IsConnecting = false;
            IsBusy = false;
            Raise(nameof(IsDemoClient));
        }
    }

    private async Task LoadSessionsAsync(bool quiet = false)
    {
        if (_client is null || _disposed)
        {
            return;
        }

        // A poll must not flash the "刷新中…" spinner every half minute.
        if (!quiet)
        {
            IsListingSessions = true;
        }
        try
        {
            // Compact list first: the relay trims the ~92% of `projections` the phone never uses and hides
            // subagent rows server-side. Core falls back to the official `session/list` when the installed
            // relay predates the endpoint, so older desktops keep working unchanged.
            IReadOnlyList<SessionSummary> sessions;
            string? cursor = null;
            var totalCount = 0;
            var hiddenSubagents = 0;
            var subagentsFiltered = false;
            if (_client is ISessionSummaryClient summaryClient)
            {
                var snapshot = await summaryClient.ListSessionSummariesAsync().ConfigureAwait(true);
                sessions = snapshot.Items;
                cursor = snapshot.Cursor;
                totalCount = snapshot.TotalCount;
                hiddenSubagents = snapshot.HiddenSubagentCount;
                subagentsFiltered = snapshot.UsedCompactEndpoint;
            }
            else
            {
                sessions = await _client.ListSessionsAsync().ConfigureAwait(true);
            }

            DshWorkspaceState? workspaceState = null;
            if (_client is IWorkspaceClient workspaceClient)
            {
                try
                {
                    workspaceState = await workspaceClient.GetWorkspaceStateAsync().ConfigureAwait(true);
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"[Workspaces] state failed: {ex.Message}");
                }
            }

            ApplySessionData(sessions, workspaceState, notifyFinishes: true);

            // Refresh the offline cache: the next cold start paints this list before the desktop answers.
            _cacheStore ??= SessionCacheStore.ForPairing(_client.Pairing);
            _cacheStore?.SaveSessionList(
                sessions,
                cursor,
                totalCount,
                subagentsFiltered ? hiddenSubagents : _hiddenSubagentSessionIds.Count,
                subagentsFiltered);
            _cacheStore?.SaveWorkspace(workspaceState);

            // Reading state is only kept for rows the list still shows (deleted / archived ones are dropped).
            _attention?.Retain(_allSessionsById.Keys.ToList());
            _attention?.Save();
            IsShowingCachedSessions = false;
        }
        catch (Exception ex)
        {
            ErrorMessage = "读取会话列表失败: " + Describe(ex);
        }
        finally
        {
            IsListingSessions = false;
        }
    }

    /// <summary>Paints cached list/workspace immediately (cold start) before the network refresh lands.</summary>
    private void HydrateFromCache()
    {
        if (_cacheStore is null)
        {
            return;
        }

        try
        {
            _cacheStore.TryLoadSessionList(out var cachedList);
            _cacheStore.TryLoadWorkspace(out var cachedWorkspace);
            var items = cachedList?.Items.Select(item => item.ToSummary()).ToList() ?? new List<SessionSummary>();
            if (items.Count == 0 && cachedWorkspace is null)
            {
                return;
            }

            ApplySessionData(items, cachedWorkspace);
            IsShowingCachedSessions = items.Count > 0;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[cache] hydrate failed: {ex.Message}");
        }
    }

    /// <summary>
    /// Builds the grouped session list from a session list + workspace baseline. Shared by the network
    /// refresh and the cached cold start.
    /// </summary>
    private void ApplySessionData(
        IReadOnlyList<SessionSummary> sessions,
        DshWorkspaceState? workspaceState,
        bool notifyFinishes = false)
    {
        // Same rows in the same order: merge in place instead of rebuilding. Rebuilding on every 30 s poll
        // would reset the list's scroll offset and make the workspace picker flicker, which is exactly what
        // a background refresh must never do.
        var signature = BuildShapeSignature(sessions, workspaceState);
        if (signature == _shapeSignature && Sessions.Count > 0)
        {
            var visibleQuiet = new List<SessionSummary>(sessions.Count);
            foreach (var summary in sessions)
            {
                if (!SessionFilter.IsSubagent(summary))
                {
                    visibleQuiet.Add(summary);
                }
            }

            ApplyAttention(visibleQuiet, notifyFinishes);
            return;
        }

        _shapeSignature = signature;

        Sessions.Clear();
        _hiddenSubagentSessionIds.Clear();

        // Keep every row (including subagents the phone hides) for interaction attribution: a subagent
        // approval carries its own agentId and must resolve to the visible parent.
        _allSessionsById.Clear();
        foreach (var summary in sessions)
        {
            _allSessionsById[summary.SessionId] = summary;
        }

        // Subagent (child) sessions appear in the raw list but are only openable from their parent, so
        // they are hidden from the phone list and excluded from the counts. The compact relay endpoint
        // already dropped them; this loop then only sees top-level rows.
        var visible = new List<SessionSummary>(sessions.Count);
        foreach (var summary in sessions)
        {
            if (SessionFilter.IsSubagent(summary))
            {
                _hiddenSubagentSessionIds.Add(summary.SessionId);
                continue;
            }

            visible.Add(summary);
        }

            _archivedSessionIds.Clear();
            if (workspaceState is not null)
            {
                foreach (var archivedId in workspaceState.ArchivedSessionIds)
                {
                    _archivedSessionIds.Add(archivedId);
                }
            }

            var visibleById = visible.ToDictionary(session => session.SessionId, StringComparer.Ordinal);
            var groupedIds = new HashSet<string>(StringComparer.Ordinal);
            var groups = new List<WorkspaceGroupViewModel>();

            // Capture the workspace the user is looking at BEFORE the picker items are replaced.
            // Clearing the picker's ItemsSource makes Avalonia write null through the TwoWay selection
            // binding, so neither the current group nor Settings.LastWorkspaceId can be trusted after
            // that; this snapshot survives the rebuild and is what the selection is restored from.
            var previousSelection = _selectedWorkspaceGroup;
            var previousWorkspaceId = previousSelection is not null
                ? previousSelection.WorkspaceId
                : Settings.LastWorkspaceId;
            var previousWasUngrouped = previousSelection?.IsUngrouped ?? false;

            if (workspaceState is not null)
            {
                foreach (var workspace in workspaceState.Workspaces)
                {
                    var group = new WorkspaceGroupViewModel(
                        workspace.WorkspaceId,
                        string.IsNullOrWhiteSpace(workspace.Title) ? "工作区" : workspace.Title,
                        workspace.Path,
                        createSessionCommand: CreateSessionCommand);

                    foreach (var sessionId in workspace.SessionIds)
                    {
                        if (!groupedIds.Add(sessionId) ||
                            !visibleById.TryGetValue(sessionId, out var summary) ||
                            _archivedSessionIds.Contains(sessionId))
                        {
                            continue;
                        }

                        group.Sessions.Add(CreateSessionItem(summary, isArchived: false));
                    }

                    // Every workspace the host reports is offered, even when it has no visible session
                    // (its sessions may all be archived). Filtering empty ones made a workspace
                    // disappear from the picker entirely once its last session was archived, so it could
                    // no longer be selected to create a new session there.
                    group.RefreshCounters();
                    groups.Add(group);
                }
            }

            // Sessions that belong to no workspace (or when the host has no workspace support).
            var ungrouped = new WorkspaceGroupViewModel(
                null,
                workspaceState is null ? "全部会话" : "其他",
                null,
                isUngrouped: true,
                createSessionCommand: CreateSessionCommand);
            foreach (var summary in visible.Where(summary => !groupedIds.Contains(summary.SessionId)))
            {
                if (_archivedSessionIds.Contains(summary.SessionId))
                {
                    continue;
                }

                ungrouped.Sessions.Add(CreateSessionItem(summary, isArchived: false));
            }

            // Keep an empty "其他" bucket only while it is the current selection.
            if (ungrouped.HasSessions || previousWasUngrouped)
            {
                ungrouped.RefreshCounters();
                groups.Add(ungrouped);
            }

            // Archived sessions are intentionally not surfaced: the client hides them completely.
            // (Archiving remains available from the row swipe action; restoring happens on the desktop.)
            foreach (var group in groups)
            {
                foreach (var item in group.Sessions)
                {
                    Sessions.Add(item);
                }
            }

            // session → workspace map (archived sessions keep their workspace through state.SessionIds)
            _workspaceIdBySessionId.Clear();
            if (workspaceState is not null)
            {
                foreach (var workspace in workspaceState.Workspaces)
                {
                    foreach (var sessionId in workspace.SessionIds)
                    {
                        _workspaceIdBySessionId[sessionId] = workspace.WorkspaceId;
                    }
                }
            }

            foreach (var summary in visible)
            {
                if (!_workspaceIdBySessionId.ContainsKey(summary.SessionId))
                {
                    _workspaceIdBySessionId[summary.SessionId] = null;
                }
            }

            // Workspace titles for the pending inbox (including archived rows that are not in a group).
            _workspaceTitleBySessionId.Clear();
            if (workspaceState is not null)
            {
                foreach (var workspace in workspaceState.Workspaces)
                {
                    foreach (var sessionId in workspace.SessionIds)
                    {
                        _workspaceTitleBySessionId[sessionId] = workspace.Title;
                    }
                }
            }

            foreach (var group in groups)
            {
                foreach (var item in group.Sessions)
                {
                    _workspaceTitleBySessionId[item.SessionId] = group.IsUngrouped ? null : group.Title;
                }
            }

            // Local reading state: baseline sessions seen for the first time, notice the ones that finished
            // while the phone was away, then let each row decide which marker to paint.
            ApplyAttention(visible, notifyFinishes);

            _archivedWorkspaceGroup = null;
            WorkspaceGroups.Clear();
            WorkspaceChoices.Clear();
            foreach (var group in groups)
            {
                WorkspaceGroups.Add(group);
                WorkspaceChoices.Add(group);
            }

            // Re-apply the last known worktree facts (and the cwd-only fallback) before the selection is
            // restored, so the first paint already labels rows that run outside the main checkout.
            ApplyCachedWorktrees();

            // Re-open the previously selected workspace (which may now be empty), else the ungrouped
            // bucket the user was on, else the one with activity, else the first.
            var selected = (!string.IsNullOrWhiteSpace(previousWorkspaceId)
                               ? groups.FirstOrDefault(group =>
                                   string.Equals(group.WorkspaceId, previousWorkspaceId, StringComparison.Ordinal))
                               : null)
                           ?? (previousWasUngrouped
                               ? groups.FirstOrDefault(group => group.IsUngrouped)
                               : null)
                           ?? groups
                               .OrderByDescending(group => group.Sessions.Any(session => session.Running))
                               .ThenByDescending(group => group.Sessions.Count > 0
                                   ? group.Sessions.Max(session => session.Summary.UpdatedAt)
                                   : 0)
                               .FirstOrDefault();
            SelectedWorkspaceGroup = selected;
            _hub.UpdateSessionCatalog(_allSessionsById, _workspaceTitleBySessionId);
            RefreshPendingBadges();

            // Rebuild unconditionally: the picker selection may be reference-equal (both null after a
            // disconnect), in which case its setter does not run and the projection would stay stale.
            RebuildVisibleSessions();
            UpdateCurrentSessionLocation();

            Raise(
                nameof(HasSessions),
                nameof(SessionsSummary),
                nameof(HasWorkspaceGroups),
                nameof(ArchivedSessionCount),
                nameof(HasSelectedWorkspaceArchived),
                nameof(ArchivedHeaderText),
                nameof(SelectedWorkspaceName),
                nameof(SelectedWorkspacePath),
                nameof(HasSelectedWorkspacePath),
                nameof(SessionTargets),
                nameof(SelectedSessionTarget),
                nameof(HasWorktreeTargets),
                nameof(CanCreateWorktree));
    }

    /// <summary>
    /// Refreshes the local reading state for the sessions just listed: first-seen rows are baselined as
    /// read, and a row this phone saw running but now sees idle is the "finished while I was away" case.
    /// </summary>
    private void ApplyAttention(IReadOnlyList<SessionSummary> sessions, bool notifyFinishes)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        foreach (var summary in sessions)
        {
            var record = _attention?.Get(summary.SessionId);
            var wasRunning = record is not null && record.LastSeenRunning;
            var updated = SessionAttention.Observe(summary, record, now);
            var state = SessionAttention.Evaluate(summary, updated, _hub.PendingCountFor(summary.SessionId) > 0);
            _attention?.Put(summary.SessionId, updated);
            ApplyRowState(summary.SessionId, summary, state);

            // Only for sessions this phone actually saw running, and only when the result is still unread.
            if (notifyFinishes && record is not null && wasRunning && !summary.Running &&
                state is SessionAttentionState.Finished or SessionAttentionState.Failed)
            {
                NotifyFinishedAway(summary, state);
            }
        }

        RefreshAttentionCounters();
    }

    private void ApplyRowState(string sessionId, SessionSummary summary, SessionAttentionState state)
    {
        _allSessionsById[sessionId] = summary;
        foreach (var row in Sessions)
        {
            if (string.Equals(row.SessionId, sessionId, StringComparison.Ordinal))
            {
                row.Update(summary, state);
                break;
            }
        }
    }

    /// <summary>Re-evaluates every row (pending interactions changed, or a session was just read).</summary>
    private void RefreshAttentionStates()
    {
        foreach (var row in Sessions)
        {
            var state = SessionAttention.Evaluate(
                row.Summary,
                _attention?.Get(row.SessionId),
                _hub.PendingCountFor(row.SessionId) > 0);
            row.Update(row.Summary, state);
        }

        RefreshAttentionCounters();
    }

    private void RefreshAttentionCounters()
    {
        foreach (var group in WorkspaceGroups)
        {
            group.RefreshCounters();
        }

        Raise(
            nameof(SessionsSummary),
            nameof(UnreadCount),
            nameof(HasUnreadEntry),
            nameof(UnreadEntryText));

        if (_isUnreadOnly)
        {
            RebuildVisibleSessions();
        }
    }

    /// <summary>
    /// Marks everything the session currently holds as read. <paramref name="serverWatermark"/> is a
    /// server timestamp (a <c>turn/end</c> time), never phone time: the watermark must stay comparable with
    /// the host's <c>updatedAt</c>.
    /// </summary>
    private void MarkSessionRead(string? sessionId, long serverWatermark = 0)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            return;
        }

        var summary = _allSessionsById.TryGetValue(sessionId!, out var known)
            ? known
            : FindSessionItem(sessionId!)?.Summary;
        var updated = SessionAttention.MarkRead(summary, _attention?.Get(sessionId), serverWatermark);
        _attention?.Put(sessionId!, updated);

        if (summary is not null)
        {
            var state = SessionAttention.Evaluate(summary, updated, _hub.PendingCountFor(sessionId) > 0);
            ApplyRowState(summary.SessionId, summary, state);
        }

        RefreshAttentionCounters();
        _attention?.Save();
    }

    private void NotifyFinishedAway(SessionSummary summary, SessionAttentionState state)
    {
        var visible = Page == AppPage.Chat &&
                      string.Equals(CurrentSession?.SessionId, summary.SessionId, StringComparison.Ordinal);
        if (visible)
        {
            return;
        }

        var title = string.IsNullOrWhiteSpace(summary.Title) ? "本轮已结束" : summary.Title!;
        var body = state == SessionAttentionState.Failed
            ? "本轮以错误结束，点按查看。"
            : "本轮已完成，点按查看结果。";
        PlatformIntegration.NotifyTurnFinished(title, body, summary.SessionId, sessionVisible: false);
    }

    /// <summary>A turn ended in the session on screen: that is read, and a failure is remembered for the
    /// list's next refresh.</summary>
    private void OnSessionTurnEnded(object? sender, SessionTurnEndedEventArgs e)
    {
        if (sender is not SessionViewModel session)
        {
            return;
        }

        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        _attention?.Put(
            session.SessionId,
            SessionAttention.NoteTurnEnd(_attention?.Get(session.SessionId), e.ServerTime, e.ReasonKind, now));

        MarkSessionRead(session.SessionId, e.ServerTime);
    }

    /// <summary>
    /// Persists the chat page's reading position. The page reports it whenever a scroll settles, so the value
    /// is already current when the user leaves (no dependence on teardown ordering). Writes are debounced:
    /// a long scroll only ever persists the position it stopped at.
    /// </summary>
    private void OnSessionReadingAnchorObserved(object? sender, ReadingAnchor anchor)
    {
        if (sender is not SessionViewModel session || _attention is null || _disposed)
        {
            return;
        }

        // Only the session on screen owns the position; a late report from a closing chat is still valid
        // (it is that session's own record), so no CurrentSession check.
        _attention.Get(session.SessionId)?.SetAnchor(anchor);

        if (_anchorSaveTimer is null)
        {
            _anchorSaveTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
            _anchorSaveTimer.Tick += (_, _) =>
            {
                _anchorSaveTimer!.Stop();
                _attention?.Save();
            };
        }

        _anchorSaveTimer.Stop();
        _anchorSaveTimer.Start();
    }

    private void OnAppForegroundChanged(bool foreground)
    {
        if (_disposed)
        {
            return;
        }

        // Background → foreground starts the list poll again; background stops it, so a paused app does no
        // network work. (Desktop heads never raise this: they are always treated as visible.)
        UpdateListPolling();

        if (!foreground)
        {
            // The chat page subscribes to the same event and reports its last position there; posting the
            // flush runs after that report, so a backgrounded app does not lose the reading position.
            Dispatcher.UIThread.Post(() => _attention?.Save(), DispatcherPriority.Background);
            return;
        }

        if (!IsConnected || _client is null)
        {
            return;
        }

        // Coming back to the app is exactly when "what finished while I was away" matters; refresh in the
        // background so the list is current by the time the user looks at it.
        Dispatcher.UIThread.Post(() => _ = RefreshSessionsInBackgroundAsync());
    }

    /// <summary>
    /// Keeps the list page current while it is on screen. Only there, only while connected, and only in the
    /// foreground: the transcript already streams for the open chat, and a poll per second would be pure
    /// traffic (one compact list is ~7 KB gzipped over the gateway).
    /// </summary>
    private void UpdateListPolling()
    {
        var wanted = IsConnected && Page == AppPage.Sessions && !_disposed && PlatformIntegration.IsAppVisible;
        if (wanted == (_listPollTimer is not null))
        {
            return;
        }

        if (wanted)
        {
            _listPollTimer = new DispatcherTimer { Interval = ListPollInterval };
            _listPollTimer.Tick += OnListPollTick;
            _listPollTimer.Start();
            return;
        }

        _listPollTimer?.Stop();
        if (_listPollTimer is not null)
        {
            _listPollTimer.Tick -= OnListPollTick;
            _listPollTimer = null;
        }
    }

    private void OnListPollTick(object? sender, EventArgs e)
    {
        if (_disposed || !IsConnected || IsListingSessions || Page != AppPage.Sessions)
        {
            return;
        }

        // Quiet: no spinner, and ApplySessionData merges in place when the row set is unchanged, so the
        // list keeps its scroll offset and the picker its selection.
        _ = RefreshSessionsQuietAsync();
    }

    private async Task RefreshSessionsQuietAsync()
    {
        try
        {
            await LoadSessionsAsync(quiet: true).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[Main] quiet refresh failed: {ex.Message}");
        }
    }

    /// <summary>
    /// Identity of the list's *shape* (which rows exist, in which workspace, which are archived). When it is
    /// unchanged a refresh can update rows in place; when it changes (new/deleted/archived session) the
    /// grouped list has to be rebuilt.
    /// </summary>
    private static string BuildShapeSignature(IReadOnlyList<SessionSummary> sessions, DshWorkspaceState? state)
    {
        var builder = new System.Text.StringBuilder(sessions.Count * 24);
        foreach (var session in sessions)
        {
            builder.Append(session.SessionId).Append('|');
        }

        builder.Append('#');
        if (state is not null)
        {
            foreach (var workspace in state.Workspaces)
            {
                builder.Append(workspace.WorkspaceId).Append(':')
                    .Append(workspace.Title).Append(':')
                    .Append(workspace.Path).Append(':');
                foreach (var sessionId in workspace.SessionIds)
                {
                    builder.Append(sessionId).Append(',');
                }

                builder.Append(';');
            }

            foreach (var archivedId in state.ArchivedSessionIds)
            {
                builder.Append(archivedId).Append(',');
            }
        }

        return builder.ToString();
    }

    private SessionListViewModel CreateSessionItem(SessionSummary summary, bool isArchived)
        => new(
            summary,
            OpenSessionCommand,
            archiveCommand: ArchiveSessionCommand,
            unarchiveCommand: UnarchiveSessionCommand,
            isArchived: isArchived);

    /// <summary>Rebuilds the archived bucket for the selected workspace after a picker change / refresh.</summary>
    private void RefreshSelectedWorkspace()
    {
        SelectedWorkspaceArchivedSessions.Clear();
        if (_archivedWorkspaceGroup is not null)
        {
            foreach (var session in _archivedWorkspaceGroup.Sessions)
            {
                if (WorkspaceMatchesSelection(session.SessionId))
                {
                    SelectedWorkspaceArchivedSessions.Add(session);
                }
            }
        }

        if (SelectedWorkspaceArchivedSessions.Count == 0)
        {
            IsArchivedExpanded = false;
        }

        // The picker changed (or the list was rebuilt): re-project the rendered rows, including the
        // unread-only filter and its counts.
        RebuildVisibleSessions();

        Raise(
            nameof(SelectedWorkspaceName),
            nameof(SelectedWorkspacePath),
            nameof(HasSelectedWorkspacePath),
            nameof(SessionTargets),
            nameof(SelectedSessionTarget),
            nameof(HasWorktreeTargets),
            nameof(CanCreateWorktree),
            nameof(HasSelectedWorkspaceArchived),
            nameof(ArchivedHeaderText),
            nameof(SessionsSummary),
            nameof(UnreadCount),
            nameof(HasUnreadEntry),
            nameof(UnreadEntryText),
            nameof(HasSessions));
    }

    private bool WorkspaceMatchesSelection(string sessionId)
        => string.Equals(
            _workspaceIdBySessionId.GetValueOrDefault(sessionId),
            _selectedWorkspaceId,
            StringComparison.Ordinal);

    // ---- Worktree navigation (read-only; creation lives in CreateSessionInGroupAsync) ----------------

    /// <summary>Re-applies the cached worktree facts to freshly rebuilt groups (and the cwd fallback).</summary>
    private void ApplyCachedWorktrees()
    {
        foreach (var group in WorkspaceGroups)
        {
            if (group.WorkspaceId is { } workspaceId && _worktreeCache.TryGetValue(workspaceId, out var navigation))
            {
                group.ApplyWorktrees(navigation);
            }
            else
            {
                // No data (plugin absent / not Git / read failed): still label rows whose cwd is not the
                // workspace directory, so "this is not the main checkout" survives without the plugin.
                group.ApplyWorktrees(null);
            }
        }
    }

    /// <summary>
    /// Reads one Workspace's worktree navigation. Failures are deliberately swallowed: the feature is
    /// optional, and a missing plugin must cost only the label, never the list or the session open path.
    /// </summary>
    private async Task RefreshWorktreesAsync(WorkspaceGroupViewModel group, bool force = false)
    {
        if (_disposed || group.WorkspaceId is not { } workspaceId || group.IsUngrouped || group.IsArchived)
        {
            return;
        }

        if (_client is not IWorktreeClient client)
        {
            _worktreeSupport = WorktreeSupport.Unavailable;
            group.ApplyWorktrees(null);
            return;
        }

        if (_worktreeSupport == WorktreeSupport.Unavailable)
        {
            group.ApplyWorktrees(null);
            return;
        }

        var now = Environment.TickCount64;
        if (!force &&
            _worktreeCache.TryGetValue(workspaceId, out var cached) &&
            _worktreeCacheAt.TryGetValue(workspaceId, out var fetchedAt) &&
            now - fetchedAt < WorktreeCacheTtl.TotalMilliseconds)
        {
            group.ApplyWorktrees(cached);
            UpdateCurrentSessionLocation();
            Raise(nameof(CanCreateWorktree));
            return;
        }

        var generation = NextWorktreeGeneration(workspaceId);
        using var timeout = new CancellationTokenSource(WorktreeRequestTimeout);
        try
        {
            var navigation = await client.GetWorkspaceWorktreesAsync(workspaceId, timeout.Token).ConfigureAwait(true);
            if (_disposed || generation != CurrentWorktreeGeneration(workspaceId))
            {
                return;
            }

            _worktreeSupport = WorktreeSupport.Available;
            _worktreeCreationBlocked.Remove(workspaceId);
            _worktreeCache[workspaceId] = navigation;
            _worktreeCacheAt[workspaceId] = Environment.TickCount64;
            group.ApplyWorktrees(navigation);
            UpdateCurrentSessionLocation();
            Raise(nameof(CanCreateWorktree));
            if (ReferenceEquals(group, SelectedWorkspaceGroup))
            {
                Raise(nameof(SessionTargets), nameof(SelectedSessionTarget), nameof(HasWorktreeTargets), nameof(CanCreateWorktree));
            }
        }
        catch (OperationCanceledException)
        {
            // The 4 s budget elapsed: keep the previous labels and try again on the next selection/refresh.
        }
        catch (DshRemoteException ex) when (IsWorktreeNamespaceMissing(ex.Code))
        {
            // Old host / plugin not installed: stop asking for this connection, keep the cwd fallback.
            _worktreeSupport = WorktreeSupport.Unavailable;
            _worktreeCache[workspaceId] = null;
            _worktreeCacheAt[workspaceId] = Environment.TickCount64;
            group.ApplyWorktrees(null);
            Raise(nameof(CanCreateWorktree));
        }
        catch (DshRemoteException ex) when (IsWorktreeDomainCode(ex.Code))
        {
            // Plugin is there but this Workspace cannot have worktrees (not a Git repo, missing root, ...).
            var empty = DshWorkspaceWorktrees.Empty(workspaceId);
            _worktreeSupport = WorktreeSupport.Available;
            _worktreeCreationBlocked.Add(workspaceId);
            _worktreeCache[workspaceId] = empty;
            _worktreeCacheAt[workspaceId] = Environment.TickCount64;
            group.ApplyWorktrees(empty);
            Raise(nameof(CanCreateWorktree));
            System.Diagnostics.Debug.WriteLine($"[Worktrees] {workspaceId}: {ex.Code} {ex.Message}");
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[Worktrees] read failed: {ex.Message}");
        }
    }

    private int NextWorktreeGeneration(string workspaceId)
    {
        var next = _worktreeGeneration.TryGetValue(workspaceId, out var current) ? current + 1 : 1;
        _worktreeGeneration[workspaceId] = next;
        return next;
    }

    private int CurrentWorktreeGeneration(string workspaceId) =>
        _worktreeGeneration.TryGetValue(workspaceId, out var current) ? current : 0;

    /// <summary>An endpoint/namespace 404 means "feature absent", not "connection lost".</summary>
    private static bool IsWorktreeNamespaceMissing(string code)
    {
        if (string.Equals(code, DshRemoteException.Codes.EndpointUnavailable, StringComparison.Ordinal))
        {
            return true;
        }

        var normalized = code.ToLowerInvariant();
        return normalized.Contains("endpoint", StringComparison.Ordinal) &&
               (normalized.Contains("not-found", StringComparison.Ordinal) ||
                normalized.Contains("unknown", StringComparison.Ordinal) ||
                normalized.Contains("unavailable", StringComparison.Ordinal));
    }

    /// <summary>Stable domain codes from the plugin's contract (the namespace itself answered).</summary>
    private static bool IsWorktreeDomainCode(string code) =>
        code.StartsWith("WORKTREE_", StringComparison.Ordinal) ||
        code.StartsWith("WORKSPACE_", StringComparison.Ordinal) ||
        code.StartsWith("GIT_", StringComparison.Ordinal) ||
        code.StartsWith("SIDECAR_", StringComparison.Ordinal);

    /// <summary>Keeps the open chat's header in step with a later worktree read.</summary>
    private void UpdateCurrentSessionLocation()
    {
        var session = CurrentSession;
        if (session is null)
        {
            return;
        }

        var group = FindGroupForSession(session.SessionId);
        var worktree = group?.FindWorktree(session.SessionId, session.Summary.Cwd);
        session.SetLocation(group?.Path, worktree?.WorktreeId, worktree?.DisplayBranch, worktree?.Path);
    }

    private WorkspaceGroupViewModel? FindGroupForSession(string sessionId)
    {
        if (!_workspaceIdBySessionId.TryGetValue(sessionId, out var workspaceId) ||
            string.IsNullOrWhiteSpace(workspaceId))
        {
            return null;
        }

        return WorkspaceGroups.FirstOrDefault(group =>
            string.Equals(group.WorkspaceId, workspaceId, StringComparison.Ordinal));
    }

    private void ResetWorktreeState()
    {
        _worktreeCache.Clear();
        _worktreeCacheAt.Clear();
        _worktreeGeneration.Clear();
        _worktreeRequestIds.Clear();
        _worktreeCreationBlocked.Clear();
        _worktreeSupport = WorktreeSupport.Unknown;
        IsCreateWorktreeOpen = false;
        CreateWorktreeBranches.Clear();
        SelectedCreateWorktreeBranch = null;
        CreateWorktreeError = string.Empty;
    }

    // ---- New Worktree dialog -------------------------------------------------------------------------

    private async Task OpenCreateWorktreeAsync()
    {
        if (_client is not IWorktreeClient || SelectedWorkspaceGroup is not { WorkspaceId: { } } group ||
            group.IsUngrouped || !CanCreateWorktree)
        {
            return;
        }

        CreateWorktreeError = string.Empty;
        NewWorktreeBranchName = "dsh/" + Guid.NewGuid().ToString("N")[..8];
        IsCreateWorktreeOpen = true;
        await LoadWorktreeBranchesAsync(fetchRemote: false).ConfigureAwait(true);
    }

    private void CloseCreateWorktree()
    {
        IsCreateWorktreeOpen = false;
        CreateWorktreeError = string.Empty;
    }

    /// <summary>Reads base branches for the dialog; <paramref name="fetchRemote"/> contacts the desktop's remotes.</summary>
    private async Task LoadWorktreeBranchesAsync(bool fetchRemote)
    {
        if (_client is not IWorktreeClient client ||
            SelectedWorkspaceGroup is not { WorkspaceId: { } workspaceId })
        {
            return;
        }

        IsLoadingWorktreeBranches = true;
        CreateWorktreeError = string.Empty;
        var timeout = fetchRemote ? TimeSpan.FromSeconds(30) : TimeSpan.FromSeconds(10);
        using var cts = new CancellationTokenSource(timeout);
        try
        {
            var previous = SelectedCreateWorktreeBranch;
            var rows = await client.ListWorktreeBranchesAsync(workspaceId, fetchRemote, cts.Token)
                .ConfigureAwait(true);
            CreateWorktreeBranches.Clear();
            foreach (var branch in rows
                         .OrderBy(branch => branch.IsRemote)
                         .ThenByDescending(branch => branch.IsCurrent)
                         .ThenBy(branch => branch.DisplayName, StringComparer.OrdinalIgnoreCase))
            {
                CreateWorktreeBranches.Add(branch);
            }

            SelectedCreateWorktreeBranch =
                CreateWorktreeBranches.FirstOrDefault(branch => SameBranch(branch, previous))
                ?? CreateWorktreeBranches.FirstOrDefault(branch => branch.IsCurrent)
                ?? CreateWorktreeBranches.FirstOrDefault(branch => !branch.IsRemote)
                ?? CreateWorktreeBranches.FirstOrDefault();
        }
        catch (OperationCanceledException)
        {
            CreateWorktreeError = fetchRemote ? "获取远端分支超时，请稍后重试。" : "读取分支超时，请稍后重试。";
        }
        catch (DshRemoteException ex)
        {
            CreateWorktreeError = DescribeWorktreeFailure(ex.Code, ex.Message);
        }
        catch (Exception ex)
        {
            CreateWorktreeError = "读取分支失败: " + ex.Message;
        }
        finally
        {
            IsLoadingWorktreeBranches = false;
        }
    }

    private async Task CreateWorktreeAndSessionAsync()
    {
        if (_client is not IWorktreeClient client ||
            SelectedWorkspaceGroup is not { WorkspaceId: { } workspaceId } group ||
            SelectedCreateWorktreeBranch is not { } baseBranch)
        {
            return;
        }

        var newBranch = NewWorktreeBranchName.Trim();
        if (!IsValidNewBranchName(newBranch))
        {
            CreateWorktreeError = "分支名不合法：不能包含空格或 ~ ^ : ? * [ \\ ，也不能以 / 或 . 结尾。";
            return;
        }

        if (CreateWorktreeBranches.Any(branch =>
                !branch.IsRemote && string.Equals(branch.Name, newBranch, StringComparison.Ordinal)))
        {
            CreateWorktreeError = "同名本地分支已存在，请换一个名称。";
            return;
        }

        IsCreatingWorktree = true;
        CreateWorktreeError = string.Empty;
        DshWorktree created;
        try
        {
            created = await client.CreateWorktreeAsync(
                    workspaceId,
                    string.IsNullOrWhiteSpace(baseBranch.Ref) ? baseBranch.Name : baseBranch.Ref!,
                    newBranch)
                .ConfigureAwait(true);
        }
        catch (DshRemoteException ex)
        {
            CreateWorktreeError = DescribeWorktreeFailure(ex.Code, ex.Message);
            return;
        }
        catch (Exception ex)
        {
            CreateWorktreeError = "创建工作树失败: " + ex.Message;
            return;
        }
        finally
        {
            IsCreatingWorktree = false;
        }

        IsCreateWorktreeOpen = false;
        _worktreeCreationBlocked.Remove(workspaceId);
        await RefreshWorktreesAsync(group, force: true).ConfigureAwait(true);
        if (group.SessionTargets.FirstOrDefault(target =>
                string.Equals(target.WorktreeId, created.WorktreeId, StringComparison.Ordinal)) is { } createdTarget)
        {
            group.SelectedTarget = createdTarget;
        }

        Raise(nameof(SessionTargets), nameof(SelectedSessionTarget), nameof(HasWorktreeTargets), nameof(CanCreateWorktree));
        ShowToast($"已创建工作树 {created.DisplayBranch}");
        await CreateWorktreeSessionAndOpenAsync(group, created.WorktreeId).ConfigureAwait(true);
    }

    /// <summary>Creates the first Session of a Worktree and opens it (shared by both creation paths).</summary>
    private async Task CreateWorktreeSessionAndOpenAsync(WorkspaceGroupViewModel group, string worktreeId)
    {
        var sessionId = await CreateWorktreeSessionAsync(group, worktreeId).ConfigureAwait(true);
        if (sessionId.Length == 0)
        {
            return;
        }

        // Refresh before rebuilding the list: the new binding must be in the cache so the freshly built
        // group already labels the row we are about to open.
        await RefreshWorktreesAsync(group, force: true).ConfigureAwait(true);
        await LoadSessionsAsync().ConfigureAwait(true);
        var item = Sessions.FirstOrDefault(session =>
            string.Equals(session.SessionId, sessionId, StringComparison.Ordinal));
        if (item is not null)
        {
            await OpenSessionAsync(item).ConfigureAwait(true);
        }
    }

    private static bool SameBranch(DshBranch branch, DshBranch? previous)
    {
        if (previous is null)
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(branch.Ref) || !string.IsNullOrWhiteSpace(previous.Ref))
        {
            return string.Equals(branch.Ref, previous.Ref, StringComparison.Ordinal);
        }

        return branch.IsRemote == previous.IsRemote &&
               string.Equals(branch.Name, previous.Name, StringComparison.Ordinal);
    }

    /// <summary>Conservative subset of git-check-ref-format used before the host sees a branch name.</summary>
    private static bool IsValidNewBranchName(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        var name = value.Trim();
        if (name is "." or ".." ||
            name.StartsWith('/') || name.StartsWith('-') || name.EndsWith('/') || name.EndsWith('.') ||
            name.EndsWith(".lock", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("..", StringComparison.Ordinal) ||
            name.Contains("//", StringComparison.Ordinal) ||
            name.Contains("@{", StringComparison.Ordinal))
        {
            return false;
        }

        foreach (var ch in name)
        {
            if (ch <= ' ' || ch is '~' or '^' or ':' or '?' or '*' or '[' or '\\' or '\u007f')
            {
                return false;
            }
        }

        return true;
    }


    public bool HasWorkspaceGroups => WorkspaceGroups.Count > 0;

    public int ArchivedSessionCount => _archivedSessionIds.Count;

    // ---- Workspace group actions ---------------------------------------------------------------

    private async Task CreateSessionInGroupAsync(WorkspaceGroupViewModel group)
    {
        if (_client is not IWorkspaceClient workspaceClient)
        {
            ErrorMessage = "当前客户端不支持新建会话。";
            return;
        }

        var target = group.SelectedTarget ?? group.SessionTargets.FirstOrDefault();
        ErrorMessage = string.Empty;
        try
        {
            // A workspace's "new session" is a single slot per checkout: tapping again must return to the
            // still-unused blank session (and its draft) of *that target*. Reusing the main checkout's blank
            // session for a worktree (or vice versa) would silently move the draft to another directory.
            var existingBlank = group.Sessions
                .Where(session => session.IsBlank &&
                                  !_sessionsWithSentPrompt.Contains(session.SessionId) &&
                                  SessionMatchesTarget(session, group, target))
                .OrderByDescending(session => session.Summary.UpdatedAt)
                .FirstOrDefault();
            if (existingBlank is not null)
            {
                await OpenSessionAsync(existingBlank).ConfigureAwait(true);
                return;
            }

            if (target is { WorktreeId: { } worktreeId })
            {
                await CreateWorktreeSessionAndOpenAsync(group, worktreeId).ConfigureAwait(true);
                return;
            }

            var sessionId = await workspaceClient.CreateSessionAsync(group.WorkspaceId).ConfigureAwait(true);
            ShowToast("已创建新会话");
            await LoadSessionsAsync().ConfigureAwait(true);

            var item = Sessions.FirstOrDefault(session =>
                string.Equals(session.SessionId, sessionId, StringComparison.Ordinal));
            if (item is not null)
            {
                await OpenSessionAsync(item).ConfigureAwait(true);
            }
        }
        catch (Exception ex)
        {
            ErrorMessage = "新建会话失败: " + Describe(ex);
        }
    }

    /// <summary>
    /// Creates a Session inside one managed Worktree through the plugin's own transaction. The request id
    /// is the plugin's idempotency key for one user action, so a transport retry reuses it instead of
    /// producing a second session; a refused creation drops it so the next tap starts cleanly.
    /// </summary>
    private async Task<string> CreateWorktreeSessionAsync(WorkspaceGroupViewModel group, string worktreeId)
    {
        if (_client is not IWorktreeClient worktreeClient)
        {
            ErrorMessage = "当前客户端不支持在工作树中新建会话。";
            return string.Empty;
        }

        var workspaceId = group.WorkspaceId!;
        var key = workspaceId + "|" + worktreeId;
        if (!_worktreeRequestIds.TryGetValue(key, out var requestId))
        {
            requestId = Guid.NewGuid().ToString("D");
            _worktreeRequestIds[key] = requestId;
        }

        DshWorktreeSessionCreation result;
        try
        {
            result = await worktreeClient
                .CreateWorktreeSessionAsync(workspaceId, worktreeId, requestId)
                .ConfigureAwait(true);
        }
        catch (DshRemoteException ex) when (ex.IsTransportFailure)
        {
            // Keep the request id: the same action is being retried after the connection returns.
            throw;
        }
        catch (DshRemoteException ex) when (IsWorktreeDomainCode(ex.Code))
        {
            // The plugin answered with a known domain refusal (Forge off, conflict, missing worktree...).
            // Translate it once here so the banner explains what to do on the desktop.
            _worktreeRequestIds.Remove(key);
            throw new DshRemoteException(
                ex.Code,
                DescribeWorktreeFailure(ex.Code, ex.Message),
                ex.Details,
                ex);
        }
        catch
        {
            _worktreeRequestIds.Remove(key);
            throw;
        }

        if (!result.RetryCreation)
        {
            _worktreeRequestIds.Remove(key);
        }

        if (!string.IsNullOrWhiteSpace(result.SessionId))
        {
            if (result.Bound)
            {
                ShowToast("已在工作树中创建会话");
            }
            else
            {
                // Partial success is a value, not a failure: the session exists, only the directory entry
                // (or the binding) failed. Opening it is still better than hiding it behind an error toast.
                ShowToast("会话已创建，但未进入工作树");
                ErrorMessage = DescribeWorktreePartial(result, worktreeId);
            }

            return result.SessionId!;
        }

        var code = string.IsNullOrWhiteSpace(result.CauseCode) ? "WORKTREE_SESSION_FAILED" : result.CauseCode!;
        throw new DshRemoteException(code, DescribeWorktreeFailure(code, result.Error));
    }

    /// <summary>True when this blank row belongs to the checkout the user picked for the next Session.</summary>
    private static bool SessionMatchesTarget(
        SessionListViewModel session,
        WorkspaceGroupViewModel group,
        SessionTargetViewModel? target)
    {
        if (target is { WorktreeId: { } worktreeId })
        {
            return string.Equals(session.WorktreeId, worktreeId, StringComparison.Ordinal) ||
                   WorkspacePath.Same(session.Summary.Cwd, target.Path);
        }

        if (session.IsInWorktree)
        {
            return false;
        }

        // Main checkout: same directory as the Workspace. A differing cwd is a worktree/subdirectory and
        // must not be reused for a main-checkout session.
        return !session.IsOutsidePrimary &&
               (string.IsNullOrWhiteSpace(group.Path) ||
                string.IsNullOrWhiteSpace(session.Summary.Cwd) ||
                WorkspacePath.Same(session.Summary.Cwd, group.Path));
    }

    private static string DescribeWorktreeFailure(string code, string? serverMessage) => code switch
    {
        "WORKTREE_FORGE_UNAVAILABLE" =>
            "Forge 未启用：请在桌面端「插件 → 实验性插件 → Change requests & worktrees」启用后重试。",
        "WORKTREE_SESSION_BUSY" => "已有一个工作树会话正在创建，请稍后重试。",
        "WORKTREE_STATE_CONFLICT" => "工作树状态已变化，请刷新后重试。",
        "WORKTREE_MUTATION_BUSY" => "工作树正在被其他操作修改，请稍后重试。",
        "WORKTREE_NOT_FOUND" => "工作树不存在或已被移除，请刷新列表。",
        "WORKTREE_BRANCH_CONFLICT" => "分支已存在或已被其他工作树检出，请换一个分支名或基线。",
        "WORKTREE_REQUIRES_INITIAL_COMMIT" => "仓库还没有提交，无法创建工作树。请先在桌面端提交。",
        "WORKTREE_RECOVERY_REQUIRED" => "工作树状态需要桌面端修复，请打开插件的错误与修复页。",
        "WORKTREE_IMPORT_INVALID" => "该目录不是可导入的工作树。",
        "WORKSPACE_NOT_GIT_REPOSITORY" => "该工作区不是 Git 仓库，无法创建工作树。",
        "WORKSPACE_ROOT_MISSING" => "工作区目录不存在，无法创建工作树。",
        "GIT_NOT_INSTALLED" => "桌面端未安装 Git，无法创建工作树。",
        _ => string.IsNullOrWhiteSpace(serverMessage) ? "工作树操作失败。" : serverMessage!
    };

    private static string DescribeWorktreePartial(DshWorktreeSessionCreation result, string worktreeId)
    {
        var reason = string.IsNullOrWhiteSpace(result.Error)
            ? (string.IsNullOrWhiteSpace(result.CauseCode) ? "未知原因" : result.CauseCode)
            : result.Error;
        return $"会话已创建，但未能进入工作树 {worktreeId}（{reason}）。" +
               (result.RetryCreation ? "可再点一次「新建会话」重试。" : "请回到桌面端检查该工作树。");
    }

    private async Task ArchiveSessionAsync(SessionListViewModel item)
    {
        if (_client is not IWorkspaceClient workspaceClient)
        {
            ErrorMessage = "当前客户端不支持归档。";
            return;
        }

        ErrorMessage = string.Empty;
        try
        {
            try
            {
                await workspaceClient.ArchiveSessionAsync(item.SessionId, stopActivity: item.Running).ConfigureAwait(true);
            }
            catch (DshRemoteException ex) when (IsSessionActiveFailure(ex) && !item.Running)
            {
                // Host asks to stop the run first: retry once with stopActivity.
                await workspaceClient.ArchiveSessionAsync(item.SessionId, stopActivity: true).ConfigureAwait(true);
            }

            if (string.Equals(CurrentSession?.SessionId, item.SessionId, StringComparison.Ordinal))
            {
                await CloseCurrentSessionAsync().ConfigureAwait(true);
                Page = AppPage.Sessions;
            }

            ShowToast("已归档");
            await LoadSessionsAsync().ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            ErrorMessage = "归档失败: " + Describe(ex) +
                           (IsSessionActiveFailure(ex) ? "（可先停止会话再归档）" : string.Empty);
        }
    }

    private async Task UnarchiveSessionAsync(SessionListViewModel item)
    {
        if (_client is not IWorkspaceClient workspaceClient)
        {
            ErrorMessage = "当前客户端不支持归档。";
            return;
        }

        ErrorMessage = string.Empty;
        try
        {
            await workspaceClient.UnarchiveSessionAsync(item.SessionId).ConfigureAwait(true);
            ShowToast("已恢复");
            await LoadSessionsAsync().ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            ErrorMessage = "恢复失败: " + Describe(ex);
        }
    }

    private static bool IsSessionActiveFailure(Exception ex)
        => ex is DshRemoteException remote &&
           (remote.Code.Contains("session-active", StringComparison.OrdinalIgnoreCase) ||
            remote.Message.Contains("session-active", StringComparison.OrdinalIgnoreCase) ||
            remote.Message.Contains("active", StringComparison.OrdinalIgnoreCase));

    private void ShowToast(string message)
    {
        ToastText = message;
        var version = ++_toastVersion;
        _ = Task.Delay(TimeSpan.FromSeconds(10)).ContinueWith(_ => Dispatcher.UIThread.Post(() =>
        {
            if (version == _toastVersion)
            {
                ToastText = string.Empty;
            }
        }), TaskScheduler.Default);
    }

    private async Task RefreshSessionsAsync()
    {
        if (_client is null)
        {
            return;
        }

        ErrorMessage = string.Empty;
        await LoadSessionsAsync().ConfigureAwait(true);
    }

    private async Task OpenSessionAsync(SessionListViewModel item)
    {
        if (_client is null || _disposed || _openingSession || _returningToConnect)
        {
            return;
        }

        // Opening a session used to be reachable from two paths at once (list selection + row command).
        // Two SessionViewModels for one session meant two follow consumers, and only one of them could own
        // the subscription — the other retried forever. Serialize the setup; the actual load deliberately
        // runs outside the gate so a slow load cannot swallow the next user tap.
        _openingSession = true;
        SessionViewModel? session = null;
        try
        {
            ErrorMessage = string.Empty;
            DiagnosticsLog.Trace($"open session id={item.Summary.SessionId} running={item.Summary.Running}");

            // Switching directly from one chat to another must release the previous follow subscription.
            if (CurrentSession is not null)
            {
                await CloseCurrentSessionAsync().ConfigureAwait(true);
            }

            // A forced return-to-connect may have won the race while the previous session was closing.
            if (_client is null || _disposed || _returningToConnect)
            {
                return;
            }

            // Decide the landing before MarkSessionRead below: that call moves the watermark, and after it
            // this session is no longer "unread" (docs/session-landing.md).
            var attention = _attention?.Get(item.SessionId);
            var landing = ReadingLanding.Decide(
                SessionAttention.Evaluate(item.Summary, attention, _hub.PendingCountFor(item.SessionId) > 0),
                item.Summary.Running,
                attention?.GetAnchor() ?? ReadingAnchor.None);

            session = new SessionViewModel(
                _client, item.Summary, BackToListCommand, _hub, Settings, _cacheStore, _drafts, landing);
            session.FollowAbandoned += OnSessionFollowAbandoned;
            session.PromptSent += OnSessionPromptSent;
            session.TurnEnded += OnSessionTurnEnded;
            session.ReadingAnchorObserved += OnSessionReadingAnchorObserved;
            CurrentSession = session;
            _hub.ActiveSessionId = item.SessionId;

            // Every entry point — list row, cross-workspace unread view, notification tap, pending
            // inbox — commits the session's workspace here, exactly like picking it in the picker. The
            // switch happens only once the session exists, so a refused open leaves the list where it
            // was. No back stack and no return affordance: coming back lands in the session's own
            // workspace, and the previous one is one picker tap away.
            SelectWorkspaceForSession(item.SessionId);

            // The chat header must say which checkout this conversation actually edits; the list row is
            // already labelled, but the user may never look back after opening.
            var group = FindGroupForSession(item.SessionId);
            var worktree = group?.FindWorktree(item.SessionId, item.Summary.Cwd);
            session.SetLocation(group?.Path, worktree?.WorktreeId, worktree?.DisplayBranch, worktree?.Path);

            // Acting on a row ends the "what did I miss" view: leaving its cross-workspace filter on
            // would hide the switch and return the user to a list that belongs to no workspace.
            if (_isUnreadOnly)
            {
                IsUnreadOnly = false;
            }

            Page = AppPage.Chat;

            // Opening a session is reading it: clear its marker before the transcript even lands, so the
            // list is already correct when the user comes back.
            MarkSessionRead(item.SessionId);
        }
        finally
        {
            _openingSession = false;
        }

        if (session is null)
        {
            return;
        }

        await session.LoadAsync().ConfigureAwait(true);

        // The transcript (and its newest `updatedAt`) is known now; move the watermark to what was read so
        // a later turn is the only thing that can make the row unread again.
        MarkSessionRead(item.SessionId);
    }

    private Task BackToListAsync()
    {
        var session = CurrentSession;
        CurrentSession = null;
        _hub.ActiveSessionId = null;
        Page = AppPage.Sessions;

        // The page switch above is the user-visible part and must never wait on network I/O. Tear the old
        // chat down and refresh the list in the background: awaiting either one here kept the shared
        // AsyncRelayCommand "running", which left the ‹ back button disabled (looks like a dead button) for
        // as long as a degraded transport kept ListSessionsAsync pending.
        if (session is not null)
        {
            _ = CloseSessionInBackgroundAsync(session);
        }

        _ = RefreshSessionsInBackgroundAsync();
        return Task.CompletedTask;
    }

    private async Task CloseSessionInBackgroundAsync(SessionViewModel session)
    {
        session.FollowAbandoned -= OnSessionFollowAbandoned;
        session.PromptSent -= OnSessionPromptSent;
        session.TurnEnded -= OnSessionTurnEnded;
        session.ReadingAnchorObserved -= OnSessionReadingAnchorObserved;
        try
        {
            await session.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[Main] session dispose failed: {ex.Message}");
        }
    }

    private async Task RefreshSessionsInBackgroundAsync()
    {
        try
        {
            await LoadSessionsAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[Main] session refresh failed: {ex.Message}");
        }
    }

    private void OnSessionPromptSent(object? sender, EventArgs e)
    {
        if (sender is SessionViewModel session)
        {
            _sessionsWithSentPrompt.Add(session.SessionId);
        }
    }

    /// <summary>
    /// A chat gave up on its live subscription (retry budget exhausted) or the user tapped 重新连接.
    /// Drop the dead client and show the connection page so the user has a clear way back in.
    /// </summary>
    private void OnSessionFollowAbandoned(object? sender, EventArgs e)
    {
        if (sender is not SessionViewModel session)
        {
            return;
        }

        Dispatcher.UIThread.Post(() =>
        {
            // The user may have switched chats (or left the chat) before this posted callback ran; a
            // stale notification must never tear down a healthy session.
            if (_disposed || !ReferenceEquals(CurrentSession, session))
            {
                return;
            }

            _ = ReturnToConnectAsync(session);
        });
    }

    private async Task ReturnToConnectAsync(SessionViewModel? session)
    {
        if (_disposed || _returningToConnect)
        {
            return;
        }

        if (session is not null && !ReferenceEquals(CurrentSession, session))
        {
            return;
        }

        _returningToConnect = true;
        try
        {
            // Leave the dead chat immediately: teardown/dispose can take a bounded moment and must never
            // look like an unresponsive app.
            Page = AppPage.Connect;
            StatusText = "未连接";
            StatusDetail = string.Empty;
            ErrorMessage = "实时连接已断开，已返回连接页面。请确认桌面 relay 在线后点「连接」，或重新扫码配对。";

            if (session is not null)
            {
                session.FollowAbandoned -= OnSessionFollowAbandoned;
            }

            if (session is not null && ReferenceEquals(CurrentSession, session))
            {
                await CloseCurrentSessionAsync().ConfigureAwait(true);
            }
            else if (session is not null)
            {
                await CloseSessionInBackgroundAsync(session).ConfigureAwait(true);
            }

            if (CurrentSession is not null)
            {
                await CloseCurrentSessionAsync().ConfigureAwait(true);
            }

            await DisposeClientAsync(keepStatus: false).ConfigureAwait(true);
            ResetToConnectPage();
            ErrorMessage = "实时连接已断开，已返回连接页面。请确认桌面 relay 在线后点「连接」，或重新扫码配对。";
        }
        finally
        {
            _returningToConnect = false;
        }
    }

    private void ResetToConnectPage()
    {
        Sessions.Clear();
        WorkspaceGroups.Clear();
        WorkspaceChoices.Clear();
        SelectedWorkspaceGroup = null;
        SelectedWorkspaceArchivedSessions.Clear();
        _pendingOpenSessionId = null;
        _hiddenSubagentSessionIds.Clear();
        _archivedSessionIds.Clear();
        _sessionsWithSentPrompt.Clear();
        _allSessionsById.Clear();
        _workspaceTitleBySessionId.Clear();
        ResetWorktreeState();
        _hub.UpdateSessionCatalog(
            new Dictionary<string, SessionSummary>(StringComparer.Ordinal),
            new Dictionary<string, string?>(StringComparer.Ordinal));
        _ = Profiles.MarkDisconnectedAsync();
        Raise(nameof(HasSessions));
        // The picker was already null on a cold start, so its setter would not rebuild: do it explicitly
        // after the direct Sessions.Clear() above.
        RebuildVisibleSessions();
        IsConnected = false;
        IsConnecting = false;
        IsReconnecting = false;
        Page = AppPage.Connect;
        StatusText = "未连接";
        StatusDetail = string.Empty;
        PlatformIntegration.SetConnectionActive(false);
    }

    private async Task DisconnectAsync()
    {
        ErrorMessage = string.Empty;
        await CloseCurrentSessionAsync().ConfigureAwait(true);
        await DisposeClientAsync(keepStatus: false).ConfigureAwait(true);
        ResetToConnectPage();
    }

    private async Task LoadPairingFromFileAsync()
    {
        await Task.Yield();
        if (AppHost.TryLoadPairingFromFile(out var pairing, out var sourcePath, out var error) && pairing is not null)
        {
            Settings.ApplyPairing(pairing);
            ErrorMessage = string.Empty;
            Settings.Status = $"已从 {Path.GetFileName(sourcePath ?? "pairing.json")} 载入: {pairing.Host}:{pairing.Port}" +
                              (string.IsNullOrWhiteSpace(pairing.SpkiSha256) ? " (无指纹)" : " (含 TLS 指纹)");
            RefreshPairingPreview();
        }
        else
        {
            ErrorMessage = error ?? "读取配对文件失败。";
        }
    }

    private void ForgetPairing()
    {
        Settings.Clear();
        ErrorMessage = string.Empty;
        RefreshPairingPreview();
        _ = PlatformIntegration.ClearPairingAsync();
    }

    // ---- Client lifecycle ---------------------------------------------------------------------------

    private void OnClientStateChanged(object? sender, DshConnectionState state)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (_disposed || sender != _client)
            {
                return;
            }

            switch (state)
            {
                case DshConnectionState.Connected:
                    IsConnected = true;
                    IsConnecting = false;
                    IsReconnecting = false;
                    StatusText = "已连接";
                    break;
                case DshConnectionState.Connecting:
                    IsConnecting = true;
                    StatusText = "正在连接…";
                    break;
                case DshConnectionState.Reconnecting:
                    IsConnecting = false;
                    IsReconnecting = true;
                    StatusText = "连接断开，正在重连…";
                    StatusDetail = string.Empty;
                    break;
                case DshConnectionState.Failed:
                    IsConnected = false;
                    IsConnecting = false;
                    IsReconnecting = false;
                    StatusText = "连接失败";
                    ErrorMessage = "连接已失败: 请确认桌面 relay 仍在运行、手机与桌面在同一网络，或重新配对。";
                    PlatformIntegration.SetConnectionActive(false);
                    break;
                case DshConnectionState.Disconnected:
                    IsConnected = false;
                    IsConnecting = false;
                    IsReconnecting = false;
                    StatusText = "连接已断开";
                    PlatformIntegration.SetConnectionActive(false);
                    break;
            }
        });
    }

    private async Task DisposeClientAsync(bool keepStatus)
    {
        var client = _client;
        _client = null;
        Settings.DetachAclClient();
        Settings.AutoApprove.Detach();
        _hub.ActiveSessionId = null;
        _hub.Detach();
        if (client is null)
        {
            return;
        }

        client.StateChanged -= OnClientStateChanged;
        try
        {
            await client.DisconnectAsync().ConfigureAwait(true);
        }
        catch
        {
            // ignored
        }

        try
        {
            await client.DisposeAsync().ConfigureAwait(true);
        }
        catch
        {
            // ignored
        }

        if (!keepStatus)
        {
            IsConnected = false;
        }
    }

    private async Task CloseCurrentSessionAsync()
    {
        var session = CurrentSession;
        CurrentSession = null;
        if (session is not null)
        {
            session.FollowAbandoned -= OnSessionFollowAbandoned;
            session.PromptSent -= OnSessionPromptSent;
            await session.DisposeAsync().ConfigureAwait(true);
        }

        // The view-model flushed its own draft on dispose; this covers the shell-owned store too so a
        // process death right after leaving a chat still keeps the text.
        _drafts.Flush();
    }

    private void OnSettingsChanged()
    {
        Raise(nameof(CanConnect));
        RefreshPairingPreview();
    }

    private void RefreshPairingPreview()
    {
        if (Settings.TryBuildPairing(out var pairing, out _) && pairing is not null)
        {
            PairingPreviewText = $"将连接 {pairing.Host}:{pairing.Port}" +
                                 (string.IsNullOrWhiteSpace(pairing.SpkiSha256) ? " (未固定 TLS 指纹)" : " (TLS 指纹已固定)");
        }
        else
        {
            PairingPreviewText = string.Empty;
        }
    }

    private static string Describe(Exception ex) => ex switch
    {
        TimeoutException => "请求超时。",
        DshRemoteException remote when remote.Code is DshRemoteException.Codes.Unauthorized or DshRemoteException.Codes.Forbidden
            => "配对 token 失效或桌面拒绝连接，请重新配对。",
        DshRemoteException remote => remote.Message,
        HttpRequestException http when IsAuthFailure(http.Message) => "配对 token 失效或已轮换，请重新配对。",
        HttpRequestException http => "无法连接中继（" + http.Message + "）。请确认手机与桌面在同一局域网、relay 已启动。",
        _ => IsAuthFailure(ex.Message) ? "配对 token 失效或已轮换，请重新配对。" : ex.Message
    };

    private static bool IsAuthFailure(string? message)
        => !string.IsNullOrEmpty(message) &&
           (message.Contains("401", StringComparison.Ordinal) ||
            message.Contains("403", StringComparison.Ordinal) ||
            message.Contains("Unauthorized", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("Forbidden", StringComparison.OrdinalIgnoreCase));

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        PlatformServices.AppForegroundChanged -= OnAppForegroundChanged;
        if (_anchorSaveTimer is not null)
        {
            _anchorSaveTimer.Stop();
            _anchorSaveTimer = null;
        }
        if (_listPollTimer is not null)
        {
            _listPollTimer.Stop();
            _listPollTimer.Tick -= OnListPollTick;
            _listPollTimer = null;
        }
        await CloseCurrentSessionAsync().ConfigureAwait(false);
        _drafts.Flush();
        _attention?.Save();
        await DisposeClientAsync(keepStatus: true).ConfigureAwait(false);
        await _hub.DisposeAsync().ConfigureAwait(false);
    }
}
