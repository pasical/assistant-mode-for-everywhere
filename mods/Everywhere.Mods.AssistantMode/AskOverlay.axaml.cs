using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Platform;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Media.Transformation;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Everywhere.Chat;
using Everywhere.Common;
using Everywhere.Extensions;
using Everywhere.I18N;
using Everywhere.Interop;
using Everywhere.Mods.AssistantMode.HostIntegration;
using Everywhere.Mods.AssistantMode.I18N;
using Everywhere.Views;
using Microsoft.Extensions.Logging;
using Tabler.Avalonia;

namespace Everywhere.Mods.AssistantMode;

/// <summary>
/// Covers one screen while the user tells the assistant what they mean: the edge glow, a callout on every recognized
/// subject, a lasso for anything else, and either the ask card or, while context is added to a conversation, the
/// capsule.
/// </summary>
/// <remarks>
/// <para>
/// The window derives from <see cref="VisualElementOverlayWindow"/> so every platform backend treats it as a
/// full-output overlay; <see cref="OverlayWindows.Place"/> configures it passively before switching it to an
/// interactive surface.
/// </para>
/// <para>
/// Everything moves through render transforms and opacity: subject callouts fade in one after another, picked items
/// fly as thumbnails into the input or the capsule, and the card steps aside into the capsule while a lasso is
/// drawn. Only the card's position follows layout, when the working area or the on-screen keyboard changes.
/// </para>
/// </remarks>
public sealed partial class AskOverlay : VisualElementOverlayWindow
{
    private const double EntranceOffset = 24d;
    private const double ThumbnailMaximumSize = 220d;
    private static readonly TimeSpan MarkerFirstDelay = TimeSpan.FromMilliseconds(120);
    private static readonly TimeSpan MarkerStagger = TimeSpan.FromMilliseconds(60);
    private static readonly TimeSpan FlightDuration = TimeSpan.FromMilliseconds(280);
    private static readonly TimeSpan OutlineFlashDuration = TimeSpan.FromMilliseconds(350);

    /// <summary>
    /// Gets the session presented by this window.
    /// </summary>
    public AskSession Session { get; }

    /// <summary>
    /// Gets the covered screen in platform desktop coordinates.
    /// </summary>
    public PixelRect ScreenBounds { get; }

    /// <summary>
    /// Gets the factor converting desktop coordinates to this window's device-independent pixels.
    /// </summary>
    public double Scale { get; }

    /// <summary>
    /// Gets the slot where the card or the capsule docks.
    /// </summary>
    public AssistantPlacement Placement { get; }

    /// <summary>
    /// Gets the effective working area in this window's device-independent pixels: the working area without the
    /// on-screen keyboard.
    /// </summary>
    public Rect EffectiveArea => AssistantLayout.ExcludeKeyboard(_workingArea, _occludedRect);

    /// <summary>
    /// Gets the card's current bounds in platform desktop coordinates.
    /// </summary>
    public PixelRect CardBounds => AssistantLayout.ToDesktop(Card.Bounds, ScreenBounds, Scale);

    /// <summary>
    /// Gets the capsule's docked bounds in platform desktop coordinates.
    /// </summary>
    public PixelRect CapsuleBounds => AssistantLayout.ToDesktop(GetCapsuleRect(), ScreenBounds, Scale);

    private readonly IWindowHelper _windowHelper;
    private readonly IExceptionHandler _exceptionHandler;
    private readonly List<Rect> _markerBounds = new(SubjectScanner.MaximumCount);
    private readonly List<Rect> _obstacles = [];
    private bool _isMarkerLayoutPending;
    private int _lassoGeneration;
    private readonly bool _isTopPlacement;
    private Rect _workingArea;
    private IInputPane? _inputPane;
    private Window? _glowWindow;
    private TextSelectionToolbar? _selectionToolbar;
    private bool _isSelectionMenuOpen;
    private Rect _occludedRect;
    private bool _isLassoActive;
    private bool _isSending;
    private bool _isDismissing;
    private readonly TaskCompletionSource _stopFlights = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _pendingFlights;

