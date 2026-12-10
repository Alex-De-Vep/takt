# Keep long text editable above the Android keyboard

Let a task description grow with its text and let the task editor scroll through the description to the subtasks below it. When editing a note, keep the full line containing the cursor visible above the keyboard and any bottom action.

## Acceptance criteria

### Task descriptions

- The field grows past six lines when the user presses Enter, types a paragraph that wraps, or pastes multiline text.
- The entire description scrolls with the task editor. Subtasks are reachable below it and move back up when the description is shortened.
- Reopening a saved task displays the full description. Editing at the end or in the middle keeps the current line visible while the keyboard is open.

### Notes

- In new and saved notes, typing, wrapping, inserting a line break, and pasting bring the cursor line into view when it would be covered by the keyboard or the Save button.
- Moving the cursor into an earlier paragraph and reopening the keyboard keep that paragraph in view. Manual scrolling and autosave preserve the reading position.
- These interactions work in both the plain-text and formatted note editors.
