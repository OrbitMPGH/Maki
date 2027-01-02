---
title: Activity, Wanted and the queue
description: Where downloads show up, what Wanted means for a chapter, and how to queue the chapters you are missing.
---

## Activity

The **Activity** page (`/activity`) has three tabs.

- **Queue** shows what is downloading and which series wait. The figures on top are **Downloading**,
  **Waiting**, **Need you** and **Time left**, and lead to their part of the page. **History**, below,
  lists finished and cancelled downloads.
- **Upgrades** lists files that fall short of the quality cutoff in their profile. When none do, it
  says **Every file meets its cutoff**. Volume releases waiting for you are listed first. Each
  recent upgrade has a **Revert this upgrade** button while its replaced file is still in the trash.
- **Upcoming** shows each series' likely next chapter on a five-week grid, as a span with a
  confidence, not a date. A release time that a source announces appears on its day.

![Upcoming tab with a week grid where each series has a pink bar for its likely release span, a confidence value beside the title, and blue diamonds on days a source announced](../../../../assets/ui/activity/upcoming.webp)

The download icon in the top bar shows an arc while something downloads. Its count is what is stuck:
red for failed downloads, amber for a release that waits for your decision. Press it to see what runs,
what comes after it, what is stuck and a button to pause. With nothing going on, it opens this page
directly.

![Activity dropdown showing the in-progress count with a Kaguya-sama torrent, a Frieren chapter from MangaDex downloading and another chapter queued, with an Open Activity button](../../../../assets/ui/activity/dropdown.webp)

When something is stuck, **Needs you** stands above the queue. Failed downloads are grouped there by
cause, each with the step that helps: **Retry**, **Remove from queue**, the series to look at, or the
setting that is missing. Failed downloads never start again on their own, except where a row
says when Maki tries next. Import, Scrobble, Health and Notifications show the same group for their
own problems, and the triangle in the top bar leads to the worst one. You only see what you can do
something about.

**Downloading now** has a card for each running download. **Up next** has one row for each series, in
the order they will download, with its waiting chapters, source and time left. Open a row to see its
chapters. Press one to see what it waits for, to retry it or to remove it.

- **Download next** puts all waiting chapters of a series right after what is running. If the series
  was paused, it resumes. **Undo** puts it back where it was.
- **Move up** and **Move down**, in the row's menu, move the series past the one beside it. A single
  chapter can't be moved, and neither can a torrent: the download client decides when it starts.
- **Remove**, in the same menu, takes the waiting and failed chapters of the series off the queue.
  **Undo** puts them back in the same place. A release is removed on its own and can't be put back.
- **Stopped** lists series with nothing left in line, only failed downloads or releases to review.
- **Clear queue** removes everything still pending and cancels downloads in progress.

**Just finished**, beside the queue on a wide screen, has a **Read** button for each series. When the queue is empty, the
page says when Maki next checks for chapters and what is expected this week.

![Queue tab with counters for In progress, Queued, Needs review and Failed above a table of two downloading rows and one queued row with move to top, up, down, pause and remove buttons](../../../../assets/ui/activity/queue-torrent.webp)

New chapters do not wait behind a big backlog. Chapters found by the monitored refresh, Smart
top-ups and a single chapter you click download first, then everything else, and **Download all**,
other bulk downloads and upgrades come last. When you read close to the last chapter on disk, that
series' next three queued chapters move to the front, ahead of a series you put next yourself.

**Time left** is a rough guess from how fast each source has been downloading lately. In a series' row
it counts until its last chapter is done. It stays hidden until there is enough download
history, and paused or held downloads are left out.

Some rows wait instead of downloading:

- **Waiting for release**: the chapter is still early access on its source. If another linked
  source already has it free, Maki takes it from there instead. Otherwise the row shows the time of
  the next check and downloads on its own once the source releases it. It does not count as a
  failure, and **Retry failed** and **Remove failed** leave it alone.
- **Waiting for disk space**: the root folder's drive is below the free space it keeps (5 GB by
  default, under **Settings → Library → Folders**). Other folders keep downloading.

Finished and cancelled downloads move to **History**, under the queue. A batch of chapters from one
series folds into one row, such as "Ch. 109–119, 11 chapters". Press a row for its details beside the
list: when it was queued and finished, its source, and its chapters, which open in the reader. A dashed
chapter came from a different source. Filter the history by
**Completed**, **Cancelled** or **Upgrades**, search it by series, or turn off **Grouped** for one
row per chapter.

![History with All, Completed, Cancelled and Upgrades filters and the Grouped button on, where one series is open to show its chapter chips, one of them dashed](../../../../assets/ui/activity/history-run.webp)

### Pausing downloads

**Pause downloads** stops new items from starting. Pick all sources or one source, and a duration:
**Until I resume**, **For 1 hour**, **Until tomorrow morning** or **Until a time I choose**. Queue
rows are untouched and downloads already in progress finish.

![Pause downloads panel with What to pause set to All sources, Resume set to Until I resume, and a Pause button](../../../../assets/ui/activity/pause-panel.webp)

To pause one series without pausing anything else, use the menu of its row in Activity, or
**Pause downloads for this series** in the download menu on its series page. Its chapters stay in
the queue and pick up where they left off when you resume.

## Wanted

Every chapter has a **Wanted** flag that records whether you want a file for it.

Maki sets the flag when it first finds a chapter, based on the series' monitor setting: **All
chapters**, **Smart**, **Main only, no specials**, or **None**. Smart keeps new chapters wanted and
queues them a batch at a time, ahead of where you are reading. A monitor setting only affects
chapters released after you change it.

On a series page, filter the chapter list to **Wanted (N)** (or use the **Wanted** column), and
select chapters to choose **Want** or **Don't want**. Unwanted chapters are skipped by every
download that queues "all wanted" chapters, and by Smart.

**Clean up read chapters** under **Settings → Downloads** can delete a file you have
finished. Its chapter stays listed as removed and is not downloaded again unless you turn **Wanted**
back on.

## Downloading what is missing

On a series page, **Download N wanted** (N is the number of wanted chapters without a file) queues
every missing chapter Maki can find. It is hidden when every wanted chapter is on disk. With 50 or
more missing, Maki asks you to confirm first.

The menu next to it has **Download the next**: the next 10 or 25 chapters, or a count you type
under **Next...**. They are queued in chapter order from the lowest missing number, and the rest
stay wanted.

![Frieren series page with the Download wanted button's menu open, listing Next 10 chapters, Next 25 chapters, Next... and Pause downloads for this series](../../../../assets/ui/chapters/download-wanted.webp)

With **Look for volume releases first** on, a new series waits for its volume release search before
downloading chapter by chapter. The series page says what is waiting and has **Download from sources
now**, and **Download N wanted** mentions a pending volume release and lets you grab it instead. See
[Torrents](/Maki/guides/sources/torrents/#volume-releases-first).

In the library, select series and choose **Search missing** from the bulk actions to search for
each one. It only appears if your account may download chapters.