    /// <summary>
    /// Creates the overlay for one session and screen. The window is configured but not shown.
    /// </summary>
    /// <param name="session">The session to present.</param>
    /// <param name="windowHelper">Applies the overlay window properties.</param>
    /// <param name="workingArea">The screen's working area in platform desktop coordinates.</param>
    /// <param name="placement">Where the card or the capsule docks.</param>
    /// <param name="logger">Receives failures of background work started by the overlay.</param>
    public AskOverlay(AskSession session, IWindowHelper windowHelper, PixelRect workingArea, AssistantPlacement placement, ILogger logger)
    {
        Session = session;
        ScreenBounds = session.ScreenBounds;
        Placement = placement;
        _windowHelper = windowHelper;
        _exceptionHandler = logger.ToExceptionHandler();
        _isTopPlacement = AssistantLayout.IsTop(placement);
        DataContext = session;
        InitializeComponent();

        var isAsk = session.Kind == AskSessionKind.Ask;
        if (session.Selection is { } selection)
        {
            _selectionToolbar = new TextSelectionToolbar
            {
                Actions = selection.Items.Select(item => item.Action).ToArray(),
                IsFreeformChatEnabled = false,
                CanExcludeApplication = false,
                HorizontalAlignment = HorizontalAlignment.Left,
                // The native toolbar reserves ten DIP for its shadow. Keep five inside
                // the scrolling viewport and let the viewport extend into the card padding.
                Margin = new Thickness(-5, -4, 0, -4)
            };
            _selectionToolbar.MenuBoundsChanged += bounds => _isSelectionMenuOpen = bounds.HasValue;
            _selectionToolbar.ActionInvoked += action => Session.RunSelectionAsync(action).Detach(_exceptionHandler);
            _selectionToolbar.CloseRequested += HideSelectionTools;
            SelectionRow.Content = _selectionToolbar;
            SelectionRow.IsVisible = true;
        }
        Scale = OverlayWindows.Place(this, windowHelper, ScreenBounds, isInteractive: true, canActivate: isAsk);
        _workingArea = AssistantLayout.ToLocal(workingArea, ScreenBounds, Scale);

        Card.CornerRadius = new CornerRadius(AssistantLayout.PanelCornerRadius);
        Card.IsVisible = isAsk;
        Card.Opacity = 0;
        Card.RenderTransform = GetEntranceTransform();
        Capsule.IsVisible = !isAsk;
        Capsule.Opacity = 0;
        Capsule.RenderTransform = GetEntranceTransform();
        Capsule.StatusKey = new DynamicLocaleKey(LocaleKey.Assistant_Capsule_Adding);
        Strategies.FlyoutPlacement = _isTopPlacement ? PlacementMode.BottomEdgeAlignedRight : PlacementMode.TopEdgeAlignedRight;
        Card.PropertyChanged += HandleCardPropertyChanged;
        UpdateLayoutBounds();
        UpdateContextPresentation();
        UpdateCapsuleDetail();

        session.PropertyChanged += HandleSessionPropertyChanged;
        session.AttachmentAdded += HandleAttachmentAdded;
        session.IsComposing = IsInputComposing;
        Lasso.BackgroundTapped += HandleBackgroundTapped;
        Lasso.LassoStarted += HandleLassoStarted;
        Lasso.LassoCompleted += HandleLassoCompleted;
        Capsule.BodyTapped += HandleCapsuleFinished;
        Capsule.DoneClicked += HandleCapsuleFinished;
        Capsule.CloseClicked += (_, _) => Session.DismissCommand.Execute(null);
        AddHandler(KeyDownEvent, HandleKeyDown, RoutingStrategies.Tunnel);
    }

