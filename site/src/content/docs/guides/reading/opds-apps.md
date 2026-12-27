---
title: Reading over OPDS and Komga
description: Connect Panels, Chunky, Mihon and other apps to Maki.
---

Outside apps can read from Maki over OPDS or the Komga-compatible API. Both are off by default.

## OPDS

OPDS 1.2 with page streaming (OPDS-PSE) works with Panels, Chunky, KOReader and Mihon. Each user's
feed URL carries its own rotatable token. Each page an app streams saves your position. A chapter
completes on its last page after you open it, so an app that fetches that page early does not mark
it read.

Each chapter entry shows the chapter's first page as its thumbnail. If that page will not render,
the series cover is used instead. A series with chapters in
several languages lists one language after the other, starting with the one you read last. Archived series are left out of the feed. Restoring one brings it
back. See [Archiving a series](/Maki/guides/library/archiving/). The on-deck shelf leaves out
series you put On hold or Dropped, until you read them again.

Streamed JPEG XL pages always go out as WebP and AVIF pages as JPEG, since most OPDS apps cannot
decode them. A CBZ an app downloads whole keeps its pages as they are, so if you download for offline
reading, keep page conversion on WebP. See [Page conversion](/Maki/guides/library/page-conversion/).

1. Turn on the OPDS catalogue under **Settings → Reading → Reading apps (OPDS)**.
2. Copy the feed URL it shows. It is shown once, right after you turn the catalogue on or regenerate
   the token.
3. Paste it into your app as a new catalogue.

![OPDS catalogue card with Enable the OPDS catalogue on, the feed URL shortened with a Regenerate button, Track reading progress from OPDS on, and the Komga-compatible API on with its server address](../../../../assets/ui/settings/opds-on.webp)

Meguru fills its On deck and Recent lists only while the **Komga-compatible API** is on as well.

From outside your network, swap the host for the address you use there. See
[Reverse proxy and HTTPS](/Maki/installation/reverse-proxy-https/).

For KOReader, which can also sync progress, see [KOReader](/Maki/guides/reading/koreader/).

## Komga-compatible API

Apps that only connect to a Komga server, like the Mihon Komga extension and Tachimanga, can use
Maki's Komga-compatible API instead. See [Komga-compatible apps](/Maki/guides/reading/komga-apps/).
