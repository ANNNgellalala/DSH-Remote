using System.Collections.Specialized;
using Arc.Avalonia.Actions.Controls;
using Arc.Avalonia.Controls;
using Arc.Avalonia.Internal;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Platform;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using DshRemote.App.Controls;
using DshRemote.App.Platform;
using DshRemote.App.Services;
using DshRemote.App.ViewModels;
using DshRemote.Core;

namespace DshRemote.App.Views;

public partial class ChatView : UserControl
{
    private SessionViewModel? _session;
    private TopLevel? _topLevel;
    private IInputPane? _inputPane;
    private DispatcherTimer? _imeCoalesceTimer;
    private double _pendingImeHeight;
    private double _imeHeight;
    private double _olderAnchorOffset;
    private double _olderAnchorExtent;
    private bool _olderLoadInProgress;
    private bool _suppressAutoScroll;
    private bool _suppressAutoExpandFocus;
    private bool _followTail = true;
    private bool _autoScrollPosted;
    private double _lastTrackedExtent = -1;

    // ---- Landing: where the transcript opens (docs/session-landing.md) ---------------------------
    private LandingPlan _landing;
    private DispatcherTimer? _landingTimer;
    private DispatcherTimer? _landingWatchdog;
    private DispatcherTimer? _anchorCaptureTimer;
    private Control? _landingContainer;
    private int _landingIndex = -1;
    private double _landingAnchorOffset;
    private double _landingLastExtent = -1;
    private DateTime _landingDeadline;
    private int _landingStablePasses;
    private int _landingRetries;
    private bool _landingActive;
    private bool _landingReadAhead;
    private bool _landingStarted;
    private readonly Dictionary<object, int> _timelineIndex = new();

    // ---- Copy (message row / selected text) ----------------------------------------------------
    private SelectableTextBlock? _selectedBlock;
    private string _selectedText = string.Empty;
    private DispatcherTimer? _copyToastTimer;

    // ---- Long screenshot state -----------------------------------------------------------------
    private bool _longShotBusy;
    private CancellationTokenSource? _longShotCancellation;
    private LongShotCaptureResult? _longShotResult;
    private IReadOnlyList<PlatformSavedImage> _longShotSaved = Array.Empty<PlatformSavedImage>();

    public ChatView()
    {
        InitializeComponent();
        DataContextChanged += (_, _) => Attach();
        // Avalonia's SelectableTextBlock only copies via the keyboard: on a phone a selection has no copy
        // affordance at all. Watch releases in the transcript and surface the selection bar for the block
        // that owns the selection (Markdown blocks, reasoning, tool arguments/results all use it).
        MessagesScroll.AddHandler(
            InputElement.PointerReleasedEvent,
            OnTranscriptPointerReleased,
            RoutingStrategies.Bubble,
            handledEventsToo: true);
        // A touch on the transcript while a landing is still settling means the reader took over: stop
        // correcting the offset instead of fighting their scroll (tunnel, so a child handling it cannot hide it).
        MessagesScroll.AddHandler(
            InputElement.PointerPressedEvent,
            OnTranscriptPointerPressed,
            RoutingStrategies.Tunnel,
            handledEventsToo: true);
        MessagesScroll.AddHandler(
            InputElement.PointerWheelChangedEvent,
            OnTranscriptPointerWheel,
            RoutingStrategies.Tunnel,
            handledEventsToo: true);
        // Tunnel so Enter is intercepted before TextBox inserts a newline (AcceptsReturn=true).
        // Soft keyboards (Android/iOS) are exempt: their newline key must insert a line break, not send.
        // The IME only keeps its keyboard open for that because both composer TextBoxes declare
        // TextInputOptions.Multiline (Avalonia then publishes TYPE_TEXT_FLAG_MULTI_LINE +
        // IME_FLAG_NO_ENTER_ACTION); without it the IME performs an "action" (done/send) and closes.
        PromptBox.AddHandler(KeyDownEvent, OnPromptKeyDown, RoutingStrategies.Tunnel);
        PromptBox.GotFocus += (_, _) =>
        {
            if (!_suppressAutoExpandFocus)
            {
                _session?.OpenComposerFullscreen();
            }
        };
        FullscreenPromptBox.AddHandler(KeyDownEvent, OnFullscreenKeyDown, RoutingStrategies.Tunnel);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        AttachTopLevel();

        // A DataContext can arrive before the view is in a tree (the page is built, then mounted). Landing
        // needs measurable containers, so a start that happened too early is retried here — once.
        if (!_landingStarted)
        {
            StartLanding();
        }
        else if (!_landing.IsTail && !_landingActive && _landingIndex < 0)
        {
            PostLanding();
        }
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        // Capture while the tree is still measurable: this is the last chance to record where the reader is.
        SaveReadingAnchor();
        base.OnDetachedFromVisualTree(e);
        DiagnosticsLog.Trace("chat: detach");
        MessagesScroll.LayoutUpdated -= OnMessagesLayoutUpdated;
        SyncPlatformSubscriptions(attach: false);
        _landingTimer?.Stop();
        _landingWatchdog?.Stop();
        _anchorCaptureTimer?.Stop();
        if (_session is not null)
        {
            _session.Messages.CollectionChanged -= OnTranscriptChanged;
            _session.TranscriptUpdated -= OnTranscriptUpdated;
            _session.OlderPageInserted -= OnOlderPageInserted;
            _session.FirstWindowLoaded -= OnFirstWindowLoaded;
            _session.Timeline.CollectionChanged -= OnTimelineChanged;
            _session.PropertyChanged -= OnSessionPropertyChanged;
            _session.ImagePicker = null;
            _session = null;
        }

        if (_inputPane is not null)
        {
            _inputPane.StateChanged -= OnInputPaneStateChanged;
            _inputPane = null;
        }

        if (_topLevel is not null)
        {
            _topLevel = null;
        }

        _imeCoalesceTimer?.Stop();
        _imeCoalesceTimer = null;
        _copyToastTimer?.Stop();
        _copyToastTimer = null;
        HideSelectionCopyBar();
        if (CopyToast is not null)
        {
            CopyToast.IsVisible = false;
        }
    }

