using System.Collections.Specialized;
using System.ComponentModel;
using Avalonia;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Everywhere.Chat;
using Everywhere.Extensions;
using Everywhere.I18N;
using Everywhere.Mods.AssistantMode.HostIntegration;
using Everywhere.Mods.AssistantMode.I18N;
using Everywhere.ProcessIsolation.Automation;
using Everywhere.Storage;
using Everywhere.StrategyEngine;
using Everywhere.TextSelection;
using Everywhere.ViewModels;
using Microsoft.Extensions.Logging;

namespace Everywhere.Mods.AssistantMode;

/// <summary>
/// Selects what an <see cref="AskSession"/> is for.
/// </summary>
public enum AskSessionKind
{
    /// <summary>
    /// A new question: the session starts with the whole screen attached and ends by sending or dismissing.
    /// </summary>
    Ask,

    /// <summary>
    /// More context for the conversation in progress: the session only adds what the user picks and keeps it.
    /// </summary>
    Supplement
}

/// <summary>
/// Owns the state of one overlay appearance: the visual context in the chat draft, the scanned subjects, circled
/// regions, and the submit or dismiss decision. The session edits the shared chat draft directly, so the overlay,
/// the answer window and the chat window show the same text, attachments and strategy.
/// </summary>
/// <remarks>
/// <para>
/// All members belong to the UI thread. An <see cref="AskSessionKind.Ask"/> session removes the attachments it
/// added when it is dismissed without sending; after a successful submission they belong to the sent message. A
/// <see cref="AskSessionKind.Supplement"/> session always leaves its attachments in the draft.
/// </para>
/// <para>
/// The whole screen is attached as an image of the clean capture taken before the overlay appeared, and circled
/// regions that match no element are cut out of the same capture. Neither can therefore contain the assistant.
/// </para>
/// </remarks>
public sealed partial class AskSession : ObservableObject, IDisposable
{
    /// <summary>
    /// The minimum intersection over union between a circled region and an element for the region to mean it.
    /// </summary>
    public const double LassoElementOverlap = 0.5;

    /// <summary>
    /// The margin kept around a circled cut-out, in desktop units.
    /// </summary>
    public const double LassoCutOutMargin = 8d;

    private const string ScreenDescription = "The user's screen at the moment they summoned the assistant.";
    private const string CutOutDescription = "A region of the user's screen that the user circled.";

    /// <summary>
    /// Gets the shared chat view model whose draft this session edits.
    /// </summary>
    public ChatWindowViewModel Chat { get; }

    /// <summary>
    /// Gets what this session is for.
    /// </summary>
    public AskSessionKind Kind { get; }

    /// <summary>
    /// Gets the covered screen in platform desktop coordinates.
    /// </summary>
    public PixelRect ScreenBounds { get; }

    /// <summary>
    /// Gets the screen as it looked before the overlay appeared, or <see langword="null"/> when it could not be captured.
    /// </summary>
    public ScreenCapture? Capture { get; }

    /// <summary>
    /// Selection tools are transient UI. Only a deliberate tool click creates a request.
    /// </summary>
    internal SelectionTools? Selection { get; private set; }
    internal SelectionRequest? SelectionRequest { get; private set; }

    /// <summary>
    /// Gets the visual context the next message carries.
    /// </summary>
    [ObservableProperty]
    public partial AskContextMode ContextMode { get; private set; }

    /// <summary>
    /// Gets the scanned subjects, empty until scanning completes.
    /// </summary>
    [ObservableProperty]
    public partial IReadOnlyList<SubjectMarker> SubjectMarkers { get; private set; } = [];

    /// <summary>
    /// Gets whether the session is waiting for the Automation Host.
    /// </summary>
    [ObservableProperty]
    public partial bool IsBusy { get; private set; }

    /// <summary>
    /// Gets whether the clean screen is being prepared for the draft.
    /// </summary>
    [ObservableProperty]
    public partial bool IsPreparingScreen { get; private set; }

    /// <summary>
    /// Gets how many attachments this session has added and the draft still contains.
    /// </summary>
    [ObservableProperty]
    public partial int AddedCount { get; private set; }

    /// <summary>
    /// Occurs when the session adds a picked subject or a circled region to the draft, with the picked bounds in
    /// desktop coordinates. The overlay flies a thumbnail from there into the input.
    /// </summary>
    public event EventHandler<AttachmentAddedEventArgs>? AttachmentAdded;

