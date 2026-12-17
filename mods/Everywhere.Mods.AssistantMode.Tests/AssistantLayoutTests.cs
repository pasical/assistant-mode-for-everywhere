using System.Runtime.Loader;
using Avalonia;
using Avalonia.Controls;
using Avalonia.VisualTree;
using Everywhere.Interop;
using Everywhere.Modding.Testing;
using Everywhere.Views;
using Microsoft.Extensions.DependencyInjection;

namespace Everywhere.Mods.AssistantMode.Tests;

[NonParallelizable]
public sealed class AssistantLayoutTests
{
    /// <summary>
    /// A compact panel can span almost the entire working area. A vertical drag must not erase the
    /// user's horizontal dock, and fractional desktop scaling must not make the shared edges jump.
    /// </summary>
    [EverywhereModTest]
    public async Task Dock_WhenResizedOrScaled_PreservesAnchorsAndAvoidsOcclusion()
    {
        await ModTestHost.Current.ModManager.SetEnabledAsync("pasical.assistant-mode", isEnabled: true);
        var assembly = AssemblyLoadContext.All.Where(context => context.IsCollectible)
            .SelectMany(context => context.Assemblies)
            .Single(candidate => candidate.GetName().Name == "Everywhere.Mods.AssistantMode");
        var layout = assembly.GetType("Everywhere.Mods.AssistantMode.AssistantLayout") ?? throw new TypeLoadException();
        var placement = assembly.GetType("Everywhere.Mods.AssistantMode.AssistantPlacement") ?? throw new TypeLoadException();
        T Call<T>(string name, params object[] args) =>
            layout.GetMethod(name)?.Invoke(null, args) is T result ? result : throw new MissingMethodException(name);

        var screen = new PixelRect(-2160, -384, 2160, 1440);
        var areas = new[]
        {
            new Rect(0, 30, 1920, 977), new Rect(15, 33, 751, 507), new Rect(1, 3, 390, 314),
            new Rect(0, 0, 568, 219), new Rect(0, 0, 24, 19), new Rect(4.8, 0, 1058.4, 753.6)
        };
        foreach (var area in areas)
        foreach (var slot in Enum.GetValues(placement))
        {
            var size = Call<Size>("GetAnswerSize", area);
            var panel = Call<Rect>("Dock", area, size, slot);
            var chat = Call<Rect>("GetExpandedBounds", area, slot);
            Assert.That(area.Inflate(0.001).Contains(chat) && chat.Inflate(0.001).Contains(panel), Is.True, $"{area} / {slot}");
            Assert.That(Call<object>("GetNearestPlacement", area, panel, slot), Is.EqualTo(slot), $"{area} / {slot}");
            foreach (var scale in new[] { 1d, 1.25, 1.5, 1.75, 2d })
            {
                var from = Call<PixelRect>("ToDesktop", panel, screen, scale);
                var to = Call<PixelRect>("ToDesktop", chat, screen, scale);
                var name = slot.ToString() ?? string.Empty;
                var dx = name.EndsWith("Center", StringComparison.Ordinal) ? Math.Abs(from.Center.X - to.Center.X) :
                    name.EndsWith("Left", StringComparison.Ordinal) ? Math.Abs(from.X - to.X) : Math.Abs(from.Right - to.Right);
                var dy = name.StartsWith("Top", StringComparison.Ordinal) ? from.Y - to.Y : from.Bottom - to.Bottom;
                Assert.That(dy, Is.Zero, $"{area} / {slot} / {scale}");
                Assert.That(dx, Is.LessThanOrEqualTo(name.EndsWith("Center", StringComparison.Ordinal) ? 1 : 0), $"{area} / {slot} / {scale}");
            }
        }

        var work = new Rect(16, 36, 1024, 720);
        Assert.That(Call<Rect>("ExcludeKeyboard", work, new Rect(1120, 530, 600, 300)), Is.EqualTo(work));
        Assert.That(Call<Rect>("ExcludeKeyboard", work, new Rect(240, 400, 400, 180)), Is.EqualTo(work));
        Assert.That(Call<Rect>("ExcludeKeyboard", work, new Rect(0, 530, 1200, 300)).Bottom, Is.EqualTo(530));
    }