    /// <summary>
    /// Platform subscriptions are attached per visual-tree lifetime, not once per construction: the same view
    /// instance can be detached and re-attached when the page changes.
    /// </summary>
    private void SyncPlatformSubscriptions(bool attach)
    {
        PlatformServices.LayoutInsetsChanged -= OnPlatformLayoutInsetsChanged;
        PlatformServices.AppForegroundChanged -= OnAppForegroundChangedForReading;
        if (!attach)
        {
            return;
        }

        PlatformServices.LayoutInsetsChanged += OnPlatformLayoutInsetsChanged;
        PlatformServices.AppForegroundChanged += OnAppForegroundChangedForReading;
    }

    private void OnAppForegroundChangedForReading(bool foreground)
    {
        // Going to the background freezes the app: record the position before Android can stop the process.
        if (!foreground)
        {
            SaveReadingAnchor();
        }
    }

    private void Attach()
    {
        if (_session is not null)
        {
            // Switching sessions inside this view: remember where the previous one was left.
            SaveReadingAnchor();
            _session.Messages.CollectionChanged -= OnTranscriptChanged;
            _session.TranscriptUpdated -= OnTranscriptUpdated;
            _session.OlderPageInserted -= OnOlderPageInserted;
            _session.FirstWindowLoaded -= OnFirstWindowLoaded;
            _session.Timeline.CollectionChanged -= OnTimelineChanged;
            _session.PropertyChanged -= OnSessionPropertyChanged;
            _session.ImagePicker = null;
        }

        _session = DataContext as SessionViewModel;
        _landingStarted = false;
        if (_session is not null)
        {
            DiagnosticsLog.Trace($"chat: attach session={_session.SessionId}");
            _session.Messages.CollectionChanged += OnTranscriptChanged;
            _session.TranscriptUpdated += OnTranscriptUpdated;
            _session.OlderPageInserted += OnOlderPageInserted;
            _session.FirstWindowLoaded += OnFirstWindowLoaded;
            _session.Timeline.CollectionChanged += OnTimelineChanged;
            _session.PropertyChanged += OnSessionPropertyChanged;
            _session.ImagePicker = PickImageAsync;
            RebuildTimelineIndex();
        }

        // Markdown bodies grow as the PuraMarkdown.UI engine returns frames; follow the tail when the user is
        // already at the bottom so a long final answer does not finish rendering below the fold.
        MessagesScroll.LayoutUpdated -= OnMessagesLayoutUpdated;
        MessagesScroll.LayoutUpdated += OnMessagesLayoutUpdated;

        // Session actions live behind the title dropdown; the long screenshot is the only entry today.
        SessionMenu.Items = new List<ArcMenuItem>
        {
            new("截取长图", () => _ = RunLongShotAsync(), "image")
        };

        StartLanding();
        HideSelectionCopyBar();
    }

    private void AttachTopLevel()
    {
        _topLevel = TopLevel.GetTopLevel(this);
        if (_topLevel?.InputPane is { } pane)
        {
            _inputPane = pane;
            pane.StateChanged += OnInputPaneStateChanged;
            RequestImeHeight(pane.OccludedRect.Height);
        }

        // The Android head also reports the keyboard height through PlatformIntegration (for heads where
        // Avalonia's IInputPane is not wired). Listen to its change notification instead of polling: a
        // timer that re-applies the bottom margin fights the platform IME animation and can lock the UI
        // thread on OEM devices.
        SyncPlatformSubscriptions(attach: true);
        RequestImeHeight(PlatformServices.ImeHeight);
    }

    private void OnInputPaneStateChanged(object? sender, InputPaneStateEventArgs e)
    {
        RequestImeHeight(e.EndRect.Height);
    }

    private void OnPlatformLayoutInsetsChanged()
    {
        RequestImeHeight(PlatformServices.ImeHeight);
    }

    /// <summary>
    /// Coalesces IME-height notifications into a single layout update. The platform pane and the head's
    /// inset callback can both fire several times per keyboard animation; applying each directly re-enters
    /// measure/arrange while the IME window is still moving.
    /// </summary>
    private void RequestImeHeight(double height)
    {
        _pendingImeHeight = Math.Max(0, height);
        if (_imeCoalesceTimer is null)
        {
            _imeCoalesceTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(80) };
            _imeCoalesceTimer.Tick += (_, _) => FlushImeHeight();
        }

