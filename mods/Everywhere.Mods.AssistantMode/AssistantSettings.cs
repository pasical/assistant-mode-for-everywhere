using System.Text.Json.Serialization;
using CommunityToolkit.Mvvm.ComponentModel;
using Everywhere.Configuration;
using Everywhere.I18N;
using Everywhere.Interop;

namespace Everywhere.Mods.AssistantMode;

/// <summary>
/// Stores assistant mode preferences. After initialization, edits belong to the UI thread.
/// </summary>
[GeneratedSettingsItems]
public sealed partial class AssistantSettings : ObservableObject
{
    /// <summary>
    /// Gets the dedicated global shortcut that toggles assistant mode.
    /// It is independent of the chat window shortcut and starts unassigned. The instance is patched in place
    /// when settings load, so shortcut registrations may subscribe to it for the lifetime of the activation.
    /// </summary>
    [DynamicLocaleKey(
        LocaleKey.Assistant_Shortcut_Header,
        LocaleKey.Assistant_Shortcut_Description)]
    [SettingsTemplatedItem]
    public CompositeKeyboardShortcut Shortcut { get; } = new();

    /// <summary>
    /// Gets or sets where the assistant appears first. Dragging an assistant window docks it at another
    /// placement for the rest of the activation without changing this preference.
    /// </summary>
    [ObservableProperty]
    [DynamicLocaleKey(
        LocaleKey.Assistant_Placement_Header,
        LocaleKey.Assistant_Placement_Description)]
    [SettingsItem]
    public partial AssistantPlacement Placement { get; set; } = AssistantPlacement.BottomRight;

    /// <summary>
    /// Gets or sets whether chat windows that hide because they lost focus collapse into a capsule instead.
    /// This covers the assistant's answer window and the host chat window, however it was opened.
    /// </summary>
    [ObservableProperty]
    [DynamicLocaleKey(
        LocaleKey.Assistant_CollapseOnFocusLoss_Header,
        LocaleKey.Assistant_CollapseOnFocusLoss_Description)]
    [SettingsItem]
    public partial bool CollapseOnFocusLoss { get; set; } = true;

    /// <summary>
    /// Routes selection tools to the assistant shortcut instead of automatically attaching selections.
    /// </summary>
    [ObservableProperty]
    [DynamicLocaleKey(LocaleKey.Assistant_TakeOverSelection_Header, LocaleKey.Assistant_TakeOverSelection_Description)]
    [SettingsItem]
    public partial bool TakeOverSelection { get; set; }
}

/// <summary>
/// Provides explicit settings metadata owned by this mod activation.
/// </summary>
[GeneratedSettingsDescriptor(typeof(AssistantSettings))]
public partial class AssistantSettingsDescriptors;

/// <summary>
/// Keeps JSON metadata out of the host's global serializer configuration.
/// </summary>
[JsonSerializable(typeof(AssistantSettings))]
[JsonSerializable(typeof(CompositeKeyboardShortcut))]
[JsonSerializable(typeof(KeyboardShortcut))]
internal partial class AssistantSettingsJsonSerializerContext : JsonSerializerContext;