    /// <summary>
    /// A background window may be picked at an exposed edge while its center is covered.
    /// Keep even the tail on the exposed side and hide the marker if the strip is too small.
    /// </summary>
    [EverywhereModTest]
    public async Task Marker_WhenWindowCenterIsCovered_FitsEntirelyOnTheExposedEdge()
    {
        await ModTestHost.Current.ModManager.SetEnabledAsync("pasical.assistant-mode", isEnabled: true);
        var assembly = AssemblyLoadContext.All.Where(context => context.IsCollectible)
            .SelectMany(context => context.Assemblies)
            .Single(candidate => candidate.GetName().Name == "Everywhere.Mods.AssistantMode");
        var layout = assembly.GetType("Everywhere.Mods.AssistantMode.MarkerLayout") ?? throw new TypeLoadException();
        var find = layout.GetMethod("Find") ?? throw new MissingMethodException();
        var target = new Rect(100, 80, 580, 400);
        Rect? Place(params Rect[] obstacles) => (Rect?)find.Invoke(null, [target, obstacles.ToList()]);

        Assert.That(Place()?.Center, Is.EqualTo(target.Center));
        Assert.That(Place(target), Is.Null);
        Assert.That(Place(new Rect(100, 80, 537, 400)), Is.Null);
        Assert.That(Place(new Rect(100, 80, 536, 400)), Is.EqualTo(new Rect(636, 258, 44, 44)));
        Assert.That(Place(new Rect(100, 80, 536, 400), new Rect(636, 124, 44, 356)),
            Is.EqualTo(new Rect(636, 80, 44, 44)));
    }

    /// <summary>
    /// The reference disk must enclose the rounded face, including the shoulders that extend
    /// beyond its inscribed circle. Keep the actual face aligned with the ask card.
    /// </summary>
    [EverywhereModTest]
    public async Task Capsule_WhenCollapsed_UsesThreeEquallySpacedAvatarCircles()
    {
        var host = ModTestHost.Current;
        await host.ModManager.SetEnabledAsync("pasical.assistant-mode", isEnabled: true);
        var assembly = AssemblyLoadContext.All.Where(context => context.IsCollectible)
            .SelectMany(context => context.Assemblies)
            .Single(candidate => candidate.GetName().Name == "Everywhere.Mods.AssistantMode");
        var layout = assembly.GetType("Everywhere.Mods.AssistantMode.AssistantLayout") ?? throw new TypeLoadException();
        var size = (Size)(layout.GetField("CapsuleSize")?.GetValue(null) ?? throw new MissingFieldException());
        var type = assembly.GetType("Everywhere.Mods.AssistantMode.CapsuleWindow") ?? throw new TypeLoadException();
        var window = Activator.CreateInstance(type, host.Services.GetRequiredService<IWindowHelper>()) as Window
            ?? throw new InvalidOperationException();
        try
        {
            window.Width = size.Width;
            window.Height = size.Height;
            window.Show();
            await host.DrainUIAsync();
            window.UpdateLayout();
            var body = (UserControl)window.Content!;
            var face = body.GetVisualDescendants().OfType<Evy>().Single();
            var add = body.FindControl<Button>("AddContextButton") ?? throw new InvalidOperationException();
            var close = body.FindControl<Button>("CloseButton") ?? throw new InvalidOperationException();
            Rect Bounds(Control c) => new(c.TranslatePoint(default, window) ?? throw new InvalidOperationException(), c.Bounds.Size);
            var first = Bounds(body.FindControl<Panel>("AvatarSlot") ?? throw new InvalidOperationException());
            var middle = Bounds(add);
            var last = Bounds(close);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(Bounds(face), Is.EqualTo(new Rect(6, 6, 30, 30)));
                Assert.That(first, Is.EqualTo(new Rect(4, 4, 34, 34)));
                Assert.That(first.Center, Is.EqualTo(Bounds(face).Center));
                Assert.That(middle.Size, Is.EqualTo(first.Size));
                Assert.That(last.Size, Is.EqualTo(first.Size));
                Assert.That(add.CornerRadius.TopLeft, Is.GreaterThanOrEqualTo(first.Width / 2));
                Assert.That(close.Background, Is.InstanceOf<Avalonia.Media.ISolidColorBrush>());
                Assert.That(((Avalonia.Media.ISolidColorBrush)close.Background!).Color.A, Is.Positive);
                Assert.That(close.CornerRadius.TopLeft, Is.GreaterThanOrEqualTo(first.Width / 2));
                Assert.That(middle.Center, Is.EqualTo(new Rect(size).Center));
                Assert.That(last.Center.Y, Is.EqualTo(first.Center.Y));
                Assert.That(middle.Left - first.Right, Is.Positive.And.EqualTo(last.Left - middle.Right));
                Assert.That(size.Width - last.Right, Is.EqualTo(first.Left));
            }
        }
        finally
        {
            window.Close();
        }
    }
}
