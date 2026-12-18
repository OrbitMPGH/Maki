---
type: fix
section: Trackers
---
Fixed several tracker sync problems.

- A series matched to a different tracker entry gets its reading progress at once, instead of only after you read past what the old entry had.
- A series a title search could not match is searched again after a week or when its title changes, not on every sync.
- While AniList, MAL or MangaBaka is down, the sync leaves it alone for a while instead of retrying for every series.
- A Kitsu sign-in that times out no longer stops the sync for everyone else or breaks the tracker status.
- Title search prefers the manga over a light novel of the same name.
- The sync no longer stays stuck on "already running" after it failed to save its finish time.
- Typing in a tracker password or token field and erasing it again no longer deletes the saved one when you save. A saved one is removed with the trash button in its field.
