---
title: Ranking and choosing sources
description: How Maki matches a series to sources, which one it downloads from first, and how to link, unlink, enable and rank them.
---

For the sources themselves, see [Built-in sources](/Maki/guides/sources/built-in-sources/).

## Automatic matching

When you add a series, Maki searches every enabled source for it in the background, and the series
shows as matching until the searches finish.

![The Sources section of a series page matching the remaining sources, with Atsumaru and MangaDex linked by Cross-id, Weeb Central found and TopManhua and MangaPill still searching](../../../../assets/ui/series/sources-matching.webp)

- A result is accepted when its title agrees closely enough with the series. If the main title finds
  nothing on a source, Maki retries with alternative titles: up to two English ones on a source that
  publishes English, otherwise the alt title in the source's own language, then the original title if
  its script fits.
- Some sources publish tracker ids such as MyAnimeList or AniList. When one matches the series, Maki
  accepts the result without comparing titles.
- WEBTOON CANVAS results are user-made, so they only match when the credited author agrees with the
  series' author. A series with no author on record never matches CANVAS automatically, but you can
  link it by hand.

Each linked source shows how it got there: **Title search**, **Cross-id** or **Manual**. A failed
search is reported as a failed source, not "no match", so a broken site does not look like a missing
series.

When a result comes close to the series title but not close enough to link on its own, the Sources
section shows it as **Is this it?** with **Link** and **Dismiss**, so an odd romanisation does not
need a manual search. A dismissed suggestion is not offered again for that source.

![The Sources section with an Is this it? card suggesting Sousou no Frieren on MangaPill, with Link and Dismiss buttons](../../../../assets/ui/series/near-miss.webp)

**Auto-match** in the Sources section of the series page searches again. It only tries sources that
are not linked yet.

### Looking for new sources

Maki also looks for new sources on its own, so a source you enable later, or a site that starts
carrying a series months after you added it, gets linked without Auto-match. Every half hour it
searches a few series on each site, never more than three per site, or one on sites that need a
browser or FlareSolverr. Series with no working source go first, then series with missing chapters.
Finished series you already have in full are skipped.

A site that had nothing is asked again after two weeks, then after a month, two months, and then
every three months. A site that failed is retried within a week. A source found this way goes after
the series' existing sources and shows a **Found later** badge. Its new chapters download under the
same rules as a refresh, so a large batch is held back for you to start.

