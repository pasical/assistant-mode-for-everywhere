using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.Loader;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.Messaging;
using Everywhere.Automation;
using Everywhere.Chat;
using Everywhere.Chat.Links;
using Everywhere.Configuration;
using Everywhere.Extensions;
using Everywhere.I18N;
using Everywhere.Interop;
using Everywhere.Messages;
using Everywhere.Mods.AssistantMode.HostIntegration;
using Everywhere.Mods.AssistantMode.I18N;
using Everywhere.ProcessIsolation.Automation;
using Everywhere.Storage;
using Everywhere.ViewModels;
using Everywhere.Views;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Everywhere.Mods.AssistantMode;

/// <summary>
/// Moves the assistant between its forms: the ask overlay, the answer window, the capsule, the overlay that adds
/// context to a conversation, and the expanded host chat window.
/// </summary>
/// <remarks>
/// <para>
/// Every summons starts a new chat on a clean capture of the screen. After the message is sent, the ask card grows
/// into the answer window at the same slot. The answer window collapses into the capsule when it loses focus, shrinks
/// into the capsule while context is added, and expands into the host chat window, whose shrink button brings it
/// back. Forms dock at the six slots of the screen's working area without the on-screen keyboard.
/// </para>
/// <para>
/// On Apple Silicon the real chat window opens and contracts through a native mask. Other transitions use
/// the screen's <see cref="TransitionStage"/>: the leaving window's snapshot morphs
/// to the arriving window's bounds while the real windows are hidden and placed, so no window is resized per frame.
/// Only one transition runs at a time.
/// </para>
/// <para>
/// All members belong to the UI thread. Host services are resolved when the host integrations are attached.
/// </para>
/// </remarks>
public sealed class AssistantController : IDisposable
{
    private static readonly TimeSpan MorphDuration = TimeSpan.FromMilliseconds(240);
    private static readonly TimeSpan ExpandDuration = TimeSpan.FromMilliseconds(280);
    private static readonly TimeSpan ShrinkDuration = TimeSpan.FromMilliseconds(340);
    private static readonly TimeSpan DockDuration = TimeSpan.FromMilliseconds(210);

    /// <summary>
    /// How long a hidden assistant window is given to leave the screen before the clean capture is taken.
    /// </summary>
    private static readonly TimeSpan HideSettleDelay = TimeSpan.FromMilliseconds(80);

    /// <summary>
    /// How often the chat is checked for the first answer output. The host raises no event for it.
    /// </summary>
    private static readonly TimeSpan AnswerPollInterval = TimeSpan.FromMilliseconds(100);

    /// <summary>
    /// How long to wait for a sent message to show up in the chat before assuming it was not accepted.
    /// </summary>
    private static readonly TimeSpan SendAcceptanceTimeout = TimeSpan.FromSeconds(1);

    /// <summary>
    /// The longest the card waits for the answer when the message carries live screen elements, which the host
    /// captures right after sending and which must not contain the assistant.
    /// </summary>
    private static readonly TimeSpan MaximumAnswerWait = TimeSpan.FromSeconds(10);

    /// <summary>
    /// The longest a transition waits for the compositor to move the pointer; a slower compositor only risks focus.
    /// </summary>
    private static readonly TimeSpan PointerTimeout = TimeSpan.FromMilliseconds(500);

    private const double DefaultChatWindowCornerRadius = 20d;

    private static double CapsuleCornerRadius => AssistantLayout.CapsuleSize.Height / 2;

    private readonly IServiceProvider _services;
    private readonly AssistantSettings _settings;
    private readonly ILogger _logger;
    private readonly CancellationToken _stopping;
    private readonly HyprlandIpc? _hyprland;
    private readonly WorkAreaMonitor _workAreas;
    private HostServices? _host;
    private ExpandedChatWindow? _expanded;
    private ChatWindowFocusLossHook? _focusLossHook;
    private SelectionIntegration? _selection;
    private AssistantForm _form;
    private AssistantPlacement _placement;
    private Screen? _screen;
    private PixelRect? _keyboard;
    private TransitionStage? _stage;
    private AskSession? _session;
    private AskOverlay? _overlay;
    private AnswerWindow? _answer;
    private CapsuleWindow? _capsule;
    private DockDrag? _drag;
    private RenderTargetBitmap? _chatWindowSnapshot;
    private RenderTargetBitmap? _pendingChatWindowSnapshot;
    private PixelRect _chatWindowBounds;
    private TaskCompletionSource? _answerRequest;
    private bool _isCapsuleFromChatWindow;
    private bool _isCapsuleFromExpandedChatWindow;
    private bool _wasChatWindowExpanded;
    private bool _wasChatBusy;
    private bool _shouldRestoreChatWindow;
    private bool _isTransitioning;
    private bool _needsLayout;
    private bool _screensChanged;
    private bool _dismissWhenReady;
    private bool _closeAnswerWhenReady;
    private bool _shrinkWhenReady;
    private TaskCompletionSource<bool>? _openingPicker;
    private PendingCapsuleAction _pendingCapsuleAction;
    private bool _isDisposed;

    /// <summary>
    /// Creates a controller for one mod activation.
    /// </summary>
    public AssistantController(IServiceProvider services, AssistantSettings settings, ILogger logger, CancellationToken stopping)
    {
        _services = services;
        _settings = settings;
        _logger = logger;
        _stopping = stopping;
        _placement = settings.Placement;
        _hyprland = HyprlandIpc.TryCreate();
        _workAreas = new WorkAreaMonitor(_hyprland, logger);
        _workAreas.Changed += HandleWorkAreaChanged;
    }

    /// <summary>
    /// Resolves the host services and attaches the integrations that extend the host chat window: the shrink button,
    /// collapsing into the capsule on focus loss, and the expanded placement. Integrations that cannot be attached
    /// are skipped and logged. Call once, on the UI thread.
    /// </summary>
    /// <returns>The attached integrations, which the caller disposes to detach them.</returns>
    public IReadOnlyList<IDisposable> AttachHost()
    {
        Dispatcher.UIThread.VerifyAccess();
        var host = ResolveHostServices(_services);
        _host = host;
        host.ChatWindow.Screens.Changed += HandleScreensChanged;
        host.Chat.PropertyChanged += HandleChatPropertyChanged;

        // Each integration is optional: a host change that breaks one disables only its feature.
        var integrations = new List<IDisposable>();
        try
        {
            _selection = new SelectionIntegration(host.Chat, _settings, () => _form is AssistantForm.Asking or
                AssistantForm.Supplementing or AssistantForm.Answering or AssistantForm.Collapsed || _openingPicker is not null,
                _services, _logger);
            integrations.Add(_selection);
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Assistant mode could not integrate the text selection toolbar.");
        }
        try
        {
            var expanded = new ExpandedChatWindow(host.ChatWindow, host.WindowHelper, host.Storage);
            expanded.Restored += HandleExpandedChatWindowRestored;
            _expanded = expanded;
            integrations.Add(expanded);
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Assistant mode could not attach to the chat window; expanding is unavailable.");
        }

        try
        {
            var exceptionHandler = _logger.ToExceptionHandler();
            integrations.Add(new ChatWindowShrinkButton(host.ChatWindow, () => ShrinkChatWindowAsync().Detach(exceptionHandler), _logger));
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Assistant mode could not add the shrink button to the chat window.");
        }

        if (ChatWindowFocusLossHook.TryInstall(
                host.ChatWindow,
                host.WindowHelper,
                _hyprland,
                bounds => App.Screens.ScreenFromBounds(bounds) is { } screen ? _workAreas.ToLayout(screen, bounds) : null,
                ShouldObserveChatWindowFocusLoss,
                HandleChatWindowHidden,
                _logger) is { } hook)
        {
            _focusLossHook = hook;
            integrations.Add(hook);
        }

        return integrations;
    }

    /// <summary>
    /// Summons the assistant with a new question, or ends the form that is currently picking from the screen.
    /// </summary>
    public void Toggle() => ToggleCore(false);

    /// <summary>
    /// Only a local shortcut may inspect the selection. Opening an assistant URL never reads it.
    /// </summary>
    public void ToggleFromShortcut() => ToggleCore(true);