        _imeCoalesceTimer.Stop();
        _imeCoalesceTimer.Start();
    }

    private void FlushImeHeight()
    {
        _imeCoalesceTimer?.Stop();
        var height = _pendingImeHeight;
        if (Math.Abs(height - _imeHeight) < 1)
        {
            return;
        }

        var previousHeight = _imeHeight;
        _imeHeight = height;
        if (ChatRoot is not null)
        {
            ChatRoot.Margin = new Thickness(0, 0, 0, _imeHeight);
        }

        if (previousHeight <= 0 && _imeHeight > 0)
        {
            DiagnosticsLog.Trace($"chat: ime shown height={_imeHeight:F0}");
        }
        else if (previousHeight > 0 && _imeHeight <= 0)
        {
            DiagnosticsLog.Trace("chat: ime hidden");
        }
    }

    /// <summary>Opens the cascading model/reasoning-effort picker; disabled while a turn runs.</summary>
    private void OnModelChipPressed(object? sender, PointerPressedEventArgs e)
    {
        if (DataContext is not SessionViewModel session)
        {
            return;
        }

        e.Handled = true;
        if (session.CanOpenModelPicker)
        {
            DiagnosticsLog.Trace("chat: model chip pressed");
            session.OpenModelPickerCommand.Execute(null);
        }
    }

    /// <summary>Closes the in-page model picker when the dimmed backdrop is tapped.</summary>
    private void OnModelPickerBackdropPressed(object? sender, PointerPressedEventArgs e)
    {
        e.Handled = true;
        if (DataContext is SessionViewModel session)
        {
            session.CloseModelPickerCommand.Execute(null);
        }
    }

    private void OnImageViewerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (DataContext is SessionViewModel session)
        {
            session.CloseImageCommand.Execute(null);
            e.Handled = true;
        }
    }

    // ---- Copy: one action per message row, plus selected-text copy -------------------------------

    /// <summary>
    /// Shows the selection bar when a pointer release leaves a non-empty selection in a transcript text
    /// block. Avalonia's <see cref="SelectableTextBlock"/> has no built-in context menu and the phone has no
    /// copy shortcut, so without this a selection could never reach the clipboard.
    /// </summary>
    private void OnTranscriptPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        // Right-click is the desktop context-menu gesture; it must not hijack a selection.
        if (e.InitialPressMouseButton == MouseButton.Right)
        {
            return;
        }

        var block = FindSelectableTextBlock(e.Source as Visual);
        var text = block?.SelectedText;
        if (string.IsNullOrEmpty(text))
        {
            HideSelectionCopyBar();
            return;
        }

        _selectedBlock = block;
        _selectedText = text;
        SelectionCopyText.Text = "已选择 " + text.Length + " 字";
        SelectionCopyBar.IsVisible = true;
    }

    private static SelectableTextBlock? FindSelectableTextBlock(Visual? source)
    {
        for (var visual = source; visual is not null; visual = visual.GetVisualParent())
        {
            if (visual is SelectableTextBlock block)
            {
                return block;
            }
        }

        return null;
    }

    /// <summary>Copies the whole row (message body, tool result/arguments, or compaction summary).</summary>
    private async void OnCopyMessageClick(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.DataContext is not ChatMessageViewModel message)
        {
            return;
        }

        var text = message.CopyText;
        if (string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        var copied = await CopyTextAsync(text).ConfigureAwait(true);
        ShowCopyToast(copied ? "已复制" : "复制失败：剪贴板不可用");
    }

    private async void OnCopySelectionClick(object? sender, RoutedEventArgs e)
    {
        // Capture the text before the button takes focus: losing focus clears the block's selection.
        var text = _selectedText;
        if (string.IsNullOrEmpty(text))
        {
            HideSelectionCopyBar();
            return;
        }

        var copied = await CopyTextAsync(text).ConfigureAwait(true);
        ClearSelection();
        HideSelectionCopyBar();
        ShowCopyToast(copied ? "已复制 " + text.Length + " 字" : "复制失败：剪贴板不可用");
    }

    private void OnDismissSelectionClick(object? sender, RoutedEventArgs e)
    {
        ClearSelection();
        HideSelectionCopyBar();
    }

    private async Task<bool> CopyTextAsync(string text)
    {
        var clipboard = (_topLevel ?? TopLevel.GetTopLevel(this))?.Clipboard;
        if (clipboard is null)
        {
            DiagnosticsLog.Trace("copy: no clipboard");
            return false;
        }

        try
        {
            await clipboard.SetTextAsync(text).ConfigureAwait(true);
            DiagnosticsLog.Trace($"copy: {text.Length} chars");
            return true;
        }
        catch (Exception ex)
        {
            DiagnosticsLog.Trace("copy: failed " + ex.Message);
            return false;
        }
    }

    private void ClearSelection()
    {
        try
        {
            _selectedBlock?.ClearSelection();
        }
        catch
        {
            // The row may already be recycled/detached; there is nothing left to clear.
        }

        _selectedBlock = null;
        _selectedText = string.Empty;
    }

    private void HideSelectionCopyBar()
    {
        if (SelectionCopyBar is not null)
        {
            SelectionCopyBar.IsVisible = false;
        }

        _selectedBlock = null;
        _selectedText = string.Empty;
    }

    private void ShowCopyToast(string message)
    {
        if (CopyToast is null || CopyToastText is null)
        {
            return;
        }

        CopyToastText.Text = message;
        CopyToast.IsVisible = true;
        _copyToastTimer ??= CreateCopyToastTimer();
        _copyToastTimer.Stop();
        _copyToastTimer.Start();
    }

    private DispatcherTimer CreateCopyToastTimer()
    {
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1.6) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            if (CopyToast is not null)
            {
                CopyToast.IsVisible = false;
            }
        };
        return timer;
    }

    /// <summary>
    /// Image picker for the composer: the platform head may register one (Android photo picker); the
    /// desktop shell falls back to Avalonia's StorageProvider file dialog.
    /// </summary>
    private async Task<DshImageAttachment?> PickImageAsync(CancellationToken cancellationToken)
    {
        try
        {
            var platformPick = await PlatformServices.PickImageAsync(cancellationToken).ConfigureAwait(true);
            if (platformPick is not null)
            {
                return platformPick;
            }
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch
        {
            // Fall through to the desktop file picker.
        }

        var topLevel = _topLevel ?? TopLevel.GetTopLevel(this);
        var storage = topLevel?.StorageProvider;
        if (storage is null || !storage.CanOpen)
        {
            return null;
        }

        var files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "选择图片",
            AllowMultiple = false,
            FileTypeFilter = new[] { FilePickerFileTypes.ImageAll }
        }).ConfigureAwait(true);

        var file = files.FirstOrDefault();
        if (file is null)
        {
            return null;
        }

        await using var source = await file.OpenReadAsync().ConfigureAwait(true);
        using var buffer = new MemoryStream();
        await source.CopyToAsync(buffer, cancellationToken).ConfigureAwait(true);
        return new DshImageAttachment(buffer.ToArray(), GuessMediaType(file.Name), file.Name);
    }

    private static string GuessMediaType(string? fileName)
    {
        var extension = Path.GetExtension(fileName ?? string.Empty).ToLowerInvariant();
        return extension switch
        {
            ".png" => "image/png",
            ".jpg" or ".jpeg" => "image/jpeg",
            ".webp" => "image/webp",
            ".gif" => "image/gif",
            _ => "image/png"
        };
    }

    private void OnTranscriptChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (!_suppressAutoScroll)
        {
            ScrollToEndSoon();
        }
    }

    // ---- Full-screen composer -------------------------------------------------------------------

    private void OnFullscreenKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            _session?.CollapseComposerFullscreen();
        }
    }

    private void OnSessionPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(SessionViewModel.IsComposerExpanded) || _session is null)
        {
            return;
        }

        var expanded = _session.IsComposerExpanded;
        Dispatcher.UIThread.Post(
            () =>
            {
                var target = expanded ? FullscreenPromptBox : PromptBox;
                try
                {
                    if (!expanded)
                    {
                        // Returning focus to the inline composer must not immediately re-open the overlay.
                        _suppressAutoExpandFocus = true;
                    }

                    target.Focus();
                    target.CaretIndex = target.Text?.Length ?? 0;
                }
                catch
                {
                    // The overlay may not be attached yet; a later focus pass retries.
                }
                finally
                {
                    Dispatcher.UIThread.Post(() => _suppressAutoExpandFocus = false, DispatcherPriority.Input);
                }
            },
            DispatcherPriority.Background);
    }

    private void OnTranscriptUpdated(object? sender, EventArgs e)
    {
        if (!_suppressAutoScroll)
        {
            ScrollToEndSoon();
        }
    }

    // ---- Lazy history paging: keep the reading position when an older page is prepended -----------

    private void OnLoadOlderClick(object? sender, RoutedEventArgs e) => BeginOlderPageLoad();

    private void OnMessagesScrollChanged(object? sender, ScrollChangedEventArgs e)
    {
        // While landing, the correction timer owns the offset; treating its own writes as user input would
        // stop the correction immediately.
        if (_landingActive)
        {
            return;
        }

        // Tail-follow bookkeeping: a user scroll changes the offset without changing the extent, while
        // markdown frames growing the transcript change the extent only. Don't let growth mark the user as
        // "scrolled away".
        if (!_suppressAutoScroll && Math.Abs(e.ExtentDelta.Y) < 0.5)
        {
            var extent = MessagesScroll.Extent.Height;
            var distanceFromEnd = extent - MessagesScroll.Viewport.Height - MessagesScroll.Offset.Y;
            _followTail = distanceFromEnd <= 96;

            // The reader moved: remember where (debounced) and offer the way back to the newest output.
            ScheduleAnchorCapture();
            UpdateJumpToLatest();
        }

        // Near the top: load the previous page automatically (the button remains the explicit path).
        if (_suppressAutoScroll || _olderLoadInProgress || MessagesScroll.Offset.Y > 80)
        {
            return;
        }

        BeginOlderPageLoad();
    }

    /// <summary>
    /// Keeps the viewport pinned to the newest content while deferred Markdown frames make the transcript grow
    /// taller (the engine renders large documents in slices, so extent changes arrive over several frames).
    /// </summary>
    private void OnMessagesLayoutUpdated(object? sender, EventArgs e)
    {
        var extent = MessagesScroll.Extent.Height;
        var previous = _lastTrackedExtent;
        _lastTrackedExtent = extent;
        if (previous < 0 || _suppressAutoScroll || _olderLoadInProgress || extent <= previous + 0.5)
        {
            return;
        }

        var distanceFromEnd = extent - MessagesScroll.Viewport.Height - MessagesScroll.Offset.Y;
        if (_followTail && distanceFromEnd > 1)
        {
            ScrollToEndSoon();
        }
        else if (!_landingActive)
        {
            UpdateJumpToLatest();
        }
    }

    private void BeginOlderPageLoad()
    {
        if (_session is null || _longShotBusy || !_session.HasOlder || _session.IsLoadingOlder || _olderLoadInProgress)
        {
            return;
        }

        _olderLoadInProgress = true;
        _suppressAutoScroll = true;
        _olderAnchorOffset = MessagesScroll.Offset.Y;
        _olderAnchorExtent = MessagesScroll.Extent.Height;
        _session.LoadOlderCommand.Execute(null);
    }

    private void OnOlderPageInserted(object? sender, int inserted)
    {
        // Restore after the layout pass that measures the prepended rows.
        Dispatcher.UIThread.Post(
            () =>
            {
                if (_landingReadAhead)
                {
                    // The page was fetched only to reach a saved anchor; the landing places the viewport.
                    _landingReadAhead = false;
                    _olderLoadInProgress = false;
                    _landingWatchdog?.Stop();
                    PostLanding();
                    return;
                }

                var delta = MessagesScroll.Extent.Height - _olderAnchorExtent;
                _olderAnchorExtent = MessagesScroll.Extent.Height;
                if (delta > 0)
                {
                    MessagesScroll.Offset = new Vector(MessagesScroll.Offset.X, _olderAnchorOffset + delta);
                }

                _olderAnchorOffset = MessagesScroll.Offset.Y;
                _olderLoadInProgress = false;
                _suppressAutoScroll = false;
                ScheduleAnchorCapture();
            },
            DispatcherPriority.Loaded);
    }

    private void ScrollToEndSoon()
    {
        _followTail = true;
        if (_autoScrollPosted)
        {
            return;
        }

        _autoScrollPosted = true;
        Dispatcher.UIThread.Post(
            () =>
            {
                _autoScrollPosted = false;
                try
                {
                    MessagesScroll.ScrollToEnd();
                }
                catch
                {
                    // The viewer may not be attached yet; the next update retries.
                }

                UpdateJumpToLatest();
            },
            DispatcherPriority.Background);
    }

    // ---- Landing: open on the answer, not at the bottom (docs/session-landing.md) ----------------

    /// <summary>
    /// Starts the open sequence. A tail landing keeps the historical behaviour (scroll to the newest
    /// content immediately); <see cref="ReadingLandingMode.NewestTurn"/> and <see cref="ReadingLandingMode.Resume"/>
    /// suppress every auto-scroll from the very first frame, so the page never flashes the bottom before
    /// jumping up to where the reader should be.
    /// </summary>
    private void StartLanding()
    {
        if (_landingStarted)
        {
            return;
        }

        _landingStarted = true;
        _landing = _session?.Landing ?? LandingPlan.Tail;
        _landingIndex = -1;
        _landingActive = false;
        _landingReadAhead = false;
        _landingRetries = 0;
        _landingContainer = null;
        _landingLastExtent = -1;
        _landingStablePasses = 0;
        // Bounds the "wait until the view is mounted" phase; the settle deadline below is separate.
        _landingDeadline = DateTime.UtcNow.AddSeconds(5);
        _landingTimer?.Stop();
        _landingWatchdog?.Stop();

        if (_landing.IsTail)
        {
            _suppressAutoScroll = false;
            ScrollToEndSoon();
            return;
        }

        _suppressAutoScroll = true;
        _followTail = false;
        if (_session is { IsHistoryLoaded: true })
        {
            PostLanding();
        }
    }

    private void OnFirstWindowLoaded(object? sender, EventArgs e)
    {
        if (_landing.IsTail)
        {
            ScrollToEndSoon();
            return;
        }

        PostLanding();
    }

    private void PostLanding() => Dispatcher.UIThread.Post(BeginLanding, DispatcherPriority.Loaded);

    private void BeginLanding()
    {
        if (_session is null || _landing.IsTail || _landingActive)
        {
            return;
        }

        if (!_session.IsHistoryLoaded)
        {
            return;
        }

        var anchor = _landing.Mode == ReadingLandingMode.NewestTurn
            ? ReadingLanding.NewestTurnAnchor(_session.Timeline)
            : _landing.Anchor;

        if (!anchor.IsUsable)
        {
            // Nothing to anchor on (empty transcript, or a window made only of unidentifiable rows).
            FallBackToTail("no anchor in window");
            return;
        }

        var index = ReadingLanding.IndexOf(_session.Timeline, anchor);
        if (index < 0)
        {
            if (TryLandingReadAhead())
            {
                return;
            }

            // Older than the loaded window and nothing left to fetch: the top of the window is the closest
            // honest position (dropping to the bottom is exactly what this feature removes).
            TraceLanding($"anchor {anchor.Kind}:{anchor.Value} not in window → window top");
            index = 0;
        }

        var container = BlockContainerAt(index);
        if (container is null)
        {
            // Not measurable yet (the view was started before it was mounted, or the containers are still
            // being built). Only a tree that *is* attached and still has no container counts as a failure.
            if (!this.IsAttachedToVisualTree())
            {
                if (DateTime.UtcNow > _landingDeadline)
                {
                    FallBackToTail("view was never mounted");
                    return;
                }

                PostLanding();
                return;
            }

            if (_landingRetries++ < 3)
            {
                PostLanding();
                return;
            }

            FallBackToTail("container never materialised");
            return;
        }

        _landingIndex = index;
        _landingAnchorOffset = anchor.Offset;
        _landingContainer = container;
        _landingActive = true;
        _landingLastExtent = -1;
        _landingStablePasses = 0;
        _landingDeadline = DateTime.UtcNow.AddSeconds(2.5);
        SetOffsetY(ContentY(container) + anchor.Offset);
        TraceLanding(
            $"land mode={_landing.Mode} anchor={anchor.Kind}:{anchor.Value} index={index} " +
            $"offset={MessagesScroll.Offset.Y:F1} extent={MessagesScroll.Extent.Height:F1}");

        if (_landingTimer is null)
        {
            _landingTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
            _landingTimer.Tick += (_, _) => PumpLanding();
        }

        _landingTimer.Start();
        PumpLanding();
    }

    /// <summary>
    /// Fetches at most one older page to reach a saved anchor that sits before the loaded window. The auto
    /// loader can only see the viewport, so without this a half-read position deep in the history would be
    /// silently clamped to the window top.
    /// </summary>
    private bool TryLandingReadAhead()
    {
        if (_session is null || _landingReadAhead || _olderLoadInProgress || !_session.HasOlder)
        {
            return false;
        }

        _landingReadAhead = true;
        _olderLoadInProgress = true;
        TraceLanding("anchor missing → one older page");
        _session.LoadOlderCommand.Execute(null);

        // The insertion event normally answers; the watchdog covers a page that never arrives (offline).
        _landingWatchdog ??= new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
        _landingWatchdog.Stop();
        _landingWatchdog.Start();
        _landingWatchdog.Tick -= OnLandingWatchdogTick;
        _landingWatchdog.Tick += OnLandingWatchdogTick;
        return true;
    }

    private void OnLandingWatchdogTick(object? sender, EventArgs e)
    {
        _landingWatchdog?.Stop();
        if (_landingActive || !_landingReadAhead)
        {
            return;
        }

        _landingReadAhead = false;
        _olderLoadInProgress = false;
        TraceLanding("read-ahead timed out → window top");
        PostLanding();
    }

    /// <summary>
    /// Re-pins the anchor while deferred Markdown frames are still growing the transcript. Blocks *above*
    /// the anchor change its y after the first placement, so a single <c>Offset</c> write is not enough.
    /// </summary>
    private void PumpLanding()
    {
        if (!_landingActive || _session is null)
        {
            _landingTimer?.Stop();
            return;
        }

        var container = _landingContainer;
        if (container is null || !container.IsAttachedToVisualTree())
        {
            container = BlockContainerAt(_landingIndex);
            _landingContainer = container;
        }

        if (container is null)
        {
            FinishLanding("container gone");
            return;
        }

        var wanted = ContentY(container) + _landingAnchorOffset;
        var moved = Math.Abs(wanted - MessagesScroll.Offset.Y) > 0.5;
        if (moved)
        {
            SetOffsetY(wanted);
        }

        var extent = MessagesScroll.Extent.Height;
        var extentStable = _landingLastExtent >= 0 && Math.Abs(extent - _landingLastExtent) < 0.5;
        _landingLastExtent = extent;
        var quiet = !moved && extentStable && MarkdownRenderQueue.IsIdle;
        _landingStablePasses = quiet ? _landingStablePasses + 1 : 0;
        if (_landingStablePasses >= 2)
        {
            FinishLanding("settled");
        }
        else if (DateTime.UtcNow > _landingDeadline)
        {
            FinishLanding("deadline");
        }
    }

    private void FinishLanding(string reason)
    {
        if (!_landingActive && _landingIndex < 0)
        {
            return;
        }

        _landingActive = false;
        _landingIndex = -1;
        _landingContainer = null;
        _landingTimer?.Stop();
        _landingWatchdog?.Stop();
        _suppressAutoScroll = false;

        // Landing never resumes tail-follow on its own: streamed output must not drag the reader away from
        // the answer they just landed on. The 「最新」 pill is the explicit way back.
        _followTail = DistanceFromEnd() <= 96;
        TraceLanding($"done: {reason} offset={MessagesScroll.Offset.Y:F1}");
        UpdateJumpToLatest();
        SaveReadingAnchor();
    }

    private void FallBackToTail(string reason)
    {
        TraceLanding("fallback to tail: " + reason);
        _landing = LandingPlan.Tail;
        _landingActive = false;
        _landingIndex = -1;
        _landingContainer = null;
        _landingTimer?.Stop();
        _landingWatchdog?.Stop();
        _suppressAutoScroll = false;
        ScrollToEndSoon();
    }

    private void ResetLandingOnUserInput()
    {
        if (_landingActive)
        {
            // The reader took over: keep the offset they are producing, drop the correction.
            FinishLanding("user scroll");
        }
    }

    private void OnTranscriptPointerPressed(object? sender, PointerPressedEventArgs e) => ResetLandingOnUserInput();

    private void OnTranscriptPointerWheel(object? sender, PointerWheelEventArgs e) => ResetLandingOnUserInput();

    private void OnJumpToLatestClick(object? sender, RoutedEventArgs e)
    {
        ScrollToEndSoon();
        UpdateJumpToLatest();
    }

    private void UpdateJumpToLatest()
    {
        if (JumpToLatestButton is null)
        {
            return;
        }

        var show = _session is not null &&
                   !_landingActive &&
                   !_longShotBusy &&
                   MessagesScroll.Viewport.Height > 0 &&
                   DistanceFromEnd() > Math.Max(160, MessagesScroll.Viewport.Height * 0.5);
        JumpToLatestButton.IsVisible = show;
    }

    private double DistanceFromEnd()
        => MessagesScroll.Extent.Height - MessagesScroll.Viewport.Height - MessagesScroll.Offset.Y;

    private void SetOffsetY(double value)
    {
        var max = Math.Max(0, MessagesScroll.Extent.Height - MessagesScroll.Viewport.Height);
        var y = Math.Clamp(value, 0, max);
        if (Math.Abs(y - MessagesScroll.Offset.Y) < 0.5)
        {
            return;
        }

        MessagesScroll.Offset = new Vector(MessagesScroll.Offset.X, y);
    }

    /// <summary>y of a block inside the scrolled content (the coordinate space of <c>ScrollViewer.Offset</c>).</summary>
    private double ContentY(Control control)
    {
        if (MessagesScroll.Content is not Visual content)
        {
            return 0;
        }

        return control.TranslatePoint(new Point(0, 0), content)?.Y ?? 0;
    }

    private Control? BlockContainerAt(int index)
    {
        if (_session is null || index < 0 || index >= _session.Timeline.Count)
        {
            return null;
        }

        if (_timelineIndex.Count != _session.Timeline.Count)
        {
            RebuildTimelineIndex();
        }

        var item = _session.Timeline[index];

        // The transcript is a plain (non-virtualizing) ItemsControl, so every row is realised. A container
        // inherits the item as DataContext, so the first (outermost) match in tree order is the row itself.
        foreach (var visual in TimelineList.GetVisualDescendants())
        {
            if (visual is Control { DataContext: { } context } control && ReferenceEquals(context, item))
            {
                return control;
            }
        }

        return null;
    }

    private void OnTimelineChanged(object? sender, NotifyCollectionChangedEventArgs e) => RebuildTimelineIndex();

    private void RebuildTimelineIndex()
    {
        _timelineIndex.Clear();
        if (_session is null)
        {
            return;
        }

        var timeline = _session.Timeline;
        for (var index = 0; index < timeline.Count; index++)
        {
            _timelineIndex[timeline[index]] = index;
        }
    }

    /// <summary>Debounced: a long drag writes the position once, when it stops.</summary>
    private void ScheduleAnchorCapture()
    {
        if (_session is null || _landingActive)
        {
            return;
        }

        if (_anchorCaptureTimer is null)
        {
            _anchorCaptureTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(600) };
            _anchorCaptureTimer.Tick += (_, _) =>
            {
                _anchorCaptureTimer!.Stop();
                SaveReadingAnchor();
            };
        }

        _anchorCaptureTimer.Stop();
        _anchorCaptureTimer.Start();
    }

    /// <summary>
    /// Reports the block at the top of the viewport as this session's reading position. Rows without a
    /// durable identity (an optimistic prompt) are skipped: the next identified block gets a negative
    /// offset instead, which restores the same pixels.
    /// </summary>
    private void SaveReadingAnchor()
    {
        _anchorCaptureTimer?.Stop();
        if (_session is null || !_session.IsHistoryLoaded || _landingActive)
        {
            return;
        }

        if (_session.Timeline.Count == 0 || MessagesScroll.Viewport.Height <= 0)
        {
            return;
        }

        if (_timelineIndex.Count != _session.Timeline.Count)
        {
            RebuildTimelineIndex();
        }

        if (_timelineIndex.Count == 0)
        {
            return;
        }

        var top = MessagesScroll.Offset.Y;
        var seen = new HashSet<int>();
        foreach (var visual in TimelineList.GetVisualDescendants())
        {
            if (visual is not Control { DataContext: { } context } control)
            {
                continue;
            }

            if (!_timelineIndex.TryGetValue(context, out var index) || !seen.Add(index))
            {
                continue;
            }

            var y = ContentY(control);
            if (y + control.Bounds.Height <= top + 1)
            {
                // Entirely above the viewport.
                continue;
            }

            if (ReadingLanding.IdentityOf(_session.Timeline[index]) is not { } identity)
            {
                continue;
            }

            _session.SetReadingAnchor(new ReadingAnchor(identity.Kind, identity.Value, top - y));
            TraceLanding($"save anchor={identity.Kind}:{identity.Value} offset={top - y:F1}");
            return;
        }
    }

    private static void TraceLanding(string message)
    {
#if DEBUG
        if (Environment.GetEnvironmentVariable("DSHREMOTE_SCROLL_TRACE") == "1")
        {
            Console.WriteLine($"[Landing] {message}");
        }
#endif
    }

    /// <summary>
    /// Waits until no Markdown view is queued and the transcript extent stopped changing between layout passes
    /// (the PuraMarkdown.UI engine's deferred frames only grow the extent). Bounded so a pathological document
    /// cannot hang a capture; the caller then captures the best settled state it has.
    /// </summary>
    private async Task WaitForTranscriptQuiescenceAsync()
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        var stablePasses = 0;
        var previousExtent = -1.0;
        while (stablePasses < 3 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(80).ConfigureAwait(true);
            await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.Background);

            var extent = MessagesScroll.Extent.Height;
            if (MarkdownRenderQueue.IsIdle && Math.Abs(extent - previousExtent) < 0.5)
            {
                stablePasses++;
            }
            else
            {
                stablePasses = 0;
            }

            previousExtent = extent;
        }

        await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.Loaded);
    }

    private void OnPromptKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || DataContext is not SessionViewModel session)
        {
            return;
        }

        // Android soft keyboards send Enter for their newline key: it must insert a line break and keep
        // the keyboard open (send with the button instead). The composer TextBoxes are declared multiline
        // for the IME (TextInputOptions.Multiline in ChatView.axaml), which is what makes the IME keep the
        // keyboard up after Enter; hardware keyboards keep the desktop rule below.
        if (OperatingSystem.IsAndroid() || OperatingSystem.IsIOS())
        {
            return;
        }

        if (e.KeyModifiers.HasFlag(KeyModifiers.Shift) || e.KeyModifiers.HasFlag(KeyModifiers.Control))
        {
            return; // Shift+Enter / Ctrl+Enter insert a newline.
        }

        e.Handled = true;
        if (session.CanSend)
        {
            session.SendCommand.Execute(null);
        }
    }

    // ---- Long screenshot ("长图") ---------------------------------------------------------------

    /// <summary>
    /// Renders the whole *loaded* transcript into one or more opaque PNGs. Public so the desktop
    /// automation probe (<c>--longshot-probe</c>) drives exactly the same production path.
    /// </summary>
    public async Task<LongShotCaptureResult> GenerateLongShotAsync(
        LongShotLimits? limits = null,
        IProgress<LongShotProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (_session is not { } session)
        {
            throw new InvalidOperationException("会话页面尚未就绪，无法生成长图。");
        }

        if (MessagesScroll.Content is not Panel content)
        {
            throw new InvalidOperationException("找不到会话内容容器，无法生成长图。");
        }

        var scale = TopLevel.GetTopLevel(this)?.RenderScaling ?? 1.0;
        var background = ChatRoot.Background;
        var hidden = HideTransientChrome(content);
        var previousScrollBarVisibility = MessagesScroll.VerticalScrollBarVisibility;
        var previousSuppressAutoScroll = _suppressAutoScroll;

        MessagesScroll.VerticalScrollBarVisibility = ScrollBarVisibility.Hidden;
        _suppressAutoScroll = true;
        try
        {
            // Hiding the scrollbar changes the viewport width: let one layout pass settle before measuring.
            await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.Loaded);

            // Markdown bodies may still be upgrading from plain text (render queue) or receiving deferred
            // engine frames; capture only once the transcript height is stable.
            await WaitForTranscriptQuiescenceAsync().ConfigureAwait(true);

            var result = await LongShotCapture.CaptureAsync(
                content,
                background,
                session.Title,
                scale,
                containsUnloadedHistory: session.HasOlder,
                visibleRowCount: session.Timeline.Count,
                limits,
                progress,
                cancellationToken).ConfigureAwait(true);

            if (!ReferenceEquals(_session, session) || TopLevel.GetTopLevel(this) is null)
            {
                throw new OperationCanceledException("会话页面已关闭，长截图已取消。");
            }

            return result;
        }
        finally
        {
            MessagesScroll.VerticalScrollBarVisibility = previousScrollBarVisibility;
            _suppressAutoScroll = previousSuppressAutoScroll;
            RestoreTransientChrome(hidden);
        }
    }

    // ---- Long screenshot ("长图") ---------------------------------------------------------------

    private async Task RunLongShotAsync()
    {
        if (_longShotBusy || _session is null)
        {
            return;
        }

        _longShotBusy = true;
        HideLongShotResult();
        _longShotCancellation?.Dispose();
        _longShotCancellation = new CancellationTokenSource();
        var cancellationToken = _longShotCancellation.Token;
        ShowLongShotProgress("正在准备长图…");

        try
        {
            var progress = new Progress<LongShotProgress>(update =>
            {
                if (LongShotProgressText is not null)
                {
                    LongShotProgressText.Text = update.Message;
                }
            });

            var result = await GenerateLongShotAsync(progress: progress, cancellationToken: cancellationToken)
                .ConfigureAwait(true);

            LongShotProgressText.Text = "正在保存到相册…";
            var platformPages = result.Pages
                .Select(page => new PlatformImagePage(page.FileName, page.PngBytes, page.PixelWidth, page.PixelHeight))
                .ToList();
            var saved = await PlatformServices.SaveImagesAsync(platformPages, cancellationToken).ConfigureAwait(true);

            _longShotResult = result;
            _longShotSaved = saved;
            ShowLongShotResult(BuildLongShotResultText(result, saved));
        }
        catch (OperationCanceledException)
        {
            ShowLongShotError("长截图已取消。");
        }
        catch (Exception ex)
        {
            ShowLongShotError("长截图失败：" + ex.Message);
        }
        finally
        {
            _longShotBusy = false;
            HideLongShotProgress();
        }
    }

    private void OnLongShotCancel(object? sender, RoutedEventArgs e)
    {
        try
        {
            _longShotCancellation?.Cancel();
            if (LongShotProgressText is not null)
            {
                LongShotProgressText.Text = "正在取消…";
            }
        }
        catch
        {
            // Cancellation is best effort; the capture loop also observes _longShotBusy/page lifetime.
        }
    }

    private void OnLongShotDismiss(object? sender, RoutedEventArgs e) => HideLongShotResult();

    private void OnLongShotView(object? sender, RoutedEventArgs e)
    {
        if (_session is null || _longShotResult is null || _longShotResult.Pages.Count == 0)
        {
            return;
        }

        var page = _longShotResult.Pages[0];
        _session.ShowImage(ChatImagePartViewModel.FromLocalBytes(page.PngBytes, "image/png"));
        HideLongShotResult();
    }

    private async void OnLongShotShare(object? sender, RoutedEventArgs e)
    {
        if (_longShotSaved.Count == 0)
        {
            return;
        }

        try
        {
            var shared = await PlatformServices.ShareImagesAsync(_longShotSaved).ConfigureAwait(true);
            if (_session is null || LongShotResultText is null)
            {
                return;
            }

            LongShotResultText.Text = shared
                ? LongShotResultText.Text + "\n已打开系统分享。"
                : LongShotResultText.Text + "\n当前平台没有系统分享入口，文件已保存在上面的位置。";
        }
        catch (Exception ex)
        {
            if (LongShotResultText is not null)
            {
                LongShotResultText.Text = LongShotResultText.Text + "\n分享失败：" + ex.Message;
            }
        }
    }

    private void ShowLongShotProgress(string message)
    {
        if (LongShotProgressText is not null)
        {
            LongShotProgressText.Text = message;
        }

        if (LongShotProgressOverlay is not null)
        {
            LongShotProgressOverlay.IsVisible = true;
        }
    }

    private void HideLongShotProgress()
    {
        if (LongShotProgressOverlay is not null)
        {
            LongShotProgressOverlay.IsVisible = false;
        }
    }

    private void ShowLongShotResult(string text)
    {
        if (LongShotResultText is not null)
        {
            LongShotResultText.Text = text;
        }

        if (LongShotResultBanner is not null)
        {
            LongShotResultBanner.IsVisible = true;
        }
    }

    private void ShowLongShotError(string message)
    {
        if (LongShotResultText is not null)
        {
            LongShotResultText.Text = message;
        }

        _longShotResult = null;
        _longShotSaved = Array.Empty<PlatformSavedImage>();
        if (LongShotResultBanner is not null)
        {
            LongShotResultBanner.IsVisible = true;
        }
    }

    private void HideLongShotResult()
    {
        if (LongShotResultBanner is not null)
        {
            LongShotResultBanner.IsVisible = false;
        }
    }

    private static string BuildLongShotResultText(
        LongShotCaptureResult result,
        IReadOnlyList<PlatformSavedImage> saved)
    {
        var text = LongShotNaming.DescribeResult(null, saved.Count, result.PixelWidth, result.TotalPixelHeight);
        text += $"（共 {result.VisibleRowCount} 条时间线）";
        if (saved.Count > 0 && !string.IsNullOrWhiteSpace(saved[0].Location))
        {
            text += saved.Count == 1
                ? "\n位置：" + saved[0].Location
                : "\n位置：" + saved[0].Location + " 等 " + saved.Count + " 张";
        }

        if (result.Downscaled)
        {
            text += "\n已按像素上限降采样（文字仍可读）。";
        }

        if (result.ExceededBudget)
        {
            text += "\n会话非常长，已分成 " + saved.Count + " 张保存。";
        }

        if (result.ContainsUnloadedHistory)
        {
            text += "\n注意：只包含当前已加载的内容；更早的历史请先点「加载更早的历史」再截。";
        }

        return text;
    }

    /// <summary>
    /// Hides transcript chrome that is not conversation content (the "load older" button and the
    /// loading spinners) while capturing, so the long image only contains messages.
    /// </summary>
    private static List<Control> HideTransientChrome(Panel content)
    {
        var hidden = new List<Control>();
        foreach (var child in content.Children)
        {
            if (child is not Control control || !control.IsVisible)
            {
                continue;
            }

            var isTransient = control is ArcButton
                || (control is StackPanel panel && panel.Children.Any(candidate => candidate is ArcSpinner));
            if (!isTransient)
            {
                continue;
            }

            control.IsVisible = false;
            hidden.Add(control);
        }

        return hidden;
    }

    private static void RestoreTransientChrome(IReadOnlyList<Control> hidden)
    {
        foreach (var control in hidden)
        {
            control.IsVisible = true;
        }
    }
}
