using System.Reflection;
using System.Runtime.Loader;
using Avalonia.Controls;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.VisualTree;
using Everywhere.Chat.Permissions;
using Everywhere.Chat.Plugins;
using Everywhere.I18N;
using Everywhere.Interop;
using Everywhere.Modding.Testing;
using Everywhere.ViewModels;
using Everywhere.Views;
using Microsoft.Extensions.DependencyInjection;
using ShadUI;

namespace Everywhere.Mods.AssistantMode.Tests;

[NonParallelizable]
public sealed class AnswerInteractionTests
{
    /// <summary>
    /// A tool may wait for consent before producing any text. Exercise both native templates and their
    /// commands in the small answer viewport, without sending a message or granting a real permission.
    /// </summary>
    [EverywhereModTest]
    public async Task AnswerWindow_WhenConsentAndQuestionAreQueued_DisplaysAndResolvesBothInOrder()
    {
        var host = ModTestHost.Current;
        await host.ModManager.SetEnabledAsync("pasical.assistant-mode", isEnabled: true);
        var model = host.Services.GetRequiredService<ChatWindowViewModel>();
        var windowHelper = host.Services.GetRequiredService<IWindowHelper>();
        var previous = GetPresentation(model);
        // Keep the production assembly in the package loader's collectible context.
        var assembly = AssemblyLoadContext.All.Where(context => context.IsCollectible)
            .SelectMany(context => context.Assemblies)
            .Single(name => name.GetName().Name == "Everywhere.Mods.AssistantMode");
        var type = assembly.GetType("Everywhere.Mods.AssistantMode.AnswerWindow", throwOnError: true);
        var window = Activator.CreateInstance(type ?? throw new TypeLoadException(), model, windowHelper, null, null) as Window
            ?? throw new InvalidOperationException("Could not create the packaged answer window.");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            // ModTestHost only imports the shared styles. Load the same native card themes as App.axaml.
            foreach (var name in new[] { "ChatPluginUserInterfaceHost", "ConsentDecisionCard", "AskQuestionCard" })
            {
                var uri = new Uri($"avares://Everywhere.Core/Views/Chat/{name}.axaml");
                window.Resources.MergedDictionaries.Add(new ResourceInclude(uri) { Source = uri });
            }

            window.Width = 440;
            window.Height = 320;
            window.Show();
            var broker = model.ChatContextManager.Current.UserInterfaceBroker;
            var consent = broker.HandleConsentRequestAsync(
                new DirectLocaleKey("Test approval"),
                null,
                RequestConsentRememberMasks.All,
                null,
                cancellationToken: timeout.Token);
            var question = broker.HandleAskQuestionAsync([new ChatPluginQuestion { Id = "test", Question = "Continue?" }], timeout.Token);
            await host.DrainUIAsync(timeout.Token);
            window.UpdateLayout();
            var request = window.GetVisualDescendants().OfType<ChatPluginUserInterfaceHost>().Single();
            Assert.That(request.IsEffectivelyVisible, Is.True);
            var dialog = window.GetVisualDescendants().OfType<DialogHost>().Single();
            Assert.That(DialogManager.ResolveHost(window), Is.SameAs(dialog));
            var toast = window.GetVisualDescendants().OfType<ToastHost>().Single();
            Assert.That(ToastManager.ResolveHost(window), Is.SameAs(toast));
            Assert.That(GetPresentation(model), Is.EqualTo((window, dialog, toast)));
            Assert.That(request.Content, Is.TypeOf<ChatPluginUserInterfaceConsentRequestItem>());
            var card = request.GetVisualDescendants().OfType<ConsentDecisionCard>().Single();
            Assert.That(card.Bounds.Height, Is.Positive);
            // A keyboard opening during review shrinks the viewport. The current request must
            // remain reachable, and growing the viewport must not create a second consent card.
            window.Width = 336;
            window.Height = 210;
            await host.DrainUIAsync(timeout.Token);
            window.UpdateLayout();
            var scroll = request.FindAncestorOfType<ScrollViewer>() ?? throw new InvalidOperationException();
            Assert.That(scroll.Viewport.Height, Is.Positive.And.LessThan(window.Height));
            Assert.That(scroll.Viewport.Width, Is.Positive.And.LessThanOrEqualTo(window.Width));
            Assert.That(request.GetVisualDescendants().OfType<ConsentDecisionCard>().Single(), Is.SameAs(card));
            card.SubmitCommand.Execute(ConsentDecisionKind.Deny);
            Assert.That((await consent.WaitAsync(timeout.Token)).Kind, Is.EqualTo(ConsentDecisionKind.Deny));

            await host.DrainUIAsync(timeout.Token);
            window.UpdateLayout();
            var followUp = request.GetVisualDescendants().OfType<AskQuestionCard>().Single();
            Assert.That(followUp.IsEffectivelyVisible, Is.True);
            Assert.That(followUp.CurrentQuestion, Is.Not.Null);
            followUp.CurrentQuestion.FreeformText = "Test response";
            window.Width = 560;
            window.Height = 540;
            await host.DrainUIAsync(timeout.Token);
            window.UpdateLayout();
            Assert.That(request.GetVisualDescendants().OfType<AskQuestionCard>().Single(), Is.SameAs(followUp));
            followUp.NextPageCommand.Execute(null);
            Assert.That((await question.WaitAsync(timeout.Token)).Single().FreeText, Is.EqualTo("Test response"));
            await host.DrainUIAsync(timeout.Token);
            window.UpdateLayout();
            Assert.That(request.Content, Is.Null);
            Assert.That(window.GetVisualDescendants().OfType<ChatInputArea>().Single().IsEffectivelyVisible, Is.True);

            // Show/Hide keeps a native window loaded. Undo the temporary binding even without Unloaded.
            window.Hide();
            Assert.That(GetPresentation(model), Is.EqualTo(previous));
            window.Show();
            Assert.That(GetPresentation(model), Is.EqualTo((window, dialog, toast)));
        }
        finally
        {
            await timeout.CancelAsync();
            window.Close();
        }
    }

    private static (Window?, DialogHost?, ToastHost?) GetPresentation(ChatWindowViewModel model)
    {
        object? Read(string name) => (typeof(ReactiveViewModelBase).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new MissingFieldException(name)).GetValue(model);

        return (Read("_topLevel") as Window, Read("_dialogHost") as DialogHost, Read("_toastHost") as ToastHost);
    }
}