    /// <summary>
    /// Gets or sets a callback reporting whether the active input editor is currently in an IME or inline composition.
    /// </summary>
    public Func<bool>? IsComposing { get; set; }

    /// <summary>
    /// A picker result belongs to the conversation and draft that requested it.
    /// </summary>
    public bool IsDraftCurrent => ReferenceEquals(Chat.ChatContextManager.Current, _context) &&
        ReferenceEquals(_context.Input.ActiveDraft, _draft) && !_context.Data.IsDisposed;

    private readonly ChatContext _context;
    private readonly ChatInputDraft _draft;
    private readonly IBlobStorage _blobStorage;
    private readonly SubjectScanner _scanner;
    private readonly PixelRect? _focusedBounds;
    private readonly Func<string?, Task> _submit;
    private readonly Action _dismiss;
    private readonly ILogger _logger;
    private readonly CancellationTokenSource _lifetime;
    private readonly HashSet<ChatAttachment> _ownedAttachments = [];
    private INotifyCollectionChanged? _observedAttachments;
    private FileAttachment? _screenAttachment;
    private int _pendingOperations;
    private int _pendingContextChanges;
    private TaskCompletionSource? _finishPicking;
    private bool _wantsScreen = true;
    private bool _isStoringScreen;
    private bool _isReplacingScreen;
    private bool _isFinishing;
    private bool _wasSent;
    private bool _isDisposed;

    /// <summary>
    /// Creates a session for one screen.
    /// </summary>
    /// <param name="chat">The shared chat view model.</param>
    /// <param name="visualService">The chat visual service whose acquisition Context owns draft anchors.</param>
    /// <param name="blobStorage">Stores captured images as chat attachments.</param>
    /// <param name="kind">What the session is for.</param>
    /// <param name="screenBounds">The covered screen in platform desktop coordinates.</param>
    /// <param name="focusedBounds">Bounds of the focused application window before the overlay appeared.</param>
    /// <param name="capture">The clean screen capture. The session takes ownership.</param>
    /// <param name="submit">Sends the draft with the given text; supplement sessions call it to finish picking.</param>
    /// <param name="dismiss">Hides the overlay without sending.</param>
    /// <param name="logger">Receives diagnostic failures.</param>
    /// <param name="stopping">Signaled when the mod stops.</param>
    public AskSession(
        ChatWindowViewModel chat,
        ChatVisualService visualService,
        IBlobStorage blobStorage,
        AskSessionKind kind,
        PixelRect screenBounds,
        PixelRect? focusedBounds,
        ScreenCapture? capture,
        Func<string?, Task> submit,
        Action dismiss,
        ILogger logger,
        CancellationToken stopping)
    {
        Chat = chat;
        Kind = kind;
        ScreenBounds = screenBounds;
        Capture = capture;
        _context = chat.ChatContextManager.Current;
        _draft = _context.Input.ActiveDraft;
        _blobStorage = blobStorage;
        _scanner = new SubjectScanner(visualService.AcquisitionContext);
        _focusedBounds = focusedBounds;
        _submit = submit;
        _dismiss = dismiss;
        _logger = logger;
        _lifetime = CancellationTokenSource.CreateLinkedTokenSource(stopping);
        Chat.PropertyChanged += HandleChatPropertyChanged;
        ObserveAttachments();
        ContextMode = GetContextMode();
    }

    /// <summary>
    /// Keep selected text and a screen capture separate unless the user explicitly chooses screen context.
    /// </summary>
    internal void SetSelection(SelectionTools selection)
    {
        Selection = selection;
        _wantsScreen = false;
    }

    internal void ClearSelection() => Selection = null;

    internal Task RunSelectionAsync(TextSelectionToolbarAction action)
    {
        if (!CanSubmit() || Selection is not { } selection || ContextMode != AskContextMode.None ||
            selection.Items.FirstOrDefault(item => ReferenceEquals(item.Action, action)) is not { } match) return Task.CompletedTask;

        SelectionRequest = new SelectionRequest(selection.Text, match.Strategy);
        return SubmitAsync(null);
    }

    /// <summary>
    /// Attaches the whole screen to a new question and starts scanning for subjects. Both run in the background
    /// so the overlay appears immediately. Call once.
    /// </summary>
    public void Start()
    {
        if (Kind == AskSessionKind.Ask && _wantsScreen) RunAsync(AttachScreenAsync, isContextChange: true).Detach(_logger.ToExceptionHandler());
        RunAsync(ScanAsync, isContextChange: false).Detach(_logger.ToExceptionHandler());
    }

