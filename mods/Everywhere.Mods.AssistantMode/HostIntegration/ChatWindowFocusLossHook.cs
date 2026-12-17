using System.Reflection;
using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CommunityToolkit.Mvvm.Messaging;
using Everywhere.Extensions;
using Everywhere.Interop;
using Everywhere.Messages;
using Everywhere.Views;
using Microsoft.Extensions.Logging;
using MonoMod.RuntimeDetour;

namespace Everywhere.Mods.AssistantMode.HostIntegration;

/// <summary>
/// Reports when the host chat window hides itself because it lost focus, so the assistant can collapse it into the
/// capsule instead of letting it vanish.
/// </summary>
/// <remarks>
/// <para>
/// Host integration #2 (see HostIntegration.md). The chat window hides on focus loss inside its protected
/// <c>OnLostFocus</c> override and raises nothing that distinguishes that from Escape, the close button or a
/// capture. A detour around the override observes the window's effective visibility immediately before and after
/// the original runs; only a visible window that the original hid is reported. Every other path is untouched.
/// </para>
/// <para>
/// On Linux/Wayland, Avalonia's Wayland backend raises <see cref="WindowBase.Deactivated"/> when focus moves to an
/// external application without clearing logical focus, so <c>OnLostFocus</c> never runs for external focus loss.
/// There this integration also observes <see cref="WindowBase.Deactivated"/> after a short debounce and, when every
/// host guard passes (unpinned, no open popups, dialogs or file/link pickers) and the mod wants to collapse, cloaks
/// the chat window via <see cref="CloakChatWindowMessage"/> and reports the hide. When the mod's collapse setting is
/// off, <c>shouldObserve</c> returns <see langword="false"/> and the chat window is left untouched.
/// </para>
/// <para>
/// The detour uses the host's MonoMod runtime and only delegate types from the base library, so no generated code
/// refers to this collectible assembly. Disposing removes the detour and unsubscribes every event and timer. All
/// callbacks run on the UI thread and failures are logged rather than propagated into the host.
/// </para>
/// </remarks>
public sealed class ChatWindowFocusLossHook : IDisposable
{
    private static readonly TimeSpan DeactivationDelay = TimeSpan.FromMilliseconds(150);
    private static readonly TimeSpan ActiveWindowProbeTimeout = TimeSpan.FromMilliseconds(120);
    private static readonly TimeSpan InitialActivationGracePeriod = TimeSpan.FromMilliseconds(350);

    private readonly ChatWindow _chatWindow;
    private readonly IWindowHelper _windowHelper;
    private readonly HyprlandIpc? _hyprland;
    private readonly Func<PixelRect, Rect?>? _toHyprlandLayout;
    private readonly Func<ChatWindow, bool> _shouldObserve;
    private readonly Action<ChatWindow, PixelRect> _hidden;
    private readonly ILogger _logger;
    private readonly Hook? _hook;
    private readonly DispatcherTimer? _deactivateTimer;
    private DateTime _firstActivatedAtUtc;
    private int _focusGeneration;
    private int _pendingGeneration;
    private bool _awaitingInitialActivation;
    private bool _recoveredInitialFocus;
    private bool _isCloakingFromDeactivation;
    private bool _isDisposed;

    private ChatWindowFocusLossHook(
        ChatWindow chatWindow,
        IWindowHelper windowHelper,
        HyprlandIpc? hyprland,
        Func<PixelRect, Rect?>? toHyprlandLayout,
        Func<ChatWindow, bool> shouldObserve,
        Action<ChatWindow, PixelRect> hidden,
        ILogger logger,
        MethodInfo? target)
    {
        _chatWindow = chatWindow;
        _windowHelper = windowHelper;
        _hyprland = hyprland;
        _toHyprlandLayout = toHyprlandLayout;
        _shouldObserve = shouldObserve;
        _hidden = hidden;
        _logger = logger;
        if (target is not null)
        {
            _hook = new Hook(target, new Action<Action<ChatWindow, FocusChangedEventArgs>, ChatWindow, FocusChangedEventArgs>(Detour));
        }

        if (OperatingSystem.IsLinux())
        {
            _deactivateTimer = new DispatcherTimer { Interval = DeactivationDelay };
            _deactivateTimer.Tick += HandleDeactivateTick;
            _chatWindow.Activated += HandleActivated;
            _chatWindow.Deactivated += HandleDeactivated;
            _chatWindow.PropertyChanged += HandleChatWindowPropertyChanged;
        }
    }