    /// <summary>
    /// Shows the overlay and plays its entrance. A new question takes keyboard focus for its input.
    /// </summary>
    /// <remarks>
    /// Platforms that map and position surfaces asynchronously expose <see cref="IWindowPresentation"/>. There the
    /// overlay requests focus again once it is in place, because an activation requested before the surface is
    /// mapped can be lost to the window the overlay appears over.
    /// </remarks>
    public async Task PresentAsync()
    {
        OverlayWindows.ShowAt(this, ScreenBounds);
        _windowHelper.RaiseWindow(this);
        if (Session.Kind == AskSessionKind.Ask) _windowHelper.BringToForeground(this);
        UpdateContextPresentation();
        if (Session.Kind == AskSessionKind.Ask)
        {
            Card.Opacity = 1;
            Card.RenderTransform = TransformOperations.Identity;
        }
        else
        {
            Capsule.Opacity = 1;
            Capsule.RenderTransform = TransformOperations.Identity;
        }

        await OverlayWindows.WaitForPlacementAsync(this, ScreenBounds);
        if (!IsVisible || _isSending || Session.Kind != AskSessionKind.Ask) return;

        _windowHelper.BringToForeground(this);
        InputArea.Focus();
    }

    /// <summary>
    /// Fades the overlay out before it is closed.
    /// </summary>
    public async Task PlayDismissAsync()
    {
        _isDismissing = true;
        _selectionToolbar?.CloseMenu();
        _lassoGeneration++;
        RootPanel.IsHitTestVisible = false;
        Strategies.HideFlyout();
        _stopFlights.TrySetResult();
        FlightLayer.Children.Clear();
        Glow.Opacity = 0;
        SubjectMarkersControl.Opacity = 0;
        Lasso.FadeOut();
        Card.Opacity = 0;
        Card.RenderTransform = GetEntranceTransform();
        Capsule.Opacity = 0;
        Capsule.RenderTransform = GetEntranceTransform();
        await Task.Delay(TimeSpan.FromMilliseconds(200));
    }

    /// <summary>
    /// Leaves only the card on screen once the message is sent. The glow, the bubbles and any lasso disappear without
    /// fading, and the method returns once that frame has been rendered, so a capture taken for the message does not
    /// contain them.
    /// </summary>
    public async Task EnterSendingAsync()
    {
        _isSending = true;
        _selectionToolbar?.CloseMenu();
        _lassoGeneration++;
        _stopFlights.TrySetResult();
        Glow.IsActive = false;
        _glowWindow?.Hide();
        Glow.IsVisible = false;
        SubjectMarkersControl.IsVisible = false;
        Lasso.IsVisible = false;
        FlightLayer.Children.Clear();
        Strategies.HideFlyout();
        Card.IsHitTestVisible = false;
        await OverlayWindows.WaitForRenderedFrameAsync(this);
    }

    /// <summary>
    /// Renders the card into a bitmap for the transition to the answer window.
    /// </summary>
    public RenderTargetBitmap? SnapshotCard() => OverlayWindows.Snapshot(Card);

    /// <summary>
    /// Moves the card or the capsule to a changed working area, such as after a panel was added or removed.
    /// </summary>
    /// <param name="workingArea">The working area in platform desktop coordinates.</param>
    public void UpdateWorkingArea(PixelRect workingArea)
    {
        _workingArea = AssistantLayout.ToLocal(workingArea, ScreenBounds, Scale);
        UpdateLayoutBounds();
    }

