---
title: Stats and Rewind
description: Pick a range on the Stats page, play Rewind for a year, and keep a series out of your stats.
---

For what each section measures, see [Stats](/Maki/features/stats/).

## Choose a range

Six presets: **30 days**, **This month**, **90 days**, **12 months**, **Year** and **All time**.
**Year** adds a picker for **Whole year** or a single month.

![The Stats range control with the This month, 30 days, 90 days, 12 months, Year and All time options](../../../../assets/ui/stats/range.webp)

Each figure compares against the window before it. The current year compares against the same days
of last year, the current month against the same days of last month, and a past month against the
whole month before it.

## Sections

**Reading**, **Rhythm**, **Taste**, **Habits**, **Library** and **Progress**. **Progress** shows
levels, streaks, achievements and reading time on two tracks: **Reader** (your own reading) and
**Library** (the whole instance). Achievements stay unlocked once earned.

## Look at another reader

Admins get a **Reader** picker at the top of the page to switch accounts. Incognito reading stays
hidden even from admins.

## Play Rewind

Rewind is a slideshow of one year: chapters and volumes read, time in the reader, your busiest
month, your most-read series, the genre you kept coming back to, how much your library grew, the
series you finished and the ones you dropped, and a recap.

1. Open **Stats**.
2. Click **Play Rewind**. It stays disabled until that year has reading, downloads, or series added
   or removed.
3. Use the pause control to stop on a slide, and **Close Rewind** to leave.

![The opening Rewind slide with the mascot and the year, over blurred covers, with slide progress bars along the top and a close button](../../../../assets/ui/stats/rewind.webp)

Rewind always covers a calendar year: the current one, or the one picked when the range is **Year**.
Other ranges do not change it. It plays only for your own reading, so the button is missing while you
view another reader. `/rewind` redirects to the Stats page.

## Keep a series out of stats

Choose **Automation → Incognito** from the series' actions menu:

- **Off** records everything.
- **No scrobble** skips tracker pushes only. The series still counts in your stats.
- **Full** also leaves the series out of Stats, Rewind and your reading history. Maki still saves your
  progress and reading time.

![The Automation menu on a series with Monitor, Notify and Incognito controls, Incognito set to Off with No scrobble and Full beside it](../../../../assets/ui/series/automation.webp)

The reader's settings panel has a separate **Incognito** toggle for the current session.

:::caution
**Full** hides reading, it does not discard it. When you switch the series to **Off** or **No
scrobble**, what you read while it was on **Full** appears in Stats, Rewind and your history. After you
switch to **Off**, connected trackers can catch up too.
:::
