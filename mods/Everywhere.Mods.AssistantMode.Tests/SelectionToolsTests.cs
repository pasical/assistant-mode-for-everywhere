using System.Reflection;
using System.Runtime.Loader;
using Avalonia;
using Avalonia.Controls;
using Avalonia.VisualTree;
using Everywhere.Chat;
using Everywhere.Configuration;
using Everywhere.Interop;
using Everywhere.Modding.Testing;
using Everywhere.ProcessIsolation.Automation;
using Everywhere.Storage;
using Everywhere.StrategyEngine;
using Everywhere.TextSelection;
using Everywhere.ViewModels;
using Everywhere.Views;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Everywhere.Mods.AssistantMode.Tests;

[NonParallelizable]
public sealed class SelectionToolsTests
{
    private const string ModId = "pasical.assistant-mode";

    /// <summary>
    /// Exercise the actual host observer with automatic attachments enabled, including the return to native behavior.
    /// </summary>
    [EverywhereModTest]
    public async Task TakeOverSelection_WhenToggled_SuppressesAndRestoresAutomaticAttachment()
    {
        var host = ModTestHost.Current;
        await host.ModManager.SetEnabledAsync(ModId, isEnabled: true);
        var chat = host.Services.GetRequiredService<ChatWindowViewModel>();
        var settings = host.Services.GetRequiredService<IModSettingsRegistry>().CreateView(ModId) as ItemsControl;
        var takeover = settings?.Items.OfType<SettingsBooleanItem>().Last() ?? throw new InvalidOperationException();
        var automatic = chat.Settings.TextSelection.IsAutomaticAttachmentEnabled;
        var original = takeover.Value;
        try
        {
            chat.Settings.TextSelection.IsAutomaticAttachmentEnabled = true;
            foreach (var isEnabled in new[] { true, false })
            {
                takeover.SetCurrentValue(SettingsItem.ValueProperty, isEnabled);
                await host.DrainUIAsync();
                ((IObserver<TextSelectionData>)chat).OnNext(new TextSelectionData("sample", null));
                await host.DrainUIAsync();
                Assert.That(chat.ChatAttachments.OfType<TextSelectionAttachment>().Count(), Is.EqualTo(isEnabled ? 0 : 1));
            }
        }
        finally
        {
            takeover.SetCurrentValue(SettingsItem.ValueProperty, original);
            chat.Settings.TextSelection.IsAutomaticAttachmentEnabled = automatic;
            foreach (var attachment in chat.ChatAttachments.OfType<TextSelectionAttachment>().ToList())
            {
                chat.RemoveAttachmentCommand.Execute(attachment);
            }
        }
    }

    /// <summary>
    /// The packaged toolbar must display matching actions without creating an attachment. Only one
    /// explicit click on an action from this selection may submit, even with the same label or a double click.
    /// </summary>
    [EverywhereModTest]
    public async Task SelectionTools_WhenClicked_SubmitsOnlyTheMatchedActionOnce()
    {
        var host = ModTestHost.Current;
        await host.ModManager.SetEnabledAsync(ModId, isEnabled: true);
        var assembly = AssemblyLoadContext.All.Where(context => context.IsCollectible)
            .SelectMany(context => context.Assemblies)
            .Single(candidate => candidate.GetName().Name == "Everywhere.Mods.AssistantMode");
        Type Resolve(string name) => assembly.GetType("Everywhere.Mods.AssistantMode." + name) ?? throw new TypeLoadException(name);
        object Create(string name, params object?[] args) => Activator.CreateInstance(Resolve(name), args) ?? throw new InvalidOperationException(name);

        var chat = host.Services.GetRequiredService<ChatWindowViewModel>();
        var screen = new PixelRect(0, 0, 720, 440);
        var submissions = new List<string?>();
        using var session = (IDisposable)Create(
            "AskSession", chat, host.Services.GetRequiredService<ChatVisualService>(), host.Services.GetRequiredService<IBlobStorage>(),
            Enum.Parse(Resolve("AskSessionKind"), "Ask"), screen, null, null,
            new Func<string?, Task>(text =>
            {
                submissions.Add(text);
                return Task.CompletedTask;
            }), new Action(() => { }), NullLogger.Instance, CancellationToken.None);
        var action = new CustomTextSelectionToolbarAction { Name = "Test", Prompt = "Test prompt" };
        var strategy = action.CreateStrategy(new Dictionary<string, Strategy>()) ?? throw new InvalidOperationException();
        var selected = new TextSelectionText("selected sample", false);
        var tools = Create("HostIntegration.SelectionTools", selected, new[] { new TextSelectionToolbarItem(action, strategy) });
        const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Instance;
        var set = session.GetType().GetMethod("SetSelection", flags) ?? throw new MissingMethodException();
        var run = session.GetType().GetMethod("RunSelectionAsync", flags) ?? throw new MissingMethodException();
        Task Click(TextSelectionToolbarAction item) => run.Invoke(session, [item]) as Task ?? throw new InvalidOperationException();
        set.Invoke(session, [tools]);
        var overlay = (Window)Create(
            "AskOverlay", session, host.Services.GetRequiredService<IWindowHelper>(), screen,
            Enum.Parse(Resolve("AssistantPlacement"), "BottomRight"), NullLogger.Instance);
        try
        {
            overlay.Show();
            await host.DrainUIAsync();
            overlay.UpdateLayout();
            var toolbar = overlay.GetVisualDescendants().OfType<TextSelectionToolbar>().Single();
            Assert.That(toolbar.IsEffectivelyVisible, Is.True);
            // A missing capture must leave the selection usable without offering a broken screen toggle.
            var contextButton = overlay.FindControl<Button>("ContextButton") ?? throw new InvalidOperationException();
            Assert.That(contextButton.IsEffectivelyEnabled, Is.False);
            Assert.That(toolbar.Actions, Is.EqualTo(new[] { action }));
            Assert.That(chat.ChatAttachments.Count, Is.Zero);
            await Click(action.CreateDraft());
            Assert.That(submissions, Is.Empty);
            await Task.WhenAll(Click(action), Click(action));
            Assert.That(submissions, Is.EqualTo(new string?[] { null }));
            var request = session.GetType().GetProperty("SelectionRequest", flags)?.GetValue(session) ?? throw new InvalidOperationException();
            Assert.That(request.GetType().GetProperty("Text")?.GetValue(request), Is.EqualTo(selected));
            Assert.That(request.GetType().GetProperty("Strategy")?.GetValue(request), Is.SameAs(strategy));
            Assert.That(chat.ChatAttachments.Count, Is.Zero);
        }
        finally
        {
            overlay.Close();
        }
    }
}
