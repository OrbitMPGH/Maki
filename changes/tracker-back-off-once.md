---
type: fix
section: Reader
---
Fixed tracker syncing filling the scrobble log with one error per series while Kitsu or MangaUpdates was blocking Maki. The sync now logs the block once, skips that tracker for the rest of the run, and finishes much sooner.