    /// <summary>
    /// Adds a circled region: the element it means when one matches closely, otherwise the region cut out of the
    /// clean capture.
    /// </summary>
    /// <param name="outline">The closed outline in platform desktop coordinates.</param>
    public Task AddRegionAsync(IReadOnlyList<Point> outline) =>
        outline.Count < 3 ? Task.CompletedTask : RunAsync(token => AddRegionCoreAsync(outline, token), isContextChange: true);

    /// <summary>
    /// Transfers ownership of submitted attachments to the host only when the send command ran.
    /// </summary>
    internal void MarkSent() => _wasSent = true;

    /// <summary>
    /// Stop accepting picker results while its closing animation still owns the overlay.
    /// </summary>
    internal void StopPicking()
    {
        if (_isDisposed) return;
        _isFinishing = true;
        _lifetime.Cancel();
        NotifySubmitChanged();
    }

    /// <summary>
    /// Releases attachments the session still owns and stops pending Host operations.
    /// </summary>
    public void Dispose()
    {
        if (_isDisposed) return;

        _isDisposed = true;
        Selection = null;
        SelectionRequest = null;
        _lifetime.Cancel();
        _finishPicking?.TrySetResult();
        Chat.PropertyChanged -= HandleChatPropertyChanged;
        if (_observedAttachments is not null) _observedAttachments.CollectionChanged -= HandleAttachmentsChanged;
        _observedAttachments = null;
        if (!_wasSent && Kind == AskSessionKind.Ask && !_context.Data.IsDisposed &&
            (ReferenceEquals(_context.Input.Draft, _draft) || ReferenceEquals(_context.Input.Edit?.Draft, _draft)))
        {
            foreach (var attachment in _ownedAttachments)
            {
                if (_draft.AttachmentsSource.Items.Any(item => ReferenceEquals(item, attachment))) _draft.RemoveAttachment(attachment);
            }
        }

        _ownedAttachments.Clear();
        _lifetime.Dispose();
        // Cancellation cannot interrupt an in-progress native PNG encode on a worker thread.
        if (_pendingOperations == 0) Capture?.Dispose();
    }

    /// <summary>
    /// Switches between the whole screen and no visual context. With a selection, switches to the whole screen.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanToggleScreenContext), AllowConcurrentExecutions = true)]
    private async Task ToggleScreenContextAsync()
    {
        if (!CanToggleScreenContext()) return;
        if (ContextMode == AskContextMode.None && _screenAttachment is null && IsPreparingScreen)
        {
            // Respect an opt-out even when an earlier PNG encode is still running.
            _wantsScreen = false;
            IsPreparingScreen = false;
            NotifySubmitChanged();
            return;
        }

        switch (ContextMode)
        {
            case AskContextMode.FullScreen:
            {
                _wantsScreen = false;
                if (_screenAttachment is { } screen) Chat.RemoveAttachmentCommand.Execute(screen);
                break;
            }
            case AskContextMode.Selection:
            {
                // Explicitly choosing the screen again clears a previous opt-out.
                _wantsScreen = true;
                foreach (var attachment in _ownedAttachments.Where(attachment => !ReferenceEquals(attachment, _screenAttachment)).ToList())
                {
                    Chat.RemoveAttachmentCommand.Execute(attachment);
                }

                break;
            }
            case AskContextMode.None:
            {
                _wantsScreen = true;
                if (_isStoringScreen)
                {
                    IsPreparingScreen = true;
                    NotifySubmitChanged();
                }
                else await RunAsync(AttachScreenAsync, isContextChange: true);
                break;
            }
        }
    }

    /// <summary>
    /// Selects or deselects a subject. Selecting replaces the whole-screen context. Markers are guarded individually
    /// by <see cref="SubjectMarker.IsAcquiring"/>, so different markers may be selected concurrently.
    /// </summary>
    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task ToggleSubjectMarkerAsync(SubjectMarker marker)
    {
        if (_isDisposed || _isFinishing || !IsDraftCurrent) return;
        if (marker.Attachment is { } selected)
        {
            Chat.RemoveAttachmentCommand.Execute(selected);
            return;
        }

        if (marker.IsAcquiring) return;

        marker.IsAcquiring = true;
        try
        {
            await RunAsync(token => SelectAsync(marker, token), isContextChange: true);
        }
        finally
        {
            marker.IsAcquiring = false;
        }
    }

