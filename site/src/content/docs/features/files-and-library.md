---
title: Files and library
description: Output layout, page conversion, the library view, health checks and Mihon import.
---

## Output

The default layout is one folder per series, such as `Berserk (1989)`, holding files such as
`Berserk Vol.3 Ch.24.cbz`, with configurable folder and file naming. ComicInfo.xml carries series,
chapter number, volume, authors, genres, language and reading direction. Files are written
atomically, so a reader never sees a half-written CBZ. Maki can also write a `cover.jpg` into each
series folder for readers that look for one, if you turn on **Save a cover.jpg into each series'
library folder** under Settings, Library.

![Folder and file naming card with the series folder format, the chapter file format, a Rename every series to current format button, Folders on import set to Rename the folder, and Rename imported files to the chapter file format switched on](../../../assets/ui/settings/naming.webp)

## Page conversion

Off by default (Settings, Library, Page conversion). Pick WebP, AVIF or JPEG XL and a quality, with
separate targets for black-and-white and colour pages, so colour inserts can go to JPEG XL while
the manga around them goes to AVIF. New downloads are stored with their JPEG pages in that format,
unless the quality is Lossless. PNG pages are lossless WebP at the Lossless stop or with **Keep PNG
pages lossless** on, and follow the quality otherwise.

There are five quality stops, Smallest, Compact, Balanced, High and Lossless, and High is the
default. Setup is one page: per-file rules and the default sit in one table, each target previews
on your own pages of that kind, and each row shows how big its files would end up. A series' own
setting can change which rule applies. Each series can be undone on its own. See
[Page conversion](/Maki/guides/library/page-conversion/).

![Page conversion setup page with Convert pages on, three Where do you read presets, a rules table whose Everything else row targets AVIF Compact for black-and-white and AVIF High for colour, Keep PNG pages lossless and Split very tall pages checkboxes, and an estimate of the size now and after conversion](../../../assets/ui/pages/page-conversion-setup.webp)

Conversion can also split very tall webtoon pages into shorter ones in the blank gaps between
panels, which e-readers and KOReader handle far better.

New downloads, upgrades and torrent imports are converted in a background queue after they land, so
downloads finish sooner. A file waits while someone is reading it, and Page conversion in Settings
shows how many files are queued.

A pausable library pass converts the files already on disk, one at a time, and shows what it saved.
Several pages of a file are encoded at once; the setup sets how many (by default half the cores,
between 2 and 4).

**Skipped on purpose**

- A page or file that would not come out at least 5% smaller.
- WebP, AVIF and JPEG XL pages, animations, pages with more than 8 bits per channel, pages under
  16 KB and pages over 16,383 pixels on a side.
- Files hardlinked to a torrent client's copy.

Originals wait in the upgrade trash (`.maki-trash/<series id>/conv-*`) for the trash retention
period. The pass pauses itself rather than leave less than 1 GB free.

**Compatibility.** WebP opens in every reader Maki works with (browsers, Kavita, Komga, KOReader,
Mihon, Panels). AVIF does not open in KOReader or on iOS before 16. JPEG XL pages are about the size
of WebP's and convert about three times faster. Maki's reader shows them as they are in browsers
that support JPEG XL and as WebP everywhere else, and OPDS, Komga and KOReader always get WebP pages.
A CBZ you download keeps its JPEG XL pages, which KOReader and most comic apps cannot open.

Upgrades, source quality estimates and the quality shown on the series page keep judging a
converted chapter by the size and format it was downloaded in, so converting never makes a copy
look like a worse release.

## Watermarks

Off by default. Turn on **Remove aggregator watermarks** under **Settings → Library → Watermarks**, and
Maki searches every chapter file for the logos and names sites stamp on pages, see-through or solid. It
paints them out as pages are served and before they are upscaled. The files on disk stay as they are.
Under a solid badge there is nothing left of the page, so Maki draws that patch from what surrounds it.

The first search of a library runs in the background, one page at a time, and waits while you read.

![Watermarks card switched on, with 1,286 of 2,140 chapter files searched and marks found in 6 series so far](../../../assets/ui/settings/watermarks.webp)

## Library view

![Library page with series, monitored, on disk and missing counts, the filter bar with saved filters, and a grid of covers with read progress and new-chapter badges](../../../assets/ui/library/top.webp)
<hr>

Grid, list or table view, with density options. Shows download state, read progress and monitor
status. Press **Monitored** or **Missing** at the top to see only those series. Each cover has a menu on hover or focus to open, continue, monitor or mute the series.
Reading progress is a ring around the status disc, which turns into a check once you've read
everything. It can sit on the progress bar instead, under **Settings → Preferences →
Reading progress on covers**.
**Automatic** switches to the bar once you have read in Maki's reader on 3 days in the last 30. "N new" counts the unread chapters in the series' latest batch of added files. The
title filter tolerates typos, and shows the closest titles when nothing matches exactly.

- **Table view.** A small cover and the title, plus columns you pick and order yourself: status,
  chapters, unread, added, last read, latest release, size on disk, sources, quality profile, next
  check, year, author, community score, your rating and tags. Click a header to sort, drag its edge
  to resize, double-click the edge to reset.

  ![Library table view grouped by status, with the Ongoing group open and columns for status, chapters, unread, last read, latest release, size on disk and sources](../../../assets/ui/library/table.webp)

