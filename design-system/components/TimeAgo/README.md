# TimeAgo

A row's timestamp, short: "3m ago" and "5h ago" for today, "yesterday" for the previous calendar date, "3d ago" by calendar days within the week, then a short date ("Nov 4"). A future stamp keeps its sign ("in 1d"). A `tip` ("Failed at ...") replaces both the hover text and the hidden text. The full date and time show in a tooltip after 300ms, drawn by `TipLayer` so a long table mounts no tooltip per row, and the element is a real `<time dateTime>` so assistive tech reads the exact value.

Use it for a stamp that stands alone in a table cell, a card or a meta line. A stamp inside a sentence uses the long relative form from `time.ts` instead ("3 minutes ago"). It renders nothing for an empty or unparseable value, so a column does not need its own guard. Add `tnum` where timestamps line up in a column.

Ops status lines use it too: "Started 4m ago", "Last 4m ago | Next in 26m", with the future half from `relativeTime` and the full time on hover.

**The consumer provides:** `value` (an ISO string), optionally `className`, and `tip` to replace the hover text ("Failed at ...").
