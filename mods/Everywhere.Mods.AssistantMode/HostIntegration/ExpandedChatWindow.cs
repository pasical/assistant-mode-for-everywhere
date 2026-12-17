using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.Messaging;
using Everywhere.Common;
using Everywhere.Configuration;
using Everywhere.Interop;
using Everywhere.Messages;
using Everywhere.Views;

namespace Everywhere.Mods.AssistantMode.HostIntegration;

/// <summary>
/// Opens the host chat window as the assistant's expanded form: larger than the answer window, independent of the
/// chat window's remembered size, at the current dock anchor.
/// </summary>
/// <remarks>
/// <para>
/// Host integration #3 (see HostIntegration.md). The chat window remembers its last position and size
/// through the host's window placement storage, which saves on every move and resize, and sizes itself from a
/// private flag that records whether the user resized it. Expanding writes both, so the placement, the flag and the
/// stored value are captured first and restored as soon as the chat window is hidden again by any path: the shrink
/// button, focus loss, Escape, the close button or a hide request. While expanded, the user may move and resize the
/// window freely.
/// </para>
/// <para>
/// All members belong to the UI thread.
/// </para>
/// </remarks>
public sealed class ExpandedChatWindow : IDisposable, IRecipient<CloakChatWindowMessage>
{
    /// <summary>
    /// Gets whether the chat window is currently shown as the expanded assistant.
    /// </summary>
    public bool IsExpanded { get; private set; }

    /// <summary>
    /// Occurs after the expanded chat window was hidden and its placement restored.
    /// </summary>
    public event EventHandler? Restored;

    private const string PlacementStorageKey = "WindowPlacement." + nameof(ChatWindow);
    private readonly ChatWindow _chatWindow;
    private readonly IWindowHelper _windowHelper;
    private readonly IKeyValueStorage _storage;
    private SavedPlacement? _saved;
    private bool _isDisposed;

    /// <summary>
    /// Observes the chat window so an expansion can be undone when it is hidden.
    /// </summary>
    public ExpandedChatWindow(ChatWindow chatWindow, IWindowHelper windowHelper, IKeyValueStorage storage)
    {
        _chatWindow = chatWindow;
        _windowHelper = windowHelper;
        _storage = storage;
        WeakReferenceMessenger.Default.Register(this);
        chatWindow.AddHandler(InputElement.KeyDownEvent, HandleKeyDown, RoutingStrategies.Tunnel, handledEventsToo: true);
        chatWindow.Closing += HandleClosing;
        chatWindow.PropertyChanged += HandlePropertyChanged;
    }

    /// <summary>
    /// Shows the chat window at the expanded bounds. The chat it shows is the host's current chat.
    /// </summary>
    /// <param name="bounds">The expanded bounds in desktop coordinates.</param>
    /// <param name="scale">The target screen's desktop scaling.</param>
    public void Expand(PixelRect bounds, double scale)
    {
        if (!IsExpanded)
        {
            _saved = new SavedPlacement(
                _chatWindow.Position,
                _chatWindow.Width,
                _chatWindow.Height,
                _chatWindow.MinWidth,
                _chatWindow.MinHeight,
                _chatWindow.SizeToContent,
                _chatWindow.WindowStartupLocation,
                IsUserResized(_chatWindow),
                _storage.Get<WindowPlacement?>(PlacementStorageKey));
            IsExpanded = true;
        }

        _chatWindow.WindowStartupLocation = WindowStartupLocation.Manual;
        _chatWindow.SizeToContent = SizeToContent.Manual;
        IsUserResized(_chatWindow) = true;
        // Preserve the host minimum on normal displays, but never push the title bar or composer
        // off a smaller display or behind a docked keyboard.
        if (_saved is { } saved)
        {
            _chatWindow.MinWidth = Math.Min(saved.MinWidth, bounds.Width / scale);
            _chatWindow.MinHeight = Math.Min(saved.MinHeight, bounds.Height / scale);
        }
        _chatWindow.Width = bounds.Width / scale;
        _chatWindow.Height = bounds.Height / scale;
        _chatWindow.Position = bounds.Position;

        // A direct show request keeps the current chat; activation through the view model may start a new one.
        WeakReferenceMessenger.Default.Send(new CloakChatWindowMessage(false));
        // The first Show can constrain the native window before applying its requested client size.
        if (OperatingSystem.IsMacOS()) _chatWindow.UpdateLayout();
        if (_chatWindow.Position != bounds.Position) _chatWindow.Position = bounds.Position;
    }

    /// <summary>
    /// Restores the remembered placement if the expanded chat window is no longer visible.
    /// </summary>
    public void RestoreIfHidden()
    {
        if (!IsExpanded || _windowHelper.GetEffectiveVisible(_chatWindow)) return;

        IsExpanded = false;
        if (_saved is { } saved)
        {
            _chatWindow.WindowStartupLocation = saved.StartupLocation;
            _chatWindow.SizeToContent = saved.SizeToContent;
            IsUserResized(_chatWindow) = saved.IsUserResized;
            _chatWindow.MinWidth = saved.MinWidth;
            _chatWindow.MinHeight = saved.MinHeight;
            _chatWindow.Width = saved.Width;
            _chatWindow.Height = saved.Height;
            _chatWindow.Position = saved.Position;

            // Restoring the window above saved its placement again; put the remembered value back exactly.
            if (saved.StoredPlacement is { } placement) _storage.Set(PlacementStorageKey, placement);
            else _storage.Remove(PlacementStorageKey);
        }

        _saved = null;
        Restored?.Invoke(this, EventArgs.Empty);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_isDisposed) return;

        _isDisposed = true;
        Dispatcher.UIThread.Invoke(() =>
        {
            WeakReferenceMessenger.Default.Unregister<CloakChatWindowMessage>(this);
            _chatWindow.RemoveHandler(InputElement.KeyDownEvent, HandleKeyDown);
            _chatWindow.Closing -= HandleClosing;
            _chatWindow.PropertyChanged -= HandlePropertyChanged;

            // An expanded window left behind by an unload keeps the user's remembered placement.
            if (!IsExpanded) return;

            WeakReferenceMessenger.Default.Send(new CloakChatWindowMessage(true));
            RestoreIfHidden();
        });
    }

    /// <inheritdoc />
    void IRecipient<CloakChatWindowMessage>.Receive(CloakChatWindowMessage message)
    {
        // The chat window applies the request in its own handler; check once it has run.
        if (message.IsCloaked) Dispatcher.UIThread.Post(RestoreIfHidden, DispatcherPriority.Background);
    }

    private void HandleKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape) Dispatcher.UIThread.Post(RestoreIfHidden, DispatcherPriority.Background);
    }

    private void HandleClosing(object? sender, WindowClosingEventArgs e) => Dispatcher.UIThread.Post(RestoreIfHidden, DispatcherPriority.Background);

    private void HandlePropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == Visual.IsVisibleProperty && !_chatWindow.IsVisible) RestoreIfHidden();
    }

    /// <summary>
    /// Accesses the chat window's record of whether the user resized it, which decides whether it measures its content
    /// at its default size or at its current size.
    /// </summary>
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_isUserResized")]
    private static extern ref bool IsUserResized(ChatWindow chatWindow);

    private sealed record SavedPlacement(
        PixelPoint Position,
        double Width,
        double Height,
        double MinWidth,
        double MinHeight,
        SizeToContent SizeToContent,
        WindowStartupLocation StartupLocation,
        bool IsUserResized,
        WindowPlacement? StoredPlacement);
}
