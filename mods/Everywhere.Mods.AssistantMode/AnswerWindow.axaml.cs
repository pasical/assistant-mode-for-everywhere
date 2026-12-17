using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Platform;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Everywhere.Chat.Links;
using Everywhere.Interop;
using Everywhere.Extensions;
using Everywhere.Common;
using Everywhere.Mods.AssistantMode.HostIntegration;
using Everywhere.ViewModels;
using Everywhere.Views;

namespace Everywhere.Mods.AssistantMode;

/// <summary>
/// Presents the conversation in a compact window docked at one of the six assistant slots: the host's message list
/// and composer, with only a drag handle, pin, expand and an overflow menu above them.
/// </summary>
/// <remarks>
/// <para>
/// The window shares the host's <see cref="ChatWindowViewModel"/>, so the answer window, the expanded chat window and
/// the capsule always show the same chat and draft. Its size and position are chosen by the controller from the
/// screen; the user cannot resize it and moves it only by dragging the header to another slot.
/// </para>
/// <para>
/// Losing focus while unpinned raises <see cref="CollapseRequested"/> after a short delay, so focus moving into one
/// of the window's own popups or the host's file picker does not collapse it.
/// </para>
/// </remarks>
public sealed partial class AnswerWindow : VisualElementOverlayWindow
{
    /// <summary>
    /// Defines the <see cref="IsPinned"/> property.
    /// </summary>
    public static readonly StyledProperty<bool> IsPinnedProperty =
        AvaloniaProperty.Register<AnswerWindow, bool>(nameof(IsPinned));

    /// <summary>
    /// Gets or sets whether the window stays open when it loses focus.
    /// </summary>
    public bool IsPinned
    {
        get => GetValue(IsPinnedProperty);
        set => SetValue(IsPinnedProperty, value);
    }

    /// <summary>
    /// Gets the shared chat view model.
    /// </summary>
    public ChatWindowViewModel ViewModel { get; }

    /// <summary>
    /// Gets the bounds the window was last placed at, in platform desktop coordinates.
    /// </summary>
    public PixelRect PanelBounds { get; private set; }

    /// <summary>
    /// Gets the gesture that reports drags on the header, which dock the window elsewhere.
    /// </summary>
    public DockDragGesture DragGesture { get; }

    private FlyoutBase? MoreFlyout => MoreButton.Flyout;

    /// <summary>
    /// Occurs when the user asks for the full chat window.
    /// </summary>
    public event EventHandler? ExpandRequested;

    /// <summary>
    /// Occurs when the user asks to add visual context from the screen.
    /// </summary>
    public event EventHandler? SupplementRequested;

    /// <summary>
    /// Occurs when the user asks for the chat history, which the full chat window presents.
    /// </summary>
    public event EventHandler? HistoryRequested;

    /// <summary>
    /// Occurs when the user closes the assistant.
    /// </summary>
    public event EventHandler? CloseRequested;

    /// <summary>
    /// Occurs when the unpinned window has lost focus to another application.
    /// </summary>
    public event EventHandler? CollapseRequested;

    /// <summary>
    /// Occurs when the platform reports that an on-screen keyboard appeared, moved or disappeared, with its bounds in
    /// desktop coordinates or <see langword="null"/> when it is hidden.
    /// </summary>
    public event EventHandler<PixelRect?>? KeyboardChanged;

    private static readonly TimeSpan FocusLossDelay = TimeSpan.FromMilliseconds(150);
    private static readonly TimeSpan ActiveWindowProbeTimeout = TimeSpan.FromMilliseconds(120);

    private readonly IWindowHelper _windowHelper;
    private readonly HyprlandIpc? _hyprland;
    private IInputPane? _inputPane;
    private int _focusGeneration;
    private AnswerWindowRouting? _presentation;

