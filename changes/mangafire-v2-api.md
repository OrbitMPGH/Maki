---
type: fix
section: Sources
---
Fixed MangaFire after the site moved to a new, encrypted API. Every MangaFire series was failing with "the expected API request never fired". The first refresh after upgrading updates the stored chapter links, so a MangaFire download that was already queued may fail once and then succeed on retry.
