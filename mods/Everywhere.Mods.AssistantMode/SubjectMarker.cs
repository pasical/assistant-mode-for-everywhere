using CommunityToolkit.Mvvm.ComponentModel;
using Everywhere.Automation;
using Everywhere.Chat;
using Everywhere.I18N;
using Everywhere.Interop;
using Everywhere.Mods.AssistantMode.I18N;
using Tabler.Avalonia;

namespace Everywhere.Mods.AssistantMode;

/// <summary>
/// Presents one scanned subject as an anchored callout. Instances belong to one session and to the UI thread.
/// </summary>
public sealed partial class SubjectMarker : ObservableObject
{
    /// <summary>
    /// Gets the scanned subject.
    /// </summary>
    public SubjectCandidate Candidate { get; }

    /// <summary>
    /// Gets the host icon shown inside the subject bubble.
    /// </summary>
    public TablerIconKind Icon { get; }

    /// <summary>
    /// Gets the accessible name for this icon-only target.
    /// </summary>
    public IDynamicLocaleKey LabelKey { get; }

    /// <summary>
    /// Gets the position of this marker in the overlay's list, which staggers its entrance.
    /// </summary>
    public int Index { get; }

    /// <summary>
    /// Gets the attachment created when this marker was selected, while it remains in the draft.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSelected))]
    public partial ChatAttachment? Attachment { get; set; }

    /// <summary>
    /// Gets whether a selection request is waiting for the Automation Host.
    /// </summary>
    [ObservableProperty]
    public partial bool IsAcquiring { get; set; }

    /// <summary>
    /// Gets whether this marker is attached to the draft.
    /// </summary>
    public bool IsSelected => Attachment is not null;

    /// <summary>
    /// Creates a presentation for one scanned candidate.
    /// </summary>
    public SubjectMarker(SubjectCandidate candidate, int index)
    {
        Candidate = candidate;
        Index = index;
        var (icon, label) = (candidate.Mode, candidate.Type) switch
        {
            (ScreenSelectionMode.Window, _) => (TablerIconKind.AppWindow, LocaleKey.Assistant_Marker_Window),
            (_, VisualElementType.Image) => (TablerIconKind.Photo, LocaleKey.Assistant_Marker_Image),
            (_, VisualElementType.Table or VisualElementType.DataGrid) => (TablerIconKind.Table, LocaleKey.Assistant_Marker_Table),
            _ => (TablerIconKind.FileText, LocaleKey.Assistant_Marker_Document)
        };
        Icon = icon;
        LabelKey = new DynamicLocaleKey(label);
    }
}
