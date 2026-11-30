---
type: fix
section: Sources
---
Fixed MangaFire after the site moved to a new, encrypted API. Every MangaFire series was failing with "the expected API request never fired". The first refresh after upgrading updates the stored chapter links, so a MangaFire download that was already queued may fail once and then succeed on retry. MangaFire also gave some series new addresses. Maki now finds the new address on the next refresh and keeps the series' chapters, files and reading progress. MangaFire searches now put the best match first, so matching finds the right series more often.
