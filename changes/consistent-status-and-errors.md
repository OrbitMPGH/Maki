---
type: improvement
section: Interface
---
Made times, figures and errors read the same way across the app:

- Health, Activity history, Scrobble and the declined releases list show times as "4m ago" or "yesterday", with the full date and time on hover. Scrobble's status line reads "Last 4m ago | Next in 26m", or "Due now" once that time has passed.
- Health's Running now and Image cache panels, the series page's Your reading panel and Settings' Image cache use the same ruled figure cells as the rest of the app. A zero count is greyed out, a falling change is no longer drawn in red, and Stats and creator pages keep their figure labels in place while they load.
- Sign-in errors, a source that failed to refresh, failed page conversion counts and notes that could not load in the reader now show a red notice, most with a Retry button.
- Saving a chapter edit that the server refuses now says why inside the dialog. A failed page conversion save keeps its question open to try again, and the offline start page says when a retry still can't reach the server.
- A torrent proposal someone already decided on drops out of the list instead of offering the same error again.
- An available update shows an amber "Update available" mark in Settings, and the content rating cards mark the allowed range with a faint tint instead of a dashed border.
