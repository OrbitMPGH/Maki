---
title: Chapter upgrades and quality
description: How Maki replaces a chapter with a better copy, how quality profiles and quality formats decide what counts as better, and where the replaced file goes.
---

An upgrade swaps a chapter you already have for a better copy of the same chapter. The daily
scan, the quality profiles and the quality formats are all in the **Quality and upgrades** section of
**Settings, Downloads**. A profile or a format opens in its own row.

## Source tiers

Every copy has a tier showing where it came from. Tiers are compared before anything else. The
default order, highest first:

1. **Volume.** A digital volume release, usually from a torrent.
2. **Official.** An official source such as MANGA Plus or WEBTOON.
3. **Scanlator.** A scanlation source, or a torrent whose tags name a group.
4. **Aggregator.** A copy scraped from an aggregator source.
5. **Unknown.** An imported file Maki has not measured, or whose origin is lost.

A profile can reorder the tiers, group two so they rank equal, and switch any tier off.

## Quality profiles

A profile decides which tiers a series accepts and when a chapter stops being upgraded. Each series
uses the default profile unless you pin another under **Upgrades → Quality profile** in its actions
menu.

| Setting | What it does |
| --- | --- |
| The list | Which kinds of copy count, best on top. Drag one, or use its arrows, to move it. **Never download** switches a kind off, and **Same as above** makes two count the same |
| **Good enough** line | The cutoff. Upgrading stops once a file reaches a kind above the line and, if **Upgrade until score** is set, that score |
| **Upgrade until score** | A score a file must reach before upgrading stops. `0` ignores the score, so only the cutoff matters |
| **Minimum score gain** | How much better a same-tier copy must score to replace the file |
| **Maximum score loss for a higher tier** | How much worse a higher-tier copy may score and still replace the file. Empty means a higher tier always wins |
| **Page tolerance %** | How many fewer pages a candidate may have than the file it replaces |
| **Resolution weight**, **Compression weight** | Points for image sharpness and compression. `0` turns each off |
| **Allow replacing unknown-tier files** | Lets unmeasured imports be replaced |
| **Format scores** | Points for each quality format |
| **Let the daily scan upgrade this profile's series** | Includes the profile in the daily scan |

**With these choices** counts, before you save, how many files the profile's series would have replaced.

![Best copy from any source profile open for editing, with the tier order table, cutoff, score fields, resolution and compression weights, and format scores for Raw or machine translated and Trusted digital ripper](../../../../assets/ui/settings/quality-profile.webp)

Starter profiles are added on first run: **Never upgrade** (keeps what was downloaded first),
**Replace aggregator copies**, **Upgrade to official releases**, **Upgrade to digital volumes** and
**Best copy from any source**. On a fresh install, **Best copy from any source** is the default
profile. You can edit or delete them.

![Quality profiles card listing the starter profiles, with Best copy from any source marked Default and Never upgrade showing Upgrades off](../../../../assets/ui/settings/profiles.webp)

## Quality formats and scores

A quality format is a named set of conditions on a copy. Conditions can check the source, the source
kind, the image format, the release name (regex), the language, or the group. A format matches when
every required condition matches and, if it has any optional conditions, at least one of those does
too. A format with no conditions never matches.

A profile gives each format a score, and a format scores 0 unless the profile says otherwise. The
seed data's example gives `-100` to raw or machine-translated copies and `20` to a trusted digital
ripper.

![Quality formats card listing Raw or machine translated and Trusted digital ripper, each with its conditions and the profiles that score it](../../../../assets/ui/settings/formats.webp)

A copy's score is the sum of its matched format scores plus measured points:

- **Resolution** uses the median page width. Each doubling adds the resolution weight.
- A copy enlarged from a smaller original is scored at the width it was made from. **Find a better
  copy** marks it **Upscaled**.
- **Compression** uses image data per pixel. Each doubling adds the compression weight.

Maki measures once it has the archive. Before a download, it scores a listing from what it knows and
gives unknown attributes their best possible value, so anything that could still reach the upgrade
gets downloaded to be measured.

## When a copy replaces a chapter

A candidate replaces a file only when all of these hold:

- Its tier is allowed by the profile.
- It has at least as many pages as the file, within the page tolerance.
- The file has not already met the cutoff and the upgrade-until score.
- A higher-tier copy is not more than the maximum score loss below the file's score. A same-tier
  copy beats the file by the minimum score gain. Maki always requires at least one point, so two
  copies with the same score never swap.
- The file is not marked **Protect from upgrades**.
- The file is not shared. A volume file that backs several chapters is not replaced by one chapter's
  copy.

When a download finishes, Maki measures it and judges it again against the file as it is at that
moment, under the profile as it is then. A loss deletes the new archive. A win moves the old file
into the series' trash and puts the new one at the same path. Maki records a history entry, so the
change can be reverted.

![Upgrades tab on the Activity page with a recent Dandadan upgrade and its revert button, above a Cutoff unmet table of files with their tier, score and profile](../../../../assets/ui/pages/activity-upgrades.webp)

## The daily scan

The scan runs once a day at **Daily scan hour**, in server local time, and queues upgrades for
series whose profile allows it. The scan is off by default. Turn on **Run the daily scan** and pick
a **Default profile** in the same section. The hour and the limits below are under **Schedule and
limits**.

![Upgrade scan card with Run the daily scan switched off, Default profile set to Best copy from any source, Schedule and limits, Replaced files kept, and a Scan now button](../../../../assets/ui/settings/upgrades.webp)

- **Max upgrades per day**: `0` means no cap.
- **Quiet period (days)**: a chapter is skipped this long after it was added or last upgraded. Only
  the daily scan waits. A manual scan ignores it.
- **Read chapters**: **Skipped** leaves out chapters that everyone reading the series has finished. It
  covers the daily scan and the volume release search.
- **Incognito series**: **Skipped** leaves out series set to No scrobble or Full incognito.

Replaced files wait in `.maki-trash/<SeriesId>/` in the root folder for the days set under **Replaced files**
(default 14), then housekeeping deletes them. See
[Retention and deleting files](/Maki/guides/library/retention/).

:::tip
Converting a file to WebP or AVIF does not make it look like a worse copy. Maki scores it as the copy
it was downloaded as. See [Page conversion](/Maki/guides/library/page-conversion/).
:::