    private void ToggleCore(bool fromShortcut)
    {
        Dispatcher.UIThread.VerifyAccess();
        if (_isDisposed || _stopping.IsCancellationRequested) return;

        // While the card waits for the answer to start, a second request opens the answer window right away.
        if (_answerRequest is { } answerRequest)
        {
            answerRequest.TrySetResult();
            return;
        }

        if (_isTransitioning)
        {
            if (_openingPicker is not null) _dismissWhenReady = true;
            return;
        }

        switch (_form)
        {
            case AssistantForm.Asking:
            {
                DismissAskAsync().Detach(_logger.ToExceptionHandler());
                break;
            }
            case AssistantForm.Supplementing:
            {
                // The shortcut has the same completion semantics as the Done button.
                if (_session is { IsDraftCurrent: true } picker) picker.SubmitCommand.ExecuteAsync(null).Detach(_logger.ToExceptionHandler());
                else FinishSupplementAsync().Detach(_logger.ToExceptionHandler());
                break;
            }
            default:
            {
                StartAskAsync(fromShortcut).Detach(_logger.ToExceptionHandler());
                break;
            }
        }
    }

    /// <summary>
    /// Closes every assistant window immediately, without animation, and releases draft attachments of an unsent
    /// question.
    /// </summary>
    public void Dispose()
    {
        if (_isDisposed) return;

        _isDisposed = true;
        _answerRequest?.TrySetResult();
        _workAreas.Changed -= HandleWorkAreaChanged;
        _workAreas.Dispose();
        _openingPicker?.TrySetResult(false);
        if (_host is { } host)
        {
            host.ChatWindow.Screens.Changed -= HandleScreensChanged;
            host.Chat.PropertyChanged -= HandleChatPropertyChanged;
        }
        if (_expanded is { } expanded) expanded.Restored -= HandleExpandedChatWindowRestored;
        CloseOverlay();
        _answer?.Close();
        _capsule?.Close();
        _stage?.Close();
        _drag?.Snapshot?.Dispose();
        _chatWindowSnapshot?.Dispose();
        _pendingChatWindowSnapshot?.Dispose();
        _answer = null;
        _capsule = null;
        _stage = null;
        _drag = null;
        _chatWindowSnapshot = null;
        _focusLossHook = null;
        _pendingCapsuleAction = PendingCapsuleAction.None;
    }

    #region Ask

