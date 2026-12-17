using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.VisualTree;
using Everywhere.I18N;

namespace Everywhere.Mods.AssistantMode;

/// <summary>
/// Presents Evy with a screen action and close button, or the picker status and Done. Used by the capsule
/// window and, while the user picks more context, inside the overlay.
/// </summary>
public sealed partial class CapsuleView : UserControl
{
    /// <summary>
    /// Defines the <see cref="StatusKey"/> property.
    /// </summary>
    public static readonly StyledProperty<IDynamicLocaleKey?> StatusKeyProperty =
        AvaloniaProperty.Register<CapsuleView, IDynamicLocaleKey?>(nameof(StatusKey));

    /// <summary>
    /// Defines the <see cref="Detail"/> property.
    /// </summary>
    public static readonly StyledProperty<string?> DetailProperty =
        AvaloniaProperty.Register<CapsuleView, string?>(nameof(Detail));

    /// <summary>
    /// Defines the <see cref="IsThinking"/> property.
    /// </summary>
    public static readonly StyledProperty<bool> IsThinkingProperty =
        AvaloniaProperty.Register<CapsuleView, bool>(nameof(IsThinking));

    /// <summary>
    /// Defines the <see cref="HasUnread"/> property.
    /// </summary>
    public static readonly StyledProperty<bool> HasUnreadProperty =
        AvaloniaProperty.Register<CapsuleView, bool>(nameof(HasUnread));

    /// <summary>
    /// Defines the <see cref="IsPicking"/> property.
    /// </summary>
    public static readonly StyledProperty<bool> IsPickingProperty =
        AvaloniaProperty.Register<CapsuleView, bool>(nameof(IsPicking));

    /// <summary>
    /// Gets or sets the status line.
    /// </summary>
    public IDynamicLocaleKey? StatusKey
    {
        get => GetValue(StatusKeyProperty);
        set => SetValue(StatusKeyProperty, value);
    }

    /// <summary>
    /// Gets or sets an optional second line, such as how many items were picked.
    /// </summary>
    public string? Detail
    {
        get => GetValue(DetailProperty);
        set => SetValue(DetailProperty, value);
    }

    /// <summary>
    /// Gets or sets whether Evy shows that an answer is being generated.
    /// </summary>
    public bool IsThinking
    {
        get => GetValue(IsThinkingProperty);
        set => SetValue(IsThinkingProperty, value);
    }

    /// <summary>
    /// Gets or sets whether an answer arrived while the assistant was collapsed.
    /// </summary>
    public bool HasUnread
    {
        get => GetValue(HasUnreadProperty);
        set => SetValue(HasUnreadProperty, value);
    }

    /// <summary>
    /// Gets or sets whether the user is picking context, which replaces the close action with a done action.
    /// </summary>
    public bool IsPicking
    {
        get => GetValue(IsPickingProperty);
        set => SetValue(IsPickingProperty, value);
    }

    /// <summary>
    /// Occurs when the capsule body is tapped.
    /// </summary>
    public event EventHandler? BodyTapped;

    /// <summary>
    /// Occurs when the close action is clicked.
    /// </summary>
    public event EventHandler? CloseClicked;

    /// <summary>
    /// Occurs when the done action is clicked.
    /// </summary>
    public event EventHandler? DoneClicked;

    /// <summary>
    /// Requests a screen selection for the current conversation without restoring it first.
    /// </summary>
    public event EventHandler? AddContextClicked;

    /// <summary>
    /// Gets the capsule body, which callers use as the drag handle.
    /// </summary>
    public Control DragHandle => Body;

    /// <summary>
    /// Thumbnail flights follow the actual slot after layout, including fractional desktop scaling.
    /// </summary>
    internal Rect AvatarBounds => new(AvatarSlot.TranslatePoint(default, this) ?? default, AvatarSlot.Bounds.Size);

    /// <summary>
    /// Gets or sets whether this view handles body taps directly. Hosts that attach <see cref="DockDragGesture"/>
    /// to <see cref="DragHandle"/> set this to <see langword="false"/> and listen to <see cref="DockDragGesture.Tapped"/>
    /// so tap and drag share one pointer capture without competing.
    /// </summary>
    public bool HandleBodyTapInternally
    {
        get;
        set
        {
            field = value;
            AddContextButton.IsVisible = !value;
            PickerStatus.IsVisible = value;
        }
    } = true;

    private IPointer? _tapPointer;
    private Point _tapPressedAt;
    private bool _tapExceededThreshold;

    /// <summary>
    /// Creates the view.
    /// </summary>
    public CapsuleView()
    {
        InitializeComponent();
        AddContextButton.IsVisible = false;
        Body.PointerPressed += HandleBodyPointerPressed;
        Body.PointerMoved += HandleBodyPointerMoved;
        Body.PointerReleased += HandleBodyPointerReleased;
        Body.PointerCaptureLost += HandleBodyPointerCaptureLost;
        AddContextButton.Click += (_, e) =>
        {
            e.Handled = true;
            AddContextClicked?.Invoke(this, EventArgs.Empty);
        };
        CloseButton.Click += (_, e) =>
        {
            e.Handled = true;
            CloseClicked?.Invoke(this, EventArgs.Empty);
        };
        DoneButton.Click += (_, e) =>
        {
            e.Handled = true;
            DoneClicked?.Invoke(this, EventArgs.Empty);
        };
    }

    private void HandleBodyPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!HandleBodyTapInternally || e.Handled || _tapPointer?.Captured == Body) return;
        if (e.Pointer.Type != PointerType.Touch && !e.GetCurrentPoint(Body).Properties.IsLeftButtonPressed) return;
        if (e.Source is Visual source && (IsWithin(source, CloseButton) || IsWithin(source, DoneButton) || IsWithin(source, AddContextButton))) return;

        _tapPointer = e.Pointer;
        _tapPressedAt = e.GetPosition(Body);
        _tapExceededThreshold = false;
        e.Pointer.Capture(Body);
        e.Handled = true;
    }

    private void HandleBodyPointerMoved(object? sender, PointerEventArgs e)
    {
        if (!ReferenceEquals(e.Pointer, _tapPointer)) return;

        var offset = e.GetPosition(Body) - _tapPressedAt;
        if (Math.Sqrt(offset.X * offset.X + offset.Y * offset.Y) >= LassoCanvas.DragThreshold)
        {
            _tapExceededThreshold = true;
        }
    }

    private void HandleBodyPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!ReferenceEquals(e.Pointer, _tapPointer)) return;

        var offset = e.GetPosition(Body) - _tapPressedAt;
        var isTap = !_tapExceededThreshold && Math.Sqrt(offset.X * offset.X + offset.Y * offset.Y) < LassoCanvas.DragThreshold;
        _tapPointer = null;
        _tapExceededThreshold = false;
        e.Pointer.Capture(null);
        e.Handled = true;
        if (isTap) BodyTapped?.Invoke(this, EventArgs.Empty);
    }

    private void HandleBodyPointerCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        if (!ReferenceEquals(e.Pointer, _tapPointer)) return;

        _tapPointer = null;
        _tapExceededThreshold = false;
    }

    private static bool IsWithin(Visual source, Visual ancestor) => ReferenceEquals(source, ancestor) || ancestor.IsVisualAncestorOf(source);
}