    /// <summary>
    /// Installs the detour (and on Linux, the deactivation fallback), or returns <see langword="null"/> when neither
    /// could be attached.
    /// </summary>
    /// <param name="chatWindow">The host chat window.</param>
    /// <param name="windowHelper">Reports the chat window's effective visibility.</param>
    /// <param name="hyprland">Optional Hyprland IPC connection for immediate external-focus detection.</param>
    /// <param name="toHyprlandLayout">Converts desktop bounds to Hyprland logical layout coordinates.</param>
    /// <param name="shouldObserve">
    /// Runs before the chat window handles the focus loss and returns whether a resulting hide should be reported.
    /// </param>
    /// <param name="hidden">Receives the chat window and its bounds in desktop coordinates before it was hidden.</param>
    /// <param name="logger">Receives installation and callback failures.</param>
    public static ChatWindowFocusLossHook? TryInstall(
        ChatWindow chatWindow,
        IWindowHelper windowHelper,
        HyprlandIpc? hyprland,
        Func<PixelRect, Rect?>? toHyprlandLayout,
        Func<ChatWindow, bool> shouldObserve,
        Action<ChatWindow, PixelRect> hidden,
        ILogger logger)
    {
        var target = typeof(ChatWindow).GetMethod(
            "OnLostFocus",
            BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly,
            [typeof(FocusChangedEventArgs)]);
        if (target is null)
        {
            logger.LogWarning("Assistant mode could not find ChatWindow.OnLostFocus; the chat window will not collapse into the capsule on logical focus loss.");
            if (!OperatingSystem.IsLinux()) return null;
        }

        try
        {
            return new ChatWindowFocusLossHook(chatWindow, windowHelper, hyprland, toHyprlandLayout, shouldObserve, hidden, logger, target);
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Assistant mode could not hook ChatWindow.OnLostFocus; the chat window will not collapse into the capsule.");
            return null;
        }
    }

    /// <summary>
    /// Cancels any pending deactivation collapse, for example after an assistant transition has just presented the
    /// chat window.
    /// </summary>
    public void ForgetFocusLoss()
    {
        _focusGeneration++;
        _deactivateTimer?.Stop();
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_isDisposed) return;