- **Group by** status, tag, type or root folder (root folder only with more than one). Each group
  has a header with its count and folds away on click. A series with several tags is listed under
  each of them.
- **Filters.** Status, reading status, type and your most common genres are chips at the top of the
  filter panel. Every other filter opens its own page in the panel: source, chapter count, year
  range, author or artist, publisher, root folder, tags and genres (include or leave out), incognito,
  muted notifications, anime adaptation, numbering clash, series with their own read file cleanup or
  page conversion setting, and series added within the last N days.
- **Sorts** include year, community score, most unread, latest chapter released, chapter count and
  author. Series with no value for a sort always go last.
- **Shelves** stand above the covers: one for each reading status and one for each saved filter.
  Saved filters can be renamed and reordered, and one can be the view the Library opens with. The
  search, sort, filters, grouping and view also live in the address bar, so a view can be bookmarked
  or sent to someone.
- **Select mode** works on a range with shift-click, and a bar at the bottom holds the actions:
  refresh, rescan files, metadata, search missing, monitoring, move, rename files, mark read or
  unread, reading status, incognito, clean up read files and page conversion. They run on the server
  as one job, keep going if you close the tab, and can be stopped.
- **Selected series stay selected** while you search, filter or group. The bar says how many of them
  are hidden, such as "5 selected, 2 hidden", and an action takes the hidden ones too. Click
  **2 hidden** to see only what is selected.

![Library in select mode with a bar at the bottom showing the selected count, All, Search missing, Monitoring, Tags, Refresh, a menu with the rest, Archive and Remove](../../../assets/ui/library/select.webp)

Per-series incognito has two levels: **No scrobble** keeps a title out of trackers, and **Full** keeps it
out of trackers and Stats. Neither hides it from the library.

Every series also has your own **reading status**: Plan to read, Reading, Completed, On hold or
Dropped. A new series starts as Plan to read, and reading it anywhere Maki can see moves it to
Reading. It becomes Completed when MangaBaka lists the series as completed and you have read every
chapter its progress counts. On hold and Dropped series leave Continue reading until you read them
again. Connected trackers get the status too. **When I stop reading a series** (Settings, Reading) can put a
series on hold, or drop it, after a number of days without reading, counting only days when something was waiting
to be read.

![Reading status card with switches to put a series on hold or drop it when you stop reading it, both off](../../../assets/ui/settings/reading-status.webp)

**Auto-tag rules** (Settings, Library) tag a series as it is added when it matches every condition
you set: genre, type, content rating, root folder, who added it, and how it came in. **Apply to
existing series** on a rule tags what is already in the library, after showing how many series it
will tag.

Archived series sit under **Archived (N)**, where you can restore them or remove their files in
bulk. See [Archiving a series](/Maki/guides/library/archiving/).

## Search and do

`Ctrl` + `K` (`⌘` + `K` on a Mac), or the search button at the top, opens one window for the whole app.
With nothing typed it lists every page. Type to find a series, a page or a setting. The best match has
**Open series**, **Read** and **Chapters**: `Enter` presses the first and `Tab` goes to the next.
`Ctrl` + `Enter` on a series starts reading.

It also does things:

- `kubo 54` reads chapter 54 of the series that fits "kubo". A chapter that isn't on disk can be
  downloaded from there.
- `kubo read to 54` marks everything up to chapter 54 read, with **Undo**.
- `rate kubo` lists the ten ratings.
- `pause` pauses downloads until you resume, for an hour or until tomorrow morning.
- `background` tries another background as you move through the list. `Esc` puts the old one back.
- `backup` makes a backup, and `random` picks something unfinished for you.

What your library lacks is looked up in the catalogue, and **See all results** opens Add series with the
same words. You only see actions your account may use.

## Library health

![Health overview with server issue, open file problem and scanned file counts, a Running now panel, a system check warning for FlareSolverr, a Scheduled jobs table with Run now buttons, and the image cache panel](../../../assets/ui/pages/health.webp)
<hr>

Health opens on how many things need you and what to start with. Admins can index and verify archives,
and find missing, unreadable, duplicate or suspicious files, listed by series with a map of each one's
files and one button to download all its missing files again.
A missing archive that moved, for example after a series folder was renamed outside Maki, is found
by name, size and page hashes and relinked by itself after each library scan. A match on name alone
waits on the Missing filter for you to confirm. Spare duplicates can be deleted in one click. The
Overview tab also shows what Maki is busy with right now, the scheduled jobs, with **Run now**, and
what was fixed lately. Repeated findings of one kind fold into one row that can be hidden until it gets worse, for a week or for good. A checked
replacement for a missing file goes into the library by itself. Deletions wait for your review, and so
does a replacement when the old file is there or a reader has a bookmark, a page note or an open page in
the chapter. Unlinked CBZs can be imported. The History tab
keeps a timeline of status changes, and failed repairs can be retried or dismissed. See
[Health checks](/Maki/guides/running/health-checks/).

![Health Files tab listing missing Frieren and ONE PIECE chapter files, each with Missing findings and a Review button](../../../assets/ui/health/files-findings.webp)

## Mihon backup import

Upload a Mihon backup (`.tachibk` or `.proto.gz`) on the Import page to add its library. Entries
are matched by tracker ids, then by title, with a review table for fixes. Categories become tags
and read chapters are marked read.