    /// <summary>
    /// Selects a strategy and sends the draft immediately.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanSubmit))]
    private Task RunStrategyAsync(Strategy strategy)
    {
        if (!CanSubmit()) return Task.CompletedTask;
        Chat.SelectedStrategy = strategy;
        return SubmitAsync(Chat.ChatInputAreaText);
    }

    /// <summary>
    /// Sends the draft, or finishes a supplement session.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanSubmit))]
    private async Task SubmitAsync(string? text)
    {
        if (!CanSubmit()) return;
        if (Kind == AskSessionKind.Ask && SelectionRequest is null && string.IsNullOrWhiteSpace(text) &&
            Chat.SelectedStrategy is null && Chat.ChatAttachments.Count == 0) return;

        _isFinishing = true;
        NotifySubmitChanged();
        if (Kind == AskSessionKind.Ask) await _lifetime.CancelAsync();
        else if (_pendingContextChanges > 0)
        {
            // Done may race the final selection. Let it land before disposing the clean capture.
            _finishPicking = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await _finishPicking.Task;
        }

        if (!_isDisposed) await _submit(text);
    }

    // A missing capture must never make a tap on the eye discard the user's picked elements.
    private bool CanToggleScreenContext() => Capture is not null && !_isDisposed && !_isFinishing && IsDraftCurrent;

    private bool CanSubmit()
    {
        if (_isDisposed || _isFinishing || !IsDraftCurrent || IsComposing?.Invoke() == true) return false;
        if (Kind == AskSessionKind.Supplement) return true;

        // A native encode already in progress cannot be interrupted. After an explicit opt-out
        // it is no longer a pending change to this draft. Still wait for every actual pick.
        var ignored = _isStoringScreen && (!_wantsScreen || ContextMode == AskContextMode.Selection) ? 1 : 0;
        return _pendingContextChanges <= ignored && Chat.CanSendMessage;
    }

    private void NotifySubmitChanged()
    {
        SubmitCommand.NotifyCanExecuteChanged();
        RunStrategyCommand.NotifyCanExecuteChanged();
        ToggleScreenContextCommand.NotifyCanExecuteChanged();
    }

    /// <summary>
    /// Hides the overlay without sending.
    /// </summary>
    [RelayCommand]
    private void Dismiss() => _dismiss();

    private async Task AttachScreenAsync(CancellationToken cancellationToken)
    {
        if (ContextMode != AskContextMode.None || _isStoringScreen || !_wantsScreen || Capture is null) return;

        _isStoringScreen = true;
        IsPreparingScreen = true;
        try
        {
            await AttachScreenCoreAsync(cancellationToken);
        }
        finally
        {
            _isStoringScreen = false;
            IsPreparingScreen = false;
        }
    }

    private async Task AttachScreenCoreAsync(CancellationToken cancellationToken)
    {
        // Reattaching after the user removed the screen reuses the stored image.
        var attachment = _screenAttachment;
        if (attachment is null)
        {
            if (Capture is not { } capture) return;

            attachment = await ScreenCapture.StoreAsync(
                _blobStorage,
                capture.Image,
                new DirectLocaleKey(LocaleKey.Assistant_Screen_FileName.I18N()),
                ScreenDescription,
                cancellationToken);
            if (cancellationToken.IsCancellationRequested || !IsDraftCurrent) return;
            _screenAttachment = attachment;
        }

        // The user may have selected something while the image was being stored.
        if (!_wantsScreen || ContextMode != AskContextMode.None) return;

        AddAttachment(attachment, cancellationToken);
    }

    private async Task SelectAsync(SubjectMarker marker, CancellationToken cancellationToken)
    {
        var anchor = await _scanner.AcquireAsync(marker.Candidate, cancellationToken);
        if (anchor is null)
        {
            _logger.LogDebug("Assistant subject {Bounds} no longer resolves to the scanned target.", marker.Candidate.Bounds);
            return;
        }

        var attachment = VisualElementAttachment.FromRemoteAnchor(anchor);
        if (!TryAddVisualElement(attachment, cancellationToken)) return;

        marker.Attachment = attachment;
        AttachmentAdded?.Invoke(this, new AttachmentAddedEventArgs(attachment, marker.Candidate.Bounds));
    }

