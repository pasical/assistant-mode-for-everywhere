using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Everywhere.StrategyEngine;

namespace Everywhere.Mods.AssistantMode;

/// <summary>
/// A round button listing the current chat's strategies in a flyout. Used by the ask card and the answer window.
/// </summary>
public sealed partial class StrategyButton : UserControl
{
    /// <summary>
    /// Defines the <see cref="Strategies"/> property.
    /// </summary>
    public static readonly StyledProperty<IReadOnlyList<Strategy>?> StrategiesProperty =
        AvaloniaProperty.Register<StrategyButton, IReadOnlyList<Strategy>?>(nameof(Strategies));

    /// <summary>
    /// Defines the <see cref="Command"/> property.
    /// </summary>
    public static readonly StyledProperty<ICommand?> CommandProperty =
        AvaloniaProperty.Register<StrategyButton, ICommand?>(nameof(Command));

    /// <summary>
    /// Defines the <see cref="FlyoutPlacement"/> property.
    /// </summary>
    public static readonly StyledProperty<PlacementMode> FlyoutPlacementProperty =
        AvaloniaProperty.Register<StrategyButton, PlacementMode>(nameof(FlyoutPlacement), PlacementMode.TopEdgeAlignedRight);

    /// <summary>
    /// Gets or sets the listed strategies.
    /// </summary>
    public IReadOnlyList<Strategy>? Strategies
    {
        get => GetValue(StrategiesProperty);
        set => SetValue(StrategiesProperty, value);
    }

    /// <summary>
    /// Gets or sets the command invoked with the chosen strategy.
    /// </summary>
    public ICommand? Command
    {
        get => GetValue(CommandProperty);
        set => SetValue(CommandProperty, value);
    }

    /// <summary>
    /// Gets or sets where the flyout opens, away from the nearest screen edge.
    /// </summary>
    public PlacementMode FlyoutPlacement
    {
        get => GetValue(FlyoutPlacementProperty);
        set => SetValue(FlyoutPlacementProperty, value);
    }

    /// <summary>
    /// Gets whether Escape belongs to the strategy list.
    /// </summary>
    public bool IsFlyoutOpen => StrategyFlyout?.IsOpen == true;

    private PopupFlyoutBase? StrategyFlyout => PART_Button?.Flyout as PopupFlyoutBase;

    /// <summary>
    /// Creates the button.
    /// </summary>
    public StrategyButton()
    {
        InitializeComponent();
    }

    /// <inheritdoc />
    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == FlyoutPlacementProperty && StrategyFlyout is { } flyout) flyout.Placement = FlyoutPlacement;
    }

    /// <summary>
    /// Closes the flyout.
    /// </summary>
    public void HideFlyout() => StrategyFlyout?.Hide();

    private void HandleStrategyClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Control { DataContext: Strategy strategy }) return;

        StrategyFlyout?.Hide();
        if (Command?.CanExecute(strategy) is true) Command.Execute(strategy);
    }
}
