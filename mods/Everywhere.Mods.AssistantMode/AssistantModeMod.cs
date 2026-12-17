using Avalonia.Threading;
using Everywhere.Common;
using Everywhere.Configuration;
using Everywhere.Configuration.Engine;
using Everywhere.I18N;
using Everywhere.Interop;
using Everywhere.Modding.Abstractions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Everywhere.Mods.AssistantMode;

/// <summary>
/// Owns the assistant mode activation: localization, settings, the assistant controller, its host integrations,
/// and its external entry points.
/// </summary>
/// <remarks>
/// Assistant mode provides a screen-aware quick-ask overlay and compact edge-docked answer window. It is opened
/// through external entry points (<see cref="AssistantTriggers"/>), answers in its own compact window bound to the
/// shared chat view model, and expands into the host chat window on request.
/// </remarks>
public sealed class AssistantModeMod : IMod, IAsyncDisposable
{
    private IModContext? _context;
    private SettingsEngine<AssistantSettings>? _settings;
    private IAsyncDisposable? _settingsRegistration;
    private AssistantController? _controller;
    private AssistantTriggers? _triggers;

    /// <inheritdoc />
    public async ValueTask InitializeAsync(IModContext context, CancellationToken cancellationToken)
    {
        _context = context;
        context.Register(
            LocaleManager.RegisterProvider(
                typeof(AssistantModeMod).Assembly,
                static () => new ResourceManagerLocaleResourceProvider(
                    "Everywhere.Mods.AssistantMode.I18N.Strings",
                    typeof(AssistantModeMod).Assembly)));

        var settings = new AssistantSettings();
        _settings = await context.OpenSettingsAsync(
                settings,
                new SemanticVersion(1),
                AssistantSettingsJsonSerializerContext.Default.Options,
                new AssistantSettingsDescriptors(),
                cancellationToken: cancellationToken)
            .ConfigureAwait(false);

        if (context.Services.GetService<IModSettingsRegistry>() is { } settingsRegistry)
        {
            _settingsRegistration = settingsRegistry.Register(context, () => settings.SettingsItems);
        }

        var logger = context.Services.GetRequiredService<ILoggerFactory>().CreateLogger(context.ModId);
        var controller = new AssistantController(context.Services, settings, logger, context.Stopping);
        _controller = controller;

        // The chat window integrations reverse with the activation; see HostIntegration.md.
        var integrations = await Dispatcher.UIThread.InvokeAsync(controller.AttachHost);
        foreach (var integration in integrations) context.Register(integration);

        _triggers = new AssistantTriggers(
            settings.Shortcut,
            context.Services.GetRequiredService<IShortcutListener>(),
            controller,
            logger);
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        try
        {
            // Stop new requests first so no entry point reopens the overlay while it is being closed.
            _triggers?.Dispose();

            if (_settingsRegistration is { } settingsRegistration)
            {
                await settingsRegistration.DisposeAsync().ConfigureAwait(false);
            }

            // Process exit must not wait for a dispatcher that may already have stopped; the overlay goes away
            // with the process. A hot unload closes it and returns any draft attachments it added.
            if (_controller is { } controller && _context?.StopReason != ModStopReason.Exit)
            {
                await Dispatcher.UIThread.InvokeAsync(controller.Dispose);
            }
        }
        finally
        {
            // Saving also runs during normal process exit, when automatic contribution cleanup is skipped.
            if (_settings is not null) await _settings.DisposeAsync().ConfigureAwait(false);
            _settings = null;
            _settingsRegistration = null;
            _triggers = null;
            _controller = null;
            _context = null;
        }
    }
}