    /// <inheritdoc />
    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);

        // Platforms without an on-screen keyboard report no input pane, or never raise its event.
        _inputPane = InputPane;
        if (_inputPane is null) return;

        _inputPane.StateChanged += HandleInputPaneStateChanged;
        _occludedRect = _inputPane.State == InputPaneState.Open ? _inputPane.OccludedRect : default;
        UpdateLayoutBounds();
    }

    /// <inheritdoc />
    protected override void OnClosing(WindowClosingEventArgs e)
    {
        base.OnClosing(e);

        // The overlay base class rejects user-initiated closing; the controller closes it programmatically.
        if (e.IsProgrammatic) e.Cancel = false;
    }

    /// <inheritdoc />
    protected override void OnClosed(EventArgs e)
    {
        _lassoGeneration++;
        Card.PropertyChanged -= HandleCardPropertyChanged;
        HideSelectionTools();
        Session.PropertyChanged -= HandleSessionPropertyChanged;
        Session.AttachmentAdded -= HandleAttachmentAdded;
        Session.IsComposing = null;
        if (_inputPane is not null) _inputPane.StateChanged -= HandleInputPaneStateChanged;
        _stopFlights.TrySetResult();
        Glow.IsActive = false;
        _glowWindow?.Close();
        _glowWindow = null;
        FlightLayer.Children.Clear();
        base.OnClosed(e);
    }

    /// <summary>
    /// Docks the card and the capsule in the effective working area. The card shares the answer window's left edge,
    /// width and the edge nearest to its slot, so the answer window can grow out of it.
    /// </summary>
    private void UpdateLayoutBounds()
    {
        var area = EffectiveArea;
        var anchor = AssistantLayout.Dock(area, new Size(AssistantLayout.GetPanelWidth(area), area.Height), Placement);
        Card.Width = anchor.Width;
        Card.MaxHeight = anchor.Height;
        if (_selectionToolbar is { } toolbar)
        {
            // Leave room for the native overflow menu when the viewport becomes narrow.
            toolbar.VisibleActionCount = Math.Min(Session.Chat.Settings.TextSelection.VisibleActionCount,
                Math.Max(0, (int)((anchor.Width - 60) / 84)));
            SelectionRow.MaxHeight = Math.Max(0, anchor.Height - 50);
        }
        AttachmentChips.MaxHeight = Math.Clamp(anchor.Height - 80, 0, 56);
        Card.VerticalAlignment = _isTopPlacement ? VerticalAlignment.Top : VerticalAlignment.Bottom;
        Card.Margin = _isTopPlacement ?
            new Thickness(anchor.X, anchor.Y, 0, 0) :
            new Thickness(anchor.X, 0, 0, Math.Max(0d, ScreenBounds.Height / Scale - anchor.Bottom));

        var capsule = GetCapsuleRect();
        Capsule.Width = capsule.Width;
        Capsule.Height = capsule.Height;
        Capsule.Margin = new Thickness(capsule.X, capsule.Y, 0, 0);
        ScheduleMarkerLayout();
    }

    private Rect GetCapsuleRect() => AssistantLayout.Dock(EffectiveArea, AssistantLayout.PickerSize, Placement);

    private void HandleInputPaneStateChanged(object? sender, InputPaneStateEventArgs e)
    {
        _occludedRect = e.NewState == InputPaneState.Open ? e.EndRect : default;
        UpdateLayoutBounds();
    }

    /// <summary>
    /// Dismisses on Escape. The handler tunnels because the input editor handles Escape itself; like the host's
    /// text selection toolbar, it leaves Escape to the IME while a composition is in progress.
    /// </summary>
    private void HandleKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Handled || e.Key != Key.Escape || e.KeyModifiers != KeyModifiers.None || IsInputComposing()) return;

        if (_isSelectionMenuOpen) _selectionToolbar?.CloseMenu();
        else if (Strategies.IsFlyoutOpen) Strategies.HideFlyout();
        else Session.DismissCommand.Execute(null);
        e.Handled = true;
    }

    private bool IsInputComposing() => ImeComposition.IsComposing(this);

    private void HideSelectionTools()
    {
        if (_selectionToolbar is null) return;
        _selectionToolbar.CloseMenu();
        _selectionToolbar = null;
        SelectionRow.Content = null;
        SelectionRow.IsVisible = false;
        Session.ClearSelection();
    }

    private void HandleSessionPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            // Sending moves the attachments from the draft into the message; the card keeps showing what was sent.
            case nameof(AskSession.IsPreparingScreen) when !_isSending:
            case nameof(AskSession.ContextMode) when !_isSending:
            {
                UpdateContextPresentation();
                break;
            }
            case nameof(AskSession.AddedCount):
            {
                UpdateCapsuleDetail();
                break;
            }
            case nameof(AskSession.IsBusy):
            {
                Capsule.IsThinking = Session.IsBusy;
                break;
            }
        }
    }

    private void UpdateContextPresentation()
    {
        var mode = Session.IsPreparingScreen && Session.ContextMode == AskContextMode.None
            ? AskContextMode.FullScreen
            : Session.ContextMode;
        // Stop the compositor clock when the screen is no longer part of the draft.
        var showGlow = mode == AskContextMode.FullScreen || Session.Kind == AskSessionKind.Supplement;
        if (mode != AskContextMode.None) HideSelectionTools();
        Glow.IsActive = IsVisible && !_isDismissing && !_isSending && showGlow;
        if (OperatingSystem.IsMacOS()) UpdateGlowWindow();
        Glow.Opacity = Glow.IsActive ? 1 : 0;
        ContextIcon.Kind = mode switch
        {
            AskContextMode.FullScreen => TablerIconKind.Eye,
            AskContextMode.Selection => TablerIconKind.ScanEye,
            _ => TablerIconKind.EyeOff
        };
        var toolTipKey = Session.Capture is null ? LocaleKey.Assistant_Context_Unavailable_ToolTip : mode switch
        {
            AskContextMode.FullScreen => LocaleKey.Assistant_Context_FullScreen_ToolTip,
            AskContextMode.Selection => LocaleKey.Assistant_Context_Selection_ToolTip,
            _ => LocaleKey.Assistant_Context_None_ToolTip
        };
        ContextToolTipText[!TextBlock.TextProperty] = new DynamicLocaleKey(toolTipKey).ToBinding();
    }

    /// <summary>
    /// Only the passive glow belongs above the menu bar. The actual input window remains below
    /// AppKit's candidate panel. Reparent the same glow once so there is just one shader clock.
    /// </summary>
    private void UpdateGlowWindow()
    {
        if (!Glow.IsActive)
        {
            _glowWindow?.Hide();
            return;
        }

        if (_glowWindow is null)
        {
            _glowWindow = new Window
            {
                Background = null,
                TransparencyLevelHint = [WindowTransparencyLevel.Transparent],
                WindowDecorations = WindowDecorations.None,
                CanResize = false,
                ShowInTaskbar = false,
                ShowActivated = false,
                IsHitTestVisible = false,
                Focusable = false,
                Topmost = true,
                WindowStartupLocation = WindowStartupLocation.Manual,
                Position = ScreenBounds.Position,
                Width = ScreenBounds.Width / Scale,
                Height = ScreenBounds.Height / Scale
            };
            _windowHelper.InitializeWindow(_glowWindow);
            _windowHelper.SetWindowProperties(_glowWindow, WindowInputMode.NonActivating, hitTestVisible: false, WindowLayer.Overlay);
            RootPanel.Children.Remove(Glow);
            _glowWindow.Content = Glow;
        }

        if (_glowWindow.IsVisible) return;
        OverlayWindows.ShowAt(_glowWindow, ScreenBounds);
        _windowHelper.RaiseWindow(_glowWindow);
    }

    private void UpdateCapsuleDetail() => Capsule.Detail = Session.AddedCount > 0 ? $"+{Session.AddedCount}" : null;

    private void HandleCardPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == BoundsProperty) ScheduleMarkerLayout();
    }

    private void HandleSubjectMarkerContainerPrepared(object? sender, ContainerPreparedEventArgs e)
    {
        if (SubjectMarkersControl.Items[e.Index] is not SubjectMarker marker) return;

        var container = e.Container;
        container.Width = MarkerLayout.Size.Width;
        container.Height = MarkerLayout.Size.Height;
        container.IsHitTestVisible = false;
        ScheduleMarkerLayout();
        DispatcherTimer.RunOnce(
            () =>
            {
                if (!IsVisible || _stopFlights.Task.IsCompleted || !ReferenceEquals(container.DataContext, marker)) return;

                var point = container.GetVisualDescendants().OfType<Panel>().FirstOrDefault(panel => panel.Classes.Contains("SubjectPoint"));
                point?.Classes.Add("Shown");
                container.IsHitTestVisible = container.Opacity > 0;
            },
            MarkerFirstDelay + MarkerStagger * marker.Index,
            DispatcherPriority.Render);
    }

    // Coalesce the initial container pass, changes in attachment height and keyboard geometry. Never
    // restart the entrance transition just because the composer changed size.
    private void ScheduleMarkerLayout()
    {
        if (_isMarkerLayoutPending || _stopFlights.Task.IsCompleted) return;

        _isMarkerLayoutPending = true;
        Dispatcher.UIThread.Post(LayoutMarkers, DispatcherPriority.Loaded);
    }

    private void LayoutMarkers()
    {
        _isMarkerLayoutPending = false;
        if (_stopFlights.Task.IsCompleted) return;

        _markerBounds.Clear();
        var area = EffectiveArea.Deflate(4);
        var reserved = (Session.Kind == AskSessionKind.Supplement ? GetCapsuleRect() : Card.Bounds).Inflate(6);
        for (var index = 0; index < SubjectMarkersControl.ItemCount; index++)
        {
            if (SubjectMarkersControl.ContainerFromIndex(index) is not { } container ||
                SubjectMarkersControl.Items[index] is not SubjectMarker marker) continue;

            var candidate = marker.Candidate;
            var target = AssistantLayout.ToLocal(candidate.FrameBounds ?? candidate.Bounds, ScreenBounds, Scale).Intersect(area);
            _obstacles.Clear();
            _obstacles.Add(reserved);
            _obstacles.AddRange(_markerBounds);
            if (candidate.Occluders is { } occluders)
            {
                foreach (var frame in occluders)
                {
                    _obstacles.Add(AssistantLayout.ToLocal(frame, ScreenBounds, Scale).Inflate(4));
                }
            }
            if (MarkerLayout.Find(target, _obstacles) is not { } bounds)
            {
                // A covered target must not steal taps from an unrelated subject.
                container.Opacity = 0;
                container.IsHitTestVisible = false;
                continue;
            }

            if (container.Opacity == 0)
            {
                container.IsHitTestVisible = container.GetVisualDescendants().OfType<Panel>()
                    .Any(panel => panel.Classes.Contains("SubjectPoint") && panel.Classes.Contains("Shown"));
            }
            container.Opacity = 1;
            Canvas.SetLeft(container, bounds.X);
            Canvas.SetTop(container, bounds.Y);
            _markerBounds.Add(bounds.Inflate(4));
        }
    }

    private void HandleSubjectMarkerTapped(object? sender, TappedEventArgs e)
    {
        if (sender is not Control { DataContext: SubjectMarker marker }) return;

        Session.ToggleSubjectMarkerCommand.Execute(marker);
        e.Handled = true;
    }

    private void HandleBackgroundTapped(object? sender, EventArgs e)
    {
        if (_isSending) return;

        // Adding context ends like the capsule's done action; a new question is dismissed.
        if (Session.Kind == AskSessionKind.Supplement) Session.SubmitCommand.Execute(null);
        else Session.DismissCommand.Execute(null);
    }

    private void HandleCapsuleFinished(object? sender, EventArgs e)
    {
        if (Session.Kind == AskSessionKind.Supplement) Session.SubmitCommand.Execute(null);
    }

    /// <summary>
    /// Clears the screen for the lasso: the card steps aside into the capsule at its slot.
    /// </summary>
    private void HandleLassoStarted(object? sender, EventArgs e)
    {
        _lassoGeneration++;
        _isLassoActive = true;
        Strategies.HideFlyout();
        SubjectMarkersControl.Opacity = 0.35;
        if (Session.Kind != AskSessionKind.Ask) return;

        Card.Opacity = 0;
        Card.RenderTransform = GetEntranceTransform();
        Card.IsHitTestVisible = false;
        Capsule.IsVisible = true;
        Capsule.IsPicking = false;
        Capsule.Opacity = 1;
        Capsule.RenderTransform = TransformOperations.Identity;
    }

    private void HandleLassoCompleted(object? sender, IReadOnlyList<Point> outline) =>
        CompleteLassoAsync(outline).Detach(_exceptionHandler);

    private async Task CompleteLassoAsync(IReadOnlyList<Point> outline)
    {
        var generation = _lassoGeneration;
        Lasso.FadeOut();
        try
        {
            if (outline.Count > 0)
            {
                var desktop = outline.Select(point => new Point(ScreenBounds.X + point.X * Scale, ScreenBounds.Y + point.Y * Scale)).ToList();
                await Session.AddRegionAsync(desktop);
            }
        }
        finally
        {
            // A slow picker can finish after the user has already started the next stroke.
            if (generation == _lassoGeneration && !_stopFlights.Task.IsCompleted)
            {
                _isLassoActive = false;
                SubjectMarkersControl.Opacity = 1;
                if (_pendingFlights == 0) RestoreCard();
            }
        }
    }

    private void RestoreCard()
    {
        if (Session.Kind != AskSessionKind.Ask || _isLassoActive || _isSending || _isDismissing || !IsVisible) return;

        Capsule.Opacity = 0;
        Capsule.RenderTransform = GetEntranceTransform();
        Capsule.IsVisible = false;
        Card.IsHitTestVisible = true;
        Card.Opacity = 1;
        Card.RenderTransform = TransformOperations.Identity;
    }

    /// <summary>
    /// Moves a uniformly scaled thumbnail directly to the new attachment or capsule. The selected
    /// outline flashes once. The input and capsule stay at their normal sizes throughout.
    /// </summary>
    private void HandleAttachmentAdded(object? sender, AttachmentAddedEventArgs e)
    {
        if (_stopFlights.Task.IsCompleted || !IsVisible) return;

        var source = AssistantLayout.ToLocal(e.SourceBounds.Intersect(ScreenBounds), ScreenBounds, Scale);
        if (source.Width < 1 || source.Height < 1) return;

        FlashOutline(source);

        if (Session.Capture?.Crop(e.SourceBounds) is not { } crop) return;

        Bitmap thumbnail;
        using (crop) thumbnail = ScreenCapture.ToThumbnail(crop, (int)Math.Ceiling(ThumbnailMaximumSize * RenderScaling));

        // The flight starts after the next layout pass, which places the new attachment chip.
        _pendingFlights++;
        Dispatcher.UIThread.Post(() => FlyAsync(thumbnail, source, e.Attachment).Detach(_exceptionHandler), DispatcherPriority.Loaded);
    }

    private async Task FlyAsync(Bitmap thumbnail, Rect source, ChatAttachment attachment)
    {
        try
        {
            if (_stopFlights.Task.IsCompleted || !IsVisible) return;

            var factor = Math.Min(1d, ThumbnailMaximumSize / Math.Max(source.Width, source.Height));
            var size = source.Size * factor;
            if (!Session.Chat.ChatAttachments.Contains(attachment)) return;
            var target = GetFlightTarget(attachment);
            var endScale = Math.Min(1d, Math.Min(target.Width / size.Width, target.Height / size.Height));
            var movement = new MatrixTransform();
            var image = new Border
            {
                Width = size.Width,
                Height = size.Height,
                CornerRadius = new CornerRadius(12),
                ClipToBounds = true,
                BoxShadow = BoxShadows.Parse("0 4 12 0 #40000000"),
                Background = new ImageBrush(thumbnail) { Stretch = Stretch.Uniform },
                RenderTransformOrigin = RelativePoint.TopLeft,
                RenderTransform = movement
            };
            var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            TimeSpan? start = null;
            Move(0);
            FlightLayer.Children.Add(image);
            RequestAnimationFrame(OnFrame);
            await Task.WhenAny(completion.Task, _stopFlights.Task, Task.Delay(FlightDuration + TimeSpan.FromMilliseconds(160)));
            completion.TrySetResult();
            FlightLayer.Children.Remove(image);

            void OnFrame(TimeSpan timestamp)
            {
                if (_stopFlights.Task.IsCompleted || completion.Task.IsCompleted) return;
                if (!Session.IsDraftCurrent || !Session.Chat.ChatAttachments.Contains(attachment))
                {
                    completion.TrySetResult();
                    return;
                }

                start ??= timestamp;
                var time = Math.Clamp((timestamp - start.Value) / FlightDuration, 0d, 1d);
                Move(time);
                if (time < 1) RequestAnimationFrame(OnFrame);
                else completion.TrySetResult();
            }

            void Move(double time)
            {
                var progress = time * time * (3 - 2 * time);
                var center = source.Center + (target.Center - source.Center) * progress;
                var scale = 1 + (endScale - 1) * progress;
                movement.Matrix = Matrix.CreateScale(scale, scale) *
                    Matrix.CreateTranslation(center.X - size.Width * scale / 2, center.Y - size.Height * scale / 2);
                image.Opacity = Math.Min(1, (1 - time) * 4);
            }
        }
        finally
        {
            thumbnail.Dispose();
            _pendingFlights--;
            if (_pendingFlights == 0 && !_isLassoActive) RestoreCard();
        }
    }

    /// <summary>
    /// Returns where a flying thumbnail lands: the corresponding attachment chip, the attachment row, or the capsule's Evy.
    /// </summary>
    private Rect GetFlightTarget(ChatAttachment attachment)
    {
        if (Capsule.IsVisible)
        {
            var capsule = GetCapsuleRect();
            return Capsule.AvatarBounds.Translate(new Vector(capsule.X, capsule.Y));
        }

        if (AttachmentChips.IsVisible && AttachmentChips.Bounds is { Width: > 0, Height: > 0 } &&
            AttachmentChips.TranslatePoint(default, RootPanel) is { } chips)
        {
            var row = new Rect(chips, AttachmentChips.Bounds.Size);
            var items = AttachmentItems.GetVisualDescendants().OfType<ChatAttachmentItemsPresenter>().FirstOrDefault();
            var chip = items?.ContainerFromItem(attachment);
            if (chip?.TranslatePoint(default, RootPanel) is { } position)
            {
                var bounds = new Rect(position, chip.Bounds.Size);
                if (row.Intersects(bounds)) return row.Intersect(bounds);
            }

            return new Rect(row.X, row.Y, Math.Min(row.Width, 120), row.Height);
        }

        var card = Card.Bounds;
        return new Rect(card.X + 16, card.Y + 8, 40, 40);
    }

    private void FlashOutline(Rect bounds)
    {
        var outline = new Border
        {
            Classes = { "SubjectFlash" },
            Width = bounds.Width,
            Height = bounds.Height,
            Opacity = 0
        };
        Canvas.SetLeft(outline, bounds.X);
        Canvas.SetTop(outline, bounds.Y);
        FlightLayer.Children.Insert(0, outline);

        TimeSpan? start = null;
        RequestAnimationFrame(OnFrame);

        void OnFrame(TimeSpan timestamp)
        {
            if (_stopFlights.Task.IsCompleted) return;

            start ??= timestamp;
            var progress = Math.Clamp((timestamp - start.Value) / OutlineFlashDuration, 0d, 1d);
            outline.Opacity = progress < 0.3 ? progress / 0.3 : (1 - progress) / 0.7;
            if (progress < 1) RequestAnimationFrame(OnFrame);
            else FlightLayer.Children.Remove(outline);
        }
    }

    /// <summary>
    /// Offsets the card toward its nearest screen edge, where it enters from and leaves to.
    /// </summary>
    private ITransform GetEntranceTransform() =>
        TransformOperations.Parse(_isTopPlacement ? $"translateY(-{EntranceOffset}px)" : $"translateY({EntranceOffset}px)");
}
