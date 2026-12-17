using System.ComponentModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.Messaging;
using Everywhere.Configuration;
using Everywhere.Interop;
using Everywhere.Messages;
using Everywhere.Utilities;
using Microsoft.Extensions.Logging;

namespace Everywhere.Mods.AssistantMode;

/// <summary>
/// Connects external entry points to <see cref="AssistantController.Toggle"/>:
/// <list type="bullet">
/// <item>the dedicated global shortcut from <see cref="AssistantSettings.Shortcut"/>;</item>
/// <item>the <c>sylinko-everywhere://assistant</c> URL, which any launcher, panel button, gesture daemon or
/// automation tool can open. A second Everywhere process forwards the URL to the running instance.</item>
/// </list>
/// </summary>
/// <remarks>
/// Shortcut callbacks arrive on the input listener's thread and are posted to the UI thread. URL callbacks are
/// already delivered on the UI thread. New entry points should be added here and must also end in
/// <see cref="AssistantController.Toggle"/>.
/// </remarks>
public sealed class AssistantTriggers : IRecipient<ApplicationMessage>, IDisposable
{
    /// <summary>
    /// The URL host that opens assistant mode, as in <c>sylinko-everywhere://assistant</c>.
    /// </summary>
    public const string UrlHost = "assistant";

    private readonly CompositeKeyboardShortcut _shortcut;
    private readonly IShortcutListener _shortcutListener;
    private readonly AssistantController _controller;
    private readonly ILogger _logger;
    private readonly Lock _syncLock = new();
    private IDisposable? _mainSubscription;
    private IDisposable? _alternativeSubscription;
    private bool _isDisposed;

    /// <summary>
    /// Registers all entry points. Dispose the instance to unregister them.
    /// </summary>
    public AssistantTriggers(
        CompositeKeyboardShortcut shortcut,
        IShortcutListener shortcutListener,
        AssistantController controller,
        ILogger logger)
    {
        _shortcut = shortcut;
        _shortcutListener = shortcutListener;
        _controller = controller;
        _logger = logger;

        _shortcut.PropertyChanged += HandleShortcutChanged;
        RegisterShortcuts();
        WeakReferenceMessenger.Default.Register(this);
    }

    /// <summary>
    /// Returns whether a URL addresses assistant mode. Other URLs belong to other receivers and are ignored.
    /// </summary>
    public static bool IsAssistantUrl(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
        uri.Scheme.Equals(UrlProtocolCallbackMessage.Scheme, StringComparison.OrdinalIgnoreCase) &&
        uri.Host.Equals(UrlHost, StringComparison.OrdinalIgnoreCase);

    /// <inheritdoc />
    public void Receive(ApplicationMessage message)
    {
        if (message is not UrlProtocolCallbackMessage callback || !IsAssistantUrl(callback.Url)) return;

        _controller.Toggle();
    }

    /// <inheritdoc />
    public void Dispose()
    {
        WeakReferenceMessenger.Default.Unregister<ApplicationMessage>(this);
        _shortcut.PropertyChanged -= HandleShortcutChanged;
        using (_syncLock.EnterScope())
        {
            _isDisposed = true;
            DisposeHelper.DisposeToDefault(ref _mainSubscription);
            DisposeHelper.DisposeToDefault(ref _alternativeSubscription);
        }
    }

    private void HandleShortcutChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(CompositeKeyboardShortcut.IsEnabled) or
            nameof(CompositeKeyboardShortcut.Main) or
            nameof(CompositeKeyboardShortcut.Alternative))
        {
            RegisterShortcuts();
        }
    }

    private void RegisterShortcuts()
    {
        using var _ = _syncLock.EnterScope();

        if (_isDisposed) return;

        Register(_shortcut.Main, ref _mainSubscription);
        Register(_shortcut.Alternative, ref _alternativeSubscription);
    }

    private void Register(KeyboardShortcut shortcut, ref IDisposable? subscription)
    {
        DisposeHelper.DisposeToDefault(ref subscription);
        if (!_shortcut.IsEnabled || !shortcut.IsValid) return;

        try
        {
            subscription = _shortcutListener.Register(shortcut, () => Dispatcher.UIThread.Post(_controller.ToggleFromShortcut));
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "Failed to register the assistant mode shortcut {Shortcut}.", shortcut);
        }
    }
}
