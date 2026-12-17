using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Chrome;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Everywhere.I18N;
using Everywhere.Mods.AssistantMode.I18N;
using Everywhere.Views;
using Microsoft.Extensions.Logging;
using Tabler.Avalonia;

namespace Everywhere.Mods.AssistantMode.HostIntegration;

/// <summary>
/// Adds a shrink button to the host chat window's title bar, which turns the chat window into the assistant's answer
/// window at any time.
/// </summary>
/// <remarks>
/// Host integration #1 (see HostIntegration.md). The host offers no title bar contribution point, so the button is
/// inserted into the title bar's button row, right before the pin button, and styled by the row's own
/// <c>TitleBar</c> class. If the row cannot be found the feature stays off and the failure is logged. Disposing
/// removes the button. All members belong to the UI thread.
/// </remarks>
public sealed class ChatWindowShrinkButton : IDisposable
{
    private readonly ChatWindow _chatWindow;
    private readonly ILogger _logger;
    private readonly Button _button;
    private bool _isDisposed;

    /// <summary>
    /// Installs the button now, or once the chat window has built its title bar.
    /// </summary>
    /// <param name="chatWindow">The host chat window.</param>
    /// <param name="shrink">Runs when the button is clicked.</param>
    /// <param name="logger">Receives installation failures.</param>
    public ChatWindowShrinkButton(ChatWindow chatWindow, Action shrink, ILogger logger)
    {
        _chatWindow = chatWindow;
        _logger = logger;
        _button = new Button
        {
            Classes = { "TitleBar" },
            Focusable = true,
            Content = new TablerIcon { Kind = TablerIconKind.ArrowsMinimize, Size = 16 }
        };
        AutomationProperties.SetAutomationId(_button, "AssistantShrinkButton");
        _button[!AutomationProperties.NameProperty] = new DynamicLocaleKey(LocaleKey.Assistant_Shrink_ToolTip).ToBinding();
        _button[!ToolTip.TipProperty] = new DynamicLocaleKey(LocaleKey.Assistant_Shrink_ToolTip).ToBinding();

        // Title bar elements that are not marked as user content act as the window's drag area.
        WindowDecorationProperties.SetElementRole(_button, WindowDecorationsElementRole.User);
        _button.Click += (_, _) => shrink();

        if (!TryInstall()) _chatWindow.Opened += HandleChatWindowOpened;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_isDisposed) return;

        _isDisposed = true;
        Dispatcher.UIThread.Invoke(() =>
        {
            _chatWindow.Opened -= HandleChatWindowOpened;
            if (_button.Parent is Panel panel) panel.Children.Remove(_button);
        });
    }

    private void HandleChatWindowOpened(object? sender, EventArgs e)
    {
        _chatWindow.Opened -= HandleChatWindowOpened;
        if (!_isDisposed && !TryInstall())
        {
            _logger.LogWarning("Assistant mode could not find the chat window title bar; the shrink button is unavailable.");
        }
    }

    /// <summary>
    /// Finds the title bar's pin button, a three-state toggle in the row of title bar buttons, and inserts the shrink
    /// button before it.
    /// </summary>
    private bool TryInstall()
    {
        var pin = _chatWindow.GetLogicalDescendants()
            .Concat(_chatWindow.GetVisualDescendants())
            .OfType<ToggleButton>()
            .FirstOrDefault(static toggle => toggle.IsThreeState && toggle.Classes.Contains("TitleBar"));
        if (pin?.Parent is not StackPanel row) return false;

        row.Children.Insert(row.Children.IndexOf(pin), _button);
        return true;
    }
}
