using System.Runtime.Loader;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Everywhere.Modding.Testing;

namespace Everywhere.Mods.AssistantMode.Tests;

[NonParallelizable]
public sealed class LassoGestureTests
{
    /// <summary>
    /// Secondary clicks must leave the draft alone, a swipe must not attach a bounding box, and
    /// the previous stroke's fade must not clear a new lasso while the pointer is down.
    /// </summary>
    [EverywhereModTest]
    public async Task Lasso_WhenGesturesOverlap_OnlyCompletesClosedRegionsAndPrimaryTaps()
    {
        var host = ModTestHost.Current;
        await host.ModManager.SetEnabledAsync("pasical.assistant-mode", isEnabled: true);
        var assembly = AssemblyLoadContext.All.Where(context => context.IsCollectible)
            .SelectMany(context => context.Assemblies)
            .Single(candidate => candidate.GetName().Name == "Everywhere.Mods.AssistantMode");
        var type = assembly.GetType("Everywhere.Mods.AssistantMode.LassoCanvas") ?? throw new TypeLoadException();
        var canvas = Activator.CreateInstance(type) as Control ?? throw new InvalidOperationException();
        var window = new Window { Content = canvas, Width = 400, Height = 300 };
        var taps = 0;
        var selections = new List<int>();
        type.GetEvent("BackgroundTapped")?.AddEventHandler(canvas, new EventHandler((_, _) => taps++));
        type.GetEvent("LassoCompleted")?.AddEventHandler(canvas, new EventHandler<IReadOnlyList<Point>>((_, points) =>
        {
            selections.Add(points.Count);
            type.GetMethod("FadeOut")?.Invoke(canvas, null);
        }));

        try
        {
            window.Show();
            await host.DrainUIAsync();
            var start = new Point(30, 30);
            window.MouseDown(start, MouseButton.Right);
            window.MouseUp(start, MouseButton.Right);
            Assert.That(taps, Is.Zero);
            window.MouseDown(start, MouseButton.Left);
            window.MouseMove(new Point(90, 90));
            window.MouseUp(new Point(160, 160), MouseButton.Left);
            Assert.That(selections, Is.EqualTo(new[] { 0 }));

            window.MouseDown(start, MouseButton.Left);
            window.MouseMove(new Point(190, 30));
            await Task.Delay(360);
            window.MouseMove(new Point(190, 150));
            window.MouseMove(new Point(30, 150));
            window.MouseUp(start, MouseButton.Left);
            Assert.That(selections, Has.Count.EqualTo(2));
            Assert.That(selections[1], Is.GreaterThanOrEqualTo(4));

            // A crossed outline can enclose two equal regions with opposite winding.
            window.MouseDown(start, MouseButton.Left);
            window.MouseMove(new Point(190, 150));
            window.MouseMove(new Point(190, 30));
            window.MouseMove(new Point(30, 150));
            window.MouseUp(start, MouseButton.Left);
            Assert.That(selections, Has.Count.EqualTo(3));
            Assert.That(selections[2], Is.GreaterThanOrEqualTo(4));
            window.MouseDown(start, MouseButton.Left);
            window.MouseUp(start, MouseButton.Left);
            Assert.That(taps, Is.EqualTo(1));
        }
        finally
        {
            window.Close();
        }
    }
}