![The Sources section of Frieren's series page, where Atsumaru carries a Found later badge](../../../../assets/ui/series/found-later.webp)

To stop it, turn off **Look for new sources** in **Settings → Downloads → Sources**. Adding a series
and Auto-match still search every source. Admins who upgrade from a version before 0.42.0 see this
notice once, with the same switch in it:

![The notice Maki now finds new sources for your library, warning about extra downloads at first and a few wrong matches, with the Look for new sources switch on](../../../../assets/ui/settings/source-discovery-notice.webp)

## Priority order

In **Settings → Downloads → Sources → Manage sources**, drag sources into order in the **Priority**
panel beside **All sources**. On narrow screens it is a tab instead. The top source is tried first
when several carry the same series. Newly enabled sources join at the bottom.

![The Manage sources window with the source list on the left, each row tagged by type, quality and language, and the Priority panel on the right ranking MangaDex first](../../../../assets/ui/settings/manage-sources.webp)

Languages affect the order too. In **Settings → Downloads → Languages**, list your languages, most
preferred first. Maki ranks each source by the most preferred enabled language it publishes in, and
uses the priority order to break ties inside that group. A source that publishes none of your
enabled languages is skipped by auto-match, but you can still link it by hand.

### Scanlation groups on MangaDex

MangaDex often has several uploads of one chapter by different groups. An admin can set preferred
groups, in order, and blocked groups for every series from the scanlation groups button on the
MangaDex row in **Manage sources**. A series can override them from its actions menu, which
suggests the groups that actually upload that series. With no preferred group, Maki takes the upload
from the group that translated most of the series. A chapter released only by blocked groups is
taken from another source instead.

## Download order

Two settings decide how a source is picked for each download.

- **Settings → Downloads → Sources → Pick a source by** sets the default. It is either **Your
  priority order** or **Best measured quality**.
- The **Download order** menu on a series overrides that default for one series. Its options are
  the default, **Manual priority** and **Best quality first**.

The Sources table on a series page lists sources in the series' default order. In manual order, drag
a row or use its arrows to move it. For a single chapter, a source that is paused or cooling down after
failures is tried last. In quality order, your manual order only breaks ties between
sources of equal quality.

Quality comes from sampling. **Measure** on the series page takes a few pages from three chapters on
every enabled source and records a quality tier for each, and **Compare** shows the same chapter from
each source in its own column. Drag the columns into the order you like and save to set the series'
download order. To measure new series automatically, turn on **Measure sources when a series is
added** in the Sources section of Downloads settings.

Smart Download waits until a new series' sources have been measured, so its first batch doesn't go
to a source ranked on a guess. If no measurement ever ran, it starts one, and it starts downloading
as soon as the measurement finishes.

### Automatic adjustments

The automatic order also moves sources around based on how they behave. A manual order is left
alone.

- A source that keeps failing, three failures for every success over 30 days, moves behind the
  others.
- Sources measured on the series go ahead of unmeasured ones.
- Paused sources, sources cooling down after failures, and sources that only serve previews are
  tried last.
- A source tried last despite its quality shows a **Tried last** badge. Hover it to see why: its
  downloads keep failing, or its chapters look like short previews.
- A Suwayomi source that wants a login or a purchase for a chapter fails over to the next source
  straight away, and isn't retried every few minutes. A manual retry still works once you've logged
  in or bought the chapter.

## Linking a source

On the series page, select **Link source** in the Sources section, pick a source, then search for
the series or paste its URL. A source with no search only works with a pasted URL.

![The Link a source dialog with TCB Scans picked, a search for Frieren: Beyond Journey's End, alternative title chips and three matching results](../../../../assets/ui/series/link-source.webp)

## Unlinking a source

Select **Remove mapping** on the source's row and confirm in the **Remove source?** dialog. Chapters
that no other enabled source lists are removed. Files downloaded from this source are detached, so
they can't be read as the chapter they used to be. Reading progress and bookmarks for the removed
chapters are deleted too.

- **Remove and clean up** does the removal above. Tick **Also delete detached files from disk** to
  delete those files as well, if your account is allowed to delete series.
- **Remove without cleanup** skips the chapter clean-up. You confirm it in a second dialog.

Either way, Maki remembers the entry you removed and never links it to that series again on its own.
Linking the same entry by hand undoes that.

![The Remove MangaDex? dialog with the Also delete detached files from disk checkbox, a note that reading progress goes with the removed chapters, and Remove without cleanup and Remove and clean up buttons](../../../../assets/ui/series/remove-source.webp)

## Turning sources off

- In **Manage sources**, the switch on a source's row turns it off for the whole library. Its links
  stay in place and come back when you turn it on again. Each series that uses it shows a note that
  the series' own setting is kept.
- The **Enabled** switch on a series' source row turns that one link off for that series.

## Using a proxy for blocked sources

Some sites block the address of a VPN or a hosting provider. An admin can send chosen sources through
one HTTP proxy under **Settings → Downloads → Source proxy**. Enter the proxy's address, pick
the sources that use it, then press **Test**.

![Source proxy card with a proxy address, a Test button and the sources that go through it](../../../../assets/ui/settings/source-proxy.webp)

- Everything for those sources goes through the proxy: chapter lists, page images, covers, the
  headless browser and FlareSolverr's solves. FlareSolverr must be able to reach the proxy's address
  too.
- When the proxy is down, those sources fail. Maki never falls back to a direct connection.
- Suwayomi sources cannot use it, because Suwayomi makes its own connections.

:::tip
Suwayomi sources are all off until you turn them on. A mixed-language Suwayomi source also needs a
chapter language picked before it can be used. See [Suwayomi extensions](/Maki/guides/sources/suwayomi/).
:::
