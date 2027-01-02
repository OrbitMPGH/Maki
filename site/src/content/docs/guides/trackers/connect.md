---
title: Connect a tracker
description: Link AniList, MyAnimeList, Kitsu, MangaBaka or MangaUpdates, and decide what Maki sends and imports.
---

Accounts are connected on the **Scrobble** page (`/scrobble`). Each tracker has its own row in
**Settings → Integrations → Trackers**, which opens in place.

- The Scrobble page shows a card for each connected tracker and a **Connect** button for the others.
- For AniList and MyAnimeList, **Connect** opens their own sign-in page. An admin must first enter the
  app's client ID and secret in Settings. **Set up trackers**, shown to admins, leads there.
- For the others, **Connect** opens Settings, where you save their credentials.
- **Sync now** appears once a tracker is connected.
- A card shows how many series are in step: the tracker accepted the progress you have now. It counts
  what Maki sent, so a change you make on the tracker itself doesn't show. The card also says when
  series wait to be sent, were refused or have no match, and when you have to sign in again.

![The Scrobble page with a status chip per tracker, Set up trackers and Sync now buttons, an empty Needs review section, Recent syncs and the Activity log](../../../../assets/ui/pages/scrobble.webp)

## AniList

1. An admin creates an API client at `anilist.co/settings/developer`. The redirect URL is your Maki
   address followed by `/api/v1/scrobble/oauth/anilist`.
2. The admin enters the client ID and client secret in **Settings → Integrations → Trackers**.
3. On the Scrobble page, press **Connect** beside AniList and approve the login there.

![The Trackers card in Settings with AniList, MyAnimeList, MangaBaka and Kitsu connected, MangaUpdates not set up, a sync interval and the Add unread series as plan-to-read switch](../../../../assets/ui/settings/scrobbling.webp)

AniList tokens last about a year and cannot be refreshed. When the token expires, connect again.

AniList and MyAnimeList both have an anime list. The **Use anime for recommendation taste** switch
lets Discover learn from it, once **Anime you've watched** is also on in Discover's **Your taste** tab. See
[Discover](/Maki/features/discover/).

## MyAnimeList

Enter the client ID and secret in the MyAnimeList row, then press **Connect** beside MyAnimeList on the Scrobble page. Maki refreshes the
token on its own, so you do not need to reconnect.

## Kitsu

Enter your Kitsu **Email** and **Password** in the Kitsu row. Maki signs in the first time it
needs Kitsu.

## MangaBaka

Copy a personal access token from your MangaBaka settings and paste it into **Personal Access
Token**.

## MangaUpdates

Enter your MangaUpdates **Username** and **Password**. Maki signs in on first use.

MangaUpdates limits how often writes can be sent, so Maki batches them and an update can take a
minute or so to show on mangaupdates.com. Entries on custom MangaUpdates lists are not imported.

## What Maki syncs

Every tracker block has these switches:

- **Scrobble reading** sends your progress. See
  [What counts as read](/Maki/guides/trackers/what-counts-as-read/) for when a chapter is sent.
- **Import reading progress** goes the other way: each sync marks every chapter up to the number on
  that tracker as read. It is off by default. See
  [Progress read elsewhere](/Maki/guides/trackers/what-counts-as-read/#progress-read-elsewhere).
- **Sync ratings** sends your final Maki ratings. See
  [Ratings and "so far" scores](/Maki/guides/trackers/ratings/) for how they are set.
- **Also sync "so far" ratings** sends the scores you set partway through a series. It needs
  **Sync ratings** on. The [ratings guide](/Maki/guides/trackers/ratings/#sending-ratings-to-trackers)
  covers the one-time question Maki asks about it.
- **Use manga list for recommendations** lets Discover use the titles you read on that tracker, with
  the scores and read dates it has. They shape your recommendations and stop being recommended, and
  nothing is added to your library. It is off by default. Maki reads the list once a day and keeps the
  title ids, status, score, chapter count and last read day in its database, so backups contain them too.
  Turning the switch off or unlinking the tracker deletes them.
- On AniList and MyAnimeList, **Use anime for recommendation taste** controls whether Discover reads
  your anime list.

![AniList opened in the Trackers card, with Import reading progress and Use manga list for recommendations switched on](../../../../assets/ui/settings/tracker-switches.webp)

Series in incognito, at either level, are never sent to a tracker or read back from one.

Progress only moves forward. Maki never lowers a tracker's progress and never demotes a completed
entry.

Your Maki reading status goes along with **Scrobble reading**: On hold is sent as paused, Dropped as
dropped, and Completed as completed with the tracker's full chapter count, even when the tracker
counts extras you skipped. A MangaBaka entry you marked as rereading stays rereading.

Each row also has an **Import ratings** button, enabled once the tracker is connected, which brings
ratings from the tracker into Maki. Imported scores always become final ratings.

The Scrobble page runs a sync on a schedule (an admin sets the interval) and shows the last and next
sync, with what the last ones sent under **Syncs**. With Kavita
connected, series Maki cannot match with confidence appear under **Needs review**, where you can
**Assign** them to an entry on the tracker, by its address or ID, or **Ignore** them.

## Importing your lists

Import lists add the series on your tracker lists to your library. Connect the tracker first, then
open **Settings → Integrations → Import lists** and turn on its switch.

- **Import entries with status.** Any of **Reading**, **Plan to read** and **Completed**. At least
  one must stay selected. **Plan to read** entries go on your
  [Shortlist](/Maki/features/discover/#shortlist), not into the library. A later Reading or
  Completed status still adds the series.
- **Root folder.** Where new series are filed. Defaults to the first folder you can see.
- **Monitor for new chapters** and **New chapters.** The latter is **All**, **Smart** (only the next
  few ahead of your reading) or **Main only** (skips specials).
- **Max per run** caps how many entries one run handles.

**Run now** starts a sync. **Sync everything** pulls the whole list again and asks for confirmation.

If your account cannot add series directly, Maki files each entry as a request for an admin to
approve. The last-run summary and the inbox message count what was shortlisted. Entries Maki could not match, or that you ignored, are listed under **Not matched or
ignored**, where you can retry or un-ignore them.

To send unread series the other way, turn on **Add unread series as plan-to-read** under **Send
updates**, below the trackers. Series with no progress are added to your tracker list as Plan to read. Entries already on your
lists are never changed.
