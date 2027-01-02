---
title: Health checks
description: What the Health page checks, how often it checks, and what to do about each kind of finding.
---

The Health page lists problems Maki has noticed in your setup and files. Only admins can open it,
because it shows file paths. Its menu item shows how many things need you, and turns red when other
work waits for one of them.

## The Overview

The page opens on how many things need you and what to start with, or says **Everything works**. Below
it, **Library**, **Files**, **Storage**, **Connections**, **Downloads** and **Jobs** each show a
state and a figure. Press one to see what it counts. **On hold** means a library folder is offline, so
Maki can't tell what is wrong inside it.

**Needs you** lists what is stuck, each with the button that fixes it. Open checks that nobody has to
act on follow below, and **All checks** opens every system check. The side column has what is running,
the next jobs, what was fixed lately and the image cache.

## When checks run

- System checks run every 15 minutes. **Check now** runs them immediately.
- Custom sources are probed every six hours, since a probe can take minutes.
- File scans run once a day at **Daily scan hour**. New files are analysed as they arrive. Turning
  off **Analyze new files and run daily reconciliation** under **Settings → System → Library
  health** stops both the daily scan and new-file analysis. **Scan files** still works by hand.

## What the system checks cover

- **Library:** unreachable root folders, series with no source mapping, and sources that keep
  failing.
- **Storage:** whether each library and download folder is writable, and free space per drive. A
  drive turns to warning or error below the thresholds in **Library health**, as a percentage or in
  GiB.
- **Connections:** whether download clients, indexers, Kavita, FlareSolverr and Suwayomi answer.
  Also notification connections that keep failing, custom sources that no longer match their site,
  and the MangaBaka dump (missing, damaged or stale).
- **System:** backup freshness, the scheduler, the database and the migration history. A backup is
  fresh if newer than the **Backup freshness** threshold, 7 days by default. A database written by a
  newer version of Maki shows as an error, with a link to the backups so you can restore the one
  taken before the upgrade.
- **Downloads:** failed downloads, and sources cooling down after failures.
- **Scheduled jobs:** background jobs that are failing.

File problems are separate. The **Files** tab lists the series that have some, with how many files and
what is wrong with them: missing, empty, corrupt, no pages, damaged image, duplicate, not linked, size
mismatch, ambiguous names, or unreadable. The strip in each row stands for the whole series, with
problem files taller than the rest. **Files** in the toolbar switches to one row per file.

![The Files tab listing missing archives from Frieren and One Piece, each with a Review button, above search, root, finding and status filters](../../../../assets/ui/health/files-findings.webp)

## Scan the files

**Scan files** offers two scans. If the Files tab has a root folder selected, the scan covers only
that folder, and the menu says so.

- **Index** finds missing, new or broken files. It takes seconds.
- **Verify** reads every byte to catch rotted files. Expect about half an hour per 100 GB.

![The Scan files menu offering Index, which finds missing, new or broken files, and Verify, which reads every byte](../../../../assets/ui/health/scan-menu.webp)

## Act on a finding

**All checks** on the Overview has these buttons:

- **Open** goes to where it is fixed, such as a custom source's setup wizard or a notification
  connection's settings.
- The crossed-out eye leaves the problem out of the count: **Until it gets worse**, **For a week**
  or **For good**. It means "stop telling me", not "this is fine". The check stays in the list under
  Hidden, and **Show again** brings it back. A problem that was solved counts again when it returns,
  unless you hid it for good. Only **For good** also stops its notifications.
- **Show passing** lists the healthy checks.
- A source outage row has **Refresh all**, which re-checks every series on that source. Use it once
  the site is back, so chapters released during the outage get queued.

![The All checks window with a failed FlareSolverr connection and a config drive that is nearly full, each with a Hide button, and the Show passing switch](../../../../assets/ui/health/system-checks.webp)

For files:

- The button in a series' row acts on all its files with that problem, such as **Download 11 again**.
  Its menu has the rest.