    private async Task AddRegionCoreAsync(IReadOnlyList<Point> outline, CancellationToken cancellationToken)
    {
        var region = ScreenCapture.GetPolygonBounds(outline, 0).Intersect(ScreenBounds);
        if (region.Width <= 0 || region.Height <= 0) return;
        var center = region.Center;

        // An element is richer context than its pixels: it carries text and structure the model can query.
        var anchor = await _scanner.ResolveRegionAsync(region, center, LassoElementOverlap, cancellationToken);
        if (anchor is not null)
        {
            var bounds = anchor.Snapshot.Bounds ?? region;
            var element = VisualElementAttachment.FromRemoteAnchor(anchor);
            if (!TryAddVisualElement(element, cancellationToken)) return;

            // Link a circled subject to its bubble so the same tap also removes it.
            var marker = SubjectMarkers.FirstOrDefault(candidate => candidate.Attachment is null && candidate.Candidate.Bounds == bounds);
            if (marker is not null) marker.Attachment = element;
            AttachmentAdded?.Invoke(this, new AttachmentAddedEventArgs(element, bounds));
            return;
        }

        if (Capture is not { } capture || !IsDraftCurrent) return;
        var cutOut = await Task.Run(() => capture.CutOut(outline, LassoCutOutMargin), cancellationToken);
        if (cutOut is null) return;

        using (cutOut)
        {
            var attachment = await ScreenCapture.StoreAsync(
                _blobStorage,
                cutOut,
                new DirectLocaleKey(LocaleKey.Assistant_Lasso_FileName.I18N()),
                CutOutDescription,
                cancellationToken);
            if (cancellationToken.IsCancellationRequested || !IsDraftCurrent) return;
            RemoveScreenForSelection();
            if (AddAttachment(attachment, cancellationToken))
            {
                AttachmentAdded?.Invoke(this, new AttachmentAddedEventArgs(attachment, region));
            }
        }
    }

    private bool TryAddVisualElement(VisualElementAttachment attachment, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested || !IsDraftCurrent || attachment.Anchor is null)
        {
            attachment.Dispose();
            return false;
        }

        // The screen occupies a slot itself. Release it before asking the host about capacity.
        var hadScreen = ContextMode == AskContextMode.FullScreen;
        RemoveScreenForSelection();

        // Owned first: the draft reports the change synchronously, and the added count reads owned items.
        _ownedAttachments.Add(attachment);
        if (Chat.TryAddVisualElementAttachment(attachment)) return true;

