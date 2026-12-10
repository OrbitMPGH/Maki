# ConfirmDialog

The one question before something that cannot be taken back: what is about to go, what follows from it, and a red button that names the action.

It is an ordinary utility modal (centred, `surface-raised`, `radius-lg`, a sectioned header over a `hairline`, a 60% scrim with no blur) holding one sentence at `body` size and two buttons on the right: `default` Cancel, then the confirm button with `color="var(--danger-fill)"`. Every irreversible action in the app asks this same way.

**Copy:** the title is the action as a question with the object named ("Delete Night reading?", "Revoke Laptop?", "Remove 3 chapters?"). The body is one sentence at body size that says what follows and ends with "This can't be undone." When part of the action can be restored (files that go to the recycle bin), the last sentence names the part that can't ("Removing the rows and read history can't be undone."). The confirm label repeats the verb with its object and names a count when there is one ("Delete profile", "Delete 3 files", "Remove 8 downloads"), never "OK" or "Yes". The consequence goes in the body at ink colour, not in a separate red line.

**What asks:** anything that deletes, cascades or cannot be recreated by typing a name again. A single item that is cheap to get back (one offline chapter, one download in the queue, a saved preset, a shortlist entry) goes at once and shows a toast with Undo instead, through `notifications.undo` in `lib/toast`. Undo must put the item back as it was: one offline chapter is only hidden until the toast goes (`useRemoveOfflineChapter`), and a removed queue row is kept by the server for ten minutes (`POST /queue/{id}/restore`). Inline confirm strips that replace a button are not used; the step always opens this dialog.

**Inside another modal:** Escape closes only the confirm. Mantine listens for Escape on the window once per open modal, so a nested confirm used to close its parent too; `confirmEscape` (imported first in `main.tsx`, so its listener runs ahead of every modal's) closes the last confirm opened and stops the event there. The parent needs nothing. When the action fails and the error shows in the parent, the confirm closes on error so the message isn't hidden behind it.

Use `danger-fill`, not `danger`, for the filled button: white on `danger-fill` is 5.6:1 in every theme, while white on dark `danger` is only 3.4:1.

Pass `opened`, `onClose`, `title`, the consequence as `children`, `confirmLabel` and `onConfirm`. Set `loading` while the request runs to show the button's loading dots. A required acknowledgement or an option ("Also delete files on disk") goes in `children` as a `Checkbox`, with `confirmDisabled` holding the button until it is ticked; a count of what matches goes in `status`. Never put a button in `status`: a second way out goes in the body.

**Tone:** red is only for steps that remove something. A step worth a second look that removes nothing (marking chapters watched, relinking on a name-only match) passes `tone="default"`: the tile takes `brand-soft` with `brand-fg` and the confirm button the normal filled accent. `icon` swaps the tile's trash can for a glyph that fits the action (a restore arrow for restoring a backup, which still keeps the red). `zIndex` is only for a dialog opened from a layer above the usual modals, such as the reader's notes.