    /// <summary>
    /// Creates the window. It is configured by <see cref="PlaceAt"/> and shown by <see cref="PresentAsync"/>.
    /// </summary>
    /// <param name="viewModel">The shared chat view model.</param>
    /// <param name="windowHelper">Applies the overlay window properties.</param>
    /// <param name="linkInteraction">Opens links in messages, or <see langword="null"/> when the host has none.</param>
    /// <param name="hyprland">Optional Hyprland IPC connection for immediate external-focus detection.</param>
    public AnswerWindow(
        ChatWindowViewModel viewModel,
        IWindowHelper windowHelper,
        ChatLinkInteraction? linkInteraction,
        HyprlandIpc? hyprland = null)
    {
        ViewModel = viewModel;
        _windowHelper = windowHelper;
        _hyprland = hyprland;
        DataContext = viewModel;
        InitializeComponent();

        PanelBorder.CornerRadius = new CornerRadius(AssistantLayout.PanelCornerRadius);

        // Message links resolve their handler from the hosting top level, as in the host's own windows.
        if (linkInteraction is not null) SetValue(ChatLinkInteraction.InteractionProperty, linkInteraction);

        // Keep actions reachable on small screens and leave a visible part of the conversation
        // when long drafts, attachments and the approval warning all share the composer.
        SizeChanged += (_, e) =>
        {
            ComposerScroll.MaxHeight = Math.Max(0, e.NewSize.Height - Header.Height - 52);
            MenuScroll.MaxHeight = Math.Max(120, e.NewSize.Height - Header.Height);
        };
        RequestHost.PropertyChanged += (_, e) =>
        {
            if (e.Property == ContentControl.ContentProperty) RequestScroll.Offset = default;
        };

        DragGesture = new DockDragGesture(Header);
        ExpandButton.Click += (_, _) => ExpandRequested?.Invoke(this, EventArgs.Empty);
        AddContextButton.Click += (_, _) => SupplementRequested?.Invoke(this, EventArgs.Empty);
        HistoryButton.Click += (_, _) =>
        {
            MoreFlyout?.Hide();
            HistoryRequested?.Invoke(this, EventArgs.Empty);
        };
        CloseButton.Click += (_, _) =>
        {
            MoreFlyout?.Hide();
            CloseRequested?.Invoke(this, EventArgs.Empty);
        };
        foreach (var button in new[] { NewChatButton, TemporaryChatButton, AttachFileButton, PasteButton })
        {
            button.AddHandler(Button.ClickEvent, (_, _) => MoreFlyout?.Hide(), RoutingStrategies.Bubble, handledEventsToo: true);
        }

        Activated += (_, _) => _focusGeneration++;
        Deactivated += HandleDeactivated;
        AddHandler(KeyDownEvent, HandleKeyDown, RoutingStrategies.Tunnel);
    }

    /// <summary>
    /// Sizes and positions the hidden window at desktop bounds.
    /// </summary>
    public void PlaceAt(PixelRect bounds)
    {
        OverlayWindows.Place(this, _windowHelper, bounds, isInteractive: true, canActivate: true);
        ApplyPinLayer();
        PanelBounds = bounds;
    }

    /// <summary>
    /// Shows the window at its placed bounds and focuses the composer once the surface is in place.
    /// </summary>
    /// <param name="shouldFocusInput">Whether the composer takes keyboard focus, which opens a touch keyboard.</param>
    public async Task PresentAsync(bool shouldFocusInput)
    {
        OverlayWindows.ShowAt(this, PanelBounds);
        _windowHelper.RaiseWindow(this);
        _windowHelper.BringToForeground(this);
        await OverlayWindows.WaitForPlacementAsync(this, PanelBounds);
        if (!IsVisible) return;

        _windowHelper.BringToForeground(this);
        if (shouldFocusInput) InputArea.Focus();
    }

    /// <summary>
    /// Renders the panel into a bitmap for a transition.
    /// </summary>
    public RenderTargetBitmap? Snapshot() => OverlayWindows.Snapshot(PanelBorder);

    /// <summary>
    /// Drops a pending collapse for a focus loss the assistant caused itself, such as the stage taking focus while it
    /// covers the screen during a drag.
    /// </summary>
    public void ForgetFocusLoss() => _focusGeneration++;

    /// <summary>
    /// Closes every popup the window owns, before it is hidden or snapshotted.
    /// </summary>
    public void HidePopups()
    {
        MoreFlyout?.Hide();
        Strategies.HideFlyout();
    }

