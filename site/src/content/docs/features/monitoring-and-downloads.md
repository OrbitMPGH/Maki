---
title: Monitoring and downloads
description: Scheduled checks, release-aware refresh, source matching, torrents and the Activity queue.
---

## Monitoring

![Chapters tab of Frieren with filter chips, a file-missing notice and rows that each have a Wanted toggle, title, release date, source and status such as Downloaded, Read, Not downloaded and Delisted](../../../assets/ui/chapters/tab.webp)
<hr>

Chapter lists refresh on a schedule and new chapters are queued automatically. Whole-series monitor
modes decide what gets queued, and a per-chapter **Wanted** toggle keeps individual chapters or
specials out.

![Automation menu on a series with Monitor choices All, Smart, Main only and None, plus Notify and Incognito choices and a Scanlation groups entry](../../../assets/ui/series/automation.webp)

The table holds every chapter in one list and opens at your next one. From 100 chapters a bar above
it stands for the whole series: what is read, on disk, missing its file or not there. Press or drag
it to go to a chapter, or use the arrow keys, Page Up, Page Down, Home and End. A phone held
sideways has no room for the bar. **Mark read up to here** in a chapter's menu marks it and every
earlier chapter on disk read, and can be undone.

**View** holds the order, grouping by volume and the columns, and two switches. **Fold finished
volumes** makes one line of each volume you have read. **Hide chapters you don't want** leaves out
those with **Wanted** off and no file, and a count above the list brings them back. For a series
whose chapters name their volumes, **Show as** has a **Shelf** with a card and a cover for each
volume. The cover is the first page of the volume's file. For volumes that are not on disk as one
file, Maki asks MangaBaka, then MangaDex.

## Release-aware refresh

A series with a new chapter in the last six hours is checked every 30 minutes. One with a chapter
in the last two weeks is checked every 2 hours, and one with a chapter in the last 60 days every 6
hours (or with no dated chapter yet). Completed series with nothing new in two weeks, and series
quiet for longer, are checked once a day. A new chapter puts a series back on the fast schedule.
Turn off **Check quiet series less often** under Settings, Downloads, What is queued by itself to
check everything every 30 minutes.

![Next chapter panel on a series page showing the usual release rhythm, how often the source is checked and when the next check is due](../../../assets/ui/series/next-chapter.webp)

## Upcoming

![Upcoming grid with a bar per series spanning the days its next chapter is likely, a confidence value beside each title, and blue diamonds on days the source announced](../../../assets/ui/activity/upcoming.webp)
<hr>

The Upcoming tab in Activity shows each series' likely next chapter on a five-week grid, as a span
with a confidence rather than a date. Release times a source announces (MANGA Plus) are shown on
the day, and Maki checks again just after them.

The **Next chapter** panel under Details on the series page shows the same estimate with the usual
gap between releases, a line with the past release days, today and the expected days, and when the
next check is due. It says so when a chapter is late, when the releases have no steady rhythm, and
when a series has gone quiet or is finished.

## Automatic source matching

![Sources panel on a series page with Atsumaru and MangaDex linked by cross-id, Weeb Central found, TopManhua and MangaPill still matching, and a delisted-chapter alert above](../../../assets/ui/series/sources-matching.webp)
<hr>

Adding a series returns instantly. Matching runs in the background and can be re-run or fixed by
hand.

- Sources are drag-ordered by preference and can be disabled globally.
- The series page can compare linked sources side by side on sampled page quality.
- A single chapter can be re-fetched from another linked source: pick the copy that looks best
  and Maki downloads it again from there.
- A result that comes close to the series title but not close enough to link on its own is offered
  as **Is this it?** with **Link** and **Dismiss**.