    private async Task StartAskAsync(bool fromShortcut)
    {
        if (_host is not { } host) return;

        var started = Stopwatch.GetTimestamp();
        _isTransitioning = true;
        _openingPicker = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            var selectionTask = fromShortcut ? _selection?.ReadAsync(_stopping) : null;
            var (screen, focusedBounds) = await GetTargetScreenAsync(host.VisualService);
            var selection = selectionTask is null ? null : await selectionTask;
            if (_isDisposed || screen is null || _dismissWhenReady) return;
            var focused = Stopwatch.GetElapsedTime(started);

            // Every summons starts over: earlier forms leave at once and the chat window steps aside, so the capture
            // below shows only what the user was looking at.
            var hasHiddenWindow = HideAssistantWindows();
            _shouldRestoreChatWindow = _expanded?.IsExpanded != true && host.WindowHelper.GetEffectiveVisible(host.ChatWindow);
            if (_shouldRestoreChatWindow || _expanded?.IsExpanded == true)
            {
                WeakReferenceMessenger.Default.Send(new CloakChatWindowMessage(true));
                hasHiddenWindow = true;
            }

            if (hasHiddenWindow) await Task.Delay(HideSettleDelay, _stopping);
            if (_isDisposed) return;

            var chatContextManager = host.Chat.ChatContextManager;
            if (chatContextManager.CreateNewCommand.CanExecute(null)) chatContextManager.CreateNewCommand.Execute(null);
            // The host can reuse a root with no history even when it has unsent text or files.
            // Keep that draft intact and preserve its temporary-chat setting for the new question.
            if (chatContextManager.Current.Input.HasContent)
            {
                chatContextManager.CreateChat(chatContextManager.Current.Data.Metadata.IsTemporary);
            }

            var draft = chatContextManager.Current.Input.ActiveDraft;
            var bounds = screen.Bounds;
            var capturing = Stopwatch.GetTimestamp();
            var capture = await CaptureScreenAsync(host.VisualService, bounds);
            var captured = Stopwatch.GetElapsedTime(capturing);
            if (_isDisposed || _dismissWhenReady || !ReferenceEquals(draft, chatContextManager.Current.Input.ActiveDraft) || bounds != screen.Bounds)
            {
                capture?.Dispose();
                if (!_isDisposed && _shouldRestoreChatWindow) WeakReferenceMessenger.Default.Send(new CloakChatWindowMessage(false));
                _shouldRestoreChatWindow = false;
                return;
            }

            SetScreen(screen, _settings.Placement);
            var session = new AskSession(
                host.Chat,
                host.VisualService,
                host.BlobStorage,
                AskSessionKind.Ask,
                screen.Bounds,
                focusedBounds,
                capture,
                SubmitAskAsync,
                () => DismissAskAsync().Detach(_logger.ToExceptionHandler()),
                _logger,
                _stopping);
            AskOverlay overlay;
            try
            {
                if (selection is not null) session.SetSelection(selection);
                overlay = new AskOverlay(session, host.WindowHelper, _workAreas.GetWorkingArea(screen), _placement, _logger);
            }
            catch
            {
                session.Dispose();
                throw;
            }

            _session = session;
            _overlay = overlay;
            _form = AssistantForm.Asking;
            session.Start();
            await overlay.PresentAsync();
            _logger.LogInformation(
                "Assistant overlay presented in {TotalMs} ms, focus {FocusMs} ms, capture {CaptureMs} ms, actions {ActionCount}, local {LocalCapture}",
                (int)Stopwatch.GetElapsedTime(started).TotalMilliseconds, (int)focused.TotalMilliseconds,
                (int)captured.TotalMilliseconds, selection?.Items.Count ?? 0, capture?.IsLocal == true);
        }
        catch
        {
            CloseOverlay();
            if (_form == AssistantForm.Asking) _form = AssistantForm.None;
            if (!_isDisposed && _shouldRestoreChatWindow) WeakReferenceMessenger.Default.Send(new CloakChatWindowMessage(false));
            _shouldRestoreChatWindow = false;
            throw;
        }
        finally
        {
            EndTransition();
        }
    }

    private async Task<ScreenCapture?> CaptureScreenAsync(ChatVisualService visualService, PixelRect bounds)
    {
        try
        {
            return await ScreenCapture.CaptureAsync(visualService, bounds, _stopping);
        }
        catch (Exception exception) when (exception is not OperationCanceledException && !_stopping.IsCancellationRequested)
        {
            // A revoked recording permission or a disappearing display must not block text tools.
            _logger.LogWarning(exception, "Assistant screen capture unavailable. Continuing without an image.");
            return null;
        }
    }

    private async Task DismissAskAsync()
    {
        if (_answerRequest is { } answerRequest)
        {
            answerRequest.TrySetResult();
            return;
        }

        if (_openingPicker is not null)
        {
            _dismissWhenReady = true;
            return;
        }

        if (_overlay is not { } overlay || _form != AssistantForm.Asking || _isTransitioning) return;

        _isTransitioning = true;
        try
        {
            _session?.StopPicking();
            await overlay.PlayDismissAsync();
        }
        finally
        {
            EndTransition();
            CloseOverlay();
            _form = AssistantForm.None;
            if (!_isDisposed && _shouldRestoreChatWindow) WeakReferenceMessenger.Default.Send(new CloakChatWindowMessage(false));
            _shouldRestoreChatWindow = false;
        }
    }

    /// <summary>
    /// Sends the question and grows the card into the answer window. A message that carries live screen elements
    /// keeps only the card on screen until the answer starts, because the host captures those elements after sending.
    /// </summary>
    private async Task SubmitAskAsync(string? text)
    {
        if (_session is not { } session) return;
        if (_openingPicker is { } opening && !await opening.Task) return;
        if (_isDisposed || _isTransitioning || !ReferenceEquals(session, _session) || _overlay is not { } overlay || _host is not { } host) return;

        _isTransitioning = true;
        var answerRequest = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var answerWait = CancellationTokenSource.CreateLinkedTokenSource(_stopping);
        try
        {
            var chat = session.Chat;
            var context = chat.ChatContextManager.Current;
            var hasLiveContext = chat.ChatAttachments.Any(static attachment => attachment is VisualElementAttachment);
            var sentFrom = hasLiveContext ? await context.DispatchAsync(() => context.Data.SelectedNodes.Count) : 0;
            await overlay.EnterSendingAsync();
            if (_isDisposed || !session.IsDraftCurrent) return;

            _shouldRestoreChatWindow = false;
            if (session.SelectionRequest is { } request)
            {
                if (_selection is null || !await _selection.SendAsync(request) || _isDisposed) return;
                session.MarkSent();
            }
            else if (chat.SendMessageCommand.CanExecute(text))
            {
                chat.SendMessageCommand.Execute(text);
                session.MarkSent();
                if (hasLiveContext)
                {
                    _answerRequest = answerRequest;
                    await Task.WhenAny(WaitForAnswerAsync(context, sentFrom, answerWait.Token), answerRequest.Task);
                    _answerRequest = null;
                }
            }

            if (_isDisposed) return;

            using var snapshot = overlay.SnapshotCard();
            var answer = EnsureAnswerWindow(host);
            var target = GetAnswerBounds();
            await RunTransitionAsync(
                host,
                snapshot,
                overlay.CardBounds,
                AssistantLayout.PanelCornerRadius,
                MorphFade.Out,
                CloseOverlay,
                target,
                AssistantLayout.PanelCornerRadius,
                MorphDuration,
                shouldKeepFocus: true,
                async () =>
                {
                    answer.PlaceAt(target);
                    _form = AssistantForm.Answering;
                    await answer.PresentAsync(shouldFocusInput: false);
                    return answer;
                });
        }
        finally
        {
            await answerWait.CancelAsync();
            _answerRequest = null;
            EndTransition();
            if (_overlay is not null)
            {
                CloseOverlay();
                _form = AssistantForm.None;
                if (!_isDisposed && _shouldRestoreChatWindow) WeakReferenceMessenger.Default.Send(new CloakChatWindowMessage(false));
                _shouldRestoreChatWindow = false;
            }
        }
    }

    #endregion

    #region Answer window and capsule

    private AnswerWindow EnsureAnswerWindow(HostServices host)
    {
        if (_answer is { } existing) return existing;

        var answer = new AnswerWindow(host.Chat, host.WindowHelper, host.LinkInteraction, _hyprland);
        answer.ExpandRequested += (_, _) => ExpandAsync().Detach(_logger.ToExceptionHandler());
        answer.SupplementRequested += (_, _) => StartSupplementAsync().Detach(_logger.ToExceptionHandler());
        answer.HistoryRequested += (_, _) =>
        {
            host.Chat.PersistentState.IsChatWindowHistoryOpened = true;
            ExpandAsync().Detach(_logger.ToExceptionHandler());
        };
        answer.CloseRequested += (_, _) => CloseAnswerWindow();
        answer.CollapseRequested += (_, _) =>
        {
            if (_settings.CollapseOnFocusLoss) CollapseAnswerAsync().Detach(_logger.ToExceptionHandler());
            else CloseAnswerWindow();
        };
        answer.KeyboardChanged += (_, keyboard) =>
        {
            _keyboard = keyboard;
            RelayoutCurrentForm();
        };
        answer.DragGesture.Started += (_, pointer) => BeginDockDrag(answer, answer.PanelBounds, AssistantLayout.PanelCornerRadius, pointer);
        answer.DragGesture.Moved += (_, pointer) => TrackDockDrag(answer, pointer);
        answer.DragGesture.Completed += (_, pointer) => CompleteDockDrag(answer, pointer);
        _answer = answer;
        return answer;
    }

    private CapsuleWindow EnsureCapsuleWindow(HostServices host)
    {
        if (_capsule is { } existing) return existing;

        var capsule = new CapsuleWindow(host.WindowHelper);
        capsule.View.AddContextClicked += (_, _) => StartSupplementAsync(fromCapsule: true).Detach(_logger.ToExceptionHandler());
        capsule.RestoreRequested += (_, _) => RestoreFromCapsuleAsync().Detach(_logger.ToExceptionHandler());
        capsule.CloseRequested += (_, _) => CloseCapsule();
        capsule.DragGesture.Started += (_, pointer) => BeginDockDrag(capsule, capsule.PanelBounds, CapsuleCornerRadius, pointer);
        capsule.DragGesture.Moved += (_, pointer) => TrackDockDrag(capsule, pointer);
        capsule.DragGesture.Completed += (_, pointer) => CompleteDockDrag(capsule, pointer);
        _capsule = capsule;
        return capsule;
    }

    private void CloseAnswerWindow()
    {
        if (_answer is not { IsVisible: true } answer) return;
        if (_isTransitioning)
        {
            if (_form == AssistantForm.Answering) _closeAnswerWhenReady = true;
            return;
        }

        answer.HidePopups();
        answer.Hide();
        _form = AssistantForm.None;
    }

    private void CloseCapsule()
    {
        if (_capsule is not { } capsule) return;
        if (_isTransitioning)
        {
            if (_form == AssistantForm.Collapsed) _pendingCapsuleAction = PendingCapsuleAction.Close;
            return;
        }

        _pendingCapsuleAction = PendingCapsuleAction.None;
        capsule.Hide();
        _form = AssistantForm.None;
        _chatWindowSnapshot?.Dispose();
        _chatWindowSnapshot = null;
    }

    private async Task CollapseAnswerAsync()
    {
        if (_answer is not { IsVisible: true } answer || _host is not { } host || _isTransitioning) return;

        _isTransitioning = true;
        try
        {
            answer.HidePopups();
            using var snapshot = answer.Snapshot();
            var capsule = EnsureCapsuleWindow(host);
            var target = GetCapsuleBounds();
            _isCapsuleFromChatWindow = false;
            capsule.View.HasUnread = false;
            UpdateCapsuleStatus();
            await RunTransitionAsync(
                host,
                snapshot,
                answer.PanelBounds,
                AssistantLayout.PanelCornerRadius,
                MorphFade.Out,
                answer.Hide,
                target,
                CapsuleCornerRadius,
                MorphDuration,
                shouldKeepFocus: false,
                () => PresentCapsuleAsync(capsule, target));
        }
        finally
        {
            EndTransition();
            FlushPendingCapsuleAction();
        }
    }

    private async Task<Window?> PresentCapsuleAsync(CapsuleWindow capsule, PixelRect bounds)
    {
        capsule.PlaceAt(bounds);
        _form = AssistantForm.Collapsed;
        await capsule.PresentAsync();
        return capsule;
    }

    /// <summary>
    /// Restores the window the capsule came from: the answer window, or the host chat window at its last bounds or,
    /// when it had been expanded, expanded again.
    /// </summary>
    private async Task RestoreFromCapsuleAsync()
    {
        if (_capsule is not { IsVisible: true } capsule || _host is not { } host) return;
        if (_isTransitioning)
        {
            if (_form == AssistantForm.Collapsed) _pendingCapsuleAction = PendingCapsuleAction.Restore;
            return;
        }

        _pendingCapsuleAction = PendingCapsuleAction.None;
        _isTransitioning = true;
        try
        {
            capsule.View.HasUnread = false;
            if (!_isCapsuleFromChatWindow)
            {
                var answer = EnsureAnswerWindow(host);
                var target = GetAnswerBounds();
                using var snapshot = answer.Snapshot();
                await RunTransitionAsync(
                    host,
                    snapshot,
                    capsule.PanelBounds,
                    CapsuleCornerRadius,
                    MorphFade.In,
                    capsule.Hide,
                    target,
                    AssistantLayout.PanelCornerRadius,
                    MorphDuration,
                    shouldKeepFocus: true,
                    async () =>
                    {
                        answer.PlaceAt(target);
                        _form = AssistantForm.Answering;
                        await answer.PresentAsync(shouldFocusInput: false);
                        return answer;
                    });
                return;
            }

            var isExpanded = _isCapsuleFromExpandedChatWindow && _expanded is not null;
            var bounds = isExpanded ? GetExpandedBounds() : _chatWindowBounds;
            var snapshotOfChat = _chatWindowSnapshot;
            _chatWindowSnapshot = null;
            using (snapshotOfChat)
            {
                await RunTransitionAsync(
                    host,
                    snapshotOfChat,
                    capsule.PanelBounds,
                    CapsuleCornerRadius,
                    MorphFade.In,
                    capsule.Hide,
                    bounds,
                    GetChatWindowCornerRadius(host),
                    ExpandDuration,
                    shouldKeepFocus: true,
                    async () =>
                    {
                        if (isExpanded && _expanded is { } expanded && _screen is { } screen)
                        {
                            expanded.Expand(bounds, screen.Scaling);
                            _form = AssistantForm.Expanded;
                        }
                        else
                        {
                            WeakReferenceMessenger.Default.Send(new CloakChatWindowMessage(false));
                            _form = AssistantForm.None;
                        }

                        await OverlayWindows.WaitForPlacementAsync(host.ChatWindow, bounds);
                        return host.ChatWindow;
                    });
                _focusLossHook?.ForgetFocusLoss();
            }
        }
        finally
        {
            EndTransition();
        }
    }

    private void UpdateCapsuleStatus()
    {
        if (_capsule is not { } capsule || _host is not { } host) return;

        var view = capsule.View;
        view.IsThinking = host.Chat.IsBusy;
        view.StatusKey = null;
    }

    private void HandleChatPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_host is not { } host) return;

        switch (e.PropertyName)
        {
            case nameof(ChatWindowViewModel.IsBusy):
            {
                // An answer that completes while the assistant waits in the capsule is marked as unread.
                if (_wasChatBusy && !host.Chat.IsBusy && _form == AssistantForm.Collapsed && _capsule is { } capsule)
                {
                    capsule.View.HasUnread = true;
                }

                _wasChatBusy = host.Chat.IsBusy;
                UpdateCapsuleStatus();
                break;
            }
        }
    }

    #endregion

    #region Supplement

    /// <summary>
    /// Shrinks the answer window into the capsule and covers the screen with the picking overlay, whose own capsule
    /// takes over at the same slot.
    /// </summary>
    /// <remarks>
    /// The capture for cut-outs is taken while the stage still shows the capsule, so the shrink stays continuous; the
    /// capsule is small and sits where the overlay's capsule covers it.
    /// </remarks>
    private async Task StartSupplementAsync(bool fromCapsule = false)
    {
        if (_host is not { } host || _screen is not { } screen || _isDisposed) return;
        if (_isTransitioning)
        {
            if (fromCapsule && _form == AssistantForm.Collapsed) _pendingCapsuleAction = PendingCapsuleAction.AddContext;
            return;
        }

        var origin = fromCapsule ? _capsule : null;
        if (fromCapsule ? origin is not { IsVisible: true } : _answer is not { IsVisible: true }) return;
        var answer = EnsureAnswerWindow(host);

        _isTransitioning = true;
        _openingPicker = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            var draft = host.Chat.ChatContextManager.Current.Input.ActiveDraft;
            var bounds = screen.Bounds;
            answer.HidePopups();
            using var snapshot = origin is null ? answer.Snapshot() : OverlayWindows.Snapshot(origin.View);
            var stage = EnsureStage(host, screen);
            var capsuleBounds = ToDesktop(AssistantLayout.Dock(GetLocalArea(), AssistantLayout.PickerSize, _placement));
            var source = origin?.PanelBounds ?? answer.PanelBounds;
            await stage.BeginAsync(snapshot, source, fromCapsule ? CapsuleCornerRadius : AssistantLayout.PanelCornerRadius, MorphFade.Out, capsuleBounds);
            if (_isDisposed) return;
            if (fromCapsule && _capsule is { } capsule)
            {
                capsule.View.HasUnread = false;
                capsule.Hide();
                _chatWindowSnapshot?.Dispose();
                _chatWindowSnapshot = null;
                _form = AssistantForm.Answering;
            }
            else answer.Hide();
            await stage.MorphAsync(capsuleBounds, CapsuleCornerRadius, MorphDuration);
            if (_isDisposed) return;

            var capture = await CaptureScreenAsync(host.VisualService, bounds);
            if (_isDisposed || _dismissWhenReady || !ReferenceEquals(draft, host.Chat.ChatContextManager.Current.Input.ActiveDraft) || bounds != screen.Bounds)
            {
                capture?.Dispose();
                if (!_isDisposed)
                {
                    stage.Abort();
                    answer.PlaceAt(GetAnswerBounds());
                    await answer.PresentAsync(shouldFocusInput: false);
                }
                return;
            }

            var session = new AskSession(
                host.Chat,
                host.VisualService,
                host.BlobStorage,
                AskSessionKind.Supplement,
                screen.Bounds,
                null,
                capture,
                _ => FinishSupplementAsync(),
                () => FinishSupplementAsync().Detach(_logger.ToExceptionHandler()),
                _logger,
                _stopping);
            AskOverlay overlay;
            try
            {
                overlay = new AskOverlay(session, host.WindowHelper, _workAreas.GetWorkingArea(screen), _placement, _logger);
            }
            catch
            {
                session.Dispose();
                throw;
            }

            _session = session;
            _overlay = overlay;
            _form = AssistantForm.Supplementing;
            session.Start();
            var presenting = overlay.PresentAsync();
            await stage.EndAsync(overlay);
            await presenting;
        }
        catch
        {
            // Failed capture or presentation must not strand the assistant behind a passive stage.
            CloseOverlay();
            if (!_isDisposed)
            {
                if (_stage is { IsVisible: true } visible) await visible.EndAsync(null);
                _form = AssistantForm.Answering;
                if (!answer.IsVisible)
                {
                    answer.PlaceAt(GetAnswerBounds());
                    await answer.PresentAsync(shouldFocusInput: false);
                }
            }

            throw;
        }
        finally
        {
            EndTransition();
        }
    }

    /// <summary>
    /// Ends picking and grows the overlay's capsule back into the answer window, whose draft now holds the picks.
    /// </summary>
    private async Task FinishSupplementAsync()
    {
        if (_openingPicker is { } opening && !await opening.Task) return;
        if (_isDisposed || _overlay is not { } overlay || _form != AssistantForm.Supplementing || _host is not { } host || _isTransitioning) return;

        _isTransitioning = true;
        try
        {
            _session?.StopPicking();
            var answer = EnsureAnswerWindow(host);
            var target = GetAnswerBounds();
            using var snapshot = answer.Snapshot();
            await RunTransitionAsync(
                host,
                snapshot,
                overlay.CapsuleBounds,
                CapsuleCornerRadius,
                MorphFade.In,
                () => overlay.PlayDismissAsync().Detach(_logger.ToExceptionHandler()),
                target,
                AssistantLayout.PanelCornerRadius,
                MorphDuration,
                shouldKeepFocus: true,
                async () =>
                {
                    CloseOverlay();
                    answer.PlaceAt(target);
                    _form = AssistantForm.Answering;
                    await answer.PresentAsync(shouldFocusInput: true);
                    return answer;
                });
        }
        finally
        {
            EndTransition();
            if (_form == AssistantForm.Supplementing)
            {
                CloseOverlay();
                _form = AssistantForm.None;
            }
        }
    }

    #endregion

    #region Expanded chat window

    private async Task ExpandAsync()
    {
        if (_answer is not { IsVisible: true } answer || _host is not { } host || _expanded is not { } expanded) return;
        if (_screen is not { } screen || _isTransitioning) return;

        var chat = host.ChatWindow;
        var opacity = chat.Opacity;
        var target = GetExpandedBounds();
        var started = Stopwatch.GetTimestamp();
        var duration = TimeSpan.FromMilliseconds(380);
        MacChatReveal? native = null;
        TransitionStage? stage = null;
        RenderTargetBitmap? snapshot = null;
        RenderTargetBitmap? destination = null;
        _isTransitioning = true;
        try
        {
            answer.HidePopups();
            native = MacChatReveal.Prepare(chat);
            if (native is not null)
            {
                // Keep the answer on screen while the real chat lays out behind it, with the
                // entire NSWindow (including its backdrop and title bar) initially invisible.
                expanded.Expand(target, screen.Scaling);
                _form = AssistantForm.Expanded;
                await OverlayWindows.WaitForPlacementAsync(chat, target);
                if (_isDisposed || !chat.IsVisible) return;
                await OverlayWindows.WaitForHandoffAsync(chat);
                if (_isDisposed || !chat.IsVisible) return;
                var actual = GetChatWindowBounds(chat);
                if (native.Start(answer, chat, answer.PanelBounds, actual, GetChatWindowCornerRadius(host), duration))
                {
                    _logger.LogInformation(
                        "Assistant native chat reveal prepared in {SetupMs} ms, dock matched {DockMatched}",
                        (int)Stopwatch.GetElapsedTime(started).TotalMilliseconds, actual == target);
                    // Core Animation runs independently. Do not pump the UI thread for every frame.
                    await Task.Delay(duration + TimeSpan.FromMilliseconds(16), _stopping);
                    _focusLossHook?.ForgetFocusLoss();
                    return;
                }
            }

            // Fallback for other backends and content layers already masked by the host.
            stage = EnsureStage(host, screen);
            snapshot = answer.Snapshot();
            await stage.BeginAsync(snapshot, answer.PanelBounds, AssistantLayout.PanelCornerRadius, MorphFade.Out, target);
            if (_isDisposed) return;
            answer.Hide();
            var pointer = MovePointerIntoAsync(target);
            if (native is null)
            {
                chat.Opacity = 0;
                expanded.Expand(target, screen.Scaling);
                _form = AssistantForm.Expanded;
                await OverlayWindows.WaitForPlacementAsync(chat, target);
            }

            if (_isDisposed || !chat.IsVisible) return;
            chat.UpdateLayout();
            // Include the official title bar and frame. Restore the veil before yielding to the next paint.
            chat.Opacity = opacity;
            destination = OverlayWindows.Snapshot(chat);
            if (native is null) chat.Opacity = 0;
            if (destination is not null) stage.Reveal(destination);
            var prepared = Stopwatch.GetElapsedTime(started);
            await stage.MorphAsync(target, GetChatWindowCornerRadius(host), duration);
            await pointer;
            _logger.LogInformation(
                "Assistant chat reveal prepared in {SetupMs} ms, {Frames} frames, longest interval {IntervalMs} ms, destination {HasDestination}",
                (int)prepared.TotalMilliseconds, stage.FrameCount, Math.Round(stage.LongestInterval.TotalMilliseconds, 1), destination is not null);
            _focusLossHook?.ForgetFocusLoss();
        }
        finally
        {
            try
            {
                if (!_isDisposed && _form != AssistantForm.Answering && answer.IsVisible) answer.Hide();
                native?.Dispose();
                chat.Opacity = opacity;
                if (!_isDisposed)
                {
                    if (_form == AssistantForm.Answering && !answer.IsVisible) await answer.PresentAsync(shouldFocusInput: false);
                    if (stage is not null) await stage.EndAsync(chat.IsVisible ? chat : null);
                }
            }
            finally
            {
                native?.Dispose();
                snapshot?.Dispose();
                destination?.Dispose();
                EndTransition();
            }
        }
    }

    /// <summary>
    /// Turns the host chat window, however it was opened, into the answer window: at the slot used last on its screen,
    /// or at the configured slot.
    /// </summary>
    private async Task ShrinkChatWindowAsync()
    {
        if (_host is not { } host || _isDisposed) return;
        if (_isTransitioning)
        {
            // The native title bar becomes interactive before the reveal finishes.
            if (_form == AssistantForm.Expanded) _shrinkWhenReady = true;
            return;
        }

        var chatWindow = host.ChatWindow;
        var bounds = GetChatWindowBounds(chatWindow);
        if (App.Screens.ScreenFromBounds(bounds) is not { } screen) return;

        _isTransitioning = true;
        try
        {
            if (_screen?.Bounds != screen.Bounds) SetScreen(screen, _settings.Placement);
            _capsule?.Hide();
            var answer = EnsureAnswerWindow(host);
            var target = GetAnswerBounds();
            answer.PlaceAt(target);
            if (bounds.Contains(target) && await TryContractChatAsync(host, answer, bounds, target)) return;
            if (_isDisposed || !chatWindow.IsVisible) return;

            // A manually moved chat can be far from the dock. Crossfade both fixed-size layouts
            // inside the moving frame so there is no separate content swap after arrival.
            bounds = GetChatWindowBounds(chatWindow);
            var stage = EnsureStage(host, screen);
            using var snapshot = OverlayWindows.Snapshot(chatWindow);
            var opacity = answer.Opacity;
            var interactive = answer.IsHitTestVisible;
            RenderTargetBitmap? destination = null;
            try
            {
                await stage.BeginAsync(snapshot, bounds, GetChatWindowCornerRadius(host), MorphFade.Handoff, target);
                if (_isDisposed || !chatWindow.IsVisible) return;
                WeakReferenceMessenger.Default.Send(new CloakChatWindowMessage(true));
                var pointer = MovePointerIntoAsync(target);
                _form = AssistantForm.Answering;
                answer.IsHitTestVisible = false;
                answer.Opacity = 0;
                await answer.PresentAsync(shouldFocusInput: false);
                if (_isDisposed || !answer.IsVisible) return;
                destination = answer.Snapshot();
                if (destination is not null) stage.Reveal(destination);
                await stage.MorphAsync(target, AssistantLayout.PanelCornerRadius, ShrinkDuration);
                await pointer;
            }
            finally
            {
                try
                {
                    answer.Opacity = opacity;
                    answer.IsHitTestVisible = interactive;
                    if (!_isDisposed) await stage.EndAsync(answer.IsVisible ? answer : null);
                }
                finally
                {
                    destination?.Dispose();
                }
            }
            if (!_isDisposed && answer.IsVisible)
            {
                answer.ForgetFocusLoss();
                host.WindowHelper.BringToForeground(answer);
            }
        }
        finally
        {
            EndTransition();
        }
    }

    /// <summary>
    /// Prepaint the answer without taking focus. Activating it early would make an unpinned
    /// host hide the chat before Core Animation can contract it. A user-initiated hide wins.
    /// </summary>
    private async Task<bool> TryContractChatAsync(HostServices host, AnswerWindow answer, PixelRect bounds, PixelRect target)
    {
        var chat = host.ChatWindow;
        using var native = MacChatReveal.Prepare(answer);
        if (native is null) return false;

        var arrived = false;
        var activate = answer.ShowActivated;
        var interactive = answer.IsHitTestVisible;
        try
        {
            answer.IsHitTestVisible = false;
            answer.ShowActivated = false;
            OverlayWindows.ShowAt(answer, target);
            host.WindowHelper.RaiseWindow(answer);
            await OverlayWindows.WaitForPlacementAsync(answer, target);
            if (_isDisposed || !chat.IsVisible || !answer.IsVisible) return true;
            await OverlayWindows.WaitForHandoffAsync(answer);
            if (_isDisposed || !chat.IsVisible || !answer.IsVisible) return true;
            if (GetChatWindowBounds(chat) != bounds || GetChatWindowBounds(answer) != target ||
                !native.Start(answer, chat, target, bounds, GetChatWindowCornerRadius(host), ShrinkDuration)) return false;

            await Task.Delay(ShrinkDuration + TimeSpan.FromMilliseconds(16), _stopping);
            if (_isDisposed || !chat.IsVisible || !answer.IsVisible) return true;
            WeakReferenceMessenger.Default.Send(new CloakChatWindowMessage(true));
            _form = AssistantForm.Answering;
            arrived = true;
            answer.ForgetFocusLoss();
            host.WindowHelper.BringToForeground(answer);
            return true;
        }
        finally
        {
            answer.ShowActivated = activate;
            answer.IsHitTestVisible = interactive;
            if (!_isDisposed && !arrived && answer.IsVisible) answer.Hide();
        }
    }

    /// <summary>
    /// Runs before the host chat window handles a focus loss, and decides whether a resulting hide collapses it into
    /// the capsule. Hides caused by the assistant itself are ignored.
    /// </summary>
    /// <remarks>
    /// The window is captured here, while it is still shown, because the host hides it before reporting.
    /// </remarks>
    private bool ShouldObserveChatWindowFocusLoss(ChatWindow chatWindow)
    {
        _pendingChatWindowSnapshot?.Dispose();
        _pendingChatWindowSnapshot = null;
        if (_isDisposed || !_settings.CollapseOnFocusLoss || _isTransitioning || chatWindow.IsWindowPinned is not false) return false;
        if (_form is AssistantForm.Asking or AssistantForm.Supplementing) return false;
        // Focus moves between the composer, menus and message controls frequently. The host only hides on
        // external focus loss. Avoid a synchronous bitmap render for every internal focus change.
        if (chatWindow.IsActive || chatWindow.ViewModel.IsPickingFiles || _host?.WindowHelper.AnyModelDialogOpened(chatWindow) == true) return false;

        _wasChatWindowExpanded = _expanded?.IsExpanded == true;
        _pendingChatWindowSnapshot = OverlayWindows.Snapshot(chatWindow);
        return true;
    }

    private void HandleChatWindowHidden(ChatWindow chatWindow, PixelRect bounds)
    {
        var snapshot = _pendingChatWindowSnapshot;
        var wasExpanded = _wasChatWindowExpanded;
        _pendingChatWindowSnapshot = null;

        // On platforms that cloak without changing visibility, nothing else reports this hide.
        _expanded?.RestoreIfHidden();

        // The host is still handling the focus change; open the stage after it returns.
        Dispatcher.UIThread.Post(() => CollapseChatWindowAsync(snapshot, bounds, wasExpanded).Detach(_logger.ToExceptionHandler()));
    }

    private async Task CollapseChatWindowAsync(RenderTargetBitmap? snapshot, PixelRect bounds, bool wasExpanded)
    {
        if (_host is not { } host || _isTransitioning || _isDisposed || App.Screens.ScreenFromBounds(bounds) is not { } screen)
        {
            snapshot?.Dispose();
            return;
        }

        _isTransitioning = true;
        try
        {
            SetScreen(screen, _placement);
            // A wide expanded window can span all three columns, even when it is anchored at a corner.
            if (!wasExpanded || bounds != GetExpandedBounds())
                _placement = AssistantLayout.GetNearestPlacement(GetLocalArea(), ToLocal(bounds), _placement);
            _chatWindowSnapshot?.Dispose();
            _chatWindowSnapshot = snapshot;
            _chatWindowBounds = bounds;
            _isCapsuleFromChatWindow = true;
            _isCapsuleFromExpandedChatWindow = wasExpanded;
            var capsule = EnsureCapsuleWindow(host);
            capsule.View.HasUnread = false;
            UpdateCapsuleStatus();
            var target = GetCapsuleBounds();
            await RunTransitionAsync(
                host,
                _chatWindowSnapshot,
                bounds,
                GetChatWindowCornerRadius(host),
                MorphFade.Out,
                static () => { },
                target,
                CapsuleCornerRadius,
                MorphDuration,
                shouldKeepFocus: false,
                () => PresentCapsuleAsync(capsule, target));
        }
        finally
        {
            EndTransition();
            FlushPendingCapsuleAction();
        }
    }

    private void FlushPendingCapsuleAction()
    {
        var action = _pendingCapsuleAction;
        _pendingCapsuleAction = PendingCapsuleAction.None;
        if (_isDisposed || _form != AssistantForm.Collapsed || action == PendingCapsuleAction.None) return;

        Dispatcher.UIThread.Post(() =>
        {
            if (_isDisposed || _isTransitioning || _form != AssistantForm.Collapsed) return;

            switch (action)
            {
                case PendingCapsuleAction.Restore:
                {
                    RestoreFromCapsuleAsync().Detach(_logger.ToExceptionHandler());
                    break;
                }
                case PendingCapsuleAction.AddContext:
                {
                    StartSupplementAsync(fromCapsule: true).Detach(_logger.ToExceptionHandler());
                    break;
                }
                case PendingCapsuleAction.Close:
                {
                    CloseCapsule();
                    break;
                }
            }
        });
    }

    private void HandleExpandedChatWindowRestored(object? sender, EventArgs e)
    {
        _shrinkWhenReady = false;
        if (_form == AssistantForm.Expanded) _form = AssistantForm.None;
    }

    #endregion

    #region Docking

    /// <summary>
    /// Starts dragging a docked window: its copy follows the pointer on the stage while the window itself stays in
    /// place, invisible, and keeps the pointer captured.
    /// </summary>
    private void BeginDockDrag(Window window, PixelRect bounds, double cornerRadius, PixelPoint pointer)
    {
        if (_host is not { } host || _screen is not { } screen || _isTransitioning || _drag is not null) return;

        _isTransitioning = true;
        var drag = new DockDrag(window, bounds, cornerRadius, pointer, OverlayWindows.Snapshot(window.Content as Visual ?? window));
        _drag = drag;
        BeginDockDragAsync(host, screen, drag).Detach(_logger.ToExceptionHandler());
    }

    private async Task BeginDockDragAsync(HostServices host, Screen screen, DockDrag drag)
    {
        TransitionStage stage;
        try
        {
            stage = EnsureStage(host, screen);
            await stage.BeginAsync(drag.Snapshot, drag.StartBounds, drag.CornerRadius, MorphFade.Hold, null);
        }
        catch
        {
            ReleaseDrag(drag);
            throw;
        }

        if (_isDisposed || _drag != drag) return;
        if (drag.Window.Content is Visual content) content.Opacity = 0;
        drag.IsStageReady = true;
        stage.Track(drag.GetDraggedBounds());
        if (drag.IsCompleted) await FinishDockDragAsync(stage, drag);
    }

    private void TrackDockDrag(Window window, PixelPoint pointer)
    {
        if (_drag is not { } drag || !ReferenceEquals(drag.Window, window)) return;

        drag.Pointer = pointer;
        if (drag.IsStageReady && !drag.IsCompleted) _stage?.Track(drag.GetDraggedBounds());
    }

    private void CompleteDockDrag(Window window, PixelPoint pointer)
    {
        if (_drag is not { } drag || !ReferenceEquals(drag.Window, window) || drag.IsCompleted) return;

        drag.Pointer = pointer;
        drag.IsCompleted = true;
        if (drag.IsStageReady && _stage is { } stage) FinishDockDragAsync(stage, drag).Detach(_logger.ToExceptionHandler());
    }

    /// <summary>
    /// Docks a dragged window at the slot nearest to where it was released. The new slot applies to this summons;
    /// the configured slot is unchanged.
    /// </summary>
    private async Task FinishDockDragAsync(TransitionStage stage, DockDrag drag)
    {
        try
        {
            _placement = AssistantLayout.GetNearestPlacement(GetLocalArea(), ToLocal(drag.GetDraggedBounds()), _placement);
            var target = ReferenceEquals(drag.Window, _answer) ? GetAnswerBounds() : GetCapsuleBounds();
            await stage.MorphAsync(target, drag.CornerRadius, DockDuration);
            if (_isDisposed || _drag != drag) return;
            switch (drag.Window)
            {
                case AnswerWindow answer:
                {
                    answer.PlaceAt(target);
                    break;
                }
                case CapsuleWindow capsule:
                {
                    capsule.PlaceAt(target);
                    break;
                }
            }

            await OverlayWindows.WaitForPlacementAsync(drag.Window, target);
            if (_isDisposed || _drag != drag) return;
            if (drag.Window.Content is Visual content) content.Opacity = 1;

            // The stage takes focus from the answer window while it covers the screen; the window keeps focus where it
            // lands, as if it had never moved.
            if (drag.Window is AnswerWindow) await MovePointerIntoAsync(target);
            await stage.EndAsync(drag.Window);
            if (drag.Window is AnswerWindow dropped && _host is { } host)
            {
                dropped.ForgetFocusLoss();
                host.WindowHelper.BringToForeground(dropped);
            }
        }
        finally
        {
            ReleaseDrag(drag);
        }
    }

    private void ReleaseDrag(DockDrag drag)
    {
        if (_drag != drag) return;

        if (drag.Window.Content is Visual content) content.Opacity = 1;
        if (_stage is { IsVisible: true } stage) stage.Abort();
        drag.Snapshot?.Dispose();
        _drag = null;
        EndTransition();
        FlushPendingCapsuleAction();
    }

    #endregion

    #region Layout

    private void SetScreen(Screen screen, AssistantPlacement placement)
    {
        if (_screen?.Bounds != screen.Bounds) _keyboard = null;
        _screen = screen;
        _placement = placement;
    }

    /// <summary>
    /// Returns the current screen's effective working area in its device-independent pixels.
    /// </summary>
    private Rect GetLocalArea()
    {
        if (_screen is not { } screen) return default;

        var area = ToLocal(_workAreas.GetWorkingArea(screen));
        return _keyboard is { } keyboard ? AssistantLayout.ExcludeKeyboard(area, ToLocal(keyboard)) : area;
    }

    private PixelRect GetAnswerBounds()
    {
        var area = GetLocalArea();
        return ToDesktop(AssistantLayout.Dock(area, AssistantLayout.GetAnswerSize(area), _placement));
    }

    private PixelRect GetCapsuleBounds() => ToDesktop(AssistantLayout.Dock(GetLocalArea(), AssistantLayout.CapsuleSize, _placement));

    private PixelRect GetExpandedBounds() => ToDesktop(AssistantLayout.GetExpandedBounds(GetLocalArea(), _placement));

    private Rect ToLocal(PixelRect bounds) =>
        _screen is { } screen ? AssistantLayout.ToLocal(bounds, screen.Bounds, screen.Scaling) : default;

    private PixelRect ToDesktop(Rect bounds) =>
        _screen is { } screen ? AssistantLayout.ToDesktop(bounds, screen.Bounds, screen.Scaling) : default;

    private void HandleWorkAreaChanged(object? sender, EventArgs e) => RelayoutCurrentForm();

    private void HandleScreensChanged(object? sender, EventArgs e)
    {
        _screensChanged = true;
        // The removed screen may never deliver a release event for the captured pointer.
        if (_drag is { IsCompleted: false } drag) ReleaseDrag(drag);
        RelayoutCurrentForm();
    }

    private void EndTransition()
    {
        _isTransitioning = false;
        _openingPicker?.TrySetResult(!_dismissWhenReady && !_isDisposed);
        _openingPicker = null;
        if (_isDisposed) return;

        var shouldDismiss = _dismissWhenReady;
        var shouldClose = _closeAnswerWhenReady;
        var shouldShrink = _shrinkWhenReady;
        _dismissWhenReady = false;
        _closeAnswerWhenReady = false;
        _shrinkWhenReady = false;
        if (!shouldDismiss && !shouldClose && !shouldShrink && !_needsLayout) return;

        // Give the owning finally block time to restore opacity, dispose snapshots and set the form.
        Dispatcher.UIThread.Post(() =>
        {
            if (_isDisposed) return;
            if (_needsLayout) RelayoutCurrentForm();
            if (shouldDismiss && _form == AssistantForm.Asking) DismissAskAsync().Detach(_logger.ToExceptionHandler());
            if (shouldDismiss && _form == AssistantForm.Supplementing) FinishSupplementAsync().Detach(_logger.ToExceptionHandler());
            if (shouldClose && _form == AssistantForm.Answering) CloseAnswerWindow();
            if (shouldShrink && !_isTransitioning && _form == AssistantForm.Expanded &&
                _host is { } host && host.ChatWindow.IsVisible && host.WindowHelper.GetEffectiveVisible(host.ChatWindow))
            {
                ShrinkChatWindowAsync().Detach(_logger.ToExceptionHandler());
            }
        });
    }

    /// <summary>
    /// Docks the visible form again after the working area or the on-screen keyboard changed.
    /// </summary>
    private void RelayoutCurrentForm()
    {
        if (_isDisposed) return;
        _needsLayout = _isTransitioning;
        if (_isTransitioning || _screen is not { } screen) return;

        if (_screensChanged && _host is { } host)
        {
            var screens = host.ChatWindow.Screens;
            var next = screens.ScreenFromBounds(screen.Bounds) ?? screens.Primary ?? screens.All.FirstOrDefault();
            if (next is null) return;

            _screensChanged = false;
            _keyboard = null;
            _screen = next;
            screen = next;
            if (_overlay is { } active &&
                (active.ScreenBounds != next.Bounds || Math.Abs(active.Scale - next.Scaling) > 0.001))
            {
                // A capture cannot be rebased onto a different display. Close the stale picker,
                // preserving text and any earlier picks in a supplement session.
                if (_form == AssistantForm.Supplementing) FinishSupplementAsync().Detach(_logger.ToExceptionHandler());
                else DismissAskAsync().Detach(_logger.ToExceptionHandler());
                return;
            }
        }

        switch (_form)
        {
            case AssistantForm.Answering when _answer is { IsVisible: true } answer:
            {
                var target = GetAnswerBounds();
                if (target != answer.PanelBounds || answer.Position != target.Position || Math.Abs(answer.Width * screen.Scaling - target.Width) > 0.5)
                    answer.PlaceAt(target);
                break;
            }
            case AssistantForm.Collapsed when _capsule is { IsVisible: true } capsule:
            {
                var target = GetCapsuleBounds();
                if (target != capsule.PanelBounds || capsule.Position != target.Position || Math.Abs(capsule.Width * screen.Scaling - target.Width) > 0.5)
                    capsule.PlaceAt(target);
                break;
            }
            case AssistantForm.Asking or AssistantForm.Supplementing when _overlay is { } overlay:
            {
                overlay.UpdateWorkingArea(_workAreas.GetWorkingArea(screen));
                break;
            }
        }
    }

    #endregion

    /// <summary>
    /// Morphs the leaving form into the arriving one on the stage: the stage covers the leaving window, which then
    /// leaves; the frame morphs to the target; the arriving window appears there; and the stage hides once the
    /// arriving window has rendered. An arriving window that keeps focus gets the pointer moved onto it during the morph
    /// where the compositor needs that; see <see cref="MovePointerIntoAsync"/>.
    /// </summary>
    private async Task RunTransitionAsync(
        HostServices host,
        Bitmap? snapshot,
        PixelRect from,
        double fromRadius,
        MorphFade fade,
        Action leave,
        PixelRect to,
        double toRadius,
        TimeSpan duration,
        bool shouldKeepFocus,
        Func<Task<Window?>> arrive)
    {
        if (_screen is not { } screen) return;

        var stage = EnsureStage(host, screen);
        Window? arriving = null;
        try
        {
            await stage.BeginAsync(snapshot, from, fromRadius, fade, to);
            if (_isDisposed) return;

            leave();
            var pointer = shouldKeepFocus ? MovePointerIntoAsync(to) : Task.CompletedTask;
            await stage.MorphAsync(to, toRadius, duration);
            await pointer;
            if (_isDisposed) return;

            arriving = await arrive();
        }
        finally
        {
            if (!_isDisposed) await stage.EndAsync(arriving);
        }

        if (shouldKeepFocus && arriving is AnswerWindow answerWindow && !_isDisposed && answerWindow.IsVisible)
        {
            answerWindow.ForgetFocusLoss();
            host.WindowHelper.BringToForeground(answerWindow);
        }
    }

    /// <summary>
    /// Moves the Hyprland pointer into the bounds of a form about to take focus; elsewhere this does nothing.
    /// See <see cref="HyprlandPointer"/>. Failures leave the pointer where it is.
    /// </summary>
    private async Task MovePointerIntoAsync(PixelRect bounds)
    {
        if (_hyprland is not { } hyprland || _screen is not { } screen || _workAreas.ToLayout(screen, bounds) is not { } layout) return;

        try
        {
            using var timeout = new CancellationTokenSource(PointerTimeout);
            await HyprlandPointer.MoveIntoAsync(hyprland, layout, timeout.Token);
        }
        catch (Exception exception) when (exception is IOException or System.Net.Sockets.SocketException or JsonException or
                                              InvalidOperationException or KeyNotFoundException or OperationCanceledException)
        {
            _logger.LogDebug(exception, "Assistant mode could not move the Hyprland pointer into {Bounds}.", bounds);
        }
    }

    private TransitionStage EnsureStage(HostServices host, Screen screen)
    {
        if (_stage is { } stage && stage.ScreenBounds == screen.Bounds) return stage;

        _stage?.Close();
        _stage = new TransitionStage(host.WindowHelper, screen.Bounds);
        return _stage;
    }

    /// <summary>
    /// Hides every assistant window without animation, leaving the host chat window alone.
    /// </summary>
    /// <returns>Whether any window was visible.</returns>
    private bool HideAssistantWindows()
    {
        var hasHidden = false;
        if (_answer is { IsVisible: true } answer)
        {
            answer.HidePopups();
            answer.Hide();
            hasHidden = true;
        }

        if (_capsule is { IsVisible: true } capsule)
        {
            capsule.Hide();
            hasHidden = true;
        }

        _chatWindowSnapshot?.Dispose();
        _chatWindowSnapshot = null;
        _form = AssistantForm.None;
        return hasHidden;
    }

    private void CloseOverlay()
    {
        var overlay = _overlay;
        var session = _session;
        _overlay = null;
        _session = null;
        overlay?.Close();
        session?.Dispose();
    }

    /// <summary>
    /// Resolves the host services, some of which the host may not have created yet.
    /// </summary>
    /// <remarks>
    /// Host singletons created here outlive this mod. They are created outside the mod's contextual reflection scope
    /// and without flowing its execution context, as the host does when it warms up its reactive runtime, so their
    /// schedulers, timers and subscriptions cannot keep the mod's load context alive after it unloads.
    /// </remarks>
    private static HostServices ResolveHostServices(IServiceProvider services)
    {
        using var reflectionScope = AssemblyLoadContext.EnterContextualReflection(null);
        if (ExecutionContext.IsFlowSuppressed()) return Resolve(services);

        using var suppressedFlow = ExecutionContext.SuppressFlow();
        return Resolve(services);

        static HostServices Resolve(IServiceProvider services) => new(
            services.GetRequiredService<ChatWindowViewModel>(),
            services.GetRequiredService<ChatWindow>(),
            services.GetRequiredService<ChatVisualService>(),
            services.GetRequiredService<IWindowHelper>(),
            services.GetRequiredService<IBlobStorage>(),
            services.GetRequiredService<IKeyValueStorage>(),
            services.GetService<ChatLinkInteraction>());
    }

    private static double GetChatWindowCornerRadius(HostServices host) =>
        host.ChatWindow.CornerRadius.TopLeft > 0 ? host.ChatWindow.CornerRadius.TopLeft : DefaultChatWindowCornerRadius;

    private static PixelRect GetChatWindowBounds(Window window) =>
        new(window.Position, PixelSize.FromSize(window.Bounds.Size, window.DesktopScaling));

    /// <summary>
    /// Chooses the screen containing the focused application window, falling back to the screen the assistant used
    /// last and then to the primary screen. When the assistant itself is focused, its window is not the subject.
    /// </summary>
    private async Task<(Screen? Screen, PixelRect? FocusedBounds)> GetTargetScreenAsync(ChatVisualService visualService)
    {
        var screens = App.Screens;
        PixelRect? focusedBounds = null;
        try
        {
            var snapshot = await visualService.ObserveElementAsync(
                VisualElementLocator.Focused,
                VisualElementResolution.TopLevel,
                new VisualElementQueryRequest(VisualElementFields.Bounds | VisualElementFields.ProcessId, 0),
                _stopping);
            if (snapshot is { } element && element.ProcessId != Environment.ProcessId) focusedBounds = element.Bounds;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _logger.LogDebug(exception, "Assistant mode could not observe the focused window; using the last or primary screen.");
        }

        var screen = focusedBounds is { } bounds ? screens.ScreenFromBounds(bounds) : null;
        screen ??= _screen is { } last ? screens.ScreenFromBounds(last.Bounds) : null;
        return (screen ?? screens.Primary ?? screens.All.FirstOrDefault(), focusedBounds);
    }

    /// <summary>
    /// Completes when the reply to the message sent after <paramref name="sentFrom"/> nodes shows its first
    /// output, when the turn ends without output, when the message was not accepted, or after
    /// <see cref="MaximumAnswerWait"/>.
    /// </summary>
    /// <param name="context">The chat that received the message.</param>
    /// <param name="sentFrom">The number of selected nodes before sending; later nodes belong to this turn.</param>
    /// <param name="cancellationToken">Stops waiting.</param>
    private static async Task WaitForAnswerAsync(ChatContext context, int sentFrom, CancellationToken cancellationToken)
    {
        var startedAt = Stopwatch.GetTimestamp();
        while (Stopwatch.GetElapsedTime(startedAt) < MaximumAnswerWait)
        {
            await Task.Delay(AnswerPollInterval, cancellationToken);

            // Consent and follow-up requests can precede the first token. The broker exposes a UI-owned list.
            if (context.UserInterfaceBroker.ChatPluginUserInterfaceItems.Count > 0) return;

            // Chat data belongs to the chat's mutation queue, so it is read there.
            var progress = await context.DispatchAsync(() => GetAnswerProgress(context, sentFrom));
            if (progress == AnswerProgress.Started) return;
            if (progress == AnswerProgress.NotSent && Stopwatch.GetElapsedTime(startedAt) >= SendAcceptanceTimeout) return;
        }
    }

    private static AnswerProgress GetAnswerProgress(ChatContext context, int sentFrom)
    {
        var nodes = context.Data.SelectedNodes;
        if (nodes.Count <= sentFrom) return context.IsBusy ? AnswerProgress.Pending : AnswerProgress.NotSent;

        for (var index = sentFrom; index < nodes.Count; index++)
        {
            if (nodes[index].Message is AssistantChatMessage message &&
                (message.HasOutputContent || message.ErrorMessageKey is not null || message.IsCanceled))
            {
                return AnswerProgress.Started;
            }
        }

        // A turn that ended without output, for example after a failure, has nothing more to wait for.
        return context.IsBusy ? AnswerProgress.Pending : AnswerProgress.Started;
    }

    /// <summary>
    /// The host services the assistant works with, resolved once.
    /// </summary>
    private sealed record HostServices(
        ChatWindowViewModel Chat,
        ChatWindow ChatWindow,
        ChatVisualService VisualService,
        IWindowHelper WindowHelper,
        IBlobStorage BlobStorage,
        IKeyValueStorage Storage,
        ChatLinkInteraction? LinkInteraction);

    /// <summary>
    /// A drag of a docked window in progress.
    /// </summary>
    private sealed class DockDrag(Window window, PixelRect startBounds, double cornerRadius, PixelPoint startPointer, RenderTargetBitmap? snapshot)
    {
        public Window Window { get; } = window;

        public PixelPoint StartPointer { get; } = startPointer;

        public PixelRect StartBounds { get; } = startBounds;

        public double CornerRadius { get; } = cornerRadius;

        public RenderTargetBitmap? Snapshot { get; } = snapshot;

        public PixelPoint Pointer { get; set; } = startPointer;

        public bool IsStageReady { get; set; }

        public bool IsCompleted { get; set; }

        public PixelRect GetDraggedBounds() => StartBounds.Translate(new PixelVector(Pointer.X - StartPointer.X, Pointer.Y - StartPointer.Y));
    }

    private enum AssistantForm
    {
        None,
        Asking,
        Answering,
        Collapsed,
        Supplementing,
        Expanded
    }

    private enum PendingCapsuleAction
    {
        None,
        Restore,
        AddContext,
        Close
    }

    private enum AnswerProgress
    {
        /// <summary>
        /// The message has not reached the chat yet, or the answer has not produced output.
        /// </summary>
        Pending,

        /// <summary>
        /// The answer produced output, failed or was canceled, or the turn ended.
        /// </summary>
        Started,

        /// <summary>
        /// The chat is idle and holds no new message, so the message was not accepted.
        /// </summary>
        NotSent
    }
}
