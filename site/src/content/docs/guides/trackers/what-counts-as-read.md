---
title: What counts as read
description: When a chapter counts as read in Maki, and what each reading path sends to your trackers.
---

A chapter counts once Maki records it as completed, and the scrobbler sends the highest completed
chapter number to each tracker. The rule is the same for every reading path.

## How a chapter reaches a tracker

Maki keeps one high-water mark per series, the highest chapter you have finished. Each sync sends
that mark to every connected tracker that has the series.

- The number sent is the chapter number rounded down. Chapter 12.5 sends 12.
- The mark never goes down. Marking chapters unread in Maki leaves your trackers' progress alone.
- Trackers only move forward, as described in [Connect a tracker](/Maki/guides/trackers/connect/).
- Chapters you tick off as watched also move the mark, so a watched anime season updates your manga
  progress too.
- A series you mark Completed is sent as completed with the tracker's own full chapter count, not
  the mark.

## Maki reader

The reader completes a chapter when you reach its last page. Opening it and reading the first pages
does not count. If the last page is a wide spread split in two, the chapter completes once you have
seen the second half.

## OPDS

OPDS apps read by fetching pages, so each page request is a progress signal. Earlier pages move your
resume position but do not complete the chapter. Fetching the last page does, with one exception:
many readers fetch the final page first to size their page bar, so Maki ignores a last-page fetch
when nothing has been read from that chapter yet.

## KOReader

KOReader reports the page you reached, including when you read offline, and Maki applies that to the
chapters the file covers. In a volume archive holding several chapters, reaching a page completes
every chapter before it and places you in the one it falls in. A chapter in the archive with no
chapter markers only completes on the last page, since Maki cannot tell how far into it you are. See
[KOReader](/Maki/guides/reading/koreader/) for setup.

## Kavita

- A one-time **read status import** brings in chapters Kavita already marks as read. They reach your
  trackers on the next sync.
- **Live read sync** is opt-in and pulls your Kavita progress as you read. It records read marks but
  does not move the high-water mark itself. The next scrobble sync does that.

## Progress read elsewhere

With **Import reading progress** on for a tracker, each sync marks every chapter up to the tracker's
number as read, downloaded or not. Press **Sync now** on the Scrobble page to run it straight away.

- It only adds reads. A lower number on the tracker never lowers your progress, though chapters up to it
  that you skipped in Maki are marked read. A chapter you marked unread stays unread.
- A tracker knows one number, not a list. If you skipped to chapter 50 there, chapters 1 to 49 are
  marked read too.
- A number Maki sent there itself is not read back. Only what you read elsewhere counts.
- Chapters are matched by number, so a tracker that numbers a series differently from your source
  marks the wrong ones. Leave the switch off for that tracker.
- Imported chapters don't count in your reading stats, because the tracker does not say when you read
  them.
- Imported chapters count for [read file cleanup](/Maki/guides/library/retention/#read-file-cleanup).
  If you have it on, their files are deleted for good after the days you set.
- Your other trackers get the new number on the sync after that.
- A series you have not started in Maki becomes Reading, or On hold or Dropped when the tracker says so.
- One-shots and volume progress are not imported.

## Komga-compatible API

Apps using the Komga API report a page number and an optional completed flag.

- Setting the page to the last page completes the chapter.
- `completed: true` completes it at any page.
- `completed: false` never un-reads a finished chapter. Only a delete does that.

## One-shots

A one-shot is a single chapter with no number, so there is nothing to move the high-water mark to.
Maki counts it only once it is finished, and never when the tracker lists more than one chapter or
says the work is still releasing. If the library already marks the work complete, that is enough.
Without that mark, the tracker must say the work is not releasing, or list exactly one chapter.
Until then it is not sent as a finished read.

:::tip
If a chapter has not reached a tracker, check that it was completed, not only opened. Then wait for
the next sync or press **Sync now** on the Scrobble page.
:::