        _ownedAttachments.Remove(attachment);
        if (hadScreen && _screenAttachment is { } screen) AddAttachment(screen, cancellationToken);
        attachment.Dispose();
        return false;
    }

    /// <summary>
    /// Adds an image attachment to the active draft, honoring the host's attachment limit.
    /// </summary>
    private bool AddAttachment(FileAttachment attachment, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested || !IsDraftCurrent) return false;

        var draft = _draft;
        if (draft.AttachmentsSource.Count >= Chat.PersistentState.MaxChatAttachmentCount || draft.AttachmentsSource.Items.Contains(attachment))
        {
            return false;
        }

        // Owned first: the draft reports the change synchronously, and the context mode counts owned cut-outs.
        _ownedAttachments.Add(attachment);
        draft.AttachmentsSource.Edit(list => list.Add(attachment));
        return true;
    }

    /// <summary>
    /// Removes the whole screen before a selection is added: the draft then passes through no visual context, which
    /// must not be mistaken for the user clearing the last selected item.
    /// </summary>
    private void RemoveScreenForSelection()
    {
        if (_screenAttachment is not { } screen || !Chat.ChatAttachments.Contains(screen)) return;

        _isReplacingScreen = true;
        try
        {
            Chat.RemoveAttachmentCommand.Execute(screen);
        }
        finally
        {
            _isReplacingScreen = false;
        }
    }

    private async Task ScanAsync(CancellationToken cancellationToken)
    {
        var fallback = new Progress<SubjectCandidate>(candidate =>
        {
            if (!cancellationToken.IsCancellationRequested && SubjectMarkers.Count == 0) SubjectMarkers = [new SubjectMarker(candidate, 0)];
        });
        var candidates = await _scanner.ScanAsync(ScreenBounds, _focusedBounds, fallback, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        if (SubjectMarkers.Any(static marker => marker.IsSelected || marker.IsAcquiring)) return;

        if (candidates.Count == 1 && SubjectMarkers.Count == 1 && SubjectMarkers[0].Candidate == candidates[0]) return;

        SubjectMarkers = candidates
            .Select((candidate, index) =>
                SubjectMarkers.FirstOrDefault(marker => marker.Candidate == candidate) ?? new SubjectMarker(candidate, index))
            .ToList();
    }

    /// <summary>
    /// Runs one Host operation under the session lifetime, tracking it for <see cref="IsBusy"/> and treating
    /// cancellation and lost Host connections as an ordinary end of the session.
    /// </summary>
    /// <param name="operation">The operation.</param>
    /// <param name="isContextChange">Whether the operation edits draft attachments, which defers submission.</param>
    private async Task RunAsync(Func<CancellationToken, Task> operation, bool isContextChange)
    {
        if (_isDisposed || _isFinishing || !IsDraftCurrent) return;

        var cancellationToken = _lifetime.Token;
        _pendingOperations++;
        if (isContextChange)
        {
            _pendingContextChanges++;
            NotifySubmitChanged();
        }
        IsBusy = true;
        try
        {
            await operation(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (VisualContextResetException exception)
        {
            _logger.LogWarning(exception, "Assistant mode lost its visual Context.");
        }
        finally
        {
            _pendingOperations--;
            if (isContextChange)
            {
                if (--_pendingContextChanges == 0) _finishPicking?.TrySetResult();
                if (!_isDisposed) NotifySubmitChanged();
            }
            IsBusy = _pendingOperations > 0;
            if (_isDisposed && _pendingOperations == 0) Capture?.Dispose();
        }
    }

    private AskContextMode GetContextMode()
    {
        var attachments = Chat.ChatAttachments;
        if (attachments.Any(attachment => !ReferenceEquals(attachment, _screenAttachment) &&
                (attachment is VisualElementAttachment || _ownedAttachments.Contains(attachment))))
        {
            return AskContextMode.Selection;
        }

        return _screenAttachment is { } screen && attachments.Contains(screen) ? AskContextMode.FullScreen : AskContextMode.None;
    }

    private void ObserveAttachments()
    {
        if (_observedAttachments is not null) _observedAttachments.CollectionChanged -= HandleAttachmentsChanged;
        _observedAttachments = Chat.ChatAttachments;
        _observedAttachments.CollectionChanged += HandleAttachmentsChanged;
    }

    private void HandleChatPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ChatWindowViewModel.CanSendMessage)) NotifySubmitChanged();
        if (e.PropertyName != nameof(ChatWindowViewModel.ChatAttachments)) return;
        if (!IsDraftCurrent)
        {
            if (!_isFinishing) _dismiss();
            return;
        }

        ObserveAttachments();
        HandleAttachmentsChanged(null, new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }

    private void HandleAttachmentsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        foreach (var marker in SubjectMarkers)
        {
            if (marker.Attachment is { } attachment && !Chat.ChatAttachments.Contains(attachment)) marker.Attachment = null;
        }

        // Keep only the active draft's picks. A long add/remove session must not retain
        // obsolete anchors or keep rechecking all previously removed attachments.
        _ownedAttachments.RemoveWhere(attachment => !Chat.ChatAttachments.Contains(attachment));
        AddedCount = _ownedAttachments.Count(attachment => !ReferenceEquals(attachment, _screenAttachment));
        var previous = ContextMode;
        ContextMode = GetContextMode();
        // The chip's remove button is also an explicit opt-out, just like the context toggle.
        if (previous == AskContextMode.FullScreen && ContextMode == AskContextMode.None && !_isReplacingScreen) _wantsScreen = false;
        if (_isStoringScreen && ContextMode != previous) NotifySubmitChanged();

        // Removing the last selected item returns a question to its default rather than to no context.
        if (Kind == AskSessionKind.Ask && previous == AskContextMode.Selection && ContextMode == AskContextMode.None &&
            !_isFinishing && _wantsScreen)
        {
            RunAsync(AttachScreenAsync, isContextChange: true).Detach(_logger.ToExceptionHandler());
        }
    }
}

/// <summary>
/// Describes an attachment the session added and where on screen it came from.
/// </summary>
/// <param name="Attachment">The added attachment.</param>
/// <param name="SourceBounds">The picked bounds in platform desktop coordinates.</param>
public sealed record AttachmentAddedEventArgs(ChatAttachment Attachment, PixelRect SourceBounds);