        _isDisposed = true;
        _focusGeneration++;
        Dispatcher.UIThread.Invoke(() =>
        {
            if (_deactivateTimer is not null)
            {
                _deactivateTimer.Stop();
                _deactivateTimer.Tick -= HandleDeactivateTick;
                _chatWindow.Activated -= HandleActivated;
                _chatWindow.Deactivated -= HandleDeactivated;
                _chatWindow.PropertyChanged -= HandleChatWindowPropertyChanged;
            }
        });
        _hook?.Dispose();
    }

    private void HandleChatWindowPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property != Visual.IsVisibleProperty || !e.GetNewValue<bool>()) return;

        _awaitingInitialActivation = true;
        _recoveredInitialFocus = false;
    }

    private void HandleActivated(object? sender, EventArgs e)
    {
        if (_awaitingInitialActivation)
        {
            _awaitingInitialActivation = false;
            _firstActivatedAtUtc = DateTime.UtcNow;
        }

        _focusGeneration++;
        _deactivateTimer?.Stop();
    }

    private void HandleDeactivated(object? sender, EventArgs e)
    {
        if (_isDisposed || _deactivateTimer is null) return;

        var generation = ++_focusGeneration;
        if (_awaitingInitialActivation || DateTime.UtcNow - _firstActivatedAtUtc < InitialActivationGracePeriod)
        {
            // When the host itself shows the chat window on Hyprland (for example via its shortcut) while a stale
            // touch pointer rests over another window, mapping and placing the surface can bounce focus away right
            // after first activation. Recover focus once instead of immediately collapsing the window the user just opened.
            if (_hyprland is { } hyprlandForRecovery && !_recoveredInitialFocus && CanCollapseDeactivatedWindow() &&
                _chatWindow.IsWindowPinned is false)
            {
                _recoveredInitialFocus = true;
                RecoverInitialFocusAsync(hyprlandForRecovery, generation).Detach(_logger.ToExceptionHandler());
            }

            return;
        }

        _pendingGeneration = generation;
        _deactivateTimer.Stop();
        _deactivateTimer.Start();

        // On Hyprland, if an external process took focus while the stale pointer sits inside the topmost chat window,
        // collapse before the host's 60 ms topmost raise pass steals focus back.
        if (_hyprland is { } hyprland && CanCollapseDeactivatedWindow())
        {
            TryCollapseIfExternalActiveAsync(hyprland, generation).Detach(_logger.ToExceptionHandler());
        }
    }

    private async Task RecoverInitialFocusAsync(HyprlandIpc hyprland, int generation)
    {
        await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.Loaded);
        if (_isDisposed || generation != _focusGeneration || !_windowHelper.GetEffectiveVisible(_chatWindow)) return;

        var bounds = new PixelRect(_chatWindow.Position, PixelSize.FromSize(_chatWindow.Bounds.Size, _chatWindow.DesktopScaling));
        if (bounds.Width <= 0 || bounds.Height <= 0) return;

        var layout = _toHyprlandLayout?.Invoke(bounds) ?? new Rect(bounds.X, bounds.Y, bounds.Width, bounds.Height);
        try
        {
            using var timeout = new CancellationTokenSource(ActiveWindowProbeTimeout);
            await HyprlandPointer.MoveIntoAsync(hyprland, layout, timeout.Token);
        }
        catch (Exception exception) when (exception is IOException or System.Net.Sockets.SocketException or System.Text.Json.JsonException or
                                              InvalidOperationException or KeyNotFoundException or OperationCanceledException)
        {
            _logger.LogDebug(exception, "Assistant mode could not move the Hyprland pointer into the newly shown chat window.");
        }

        if (_isDisposed || generation != _focusGeneration || !_windowHelper.GetEffectiveVisible(_chatWindow)) return;

        _windowHelper.BringToForeground(_chatWindow);
    }

    private async Task TryCollapseIfExternalActiveAsync(HyprlandIpc hyprland, int generation)
    {
        using var timeout = new CancellationTokenSource(ActiveWindowProbeTimeout);
        var isExternal = await HyprlandPointer.IsExternalWindowActiveAsync(hyprland, timeout.Token);
        if (!isExternal || _isDisposed || generation != _focusGeneration) return;

        TryCollapseDeactivatedWindow(generation);
    }

    private void HandleDeactivateTick(object? sender, EventArgs e)
    {
        _deactivateTimer?.Stop();
        TryCollapseDeactivatedWindow(_pendingGeneration);
    }

    private bool CanCollapseDeactivatedWindow() =>
        !_isDisposed &&
        _windowHelper.GetEffectiveVisible(_chatWindow) &&
        !_chatWindow.IsActive &&
        !_chatWindow.ViewModel.IsPickingFiles &&
        GetActiveLinkPickers(_chatWindow) == 0 &&
        !_windowHelper.AnyModelDialogOpened(_chatWindow) &&
        !HasOpenPopup(_chatWindow);

    private void TryCollapseDeactivatedWindow(int generation)
    {
        if (_isDisposed || generation != _focusGeneration) return;

        try
        {
            if (!CanCollapseDeactivatedWindow()) return;
            if (!_shouldObserve(_chatWindow)) return;

            _focusGeneration++;
            _deactivateTimer?.Stop();
            var bounds = new PixelRect(_chatWindow.Position, PixelSize.FromSize(_chatWindow.Bounds.Size, _chatWindow.DesktopScaling));
            _isCloakingFromDeactivation = true;
            try
            {
                WeakReferenceMessenger.Default.Send(new CloakChatWindowMessage(true));
            }
            finally
            {
                _isCloakingFromDeactivation = false;
            }

            if (!_windowHelper.GetEffectiveVisible(_chatWindow)) _hidden(_chatWindow, bounds);
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Assistant mode could not collapse the deactivated chat window into the capsule.");
        }
    }

    private void Detour(Action<ChatWindow, FocusChangedEventArgs> original, ChatWindow window, FocusChangedEventArgs e)
    {
        if (_isCloakingFromDeactivation)
        {
            original(window, e);
            return;
        }

        var shouldObserve = false;
        var bounds = default(PixelRect);
        try
        {
            shouldObserve = _windowHelper.GetEffectiveVisible(window) && _shouldObserve(window);
            if (shouldObserve) bounds = new PixelRect(window.Position, PixelSize.FromSize(window.Bounds.Size, window.DesktopScaling));
        }
        catch (Exception exception)
        {
            _logger.LogDebug(exception, "Assistant mode could not observe the chat window before it lost focus.");
        }

        original(window, e);
        if (!shouldObserve) return;

        try
        {
            if (!_windowHelper.GetEffectiveVisible(window))
            {
                _focusGeneration++;
                _deactivateTimer?.Stop();
                _hidden(window, bounds);
            }
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Assistant mode could not collapse the chat window into the capsule.");
        }
    }

    private static bool HasOpenPopup(ChatWindow window) =>
        window.GetLogicalDescendants().OfType<Popup>().Any(static popup => popup.IsOpen) ||
        window.GetVisualDescendants().OfType<Popup>().Any(static popup => popup.IsOpen);

    private static int GetActiveLinkPickers(ChatWindow chatWindow)
    {
        try
        {
            return ActiveLinkPickers(chatWindow);
        }
        catch
        {
            return 0;
        }
    }

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_activeLinkPickers")]
    private static extern ref int ActiveLinkPickers(ChatWindow chatWindow);
}
