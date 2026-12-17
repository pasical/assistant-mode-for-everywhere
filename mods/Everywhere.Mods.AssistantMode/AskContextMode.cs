namespace Everywhere.Mods.AssistantMode;

/// <summary>
/// Describes which visual context the next assistant message carries. The mode is derived from the visual
/// attachments in the active chat draft rather than stored separately, so the overlay and the chat window
/// always agree about what will be sent.
/// </summary>
public enum AskContextMode
{
    /// <summary>
    /// The whole screen is attached. This is the initial mode of every new question.
    /// </summary>
    FullScreen,

    /// <summary>
    /// One or more selected elements are attached instead of the screen.
    /// </summary>
    Selection,

    /// <summary>
    /// No visual context is attached.
    /// </summary>
    None
}
