---
title: Reading in other apps
description: OPDS, KOReader sync and the Komga-compatible API.
---

## OPDS server

OPDS 1.2 with page streaming (OPDS-PSE), so Panels, Chunky, KOReader and Mihon read straight from
Maki. Off by default. Each user's feed URL carries its own rotatable token. Each page a reader
fetches saves your position, and a chapter is marked read when you reach its last page after
opening it. Turn this off with **Track reading progress from OPDS** under Settings, Reading,
Reading apps (OPDS).

![OPDS catalogue card with Enable the OPDS catalogue, the feed URL token and a Regenerate button, Track reading progress from OPDS, the Komga-compatible API switch and its server address](../../../assets/ui/settings/opds-on.webp)

Chapter entries carry their own thumbnail, the chapter's first page, and fall back to the series
cover when that page will not render. Archived series are left out of the feed. See
[Archiving a series](/Maki/guides/library/archiving/).

## KOReader progress sync

Maki is a KOReader sync server. Chapters downloaded to KOReader report the page you reached, even
when read offline, and KOReader picks up where you stopped in Maki. It signs in with the OPDS token.
See [KOReader](/Maki/guides/reading/koreader/).

![KOReader progress sync card with the sync server address, a copy button and three setup steps for KOReader's Progress sync menu](../../../assets/ui/settings/koreader-sync-on.webp)

## Komga-compatible API

Apps that only connect to a Komga server, like the Mihon Komga extension and Tachimanga, can use
Maki instead. Off by default, switched on under Settings, Reading, Reading apps (OPDS).

- Point the app at `http://your-host:8990/komga`.
- Use your OPDS token as the API key (or as the password, with any username).
- Reading progress syncs both ways, including through Mihon's Komga tracker.
- A client that cannot decode a page's format (an AVIF or WebP page) can ask for it as JPEG or PNG,
  as it would from Komga.
- Archived series are left out of the API, so the app does not list them.