    /// <inheritdoc />
    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);

        // Platforms without an on-screen keyboard report no input pane, or never raise its event.
        if (_inputPane is not null) _inputPane.StateChanged -= HandleInputPaneStateChanged;
        _inputPane = InputPane;
        if (_inputPane is not null) _inputPane.StateChanged += HandleInputPaneStateChanged;
        ReportKeyboard(_inputPane?.State == InputPaneState.Open ? _inputPane.OccludedRect : default);
    }

    /// <inheritdoc />
    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);

        // Like the host chat window, stop view-owned loading while hidden; the chat itself keeps running.
        if (change.Property == IsVisibleProperty)
        {
            ChatMessages.SetViewportActive(IsVisible);
            if (IsVisible)
            {
                try
                {
                    _presentation ??= new AnswerWindowRouting(ViewModel, this, Dialogs, Toasts);
                }
                catch (MissingFieldException exception)
                {
                    Serilog.Log.Warning(exception, "Assistant mode cannot redirect shared chat dialogs on this host.");
                }
            }
            else
            {
                if (_inputPane is not null) _inputPane.StateChanged -= HandleInputPaneStateChanged;
                _inputPane = null;
                KeyboardChanged?.Invoke(this, null);
                ReleasePresentation();
            }
        }
        else if (change.Property == IsPinnedProperty) ApplyPinLayer();
    }

    /// <summary>
    /// Keeps an unpinned answer window off Hyprland's topmost re-raise list on Linux so the host's 60 ms focus-change
    /// raise pass cannot steal focus back from an external application the user just tapped while the stale pointer
    /// sits inside this window. When pinned, the window stays topmost above other windows.
    /// </summary>
    /// <remarks>
    /// Sets <see cref="Avalonia.Controls.WindowBase.Topmost"/> directly instead of calling
    /// <see cref="IWindowHelper.SetWindowProperties"/>, because the Linux helper re-initializes overlay windows as
    /// non-activating and click-through when those arguments are omitted.
    /// </remarks>
    private void ApplyPinLayer()
    {
        if (!OperatingSystem.IsLinux()) return;

        Topmost = IsPinned;
        if (IsPinned && IsVisible) _windowHelper.RaiseWindow(this);
    }

    /// <inheritdoc />
    protected override void OnClosing(WindowClosingEventArgs e)
    {
        base.OnClosing(e);

        // The overlay base class rejects user-initiated closing; the controller closes the window programmatically.
        if (e.IsProgrammatic) e.Cancel = false;
    }

    private void ReleasePresentation()
    {
        _presentation?.Dispose();
        _presentation = null;
        Dialogs.CloseAll();
    }

    /// <inheritdoc />
    protected override void OnClosed(EventArgs e)
    {
        if (_inputPane is not null) _inputPane.StateChanged -= HandleInputPaneStateChanged;
        ReleasePresentation();
        RequestHost.ItemsSource = null;
        DragGesture.Dispose();
        ChatMessages.SetViewportActive(false);
        base.OnClosed(e);
    }

    private void HandleInputPaneStateChanged(object? sender, InputPaneStateEventArgs e)
    {
        ReportKeyboard(e.NewState == InputPaneState.Open ? e.EndRect : default);
    }

    private void ReportKeyboard(Rect occluded)
    {
        if (occluded is not { Width: > 0, Height: > 0 })
        {
            KeyboardChanged?.Invoke(this, null);
            return;
        }

        // The occluded rectangle is relative to this window; the controller lays out in desktop coordinates.
        var topLeft = this.PointToScreen(occluded.TopLeft);
        var bottomRight = this.PointToScreen(occluded.BottomRight);
        KeyboardChanged?.Invoke(this, new PixelRect(topLeft, bottomRight));
    }

    private void HandleDeactivated(object? sender, EventArgs e)
    {
        var generation = ++_focusGeneration;
        if (_hyprland is { } hyprland && CanCollapseAfterDeactivation())
        {
            TryCollapseIfExternalActiveAsync(hyprland, generation).Detach(IExceptionHandler.DangerouslyIgnoreAllException);
        }

        DispatcherTimer.RunOnce(
            () => TryCollapseAfterDeactivation(generation),
            FocusLossDelay);
    }

    private async Task TryCollapseIfExternalActiveAsync(HyprlandIpc hyprland, int generation)
    {
        using var timeout = new CancellationTokenSource(ActiveWindowProbeTimeout);
        var isExternal = await HyprlandPointer.IsExternalWindowActiveAsync(hyprland, timeout.Token);
        if (!isExternal || generation != _focusGeneration) return;

        TryCollapseAfterDeactivation(generation);
    }

    private bool CanCollapseAfterDeactivation() =>
        IsVisible && !IsActive && !IsPinned && !ViewModel.IsPickingFiles &&
        RequestHost.Content is null && !IsInputComposing() && !HasOpenPopup() && !_windowHelper.AnyModelDialogOpened(this);

    private void TryCollapseAfterDeactivation(int generation)
    {
        if (generation != _focusGeneration || !CanCollapseAfterDeactivation()) return;

        _focusGeneration++;
        CollapseRequested?.Invoke(this, EventArgs.Empty);
    }

    private bool HasOpenPopup() =>
        Dialogs.IsDialogOpen || Strategies.IsFlyoutOpen || MoreFlyout?.IsOpen == true ||
        this.GetLogicalDescendants().OfType<Popup>().Any(static popup => popup.IsOpen) ||
        this.GetVisualDescendants().OfType<Popup>().Any(static popup => popup.IsOpen);

    /// <summary>
    /// Closes on Escape, as the host chat window hides on Escape. The handler tunnels because the input editor
    /// handles Escape itself; it leaves Escape to the IME while a composition is in progress.
    /// </summary>
    private void HandleKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Handled || e.Key != Key.Escape || e.KeyModifiers != KeyModifiers.None) return;
        if (IsInputComposing() || HasOpenPopup() || RequestHost.Content is not null) return;

        CloseRequested?.Invoke(this, EventArgs.Empty);
        e.Handled = true;
    }

    private bool IsInputComposing() => ImeComposition.IsComposing(this);
}
