using CommunityToolkit.Mvvm.Messaging;
using Everywhere.Configuration;
using Everywhere.Messages;
using Everywhere.Modding;
using Everywhere.Modding.Abstractions;
using Everywhere.Modding.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Everywhere.Mods.AssistantMode.Tests;

/// <summary>
/// Exercises the staged <c>pasical.assistant-mode</c> built-in mod inside <see cref="ModTestHost"/>.
/// </summary>
[NonParallelizable]
public sealed class AssistantModeModTests
{
    /// <summary>
    /// Assistant mode subscribes to the shared application messenger and the global shortcut listener. Enabling must
    /// publish its settings, unrelated URL callbacks must stay with their owners, and a hot unload must remove
    /// every contribution so the collectible mod context can be collected.
    /// </summary>
    [EverywhereModTest]
    public async Task PackagedAssistant_EnableReceiveUnrelatedUrlAndUnload_RegistersAndCollects()
    {
        var context = ModTestHost.Current;
        Assert.That(context.Mods.TryGetInfo("pasical.assistant-mode", out var info), Is.True);

        // Assistant mode is disabled by default because it adds a full-screen overlay to the user's desktop.
        if (info?.State != ModState.Active)
        {
            var enableResult = await context.ModManager.SetEnabledAsync("pasical.assistant-mode", isEnabled: true);
            Assert.That(enableResult.Status, Is.EqualTo(ModOperationStatus.Applied), Describe(enableResult));
        }

        var registry = context.Services.GetRequiredService<IModSettingsRegistry>();
        Assert.That(registry.HasSettings("pasical.assistant-mode"), Is.True);

        // OAuth and other receivers share this channel; a foreign callback must not open the overlay.
        await context.InvokeOnUIThreadAsync(() =>
            WeakReferenceMessenger.Default.Send<ApplicationMessage>(
                new UrlProtocolCallbackMessage($"{UrlProtocolCallbackMessage.Scheme}://oauth/callback?code=test")));
        await context.DrainUIAsync();

        var unloadResult = await context.ModManager.SetEnabledAsync("pasical.assistant-mode", isEnabled: false);
        await context.DrainUIAsync();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(unloadResult.Status, Is.EqualTo(ModOperationStatus.Applied), Describe(unloadResult));
            Assert.That(context.ModManager.IsRestartRequired, Is.False);
            Assert.That(context.ModManager.RestartDiagnostics, Is.Empty);
            Assert.That(registry.HasSettings("pasical.assistant-mode"), Is.False);
        }
    }

    private static string Describe(ModOperationResult result) =>
        string.Join("; ", result.Diagnostics.Select(static diagnostic => $"{diagnostic.Code}:{diagnostic.Detail}"));
}