- Open a series to see its files as a map, one square each. Press a square, or a row in the **Files**
  view, for its details beside the list: what is wrong, which chapters read from the file, and what
  you can do. The arrow keys go to the next file.
- **Not linked** in the **Finding** filter splits archives without a chapter by reason, such as a file
  that moved, an identical copy, or a name Maki can't place. **Import all** links the ones that are
  ready.
- A damaged file has **Get a new copy**, and a size mismatch has **Update the record**.
- Mark a finding with **Ignore this version** or **Acknowledge** once you have decided what it means.
- Ticked series and files stay ticked across filters, searches and pages. Bulk actions report which
  files failed, and those stay ticked.
- While a library folder is offline its series say **On hold**. Nothing in them can be fixed until it
  is back.

### Missing files that moved

When an archive goes missing, Maki looks for it elsewhere in the same root folder, by file name, size
and page hashes. A match on all three is relinked by itself after each library scan, for example when
a series folder was renamed outside Maki, and the chapter keeps its read state and history. A match
on the file name alone waits on the **Missing** filter for you to confirm it.

Until a missing file is relinked or dealt with, its chapter says **File missing** on the series
page and is left out of the downloaded count. The series page has a **Relink files** button and a
filter for these chapters.

### Duplicates

A duplicate finding lists every copy and marks the one to keep: the copy a chapter reads from, or
the oldest when none does. Delete a spare from the file's details, or use the bar on the
**Duplicate** filter to delete every spare at once. If you delete the copy a chapter reads from
and an identical copy exists, the chapter moves to that copy instead of losing its file.

The **Repairs** tab lists repair and delete requests and their status. A new copy of a missing file is
checked and then goes in by itself. It waits on this tab for you to look at it when the old file is still
there, when the copy has a problem, or when somebody has a bookmark, a page note or an open page in the
chapter. A repair ends when its downloads are removed from the
queue. Open a failed one to **Retry**
it. A retried deletion comes back for review first. **Dismiss** clears a finished request, and
**Dismiss all** clears a whole group of them. A failed request drops off the list by itself once its
file is gone or has changed since, because a retry could never run. A PDF cannot be repaired, because
Maki has no other copy to replace it from.

## The History tab

The **History** tab is a timeline of status changes, newest first and grouped by day. A check's
entry names the problem and shows the status it moved from. Background jobs appear there too when
their status changes, under readable names. History keeps 90 days of events, and always at least the
newest 300.

![The History tab grouping status changes by day, such as FlareSolverr moving to Warning and the MangaBaka database check back to Healthy, with file scans between them](../../../../assets/ui/pages/health-history.webp)

## Running now and scheduled jobs

**Running now** on the **Overview** tab shows what Maki is busy with, next to its current processor and
memory use: scheduled jobs mid-run, server Enhance for readers, Prepare ahead, page conversion, downloads,
bulk series edits, source matching and the background credit page scan. A job or bulk edit can be
stopped from there, and the conversion pass, the credit scan and the download queue paused.

**Up next** shows the next four background jobs. The button beside it opens all of them, with when each
last ran and runs next. **Run now** starts one straight away.

## Image cache

The **Image cache and backups** panel on the **Overview** tab shows the space used by
posters and thumbnails, and how many posters are missing. **Rebuild missing images** re-downloads
posters that are missing or do not decode. Thumbnails regenerate on their own as the reader asks for
them. **Backup and cache tools** opens the System tab in settings.

![The Image cache and backups panel showing poster and thumbnail sizes, the missing poster count, and the Rebuild missing images and Backup and cache tools buttons](../../../../assets/ui/health/image-cache.webp)

## Tune the checks

Click the gear next to **Check now**, or open **Settings → System → Library health**. You can change
the low disk thresholds (percentage and GiB, for warning and error), backup freshness in days, the
daily scan hour, the time zone, and how many pages are decoded at once.

![The Library health settings card with the Analyze new files and run daily reconciliation switch, Daily scan hour, Timezone, Pages decoded at once, and low disk and backup freshness thresholds](../../../../assets/ui/settings/health.webp)
