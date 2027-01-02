---
title: The reader
description: Maki's built-in reader, reading profiles, the Home screen and offline reading.
---

## Built-in reader

![Reader on a Frieren page with the quick settings panel open: the Manga profile picker, Single, Double and Continuous layouts, direction, fit, brightness and tint, and Enhance set to Always, Real-ESRGAN](../../../assets/ui/reader/settings-open.webp)
<hr>

Single, double and continuous layouts, plus a 1:1 (original size) fit. Progress is tracked and merged
with Kavita so nothing double-counts. A read meter shows how far through the series you are. The
series page estimates time to finish from comparable chapters.

- Wide pages in single-page mode can be shown whole, split into two halves in reading order, or
  rotated.
- **Crop borders** (shortcut C) trims plain white or black margins.
- **Enhance** sharpens soft pages, with browser shaders or server upscaling. See
  [Page enhance](/Maki/features/page-enhance/).
- Chapters with very tall pages open in continuous mode on their own.
- In continuous mode the next chapter follows below the last page, after a wide break with its name.
  Chapters missing in between still stop you with a notice.
- The **chapter list** (`L`, or the series name at the top) shows what you have read, finds a chapter by
  number or title and goes there.
- On a phone the controls have names: **Chapters**, **Pages**, **Bookmark**, **Notes** and **View**, which
  holds the layout, zoom and page settings.
- Continuous mode also moves a screen at a time with a tap on the top or bottom of the screen, or
  with `Space`, `Page Down` and `Page Up`. **Adaptive scrolling**, on by default, tries to keep
  panels and their dialogue together across those screen turns. Auto-scroll (`A`) has ten speeds
  and pauses while you touch the screen.
- The gear opens a quick settings panel that says what a change applies to: a profile and every
  series using it, this series, or your defaults.
- The page bar has one segment per page, lit up to the page on screen. Hover a segment for that
  page's thumbnail, and click or drag to jump. Bookmarked pages are flagged on it, and `,` and `.`
  jump to the previous and next bookmark.

  ![Reader page bar along the bottom with one segment per page and a thumbnail shown above the hovered segment](../../../assets/ui/reader/page-bar.webp)

- In the Single and Double layouts, pinch to zoom around the point between your fingers (or use
  Ctrl and the scroll wheel, or a trackpad pinch), swipe sideways to turn the page, which follows
  your finger, and use the scroll wheel to turn pages too. Double-tap zooms in on the spot you tapped. Pinch and Ctrl and the
  scroll wheel zoom in Continuous too.
- Tap zones come in four layouts: Sides, L-shape, Kindle and Edges. Their size can be changed and
  back and forward swapped, and they are drawn on the page while you adjust them.
- **Hide credit pages** leaves out scanlator credit, recruitment, donation and notice pages at the
  start and end of a chapter. Maki finds pages that repeat at the same edge of nearby chapters and
  reads their text, so copyright pages, title pages and covers stay. Your files are never changed.
- **Skip recap**: webtoon chapters that open by repeating the end of the previous one get a button
  in Continuous layout that jumps to where the new pages start, or skip it automatically.
- Continuous mode can show a progress rail down the right edge that you drag with the bars up.
- Page backgrounds: dark, OLED black, white, grey and Auto, which takes the colour of the page's edge.
- The end of a chapter does more. On the last chapter of a series you have finished, it asks for
  your final rating. It shows about how much reading time is left in the series at your pace, and
  when you are caught up, a rough span for the next chapter, such as "usually comes in 1 to 2
  weeks", never a date.

![End of the last downloaded chapter of Frieren with the read progress, the time left in the series, a note about wanted chapters, and Back to series, Stay here and Add a note buttons](../../../assets/ui/reader/chapter-end.webp)

## Chapter notes

Write a note on any page while you read. Keep it private or share it with everyone who can see the
series, and reply to other readers' shared notes. On wide screens notes sit in the margin beside
their page, and other people's notes stay folded until you finish the chapter. See
[Chapter notes](/Maki/guides/reading/chapter-notes/).

