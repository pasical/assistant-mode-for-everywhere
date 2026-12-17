using System.ComponentModel;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using Everywhere.AI;
using Everywhere.Chat;
using Everywhere.Interop;
using Everywhere.ProcessIsolation.Automation;
using Everywhere.StrategyEngine;
using Everywhere.TextSelection;
using Everywhere.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MonoMod.RuntimeDetour;

namespace Everywhere.Mods.AssistantMode.HostIntegration;

/// <summary>
/// A single shortcut's selection and the actions matched against exactly that text.
/// </summary>
internal sealed record SelectionTools(TextSelectionText Text, IReadOnlyList<TextSelectionToolbarItem> Items);

/// <summary>
/// An explicit tool click. No draft or clipboard contents are included.
/// </summary>
internal sealed record SelectionRequest(TextSelectionText Text, Strategy Strategy);

/// <summary>
/// The host watcher has a single owner. Intercept its UI-thread consumer before it modifies the
/// draft or shows the floating toolbar. Leave both native preferences and the watcher intact.
/// </summary>
internal sealed class SelectionIntegration : IDisposable
{
    private readonly ChatWindowViewModel _chat;
    private readonly AssistantSettings _settings;
    private readonly Func<bool> _hasPicker;
    private readonly TextSelectionToolbarActionsManager _actions;
    private readonly TextSelectionToolbarService _toolbar;
    private readonly AssistantSpecializationResolver _resolver;
    private readonly ILogger _logger;
    private readonly Hook _hook;
    private TextSelectionData? _observed;
    private long _observedAt;
    private bool _isDisposed;

    public SelectionIntegration(ChatWindowViewModel chat, AssistantSettings settings, Func<bool> hasPicker, IServiceProvider services, ILogger logger)
    {
        _chat = chat;
        _settings = settings;
        _hasPicker = hasPicker;
        _logger = logger;
        _actions = services.GetRequiredService<TextSelectionToolbarActionsManager>();
        _toolbar = services.GetRequiredService<TextSelectionToolbarService>();
        _resolver = services.GetRequiredService<AssistantSpecializationResolver>();
        var target = typeof(ChatWindowViewModel).GetMethod("HandleTextSelectionAsync", BindingFlags.NonPublic | BindingFlags.Instance,
            null, [typeof(TextSelectionData), typeof(int)], null) ?? throw new MissingMethodException("HandleTextSelectionAsync");
        _hook = new Hook(target, new Func<Func<ChatWindowViewModel, TextSelectionData, int, Task>,
            ChatWindowViewModel, TextSelectionData, int, Task>(OnSelection));
        settings.PropertyChanged += OnSettingsChanged;
        if (settings.TakeOverSelection) _toolbar.Hide();
    }

    private void OnSettingsChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(AssistantSettings.TakeOverSelection)) return;
        _observed = null;
        if (_settings.TakeOverSelection) _toolbar.Hide();
    }

    private Task OnSelection(Func<ChatWindowViewModel, TextSelectionData, int, Task> original, ChatWindowViewModel chat,
        TextSelectionData data, int version)
    {
        if (_isDisposed || chat != _chat || (!_settings.TakeOverSelection && !_hasPicker())) return original(chat, data, version);

        // macOS can query the selection at shortcut time, even after Shift+Arrow or Cmd+A.
        // Elsewhere keep only the host's revision-checked observation, never a remote anchor.
        using (data)
        {
            if (!OperatingSystem.IsMacOS() && _settings.TakeOverSelection)
            {
                _observed = _chat.Settings.TextSelection.Platform.IsToolbarExcluded(data.ApplicationIdentity) ? null : data;
                _observedAt = Stopwatch.GetTimestamp();
            }
        }
        return Task.CompletedTask;
    }

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "get_IsCurrent")]
    private static extern bool IsCurrent(TextSelectionData data);

    /// <summary>
    /// Read while the source application still owns focus. Never synthesize a copy command.
    /// </summary>
    public async Task<SelectionTools?> ReadAsync(CancellationToken token)
    {
        if (_isDisposed || !_settings.TakeOverSelection) return null;

        try
        {
            var preferences = _chat.Settings.TextSelection;
            TextSelectionText selection;
            if (OperatingSystem.IsMacOS())
            {
                var source = MacSelection.Foreground();
                if (source.Pid <= 0 || source.Pid == Environment.ProcessId || string.IsNullOrEmpty(source.Bundle) ||
                    preferences.Platform.ExcludedApplications.Contains(source.Bundle, StringComparer.Ordinal) ||
                    preferences.Platform.IsToolbarExcluded(source.Bundle)) return null;

                var excludeFullscreen = preferences.IsFullscreenExcluded;
                selection = await Task.Run(() => MacSelection.Read(source.Pid, excludeFullscreen), token)
                    .WaitAsync(TimeSpan.FromMilliseconds(220), token);
                if (_isDisposed || source != MacSelection.Foreground()) return null;
            }
            else
            {
                var observed = _observed;
                _observed = null;
                if (observed is null || Stopwatch.GetElapsedTime(_observedAt) > TimeSpan.FromSeconds(15) || !IsCurrent(observed)) return null;
                selection = new TextSelectionText(observed.Text, observed.IsTextIncomplete);
            }

            if (!_settings.TakeOverSelection || string.IsNullOrWhiteSpace(selection.Text) || token.IsCancellationRequested) return null;
            using var attachment = new TextSelectionAttachment(selection.Text, selection.IsIncomplete);
            var items = _actions.GetMatchingItems(attachment);
            return items.Count > 0 ? new SelectionTools(selection, items) : null;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _logger.LogDebug(exception, "Selection unavailable. Opening the standard assistant.");
            return null;
        }
    }

    /// <summary>
    /// Use the same selection assistant, temporary-chat preference and submission path as the native toolbar.
    /// </summary>
    public async Task<bool> SendAsync(SelectionRequest request)
    {
        if (_isDisposed || !_settings.TakeOverSelection || request.Text.Text is not { Length: > 0 } text) return false;
        var assistant = _resolver.TryResolveDetailed(_chat.Settings.TextSelection.Assistant, _chat.Settings.Model.SelectedCustomAssistant)?.Assistant;
        var selection = new TextSelectionAttachment(text, request.Text.IsIncomplete);
        var accepted = false;
        try
        {
            var message = new UserStrategyChatMessage(string.Empty, [selection], request.Strategy);
            accepted = await _chat.SendTextSelectionMessageAsync(message, assistant);
            return accepted;
        }
        finally
        {
            if (!accepted) selection.Dispose();
        }
    }

    public void Dispose()
    {
        _isDisposed = true;
        _settings.PropertyChanged -= OnSettingsChanged;
        _observed = null;
        _hook.Dispose();
    }
}