- On MangaDex you can prefer or block scanlation groups, for every series or for one. See
  [Choosing sources](/Maki/guides/sources/choosing-sources/#scanlation-groups-on-mangadex).
- A chapter that is still early access on one source is taken from another linked source that has
  it free, and only waits when none does.

![Is this it? card under the linked sources offering MangaPill's Sousou no Frieren, with its authors and synopsis, and Link and Dismiss buttons](../../../assets/ui/series/near-miss.webp)

Files that no source chapter claims still become chapters. A chapter file gets a row under its
number, and a volume file gets a row for each chapter its page names mark. A volume file with no
chapter marks gets one **Vol.N** entry per volume it spans while no source lists any chapter of the
series. Once sources list chapters, only volumes past the last volume they list get an entry, so you
can still read and mark read the volumes the sources have not reached. Entries can be read but are
never downloaded. Chapter 0 and files with no number are left alone, but you can add a chapter for
them by hand (below). Once sources list chapters, numbered rows take their links, and each entry
gives way to the numbered chapters on its file, with its reads moving onto them.

## Split chapters

Some sources split a chapter into parts, such as 12.1 and 12.2, that others list whole. Maki compares
the page images and keeps one chapter.

- **Parts on one source, whole on another.** When the pages match, the parts count as the whole
  chapter, and Maki can download it from either source.
- **Parts on every source.** When there is only 2.1 and 2.2, Maki joins them into chapter 2, and joins
  the files once you have all of them. The newest chapter stays in parts until the next one is out.
- **Kept separate.** Parts whose pages do not match, such as extras, stay as they are. So do two
  groups' versions of the same chapter.

Part files that were joined go to the recycle bin, and your progress, bookmarks and notes move to the
whole chapter. While sources still number chapters differently, the Sources section of the series page
warns about it and names the sources that disagree, behind **Show pairs** when there are several. It tags
each source **Sub-chapters** or **Whole chapters**.

## Edit chapters by hand

When the sources don't list everything or number it differently, set chapter numbers and volumes
yourself. On the series page's **Chapters** tab, click **Select**, pick chapters (shift-click for a
range), then open the **...** menu in the bar at the bottom:

- **Edit chapter**, with one chapter selected, sets its number, volume and title.
- **Renumber**, with several selected, gives them a new first number and keeps the gaps between
  them. **Set the volume** puts them all in one volume, or clears it when left empty. This fixes a
  source that starts again at chapter 1 each volume. The dialog shows the result, such as "Ch. 3-6
  becomes Ch. 201-204", and warns when a new number lands on a chapter it cannot merge into.

![Renumber chapters dialog over four selected Frieren chapters, set to start at 201 in volume 2, saying Ch. 3-6 becomes Ch. 201-204](../../../assets/ui/chapters/renumber.webp)

Refreshes keep what you set, and the source stays linked, so the chapter still downloads from it.

![Edit chapter dialog for Ch. 3 with Chapter, Volume and Title fields](../../../assets/ui/chapters/edit-chapter.webp)

A file that no chapter fits, including one whose name carries no number, can get a chapter of its
own: on the **Files** tab, open **Link chapters** for the file and choose **New chapter**. A chapter
with no number or volume needs a title.

**Mark chapters**, on the row of a volume file in the **Files** tab, is for a volume whose chapters all
open at its first page. Click the first page of each chapter, or let **Suggest** find them from the
folders in the file or its contents page. Each chapter then opens on its own pages for every reader.
The file itself is not changed, and the marks go when another copy replaces it.

## Delisted and missing chapters

A chapter that no enabled source lists any more is flagged as **Delisted**, with a badge and a
filter on the series page. An alert there offers **Show them** and **Keep them**. The flag clears
itself if a source lists the chapter again, and a sync that delists chapters you have files for
sends one inbox warning per series. Nothing is downloaded or deleted because of it.

![Chapter rows where one chapter carries a Delisted badge next to Not downloaded, between downloaded and read chapters](../../../assets/ui/chapters/delisted.webp)

Chapters no source has can still come from your indexers: **Search releases for chapters no source
has** is on by default once an indexer and a download client are set up. See
[Torrents](/Maki/guides/sources/torrents/#getting-a-release).

![Volume releases card with Search for volume releases and Search releases for chapters no source has switched on, and Minimum seeders, Auto-grab size limit, Approve automatically and Search limits rows](../../../assets/ui/settings/volume-releases.webp)

A chapter whose file has gone from disk says **File missing**, with a count in the chapter heading,
a filter and a **Relink files** button. Relink shows how many chapters are on disk now and how many
will be afterwards. When it can't read the folder it names the folder and the likely cause.
Downloaded counts leave these chapters out. See
[Health checks](/Maki/guides/running/health-checks/#missing-files-that-moved).

## Stray chapter numbers

A source sometimes lists a chapter with a number far past the end of a series, like a chapter 9000 in
a series of 52. Maki leaves it out when the number jumps more than the **Stray chapter limit** past
both the series' total and the chapter before it. Chapters that simply run on past an outdated total
are kept. The limit is 20, under **Settings → Downloads → What is queued by itself**, and 0 keeps every
chapter.
Strays already in the library go on the next refresh unless they are downloaded or read.

![Download queue card opened on Stray chapter limit, set to 20](../../../assets/ui/settings/stray-chapters.webp)

## Multilingual libraries

A series' link to a source can hold several languages, each with its own chapter rows and files,
with the language recorded in ComicInfo.xml. Per-user title-language preferences pick the display
title without renaming anything on disk.

## Torrents

Search releases through Prowlarr or Jackett, grab them with qBittorrent, Transmission or Deluge,
and auto-import on completion. Torrents share the queue with scraper downloads, and files are
hardlinked into the library where possible. A release whose title names a related work (a spin-off
or sequel) better than the series itself is rejected.

![Kaguya-sama series page with a volume torrent downloading in a banner above the details, with an Open Activity link](../../../assets/ui/series/torrent-download.webp)

Maki can also remove a torrent from the client, right after import or once it reaches a seed ratio
or seeding time. This is off by default. Turn on **Remove torrents from the download client after
import** under **Settings → Downloads → Download client → Finished torrents**, and **Also delete the
downloaded files** under it to delete the data as well. A torrent that stalls is failed after a limit you set, declined, and replaced by
the next best release. **Look for volume releases first** tries a volume release before downloading
a new series chapter by chapter. See [Torrents](/Maki/guides/sources/torrents/).

Anything that is not already CBZ is converted on the way in:

| Input | Result |
|---|---|
| `.zip` | Placed unchanged (a CBZ is a zip) |
| `.cbr`, `.rar`, `.7z`, `.tar` | Repacked as CBZ |
| Folder of loose images | One CBZ per folder |
| PDF | Kept as is and read in place |

Manual library import converts files the same way and leaves your originals in place.

## Activity queue

One row per series and a card for each running download, live with per-page progress. **Download next**
puts a whole series first. You can pause, move or remove a series, retry or remove single chapters, and
review downloads that need a decision, for example an import that would replace existing chapter files. Failed downloads
stand together by cause with the step that helps. New chapters download ahead of big backlogs, a drive running low on space
holds the downloads for that root folder, and the queue shows roughly how long it has left. See
[Activity, Wanted and the queue](/Maki/guides/getting-started/activity-and-queue/).

![Activity queue with a Kaguya-sama torrent and a Frieren chapter downloading, one more Frieren chapter queued with move and pause buttons, and a History list below](../../../assets/ui/activity/queue-torrent.webp)