![Reader with three notes in the margin beside page 1: a shared note with one reply, a private note, and Rin's shared note folded behind a Show button](../../../assets/ui/reader/notes.webp)

## Chapter map and Last pages

**Map** in a series' **Progress** card swaps the bars for one cell per chapter: read, in progress, on
disk, wanted, not wanted, or not at any source. Select a chapter to open it in the reader when
it is on disk, or to show its row in the **Chapters** tab. On longer series a small card with that button
opens first. Above 100 chapters you can pick a range of 100, above 300 the map opens on the range you
are in, and **All** is offered up to 1,000. **Map** or **Bars** is one choice for every
series.

![Progress card of Frieren set to Map, with one cell per chapter coloured by read, on disk and wanted](../../../assets/ui/series/chapter-map.webp)

**Last pages**, the button joined to Continue reading on a series page, shows the last pages you read,
with the one you stopped on ringed. Pick one to open the reader there. Your saved place does not move
until you turn a page. **Enlarge** opens the pages near full size.

![Last pages of Frieren under Where you left off, Ch. 63, page 12 of 18, with page 12 ringed and earlier pages beside it](../../../assets/ui/series/last-pages.webp)

- A webtoon shows one window onto the strip, with a **Here** line where you stopped.
- Credit and notice pages Maki has found are left out. If you stopped on one, the page before it is
  ringed.
- Pages of an Erotica or Pornographic series stay blurred until you choose **Show**.

The Continue reading card on Home has a **Last pages** pill too, and an **N left** pill that opens a map
of the chapters you can still read there.

## Finishing a series and reading it again

A completed series you have read to the end says **Finished** in place of **Progress**, with the
time you spent, the number of sittings and the days from start to end. Listed chapters that are not
wanted do not count against it. **After this** on the Details tab names up to three series to go on
with: the next in the story, one by the same author and the closest in feel. **Archive** there puts
the finished series away, and **Not now** closes the card.

**Read again** opens the first chapter and starts a second reading. The bar then counts this
reading, and Continue reading, the reader and connected Komga and OPDS apps follow it. Your read
marks stay as they are, and **Stop reading again** in the series menu ends it. If read files are
cleaned up on their own, those still to come in the second reading are kept. Mihon's Komga tracker only
moves forward, so chapters read again there don't count.

## Reading profiles

![Reader profiles card with Default for everything else, Comic for Western, Manga for manga with enhance Always on Real-ESRGAN, and Webtoon for manhwa and manhua in Continuous layout](../../../assets/ui/settings/reader.webp)
<hr>

Per-user defaults for page fit, direction and mode by series type, with per-series overrides on top.

## Home

![Home screen with Horimiya in the Continue reading card, a reading grid, a Next up row and Recently added covers](../../../assets/ui/pages/home-top.webp)
<hr>

Opens on one large card for the series you read last, with the rest of **Continue reading** in a
**Next up** tray under it, and a **Your last five weeks** card with reading days, streak and goal
progress. The large card says whether you are inside a chapter, have a new or next one waiting, or
have been away for a month, and then offers the chapter you stopped at again. Press a day in the five
weeks to see what you read on it. On a phone the row opens the whole week.

Continue reading lists every series with something left to read, most recently read first, whether
you stopped part-way through a chapter or between two. Series you put On hold or Dropped leave it
until you read them again.

**Next up** has two filters: **Nearly caught up** for series with 20 chapters or fewer left, and
**Left a while** for those whose last read and newest chapter are both more than a month old.
**Left a while** can put them all on hold at once, with one Undo.

**Catch up** in the same row makes one sitting out of several series. Say how long you have, from 15
minutes to everything new, or how many chapters while Maki doesn't know your pace yet. It fills that with
new chapters first, then the chapter you are in the middle of in each series, then series with 20 chapters
or fewer left. Drag the series into another order, leave some out or add chapters with the plus, then press
**Start**.

- The end screen leads from the last chapter of one series into the next. **Skip** passes a series over,
  and **Back to** brings it back.
- The reader's bars say which series you are at and about how long is left.
- Leave at any time. The button then says **Go on** for a day, on that device.
- A chapter is new when you had read everything on disk before it came in. With nothing new the button says
  **Read for a while**.

**Continue from the anime** shows the season, the chapter it ends at and how far into the manga that
is, with a button for the first chapter after it. **Popular and not on your shelf** leaves out what
you already have. **Recently added**, **You might like** and
the other rails follow, and a library rail can show one of your saved Library filters. Every part can be reordered or switched off per user in the layout editor.

When nothing is left to continue, the large card stays and keeps the five-week reading card.

![Home with the large card saying Nothing to pick up right now, a Browse library button and the last five weeks of reading](../../../assets/ui/home/nothing-to-continue.webp)
<hr>

![Home layout editor listing Continue reading as the hero, then Recently added, You might like, Continue from the anime, New from creators you follow, Popular and not on your shelf and a Romance on the shelf library rail, with drag handles and Add a rail](../../../assets/ui/home/edit-layout.webp)

## Install as an app and read offline

Maki installs to a phone or desktop home screen. Save chapters or whole series to the device, or let
it keep the next few unread chapters of what you're reading. Library and series pages you have
visited still open offline, and progress read offline syncs when the connection returns. Push
notifications can announce new chapters. See [Offline reading](/Maki/guides/reading/offline-and-app/).
