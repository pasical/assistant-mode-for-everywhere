# Assistant Mode

Ask Everywhere about anything on your screen without breaking focus. Summon an overlay over your current workspace, pick recognized elements or circle any area, ask in one line, and read or follow up in a compact window docked to the screen edge.

## Selection tools

Turn on Take over text selection in the mod settings. Select text in another application and press the assistant shortcut. Matching Everywhere tools appear above the input. Click a tool to send only that text using the toolbar's configured assistant. Typing a normal question leaves the selection out. The screen starts detached in this mode. The eye button or a screen selection switches back to screen context.

On macOS the shortcut reads the current accessibility selection without copying it. Other platforms require native selection monitoring. Unsupported or excluded apps fall back to the usual question card. URL activation never reads selected text. Automatic selection attachments and the floating selection toolbar are suspended during takeover. Manual paste stays available.

The collapsed capsule contains an avatar, Add from screen, and Close. Click the middle button to pick context directly and return to the compact answer window. The avatar restores the original window.

If screen capture is unavailable, the eye button is disabled. Text questions and matching selection tools remain available. Turn the eye off during screen preparation to send without waiting for the screen. Pending manual picks still finish before sending.

## Workflow

1. Summon Assistant Mode from anywhere using your shortcut or URL trigger (see below). Each summon captures the clean screen before the overlay appears, starts a new chat, and places a compact input card at your dock position (bottom right by default) with an edge glow around the screen.
2. Choose screen context (starts with the full screen attached by default):
   - Pick a target bubble: recognized windows, images, tables, and documents show small icon bubbles. Click a bubble to attach that element as structured context; click it again or remove its chip to deselect.
   - Circle any area: drag freely around anything on screen. If the circle matches an underlying UI element, that element is attached; otherwise the circled region is cropped from the screen capture as an image. The input card steps aside into a capsule while you draw.
   - Toggle screen context: use the context button next to the input to cycle between full screen, selected items only, and no screen context.
3. Send your question, or click the bolt button to run any Everywhere strategy right away. The input card morphs in place into the answer window.
4. Read and follow up in the answer window:
   - Drag the top handle to snap the window to any of the six dock slots (four corners, top center, or bottom center).
   - Pin keeps the window visible when you switch to other apps. When unpinned, switching away tucks it into a floating capsule at the nearest edge slot, showing a thinking indicator while generating and an unread dot once a reply arrives. Click the capsule to restore, or drag it to another slot.
   - Add from screen collapses the answer window into a capsule so you can pick more bubbles or circle additional regions into the ongoing conversation. Click Done or empty space to return.
   - Expand opens the same conversation in Everywhere's full chat window at the current dock edge, restoring the chat window's previous position and size when closed.
   - More (`⋯`) holds New chat, Temporary chat, Attach file, Paste from clipboard, Assistant and Tool Approval selectors, Chat history, and Close. Tool approval prompts and follow-up questions also work directly inside the answer window.

Click empty space or press `Esc` to dismiss the ask overlay without sending.

## Chat Window Integration

- Shrink to assistant window: adds a shrink button next to the pin button in Everywhere's main chat window title bar to turn any conversation into the compact docked answer window at any time.
- Collapse into capsule: when the unpinned chat window hides on focus loss, it minimizes into the edge capsule instead of disappearing (configurable in mod settings). `Esc` and the close button still hide it normally.

## Triggers

- Global shortcut: configure a dedicated shortcut in this mod's settings (independent of the main chat window shortcut; unassigned by default).
- URL scheme: open `sylinko-everywhere://assistant` from any launcher, taskbar/panel button, gesture tool, or script. For example, on Linux:

  ```sh
  xdg-open sylinko-everywhere://assistant
  ```

Triggering again while the overlay is open closes it (or finishes adding context).
